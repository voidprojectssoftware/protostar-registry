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

On a home server, `registry.sh` in your registry folder does the whole upgrade. Read the release notes at
[github.com/voidprojectssoftware/protostar-registry/releases](https://github.com/voidprojectssoftware/protostar-registry/releases),
then:

```bash
cd ~/protostar-registry && ./registry.sh update          # the newest release; or name one: ./registry.sh update v0.9.0
```

It says which release it moves from and to, then:

1. pulls the new image (a tag that does not exist stops here, with nothing changed);
2. stops the registry and writes a [backup](#back-up) to `~/protostar-backups/<date>-before-<tag>`;
3. starts the new release with the [step 6](./home-server.md#6-start-the-registry) command; Postgres and the
   object store keep running, so everyone stays signed in;
4. waits for `/health` and checks `/v1/meta` names the new version;
5. only then writes the new `TAG` into `settings.sh`.

The registry applies any database migration by itself when it starts. If any step fails, the script stops,
`settings.sh` still names the release you had, and it prints the exact command to go back:

```bash
./registry.sh rollback ~/protostar-backups/<date>-before-<tag>
```

If you do not have `registry.sh` yet (a server set up before it existed), download it into your registry folder
from the release you are moving to:

```bash
cd ~/protostar-registry
curl -fsSLO https://raw.githubusercontent.com/voidprojectssoftware/protostar-registry/<new release>/scripts/registry.sh
chmod +x registry.sh
```

`registry.sh` only works on the containers and volumes [the home server guide](./home-server.md) starts. It refuses
to run when one of them is missing, runs a different image, keeps its data in another volume, or belongs to a
Compose project. If you gave them other names, set them in `settings.sh` (the script's header lists the settings:
`POSTGRES_CONTAINER`, `REGISTRY_CONTAINER`, `BACKUP_DIR` and the rest). It starts the registry with the step 6
command, so if you changed that command, upgrade by hand instead.

### Go back to the release you had

Migrations only go forward, and a registry refuses to start on a database a newer release migrated: it logs the
migrations it does not know and exits, without changing anything. So to go back, put back the data too:

```bash
cd ~/protostar-registry && ./registry.sh rollback     # the newest pre-update backup; or name one
```

It asks you to type `yes` (or pass `--yes`), then checks that the backup's dump and object store copy read through to
the end (a damaged backup stops it with nothing changed), and backs up the current state to
`~/protostar-backups/<date>-before-rollback-from-<tag>`, so the rollback can itself be undone by rolling back to that
folder. (A plain `rollback` never picks one of these.) Then it removes the registry container, replaces the database
with the backup's dump (it drops and creates the database, so tables the newer release added go too), replaces the object
store's files with the backup's copy, starts the release the backup was taken on, checks it, and writes that `TAG`
into `settings.sh`. If anything fails part way, it names the folder with the state from before the rollback. **Anything
stored after the backup is gone from the registry** (it stays in the before-rollback folder); run `protostar sessions push --verify` on each
machine afterwards to send sessions again.

The object store is restored as well as the database because it is not purely append-only: transcript chunks are
stored by content and never changed, but deleting a session deletes its chunks. A database put back without the
object store would point at chunks deleted after the backup. Chunks uploaded after the backup would only be orphans
(the registry sweeps those), but restoring both is the one way to be exactly where the backup was.

### Upgrade by hand (Compose, the trial, or without the script)

1. Find the newest release and read its notes. [Back up](#back-up) first: migrations only go forward.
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
   same `PORT`: unset, Docker picks a random port). With Compose, change the image tag and run `docker compose up -d`.
4. Check it: `curl -sk https://<address>/v1/meta` (for the trial, `curl -s http://127.0.0.1:$PORT/v1/meta`) shows the new `version`, and `protostar auth status` still
   says you are signed in. The registry applies any database migration by itself when it starts.

To go back by hand, follow [Restore](#restore) with the backup from step 1, then start the release you had.

To run the migration as its own step, or read its SQL before it runs, see
[Choosing when it migrates](../deploy/production.md#choosing-when-it-migrates).

## Back up

On a home server, `cd ~/protostar-registry && ./registry.sh backup` writes everything below into
`~/protostar-backups/<date>` while the registry keeps running. By hand, run this on the machine the registry runs
on. It writes a dated folder with a database dump and a copy of the object store:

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
