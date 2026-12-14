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

- **Docker** (Docker Desktop on macOS or Windows, or Docker Engine on Linux). On a Mac with Apple Silicon or
  another arm64 machine, use a release newer than v0.7.0, the first published for arm64; see
  [What it runs on](./index.md#what-it-runs-on).
- A shell: these commands are for bash or zsh on Linux and macOS. On Windows, run them in WSL 2.
- No other containers named `protostar-postgres`, `protostar-objectstore` or `protostar-registry` (from an
  earlier try, for example): the commands below use those names. `docker ps -a --filter name=protostar-` lists
  any.
- About 10 minutes, most of it downloading images.
- Registry **v0.3.0 or newer**. Earlier releases refuse plain HTTP, so they need a certificate for `localhost`
  first; use the copy of this page in that release.

There is no certificate to make. A registry in Development mode accepts plain HTTP when it is addressed as
`localhost` or `127.0.0.1`, and the CLI accepts plain HTTP to those addresses only. Nothing leaves your
computer, so there is nothing to encrypt.

The registry will listen on `http://127.0.0.1:7443`. If something on your computer already uses port 7443 (a
registry development stack does), choose another port in the first step.

## 1. Choose a port and a version

```bash
PORT=7443
TAG=v0.3.0    # use the newest release: see "Which version to run"
```

These two variables live only in this terminal. The upgrade and restore commands use them again, so set them
the same way in any new terminal.

## 2. Start Postgres, the object store and the registry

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
  -p 127.0.0.1:$PORT:8080 \
  -e ASPNETCORE_ENVIRONMENT=Development \
  -e "ConnectionStrings__registrydb=Host=protostar-postgres;Database=registry;Username=registry;Password=try-it;GSS Encryption Mode=Disable" \
  -e ObjectStore__ServiceUrl=http://protostar-objectstore:9000 \
  -e ObjectStore__AccessKey=try-it-access \
  -e ObjectStore__SecretKey=try-it-secret \
  -v protostar-home:/home/app \
  ghcr.io/voidprojectssoftware/protostar-registry:$TAG
```

The `protostar-home` volume keeps the registry's development token keys, so you stay signed in when the
container restarts. The passwords here (`try-it`) are fine because nothing outside your computer can reach
these containers.

## 3. Check that it is running

The first start creates the database tables, which takes a few seconds:

```bash
until curl -s http://127.0.0.1:$PORT/health | grep -q Healthy; do sleep 2; done
curl -s http://127.0.0.1:$PORT/health; echo
curl -s http://127.0.0.1:$PORT/v1/meta; echo
```

You should see `Healthy`, then a line starting
`{"service":"protostar-registry","version":"0.3.0","apiMajors":[1],"capabilities":[...`.
If the loop never ends, `docker logs protostar-registry` says why.

## 4. Install the CLI and sign in

Install the CLI with the
[one-line installer](https://github.com/voidprojectssoftware/protostar-cli#install-the-cli), or download the binary for
your system from its [releases](https://github.com/voidprojectssoftware/protostar-cli/releases). Then:

```bash
protostar auth login --registry http://127.0.0.1:$PORT --provider dev
```

Your browser opens the registry's sign-in, which signs you in as `dev` straight away and hands control back
to the CLI:

```text
Signed in to http://127.0.0.1:7443 as dev.
```

On a computer with no browser, add `--no-browser`: the CLI prints the address to open instead. The registry
is now saved as your default, so later commands need no `--registry`.

To try it as someone other than `dev`, see
[more than one dev user](develop.md#more-than-one-dev-user).

## 5. Back up a session

If you use Claude Code on this computer, back up its sessions:

```bash
protostar sessions push
protostar sessions list
```

`sessions push` sends every session transcript the registry does not have yet, and `sessions list` shows what
the registry holds. On a computer without Claude Code sessions, `sessions push` says
`No session transcripts found on this machine.` and there is nothing to back up yet. To have new sessions backed up as you work, run `protostar setup`; see the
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

The CLI remembers which sessions it has sent to `http://127.0.0.1:<port>`. If you start a new trial at the same
address, sign in again and run `protostar sessions push --verify` once: plain `sessions push` would say
everything is already backed up, because it trusts that memory, and `--verify` asks the new registry what it
really holds.
