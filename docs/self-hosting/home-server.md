---
sidebar_position: 2
title: How to run a registry on your home network
sidebar_label: On your home network
---

# How to run a registry on your home network

This gives you a registry you keep, on a Linux machine on your own network. Other machines reach it at `https://<its address>:7443`. It serves
HTTPS itself with a certificate you make, so it needs no reverse proxy.

If you already run a proxy with a certificate your machines trust, follow [How to run a registry on a public address](./public-server.md)
with your local host name instead.

## Before you start

You need:

- A Linux machine with Docker Engine that stays on, with an address that does not change: an IP address your router always gives it, or a name your
  network resolves, such as `homeserver.lan`.
- `openssl` and `curl` on it.
- The [`protostar` command](https://github.com/voidprojectssoftware/protostar-cli#install-the-cli) on each machine that will use the registry.

Run steps 1 to 7 on the server, in one terminal. If it closes before step 5, run `. ./settings.sh` and do steps 2 and 3 again.

## 1. Make a folder and write down the address

Change the values to yours before you run this. For `TAG`, take the [newest release](https://github.com/voidprojectssoftware/protostar-registry/releases).

```bash
mkdir -p ~/protostar-registry && cd ~/protostar-registry
cat > settings.sh <<'EOF'
REGISTRY_ADDRESS=192.168.1.50   # how other machines reach this server: its IP address or its name
PORT=7443                       # the port the registry listens on
TAG=v0.23.0                     # the registry release to run
EOF
. ./settings.sh
echo "The registry will be https://$REGISTRY_ADDRESS:$PORT"
```

## 2. Choose how people sign in

**With a password the registry makes.** This needs no other service, and v0.23.0 or newer. People join with an invite from you.

```bash
SIGN_IN_SETTINGS="SignIn__Providers=password"
```

**Or with GitHub.** Any release has it.

1. Print the callback address GitHub needs:
   ```bash
   echo "https://$REGISTRY_ADDRESS:$PORT/signin-github"
   ```
2. Open [github.com/settings/applications/new](https://github.com/settings/applications/new). For an organization, go to its Settings, Developer
   settings, OAuth Apps, New OAuth App. It has to be an **OAuth App**, not a GitHub App.
3. Give it any name and homepage address. For **Authorization callback URL**, enter the address from step 1 exactly.
4. Select **Register application**, then **Generate a new client secret**. GitHub shows the secret once.
5. Give both values to the shell. The secret is not shown as you type:
   ```bash
   read -rp "GitHub client ID: " GITHUB_CLIENT_ID
   read -rsp "GitHub client secret: " GITHUB_CLIENT_SECRET; echo
   SIGN_IN_SETTINGS="GitHub__ClientId=$GITHUB_CLIENT_ID
   GitHub__ClientSecret=$GITHUB_CLIENT_SECRET
   GitHub__Registration=invite"
   ```
   If anybody with a GitHub account who can reach the server may join, leave out the `GitHub__Registration` line.

[How to choose how people sign in](./people/choose-sign-in.md) compares these, and passkeys.

## 3. Make a TLS certificate

This makes a self-signed certificate for the server's address, good for a little over two years:

```bash
if [[ $REGISTRY_ADDRESS =~ ^[0-9.]+$ ]]; then SAN="IP:$REGISTRY_ADDRESS"; else SAN="DNS:$REGISTRY_ADDRESS"; fi
TLS_PASSWORD=$(openssl rand -hex 24)
mkdir -p tls
openssl req -x509 -newkey rsa:3072 -sha256 -days 825 -nodes \
  -subj "/CN=$REGISTRY_ADDRESS" \
  -addext "subjectAltName=$SAN" \
  -addext "basicConstraints=critical,CA:FALSE" \
  -addext "extendedKeyUsage=serverAuth" \
  -keyout tls/tls.key -out tls/tls.crt
openssl pkcs12 -export -inkey tls/tls.key -in tls/tls.crt -passout "pass:$TLS_PASSWORD" -out tls/tls.pfx
chmod 644 tls/tls.pfx    # the registry's user, UID 1654, must read it; its password goes into registry.env
```

## 4. Make the token keys

The registry signs what it gives the CLI with two keys. Make them once and keep them, because replacing them signs everybody out.

```bash
curl -fsSLO "https://raw.githubusercontent.com/voidprojectssoftware/protostar-registry/$TAG/scripts/generate-token-certificates.sh"
bash generate-token-certificates.sh --mode 644 token-certs
```

The key files are readable by every user of the server, and encrypted with passwords that only you can read. To let only the registry's user
read them, run `sudo bash generate-token-certificates.sh --owner 1654 token-certs` instead.

Download the script that upgrades and backs up this server later:

```bash
curl -fsSLO "https://raw.githubusercontent.com/voidprojectssoftware/protostar-registry/$TAG/scripts/registry.sh"
chmod +x registry.sh
```

## 5. Write the settings file

This makes the passwords for Postgres and the object store, and writes them with everything else into `registry.env`, which only you can read:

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
ASPNETCORE_HTTPS_PORTS=8443
ASPNETCORE_Kestrel__Certificates__Default__Path=/tls/tls.pfx
ASPNETCORE_Kestrel__Certificates__Default__Password=$TLS_PASSWORD
ConnectionStrings__registrydb=Host=protostar-postgres;Database=registry;Username=registry;Password=$POSTGRES_PASSWORD;GSS Encryption Mode=Disable
ObjectStore__ServiceUrl=http://protostar-objectstore:9000
ObjectStore__AccessKey=$OBJECTSTORE_ACCESS_KEY
ObjectStore__SecretKey=$OBJECTSTORE_SECRET_KEY
$SIGN_IN_SETTINGS
PublicOrigin=https://$REGISTRY_ADDRESS:$PORT
OpenIddict__SigningCertificate__Path=/token-certs/signing.pfx
OpenIddict__EncryptionCertificate__Path=/token-certs/encryption.pfx
EOF
)
```

[Settings](../reference/settings.md) describes each of them.

## 6. Start the registry

Postgres and the object store first:

```bash
docker network create protostar

docker run -d --name protostar-postgres --network protostar --restart unless-stopped \
  --env-file registry.env \
  -v protostar-postgres:/var/lib/postgresql \
  postgres:18

docker run -d --name protostar-objectstore --network protostar --restart unless-stopped \
  --env-file registry.env \
  -v protostar-objectstore:/data \
  rustfs/rustfs:1.0.5
```

Then the registry:

```bash
cd ~/protostar-registry && . ./settings.sh
docker run -d --name protostar-registry --network protostar --restart unless-stopped \
  -p $PORT:8443 \
  --env-file registry.env \
  --env-file token-certs/passwords.env \
  -v "$PWD/tls/tls.pfx:/tls/tls.pfx:ro" \
  -v "$PWD/token-certs:/token-certs:ro" \
  ghcr.io/voidprojectssoftware/protostar-registry:$TAG
```

All three start again when the server does.

## 7. Check that it is running

```bash
until curl -sk https://localhost:$PORT/health | grep -q Healthy; do sleep 2; done
curl -sk https://localhost:$PORT/v1/meta; echo
curl -sk https://localhost:$PORT/.well-known/openid-configuration | grep -o '"issuer": *"[^"]*"'
```

You should see the version you chose and `"issuer": "https://<your address>:<port>/"`. If the first line never ends, `docker logs protostar-registry` names
what is wrong in its last lines.

## 8. Trust the certificate on each machine

Do this on every machine that will use the registry, and on the server too if you use Claude Code there. Copy the certificate over, for example with
`scp server:protostar-registry/tls/tls.crt protostar-registry.crt`, then:

- **Linux:** run this, and add the `export` line to your `~/.bashrc`:
  ```bash
  mkdir -p ~/.protostar-certs && cp protostar-registry.crt ~/.protostar-certs/
  export SSL_CERT_DIR=$HOME/.protostar-certs:/etc/ssl/certs
  ```
- **macOS:** `security add-trusted-cert -r trustRoot -k ~/Library/Keychains/login.keychain-db protostar-registry.crt`
- **Windows (PowerShell):** `Import-Certificate -FilePath protostar-registry.crt -CertStoreLocation Cert:\CurrentUser\Root`

On Linux your browser may still warn about the certificate. It is your own server, so it is safe to continue.

## 9. Join and connect

The first account on the registry needs no invite and is its administrator. Make it now, before anybody else on your network does:

```bash
protostar auth login --registry https://192.168.1.50:7443
```

The sign-in page says the registry has no accounts yet: choose **Make the first account**. With GitHub alone, coming back from GitHub makes it. If you set `SignIn__FirstAccountIsAdministrator=false`,
make an invite for yourself on the server instead, and open the link it prints:

```bash
docker exec protostar-registry dotnet Protostar.Registry.Api.dll create-invite --admin
```

Follow the page. With a password, save the password and the recovery codes in your password manager before you go on: they
are shown once. You are now the administrator, and can [invite others](./people/invite-people.md) at `https://<your address>:<port>/invites`.

Then connect the machine, with your own address and port:

```bash
protostar auth login --registry https://192.168.1.50:7443
protostar sessions push
protostar setup
```

Your browser opens for the sign-in, and the terminal then says `Signed in to https://192.168.1.50:7443`. The second command backs up your sessions, and the third has new
ones backed up as you work.

## If it does not work

| You see | Do |
|---|---|
| `The SSL connection could not be established` | This machine does not trust the certificate. On Linux, check that `SSL_CERT_DIR` is set in this terminal |
| GitHub says the `redirect_uri` is not associated with the application | The OAuth app's callback is not exactly `https://<address>:<port>/signin-github` |
| The log names `SignIn__Providers` and the registry stops | The release in `TAG` does not have that way to sign in. Use a newer one, or GitHub |
| `relation "__EFMigrationsHistory" does not exist` in the log of a first start | Nothing. The registry looks for the table before it makes it |

## Next

[Set up backups](./back-up-and-restore.md) now, before you need them. Keep the port closed to the internet unless you mean to share the registry.
