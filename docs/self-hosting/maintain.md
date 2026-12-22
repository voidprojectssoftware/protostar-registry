---
sidebar_position: 5
title: How to upgrade a registry
sidebar_label: Upgrade it
---

# How to upgrade a registry

Move your registry to a newer release, and go back if it does not suit you. If the `protostar` command sent you here, this is the page: it needs a
newer registry than the one it talks to, and upgrading is done on the machine the registry runs on.

If the registry runs in an AWS account from `setup.sh`, follow [How to upgrade or change a registry in AWS](./aws/upgrade.md) instead.

Looking for something that was on this page?
<a id="what-to-keep"></a><a id="back-up"></a><a id="restore"></a>[Back up and restore](./back-up-and-restore.md),
<a id="reclaim-space-from-sessions-stored-before-compaction"></a>[reclaim space](./operations/reclaim-space.md),
<a id="send-telemetry-to-a-collector"></a>[send telemetry to a collector](./operations/send-telemetry.md).

## Upgrade to a new version

If you set the server up from [the home network guide](./home-server.md), `registry.sh` in your registry folder does all of it. Read the
[release notes](https://github.com/voidprojectssoftware/protostar-registry/releases), then:

```bash
cd ~/protostar-registry && ./registry.sh update
```

This moves to the newest release. To choose one, name it: `./registry.sh update v0.23.0`.

The script backs up first, starts the new release, and checks that it answers. Postgres and the object store keep running, and
everybody stays signed in. The registry is away for as long as the backup and the start take.

If something fails, the script stops and prints the command that goes back. If the tag does not exist, nothing has changed.

**If you do not have `registry.sh`,** download it into the folder from the release you are moving to:

```bash
cd ~/protostar-registry
curl -fsSLO https://raw.githubusercontent.com/voidprojectssoftware/protostar-registry/<new release>/scripts/registry.sh
chmod +x registry.sh
```

**If the script refuses to run,** your containers or volumes are not the ones the guide makes. If only their names differ, set the names in
`settings.sh`; the script's first lines list the settings. If you changed the command that starts the registry, or you use Compose or a reverse proxy, upgrade by hand.

## Go back to the release you had

A registry refuses to start on a database that a newer release changed, so going back means putting back the data too. **Whatever was stored after the
backup leaves the registry.**

```bash
cd ~/protostar-registry && ./registry.sh rollback
```

It uses the newest backup that an update made. To choose one, name its folder: `./registry.sh rollback ~/protostar-backups/<date>-before-<tag>`.

It asks you to type `yes`. Then it checks that the backup can be read, saves the present state to `~/protostar-backups/<date>-before-rollback-from-<tag>`, and puts back the
database, the object store and the release. To undo it, roll back to that folder. If it fails part way, it names the folder.

Afterwards, on each machine, send again what the registry lost:

```bash
protostar sessions push --verify
```

## Upgrade by hand

<a id="upgrade-by-hand-compose-the-trial-or-without-the-script"></a>For Compose, for a registry behind a reverse proxy, or without the script.

1. [Back up](./back-up-and-restore.md). Going back needs it.
2. Change the tag. In `~/protostar-registry/settings.sh` that is `TAG`; with Compose, `REGISTRY_TAG` in `.env`.
3. Start the new release. With Compose:
   ```bash
   docker compose pull && docker compose up -d
   ```
   Otherwise, remove the registry's container, then run the `docker run` command you started it with, for [a home network](./home-server.md#6-start-the-registry) or
   [a public address](./public-server.md#5-start-the-registry):
   ```bash
   cd ~/protostar-registry && . ./settings.sh
   docker pull ghcr.io/voidprojectssoftware/protostar-registry:$TAG
   docker rm -f protostar-registry
   ```
4. Check it. `/v1/meta` on your registry shows the new version, and `protostar auth status` still says that you are signed in.

To go back, [restore](./back-up-and-restore.md#restore) the backup from step 1 and start the release you had.

The registry changes its own database as it starts. To do that as a separate step, or to read the SQL first, see
[How to migrate the database as its own step](./operations/migrate-separately.md).

[Why it works this way](../explanation/keeping-data-safe.md) explains migrations and why a rollback takes the data with it.
