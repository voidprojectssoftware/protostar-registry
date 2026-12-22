---
sidebar_position: 3
title: How to run a registry on a public address
sidebar_label: On a public address
---

# How to run a registry on a public address

This gives you a registry at an address such as `https://registry.example.com`, behind a reverse proxy you already run: Nginx Proxy Manager,
Caddy, Traefik or nginx. The proxy holds the TLS certificate. The registry serves plain HTTP to it.

```
CLI and browser --https--> reverse proxy --http--> protostar-registry:8080 --> protostar-postgres
                                                                          \-> protostar-objectstore
```

Some steps are the same as [on a home network](./home-server.md), and link there.

## Before you start

You need:

- A Linux machine with Docker Engine, `openssl` and `curl`.
- A host name whose DNS points at your proxy. **Choose one you will keep:** passkeys stop working when it changes.
- A certificate for that name on the proxy, for example from Let's Encrypt.
- A proxy that sends `X-Forwarded-Proto` and `X-Forwarded-For`, passes on the original `Host` or sends `X-Forwarded-Host`, and does not rewrite `Location` headers.
  Nginx Proxy Manager and Caddy do this without being told.

## 1. Find out which address the proxy has

The registry believes forwarded headers only from an address you give it, so that nobody else can pretend to be the proxy. Make the folder and the
network first, because the network decides that address when the proxy is on this machine:

```bash
mkdir -p ~/protostar-registry && cd ~/protostar-registry
docker network create protostar
docker network inspect protostar -f 'Gateway: {{(index .IPAM.Config 0).Gateway}}'
```

- **If the proxy is on another machine,** `KNOWN_PROXY` below is that machine's IP address. The proxy will forward to `http://<this machine>:<PORT>`.
- **If the proxy is on this machine,** installed directly or in a container with host networking, `KNOWN_PROXY` is the gateway address just printed. The proxy will forward to
  `http://127.0.0.1:<PORT>`. If it forwards to this machine's network address instead, the registry sees that one, so use it.

```bash
cat > settings.sh <<'EOF'
PUBLIC_HOST=registry.example.com   # the public host name
KNOWN_PROXY=172.18.0.1             # the proxy's address, as above
PORT=8080                          # the port the proxy forwards to on this machine
TAG=v0.23.0                        # the registry release to run
EOF
. ./settings.sh
```

## 2. Choose how people sign in

**With a passkey,** from v0.21.0 on. It needs no other service, and people join with an invite from you:

```bash
SIGN_IN_SETTINGS="SignIn__Providers=passkey"
```

**Or with GitHub.** Make an OAuth app as in [step 2 for a home network](./home-server.md#2-choose-how-people-sign-in), with the callback
`https://registry.example.com/signin-github` and no port, and run the last block there.

To offer both, see [How to choose how people sign in](./people/choose-sign-in.md).

## 3. Make the token keys

As in [step 4 for a home network](./home-server.md#4-make-the-token-keys).

## 4. Write the settings file

```bash
POSTGRES_PASSWORD=$(openssl rand -hex 24)
OBJECTSTORE_ACCESS_KEY=$(openssl rand -hex 12)
OBJECTSTORE_SECRET_KEY=$(openssl rand -hex 24)
(umask 077; cat > registry.env <<EOF
POSTGRES_USER=registry
POSTGRES_DB=registry
POSTGRES_PASSWORD=$POSTGRES_PASSWORD
RUSTFS_ACCESS_KEY=$OBJECTSTORE_ACCESS_KEY
RUSTFS_SECRET_KEY=$OBJECTSTORE_SECRET_KEY
ASPNETCORE_ENVIRONMENT=Production
ConnectionStrings__registrydb=Host=protostar-postgres;Database=registry;Username=registry;Password=$POSTGRES_PASSWORD;GSS Encryption Mode=Disable
ObjectStore__ServiceUrl=http://protostar-objectstore:9000
ObjectStore__AccessKey=$OBJECTSTORE_ACCESS_KEY
ObjectStore__SecretKey=$OBJECTSTORE_SECRET_KEY
$SIGN_IN_SETTINGS
PublicOrigin=https://$PUBLIC_HOST
OpenIddict__SigningCertificate__Path=/token-certs/signing.pfx
OpenIddict__EncryptionCertificate__Path=/token-certs/encryption.pfx
ForwardedHeaders__KnownProxies=$KNOWN_PROXY
EOF
)
```

## 5. Start the registry

Start Postgres and the object store as in [step 6 for a home network](./home-server.md#6-start-the-registry), without its first line, since the network exists. Then:

```bash
cd ~/protostar-registry && . ./settings.sh
docker run -d --name protostar-registry --network protostar --restart unless-stopped \
  -p $PORT:8080 \
  --env-file registry.env \
  --env-file token-certs/passwords.env \
  -v "$PWD/token-certs:/token-certs:ro" \
  ghcr.io/voidprojectssoftware/protostar-registry:$TAG
```

Keep the plain HTTP port away from everybody but the proxy:

- **If the proxy is on this machine,** publish the port on loopback only: `-p 127.0.0.1:$PORT:8080`.
- **If it is on another machine,** let your firewall admit only the proxy to the port. If you cannot, [give the proxy a secret](./operations/origin-secret.md).

## 6. Point the proxy at it

Add a host for the public name, with its certificate, forwarding to the address from step 1. In Nginx Proxy Manager that is a Proxy Host with scheme
`http`, the machine's address and port, and the certificate on the SSL tab.

## 7. Check it from outside

```bash
curl -s https://registry.example.com/health; echo
curl -s https://registry.example.com/v1/meta; echo
curl -s https://registry.example.com/.well-known/openid-configuration | grep -o '"issuer": *"[^"]*"'
```

You should see `Healthy`, the version, and `"issuer": "https://registry.example.com/"`.

## 8. Join and connect

The first account on the registry needs no invite and is its administrator. **Sign in as soon as the registry answers**: until somebody does,
whoever reaches its address first gets that account. `protostar auth login`, below, makes it: with GitHub as you come back from GitHub, otherwise with **Make the first account** on the sign-in page.

If you would rather nobody could, set `SignIn__FirstAccountIsAdministrator=false` before the first start, and make an invite for yourself on the
server instead, then open the link it prints:

```bash
docker exec protostar-registry dotnet Protostar.Registry.Api.dll create-invite --admin
```

Then, on each machine:

```bash
protostar auth login --registry https://registry.example.com
protostar sessions push
protostar setup
```

To be sure that sign-ins last, restart the registry and run `protostar auth status`. You should still be signed in.

## If it does not work

| You see | Do |
|---|---|
| `This server only accepts HTTPS requests` (ID2083) with a `400`, or `http://` addresses in the discovery document | The registry does not believe the proxy. `KNOWN_PROXY` is not the address the connection comes from, or the proxy does not send `X-Forwarded-Proto` |
| The registry stops at startup and names `PublicOrigin` | It has to be only `https://` and the name, with no path |

## Use Docker Compose instead

[`docker-compose.example.yml`](https://github.com/voidprojectssoftware/protostar-registry/blob/main/docs/deploy/docker-compose.example.yml) is the same setup in one file, with the values in a
`.env` file beside it. Its first lines say what it expects.

## Next

[Set up backups](./back-up-and-restore.md); `registry.sh backup` works here. [Upgrade by hand](./maintain.md#upgrade-by-hand): `registry.sh update` and `rollback` start the
registry with its own HTTPS certificate, as on a home network, which this one does not have.
