---
sidebar_position: 2
title: A server on your home network
---

# A server on your home network

Run a registry you keep, on a Linux machine on your own network, for yourself or a few people. Other
machines on the network connect to it at `https://<server address>:7443`. It is not reachable from the
internet unless you forward a port to it; for that, see [Reachable from anywhere](./public-server.md).

The registry serves HTTPS itself here, with a certificate you make, so no reverse proxy is needed. If you
already run a reverse proxy with a certificate your machines trust (Nginx Proxy Manager, Caddy, Traefik),
follow [Reachable from anywhere](./public-server.md) instead, with your local hostname as the public one.

## Before you start

- **A Linux machine with Docker Engine** (see [What it runs on](./index.md#what-it-runs-on) for others), that stays on, with a fixed address on your network: an IP address
  your router always gives it, or a name your network resolves (for example `homeserver.lan`).
- **openssl** and **curl** on that machine (most distributions have both).
- **A GitHub account.** People sign in with GitHub, so you create a GitHub OAuth app in step 2. It costs
  nothing and takes two minutes.
- The **`protostar` CLI** on each machine that will use the registry
  ([install it](https://github.com/voidprojectssoftware/protostar-cli#install-the-cli)).

Run steps 1 to 7 on the server, in one terminal. Steps 2 and 3 keep the GitHub secret and the certificate's
password in shell variables only, and step 5 writes them to `registry.env`; if the terminal closes before step
5, run `. ./settings.sh` and steps 2.5 and 3 again (step 3 makes a new certificate, which is fine before
anyone trusts it).

The containers are named `protostar-postgres`, `protostar-objectstore` and `protostar-registry`, on a network
called `protostar`. If you already ran [the trial](./try-it-locally.md) on this machine, throw it away first
(its last section): the names would collide.

## 1. Make a folder and write down the address

Everything the registry needs on disk lives in this folder. Change the three values to yours before you
run this (or edit `settings.sh` afterwards and run `. ./settings.sh` again):

```bash
mkdir -p ~/protostar-registry && cd ~/protostar-registry
cat > settings.sh <<'EOF'
REGISTRY_ADDRESS=192.168.1.50   # how other machines reach this server: its IP address or its name
PORT=7443                       # the port the registry listens on
TAG=v0.3.0                      # the registry release to run (see "Which version to run")
EOF
. ./settings.sh
echo "The registry will be https://$REGISTRY_ADDRESS:$PORT"
```

Use the newest release for `TAG` (see [Which version to run](./index.md#which-version-to-run)).

## 2. Create a GitHub OAuth app

1. Print the callback URL GitHub needs:
   ```bash
   echo "https://$REGISTRY_ADDRESS:$PORT/signin-github"
   ```
2. Open [github.com/settings/applications/new](https://github.com/settings/applications/new) (or, for an
   organization, its Settings, then Developer settings, then OAuth Apps, then New OAuth App). Pick an
   **OAuth App**, not a GitHub App.
3. Fill in:
   - **Application name:** anything, for example `protostar registry (home)`
   - **Homepage URL:** `https://github.com/voidprojectssoftware/protostar-registry` (any URL works)
   - **Authorization callback URL:** the URL from step 2.1, exactly
4. Select **Register application**, then **Generate a new client secret**. GitHub shows the secret once.
5. Give both values to the shell (the secret is not echoed):
   ```bash
   read -rp "GitHub client ID: " GITHUB_CLIENT_ID
   read -rsp "GitHub client secret: " GITHUB_CLIENT_SECRET; echo
   ```

## 3. Make a TLS certificate

The CLI only talks to a registry over HTTPS. This makes a self-signed certificate for the server's address,
valid for a little over two years:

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
chmod 644 tls/tls.pfx    # the registry runs as UID 1654 and must read it; the password stays in registry.env
```

Each machine that uses the registry will trust `tls/tls.crt` in step 8.

## 4. Make the token keys

The registry signs the tokens it gives the CLI with two keys of its own. Make them once and keep them:
replacing them signs everyone out.

```bash
curl -fsSLO "https://raw.githubusercontent.com/voidprojectssoftware/protostar-registry/$TAG/scripts/generate-token-certificates.sh"
bash generate-token-certificates.sh --mode 644 token-certs
```

`--mode 644` makes the two `.pfx` files readable by the registry's user (UID 1654), and the script says what it
set. They are encrypted with the passwords in `token-certs/passwords.env`, which stays mode 600, readable only by
you. To make the key files readable by the registry's user alone, run
`sudo bash generate-token-certificates.sh --owner 1654 token-certs` instead: it leaves them mode 600, owned by
UID 1654, and gives `passwords.env` back to you.

Download `registry.sh` too, the script that [upgrades, backs up and rolls back](./maintain.md#upgrade-to-a-new-version)
this server later:

```bash
curl -fsSLO "https://raw.githubusercontent.com/voidprojectssoftware/protostar-registry/$TAG/scripts/registry.sh"
chmod +x registry.sh
```

## 5. Write the settings file

This writes `registry.env` with random passwords for Postgres and the object store and everything the
registry needs. Only you can read it.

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
GitHub__ClientId=$GITHUB_CLIENT_ID
GitHub__ClientSecret=$GITHUB_CLIENT_SECRET
OpenIddict__Issuer=https://$REGISTRY_ADDRESS:$PORT
OpenIddict__SigningCertificate__Path=/token-certs/signing.pfx
OpenIddict__EncryptionCertificate__Path=/token-certs/encryption.pfx
EOF
)
```

Every setting is described in [Running the registry in production](../deploy/production.md#environment-variables).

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

Then the registry. `./registry.sh update` runs this same command when you [upgrade](./maintain.md#upgrade-to-a-new-version):

```bash
cd ~/protostar-registry && . ./settings.sh
docker run -d --name protostar-registry --network protostar --restart unless-stopped \
  -p $PORT:8443 \
  --env-file registry.env \
  --env-file token-certs/passwords.env \
  -v "$PWD/tls/tls.pfx:/tls/tls.pfx:ro" \
  -v "$PWD/token-certs:/token-certs:ro" \
  -v protostar-dataprotection:/home/app/.aspnet/DataProtection-Keys \
  ghcr.io/voidprojectssoftware/protostar-registry:$TAG
```

`--restart unless-stopped` starts all three again when the server reboots.

## 7. Check that it is running

```bash
until curl -sk https://localhost:$PORT/health | grep -q Healthy; do sleep 2; done
curl -sk https://localhost:$PORT/health; echo
curl -sk https://localhost:$PORT/v1/meta; echo
curl -sk https://localhost:$PORT/.well-known/openid-configuration | grep -o '"issuer": *"[^"]*"'
```

You should see `Healthy`, the version you chose in `/v1/meta`, and
`"issuer": "https://<your address>:<port>/"`. If the loop never ends, `docker logs protostar-registry` says why:
a missing setting is named in its last lines.

## 8. Connect a machine

Do this on each machine that will use the registry (the server too, if you use Claude Code there).

1. Copy `~/protostar-registry/tls/tls.crt` from the server to the machine, for example with
   `scp server:protostar-registry/tls/tls.crt protostar-registry.crt`.
2. Trust it:
   - **Linux:** the CLI reads extra trusted certificates from `SSL_CERT_DIR`. Run this, and add the `export`
     line to your `~/.bashrc`:
     ```bash
     mkdir -p ~/.protostar-certs && cp protostar-registry.crt ~/.protostar-certs/
     export SSL_CERT_DIR=$HOME/.protostar-certs:/etc/ssl/certs
     ```
   - **macOS:** `security add-trusted-cert -r trustRoot -k ~/Library/Keychains/login.keychain-db protostar-registry.crt`
   - **Windows (PowerShell):** `Import-Certificate -FilePath protostar-registry.crt -CertStoreLocation Cert:\CurrentUser\Root`

   On macOS and Windows this also stops the browser's certificate warning on the sign-in page; on Linux the
   browser may still warn once, and it is safe to continue to your own server.
3. Sign in, with your own address and port:
   ```bash
   protostar auth login --registry https://192.168.1.50:7443
   ```
   Your browser goes through the registry to GitHub (GitHub is its only sign-in, so there is no page to choose
   on). Approve the app the first time, and the CLI prints
   `Signed in to https://192.168.1.50:7443 as <your GitHub login>.` The registry is now this machine's default.

   If the CLI says `The SSL connection could not be established`, this machine does not trust the certificate
   yet: check step 2 (on Linux, that `SSL_CERT_DIR` is exported in this terminal). If GitHub says the
   `redirect_uri` is not associated with the application, the OAuth app's callback URL is not exactly
   `https://<address>:<port>/signin-github`.
4. Back up your sessions, and have new ones backed up as you work:
   ```bash
   protostar sessions push
   protostar setup
   ```

Anyone with a GitHub account who can reach the server can sign in and keep their own sessions there; they
cannot see yours. Keep the port closed to the internet unless you mean to share it.

## Next

- [Upgrade, back up and restore](./maintain.md): set up backups now, before you need them.
- [Running the registry in production](../deploy/production.md) for every setting.
