---
sidebar_position: 2
title: Commands for operators
---

# Commands for operators

The registry's image has commands that do one thing and exit without serving. `registry.sh` wraps the everyday ones for a home server.

## The image's commands

Each is an argument to the image's entry point:

```bash
docker exec protostar-registry dotnet Protostar.Registry.Api.dll create-invite --admin         # in a running container
docker run --rm --env-file registry.env ghcr.io/voidprojectssoftware/protostar-registry:<tag> migrate   # in one of its own
```

A command reads the same [settings](./settings.md) as the registry it works for, and outside `Development` it needs the token certificates, whatever it does. Exit code 0 means done.
Anything else means refused or failed, with the reason on standard error or in the log.

| Command | What it does |
|---|---|
| [`migrate`](#migrate) | Applies pending database migrations |
| [`create-invite`](#create-invite) | Prints a link that makes one account |
| [`make-admin`](#make-admin) | Makes an existing account an administrator |
| [`create-recovery-link`](#create-recovery-link) | Prints a link that signs in to an account once |
| [`close-account`, `reopen-account`](#close-account-reopen-account) | Closes an account when somebody leaves, and opens it again |
| [`adopt-object-store`](#adopt-object-store) | Takes the configured bucket or folder as this database's own |
| [`compact-sessions`](#compact-sessions) | Stores sessions in less space |
| [`sweep-orphan-blobs`](#sweep-orphan-blobs) | Deletes session content that nothing uses |
| [`reparse-sessions`](#reparse-sessions) | Rereads stored sessions and rebuilds the search index where a release changed how |

What each one checks before it starts:

| Command | Schema, as `Database__Migrate` says | Object store is this database's |
|---|---|---|
| `migrate` | applies pending migrations whatever the setting says | not looked at |
| `create-invite`, `make-admin`, `create-recovery-link`, `close-account`, `reopen-account` | yes: `apply` migrates first | not looked at |
| `adopt-object-store` | yes | this is the command that decides it |
| `compact-sessions`, `reparse-sessions` | yes | yes |
| `sweep-orphan-blobs` | checks, and never migrates, also with `apply` | yes, and never takes one that has no marker |

With `Database__Migrate=off` no command looks at the schema. `compact-sessions` and `sweep-orphan-blobs` delete content, so with `off` they have
to come from the release the schema belongs to. Both also stop, with exit code 1, when a newer release migrates the database while they run.

### migrate

```
migrate [--script]
```

Applies pending migrations, also when there are none, and exits with 0. `--script` changes nothing and writes the SQL that would bring the database
up to date to standard output, from the last migration it has. The script checks for each migration first, so running it twice is safe. Log lines
go to standard error. Exits with 1 on a database a newer release migrated.

Without `--script` it holds the same lock as a registry starting with `Database__Migrate=apply`, so it waits for one that is migrating, and one that
starts meanwhile waits for it.

### create-invite

```
create-invite [--admin] [--url https://registry.example.com]
```

Prints one link to standard output and everything else to standard error. The link makes one account, once, within 24 hours. `--admin` makes it an
administrator's. The address in the link comes from `--url`, else `PublicOrigin`, else `OpenIddict__Issuer`; with none, only the code is printed,
to paste at `/join`. With `SignIn__Key` set on the registry, the command needs the same key. The link is not logged or exported.

### make-admin

```
make-admin <account>
```

Takes a name or an account id. When two accounts have the name, it changes nothing and lists them with their ids.

### create-recovery-link

```
create-recovery-link <account> [--sign-out-everywhere] [--url https://registry.example.com]
```

Prints one link to standard output, as `create-invite` does, and takes an account as `make-admin` does. The link signs in once, within 24 hours,
and replaces the account's earlier one. `--sign-out-everywhere` also signs out every browser of the account and revokes its CLI and MCP sign-ins and
its access tokens. Needs the registry's `SignIn__Key` when it has one. Refused on a registry that offers neither passkeys nor a password.

A closed account gets no link: the command changes nothing and says to run `reopen-account` first.

### close-account, reopen-account

```
close-account <account>
reopen-account <account>
```

Take an account as `make-admin` does. `close-account` closes it, as an administrator does from the CLI: nothing signs in to it from then on, and
every browser, CLI and MCP sign-in and access token it had is ended. Its data stays. It refuses the registry's last open administrator: run
`make-admin` for another account first. `reopen-account` opens it again, and its ways in sign in to it; what it held before stays ended. Each says
what it did on standard error and exits with 0, also when the account was already as asked
([ADR 0022](../architecture/decisions/0022-a-closed-account-keeps-its-data-and-nothing-signs-in-to-it.md)).

### adopt-object-store

Writes a new marker into the bucket or folder, records it in the database, and says how many of the blobs it checked are there.
`adopt-object-store-folder` is its earlier name and still works for folders.

### compact-sessions

Stores each session's small chunks together, and recompresses as zstd those a registry from before zstd stored as gzip. Deletes each blob it replaces.
Holds one blob of at most 16 MiB at a time, runs beside a serving registry, and can be run again; a run that stops part way keeps what it did.
Exits with 1 when a session failed.

### sweep-orphan-blobs

One pass of the sweep, whatever `ObjectStore__OrphanSweepEnabled` says. Exits with 1, having deleted nothing, when the database refers to no session content
while the store holds some older than the grace period, and when the store has no marker yet.

### reparse-sessions

One pass of reprocessing, whatever `Reprocessing__Enabled` says. `reindex-search` is its earlier name and the same pass. A session that could not
be read is counted in the output, and the exit code stays 0.

### Their telemetry

With `OTEL_EXPORTER_OTLP_ENDPOINT` set, every command sends one trace, its log lines and one set of metrics before it ends.
See [Telemetry](./telemetry.md#what-operator-commands-send).

## registry.sh

A script for a registry set up as [the home server guide](../self-hosting/home-server.md) describes. It is run from the registry's folder.

| Command | What it does |
|---|---|
| `./registry.sh update [TAG]` | Backs up, then moves to the newest release or to `TAG`, checks it, and writes the tag into `settings.sh` |
| `./registry.sh backup` | Writes the database dump, the object store's files and the registry folder to `~/protostar-backups/<date>` |
| `./registry.sh rollback [BACKUP] [--yes]` | Puts a backup and its release back, after saving the current state. Without a name, the newest backup an update made |
| `./registry.sh compact` | Runs `compact-sessions`, then `sweep-orphan-blobs`, in the running container |

It refuses to run when one of the containers is missing, runs another image, keeps its data in another volume, or belongs to a Compose project. Other
names and folders are set in `settings.sh`; the script's first lines list them (`POSTGRES_CONTAINER`, `REGISTRY_CONTAINER`, `BACKUP_DIR` and the rest).
