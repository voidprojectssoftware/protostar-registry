---
sidebar_position: 6
title: How to back up and restore a registry
sidebar_label: Back it up and restore it
---

# How to back up and restore a registry

Take a copy of everything a registry holds, and put it back. The commands use the names from [the home network guide](./home-server.md), which
[the public one](./public-server.md) shares. For a registry in AWS, see
[its own page](./aws/back-up.md). Compose puts the project's name in front of the volume names; `docker volume ls` shows them.

**A backup holds the original of every session, and the registry's keys and passwords.** Keep it private, and on another disk than the registry's.

## Back up

With `registry.sh`, while the registry keeps running:

```bash
cd ~/protostar-registry && ./registry.sh backup
```

This writes `~/protostar-backups/<date>` with the database, the object store's files and your registry folder.

By hand:

```bash
umask 077    # only you can read what follows
mkdir -p ~/protostar-backups/$(date +%F) && cd ~/protostar-backups/$(date +%F)
docker exec protostar-postgres pg_dump -U registry -Fc registry > registry.dump
docker stop protostar-objectstore
docker run --rm -v protostar-objectstore:/data:ro -v "$PWD":/backup -e OWNER="$(id -u):$(id -g)" alpine \
  sh -c 'tar czf /backup/objectstore.tgz -C /data . && chown "$OWNER" /backup/objectstore.tgz'
docker start protostar-objectstore
cp -a ~/protostar-registry ./registry-folder
```

The object store stops for the few seconds the copy takes. A machine that sends a session in that moment tries again later.

**If session content is in a folder** and not an object store, copy its volume instead. Nothing has to stop:

```bash
docker run --rm -v protostar-blobs:/data:ro -v "$PWD":/backup -e OWNER="$(id -u):$(id -g)" alpine \
  sh -c 'tar czf /backup/objectstore.tgz -C /data . && chown "$OWNER" /backup/objectstore.tgz'
```

Take the database first in either case.

## Restore

**This deletes what the registry holds now.** Use it when that is lost or unwanted, or on a new machine.

1. Say which backup, and put the registry folder back. An existing one is moved aside:
   ```bash
   BACKUP=~/protostar-backups/<date>
   [ -e ~/protostar-registry ] && mv ~/protostar-registry ~/protostar-registry.old
   cp -a "$BACKUP/registry-folder" ~/protostar-registry
   cd ~/protostar-registry && . ./settings.sh
   ```
2. Remove the containers and volumes, if there are any:
   ```bash
   docker rm -f protostar-registry protostar-objectstore protostar-postgres
   docker volume rm protostar-postgres protostar-objectstore
   ```
3. Start Postgres with the command from [step 6](./home-server.md#6-start-the-registry) (on a new machine, `docker network create protostar` first). Then load the
   database:
   ```bash
   until docker exec protostar-postgres pg_isready -h localhost -U registry -d registry; do sleep 1; done
   docker exec -i protostar-postgres pg_restore -U registry -d registry --no-owner < "$BACKUP/registry.dump"
   ```
4. Put the object store's files into a new volume, before the object store starts:
   ```bash
   docker volume create protostar-objectstore
   docker run --rm -v protostar-objectstore:/data -v "$BACKUP":/backup:ro alpine tar xzf /backup/objectstore.tgz -C /data
   ```
   If content was in a folder, use the volume `protostar-blobs` here and in step 2.
5. Start the object store and the registry with the commands you set them up with. Check `/health`, and run `protostar sessions list`.
6. On each machine that backs up to this registry, run this once. It asks the registry what it has and sends again what the restore lost:
   ```bash
   protostar sessions push --verify
   ```

Everybody stays signed in, because the token keys came back with the folder.

**If the registry refuses its store,** the database and the store are from different backups, or the database is from before the store was marked. Use both from the same
backup, or [adopt the store](./operations/object-store.md#take-a-folder-or-bucket-on-purpose).

What each part is, and what happens without it, is in [Data that must persist](../reference/image.md#data-that-must-persist).
