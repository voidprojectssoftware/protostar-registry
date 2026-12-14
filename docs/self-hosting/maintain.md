---
sidebar_position: 5
title: Upgrade, back up and restore
---

# Upgrade, back up and restore

How to look after a registry you started from [Try it on your machine](./try-it-locally.md) or
[A server on your home network](./home-server.md). Both use the same container and volume names, so the
commands here work for either. If you run the [Compose file](../deploy/docker-compose.example.yml) instead, the
ideas are the same; Compose prefixes the volume names with the project name (`docker volume ls` shows them).

## What to keep

| What | Where | If you lose it |
|---|---|---|
| The database | volume `protostar-postgres` | everything |
| Session transcript content | volume `protostar-objectstore` | every backed-up transcript |
| Token keys (home server) | `token-certs/` in your registry folder | everyone has to sign in again |
| TLS certificate and settings (home server) | `tls/` and `registry.env` in your registry folder | you make new ones, and every client has to trust the new certificate |

## Upgrade to a new version

1. Find the newest release at
   [github.com/voidprojectssoftware/protostar-registry/releases](https://github.com/voidprojectssoftware/protostar-registry/releases)
   and read its notes. If they mention a database migration, [back up](#back-up) first: migrations only go
   forward.
2. Pull the new image, then replace the registry container. Postgres and the object store keep running.
   On a home server, first change `TAG` in `~/protostar-registry/settings.sh` to the new release:
   ```bash
   cd ~/protostar-registry && . ./settings.sh    # home server; for the trial, set PORT=<your port> TAG=<new release> instead
   docker pull ghcr.io/voidprojectssoftware/protostar-registry:$TAG
   docker rm -f protostar-registry
   ```
3. Start the registry again, from the folder you set up in. On a home server, run the registry command in
   [step 6](./home-server.md#6-start-the-registry) again; it reads the tag from `settings.sh`. For the trial,
   run the registry's `docker run` command from
   [step 2](./try-it-locally.md#2-start-postgres-the-object-store-and-the-registry) with the new `TAG` (and the
   same `PORT`: unset, Docker picks a random port).
4. Check it: `curl -sk https://<address>/v1/meta` (for the trial, `curl -s http://127.0.0.1:$PORT/v1/meta`) shows the new `version`, and `protostar auth status` still
   says you are signed in. The registry applies any database migration by itself when it starts.

## Back up

Run this on the machine the registry runs on. It writes a dated folder with a database dump and a copy of the
object store:

```bash
umask 077    # the backup is readable by you alone
mkdir -p ~/protostar-backups/$(date +%F) && cd ~/protostar-backups/$(date +%F)
docker exec protostar-postgres pg_dump -U registry -Fc registry > registry.dump
docker stop protostar-objectstore
docker run --rm -v protostar-objectstore:/data:ro -v "$PWD":/backup -e OWNER="$(id -u):$(id -g)" alpine \
  sh -c 'tar czf /backup/objectstore.tgz -C /data . && chown "$OWNER" /backup/objectstore.tgz'
docker start protostar-objectstore
```

The object store is stopped for the few seconds the copy takes, so the copy is consistent; a CLI that
uploads in that moment retries later. On a home server, also copy your registry folder (it holds the token
keys, the TLS certificate and `registry.env` with every password):

```bash
cp -a ~/protostar-registry ./registry-folder
```

Keep backups somewhere other than the registry's own disk, and keep them private: the dump holds every
session the registry stores, and the folder holds its keys.

## Restore

This puts a backup into an empty registry, on the same machine or a new one. **It deletes the registry's
current data**, so only do it when that data is lost or unwanted.

1. Say which backup to restore:
   ```bash
   BACKUP=~/protostar-backups/<date>
   ```
2. On a home server, put the registry folder back, and work from it: the setup commands below read
   `registry.env` and mount files from it. If `~/protostar-registry` still exists, move it aside first, or `cp`
   puts the copy inside it instead of in its place.
   ```bash
   [ -e ~/protostar-registry ] && mv ~/protostar-registry ~/protostar-registry.old
   cp -a "$BACKUP/registry-folder" ~/protostar-registry
   cd ~/protostar-registry && . ./settings.sh
   ```
   For the trial, set `PORT` and `TAG` as in its [step 1](./try-it-locally.md#1-choose-a-port-and-a-version).
3. Remove the containers and volumes, if they exist:
   ```bash
   docker rm -f protostar-registry protostar-objectstore protostar-postgres
   docker volume rm protostar-postgres protostar-objectstore
   ```
4. Start Postgres with the same `docker run` command as when you set up (its own volume starts empty), wait
   until it accepts connections, and load the dump:
   ```bash
   until docker exec protostar-postgres pg_isready -h localhost -U registry -d registry; do sleep 1; done
   docker exec -i protostar-postgres pg_restore -U registry -d registry --no-owner < "$BACKUP/registry.dump"
   ```
5. Put the object store's files back into a new volume, before the object store starts:
   ```bash
   docker volume create protostar-objectstore
   docker run --rm -v protostar-objectstore:/data -v "$BACKUP":/backup:ro alpine tar xzf /backup/objectstore.tgz -C /data
   ```
6. Start the object store and the registry with the same `docker run` commands as when you set up, then check
   `/health` and run `protostar sessions list`.
7. On each machine that backs up to this registry, run `protostar sessions push --verify` once. The CLI
   remembers what it has sent, so a plain `sessions push` skips sessions it sent after the backup was taken;
   `--verify` asks the registry what it holds and sends again what the restore lost.

On a home server, the token keys come back with the folder, so everyone stays signed in. The trial on
[Try it on your machine](./try-it-locally.md) keeps its keys in the `protostar-home` volume instead, which this
does not remove or back up: restored on the same computer you stay signed in, restored on another one you run
`protostar auth login` again.
