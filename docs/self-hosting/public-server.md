---
sidebar_position: 3
title: Reachable from anywhere
---

# Reachable from anywhere

Run a registry at a public hostname, such as `https://registry.example.com`, so the CLI can reach it from
any network. A reverse proxy you already run (Nginx Proxy Manager, Caddy, Traefik, nginx) holds the TLS
certificate and forwards to the registry, which serves plain HTTP behind it.

```
CLI and browser --https--> reverse proxy (TLS) --http--> protostar-registry:8080 --> protostar-postgres
                                                                                 \-> protostar-objectstore
```

This page is [A server on your home network](./home-server.md) with three changes: no certificate of your own
(the proxy has one), the registry told which proxy to believe, and the public hostname in place of the
server's address. Read that page first; the steps below say where they differ.

## Before you start

Everything [the home server needs](./home-server.md#before-you-start), plus:

- **A hostname** whose DNS points at your reverse proxy, for example `registry.example.com`.
- **A reverse proxy with a valid TLS certificate** for that hostname (for example from Let's Encrypt), that
  sends `X-Forwarded-Proto`, `X-Forwarded-For` and the original `Host` (or `X-Forwarded-Host`). Nginx Proxy
  Manager and Caddy do this by default.
- **The proxy's IP address as the registry sees it.** The registry only believes forwarded headers from this
  address, so nobody else can pretend a request arrived over HTTPS. Step 1 shows you which address it is.

## 1. Folder, network and settings

Make the folder and the Docker network first, because for a proxy on this same machine the network decides
the address the registry sees:

```bash
mkdir -p ~/protostar-registry && cd ~/protostar-registry
docker network create protostar
docker network inspect protostar -f 'Gateway: {{(index .IPAM.Config 0).Gateway}}'
```

Now pick `KNOWN_PROXY`:

- **Proxy on another machine:** that machine's IP address on your network. You will point the proxy at
  `http://<this machine's address>:<PORT>`.
- **Proxy on this machine** (installed directly, or a container with host networking): the `Gateway` address
  just printed. You will point the proxy at `http://127.0.0.1:<PORT>`. (If it forwards to this machine's
  network address instead, the registry sees that address, so use that.)

Then write the settings, as in [home server step 1](./home-server.md#1-make-a-folder-and-write-down-the-address)
but with these values:

```bash
cat > settings.sh <<'EOF'
PUBLIC_HOST=registry.example.com   # the public hostname
KNOWN_PROXY=172.18.0.1             # the proxy's IP address as the registry sees it (see above)
PORT=8080                          # the port the proxy forwards to on this machine
TAG=v0.3.0                         # the registry release to run
EOF
. ./settings.sh
```

## 2. GitHub OAuth app

As in [home server step 2](./home-server.md#2-create-a-github-oauth-app), with the callback URL
`https://<public hostname>/signin-github` (no port):

```bash
echo "https://$PUBLIC_HOST/signin-github"
```

## 3. No TLS certificate

Skip [home server step 3](./home-server.md#3-make-a-tls-certificate): the proxy holds the certificate.

## 4. Token keys

Exactly as [home server step 4](./home-server.md#4-make-the-token-keys).

## 5. Settings file

As [home server step 5](./home-server.md#5-write-the-settings-file), but without the HTTPS lines and with the
proxy and the public origin:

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
GitHub__ClientId=$GITHUB_CLIENT_ID
GitHub__ClientSecret=$GITHUB_CLIENT_SECRET
OpenIddict__Issuer=https://$PUBLIC_HOST
OpenIddict__SigningCertificate__Path=/token-certs/signing.pfx
OpenIddict__EncryptionCertificate__Path=/token-certs/encryption.pfx
ForwardedHeaders__KnownProxies=$KNOWN_PROXY
EOF
)
```

## 6. Start the registry

Postgres and the object store as in [home server step 6](./home-server.md#6-start-the-registry), leaving out its
first line (`docker network create protostar`, done in step 1). Then the registry, which serves plain HTTP on
8080:

```bash
cd ~/protostar-registry && . ./settings.sh
docker run -d --name protostar-registry --network protostar --restart unless-stopped \
  -p $PORT:8080 \
  --env-file registry.env \
  --env-file token-certs/passwords.env \
  -v "$PWD/token-certs:/token-certs:ro" \
  -v protostar-dataprotection:/home/app/.aspnet/DataProtection-Keys \
  ghcr.io/voidprojectssoftware/protostar-registry:$TAG
```

With a **proxy on this machine**, publish the port on loopback only, `-p 127.0.0.1:$PORT:8080`, so the
registry's plain-HTTP port is not reachable from your network and everything goes through the proxy. With a
proxy on another machine it has to be reachable, so keep `-p $PORT:8080` and, if you can, let your firewall
admit only the proxy to that port.

## 7. Point the proxy at it

In your proxy, add a host for `<public hostname>` with its TLS certificate, forwarding to the address from
step 1 (`http://127.0.0.1:<PORT>` for a proxy on this machine). In Nginx Proxy Manager that is a Proxy Host with scheme `http`, the
machine's address and port, and the certificate on the SSL tab. The proxy must not rewrite `Location` headers.

## 8. Check it from outside

```bash
curl -s https://registry.example.com/health; echo
curl -s https://registry.example.com/v1/meta; echo
curl -s https://registry.example.com/.well-known/openid-configuration | grep -o '"issuer": *"[^"]*"'
```

You should see `Healthy`, the version, and `"issuer": "https://registry.example.com/"`. If the discovery
document answers `400` with `This server only accepts HTTPS requests`, or shows `http://` addresses, the
registry is not believing the proxy: `KNOWN_PROXY` is not the address the connection comes from. See
[Behind the reverse proxy](../deploy/production.md#behind-the-reverse-proxy).

## 9. Connect a machine

No certificate to trust: the proxy's certificate is a real one. On each machine:

```bash
protostar auth login --registry https://registry.example.com
protostar sessions push
protostar setup
```

Anyone with a GitHub account can sign in to a public registry and keep their own sessions there; they cannot
see yours.

## With Docker Compose instead

[`docker-compose.example.yml`](../deploy/docker-compose.example.yml) is this same setup as one Compose file:
the same images, settings and token keys, with the values in a `.env` file next to it. Its header lists what
it expects, and [Running the registry in production](../deploy/production.md) describes every variable.

## Next

[Upgrade, back up and restore](./maintain.md) works for this registry as written, with the public hostname in
the checks.
