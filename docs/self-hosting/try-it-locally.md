---
sidebar_position: 1
title: Try it on your machine
---

# Try it on your machine

The fewest steps from nothing to the `protostar` CLI signed in to your own registry and a session backed up.
Everything runs on one computer and nothing is reachable from outside it.

:::warning This mode lets anyone who can reach the port sign in
To skip the GitHub OAuth app, this page runs the registry in its **Development** mode, which adds a
**Local dev user** sign-in: one click, no password, and you are signed in as the user `dev`. The commands below
bind the registry to `127.0.0.1` so only your own computer can reach it. Do not change that, and do not use
this mode for anything you want to keep. For a registry you keep, use
[A server on your home network](./home-server.md).
:::

## Before you start

- **Docker** (Docker Desktop on macOS, or Docker Engine on Linux).
- **openssl**, which Linux and macOS already have.
- A shell: these commands are for bash or zsh on Linux and macOS. On Windows, run them in WSL 2.
- About 10 minutes, most of it downloading images.

The registry will listen on `https://localhost:7443`, the address the CLI uses when you do not tell it
otherwise. If something on your computer already uses port 7443 (a registry development stack does),
choose another port in the first step and pass `--registry https://localhost:<port>` to every `protostar`
command.

## 1. Make a folder and choose a port

```bash
mkdir -p ~/protostar-try && cd ~/protostar-try
PORT=7443
```

## 2. Make a certificate for `https://localhost`

The CLI only talks to a registry over HTTPS, so the registry needs a certificate. For a trial a
self-signed one is fine:

```bash
openssl req -x509 -newkey rsa:2048 -sha256 -days 365 -nodes \
  -subj "/CN=localhost" \
  -addext "subjectAltName=DNS:localhost,IP:127.0.0.1" \
  -addext "basicConstraints=critical,CA:FALSE" \
  -addext "extendedKeyUsage=serverAuth" \
  -keyout tls.key -out tls.crt
openssl pkcs12 -export -inkey tls.key -in tls.crt -passout pass:try-it -out tls.pfx
chmod 644 tls.pfx    # the registry runs as another user (UID 1654) and must be able to read it
```

## 3. Start Postgres, the object store and the registry

```bash
docker network create protostar

docker run -d --name protostar-postgres --network protostar --restart on-failure \
  -e POSTGRES_USER=registry -e POSTGRES_PASSWORD=try-it -e POSTGRES_DB=registry \
  -v protostar-postgres:/var/lib/postgresql \
  postgres:18

docker run -d --name protostar-objectstore --network protostar --restart on-failure \
  -e RUSTFS_ACCESS_KEY=try-it-access -e RUSTFS_SECRET_KEY=try-it-secret \
  -v protostar-objectstore:/data \
  rustfs/rustfs:1.0.5

docker run -d --name protostar-registry --network protostar --restart on-failure \
  -p 127.0.0.1:$PORT:8443 \
  -e ASPNETCORE_ENVIRONMENT=Development \
  -e ASPNETCORE_HTTPS_PORTS=8443 \
  -e ASPNETCORE_Kestrel__Certificates__Default__Path=/certs/tls.pfx \
  -e ASPNETCORE_Kestrel__Certificates__Default__Password=try-it \
  -e "ConnectionStrings__registrydb=Host=protostar-postgres;Database=registry;Username=registry;Password=try-it;GSS Encryption Mode=Disable" \
  -e ObjectStore__ServiceUrl=http://protostar-objectstore:9000 \
  -e ObjectStore__AccessKey=try-it-access \
  -e ObjectStore__SecretKey=try-it-secret \
  -v "$PWD/tls.pfx:/certs/tls.pfx:ro" \
  -v protostar-home:/home/app \
  ghcr.io/voidprojectssoftware/protostar-registry:v0.2.0
```

The `protostar-home` volume keeps the registry's development token keys, so you stay signed in when the
container restarts. The passwords here (`try-it`) are fine because nothing outside your computer can reach
these containers.

## 4. Check that it is running

The first start creates the database tables, which takes a few seconds:

```bash
until curl -sk https://localhost:$PORT/health | grep -q Healthy; do sleep 2; done
curl -sk https://localhost:$PORT/health; echo
curl -sk https://localhost:$PORT/v1/meta; echo
```

You should see `Healthy`, then a line starting
`{"service":"protostar-registry","version":"0.2.0","apiMajors":[1],"capabilities":[...`.
If the loop never ends, `docker logs protostar-registry` says why.

## 5. Trust the certificate

`curl -k` skips the certificate check; the CLI does not. Tell your system to trust `tls.crt`:

- **Linux:** the CLI reads extra trusted certificates from `SSL_CERT_DIR`. Put this in the shell you run
  `protostar` from (or in your `~/.bashrc`):
  ```bash
  mkdir -p ~/.protostar-certs && cp ~/protostar-try/tls.crt ~/.protostar-certs/protostar-try.crt
  export SSL_CERT_DIR=$HOME/.protostar-certs:/etc/ssl/certs
  ```
- **macOS:** add it to your login keychain (it asks for your password):
  ```bash
  security add-trusted-cert -r trustRoot -k ~/Library/Keychains/login.keychain-db tls.crt
  ```

Your browser will still warn about the certificate when the sign-in page opens, unless it uses the system's
trusted certificates. For this trial it is safe to continue past the warning to `localhost`.

## 6. Install the CLI and sign in

Install the CLI with the
[one-line installer](https://github.com/voidprojectssoftware/protostar-cli#install-the-cli), or download the binary for
your system from its [releases](https://github.com/voidprojectssoftware/protostar-cli/releases). Then:

```bash
protostar auth login --registry https://localhost:$PORT --provider dev
```

Your browser opens the registry's sign-in, which signs you in as `dev` straight away and hands control back
to the CLI:

```text
Signed in to https://localhost:7443 as dev.
```

On a computer with no browser, add `--no-browser`: the CLI prints the address to open instead. The registry
is now saved as your default, so later commands need no `--registry`.

## 7. Back up a session

If you use Claude Code on this computer, back up its sessions:

```bash
protostar sessions push
protostar sessions list
```

`sessions push` sends every session transcript the registry does not have yet, and `sessions list` shows what
the registry holds. To have new sessions backed up as you work, run `protostar setup`; see the
[CLI docs](https://github.com/voidprojectssoftware/protostar-cli/tree/main/docs).

## Upgrade, back up, or start again

[Upgrade, back up and restore](./maintain.md) applies to this registry too. To throw the trial away
completely:

```bash
docker rm -f protostar-registry protostar-objectstore protostar-postgres
docker volume rm protostar-home protostar-objectstore protostar-postgres
docker network rm protostar
protostar auth logout
```

Then delete `~/protostar-try` (and `~/.protostar-certs` on Linux, or the `localhost` certificate in Keychain
Access on macOS).
