---
sidebar_position: 3.5
title: What the container needs, and how it behaves
sidebar_label: The container's contract
---

# What the container needs, and how it behaves

For whoever runs the registry's container on a platform of their own: AWS, Kubernetes, Nomad or a server. Each entry was checked against the code, and what is marked
*tested* was also seen with v0.23.0.

## Image and port

- **Image:** `ghcr.io/voidprojectssoftware/protostar-registry:vX.Y.Z`, for `linux/amd64` and `linux/arm64`. See [its tags](./image.md#the-image).
- **Port:** 8080, plain HTTP.
- **User:** `app`, UID 1654. It needs no privileges.
- **File system:** Keeps nothing on it. It starts on a read-only one (*tested*, with an S3 store), but give it a writable `/tmp`: a larger file in a skill or agent upload waits there while it is read.
- **Memory:** About 110 MB just after it starts (*tested*). It handles session content in pieces of up to 16 MiB.

## What it has to have

- **PostgreSQL.** 18 is the version it is tested with. The schema needs at least 15. No extensions. The database must exist, and its user must be able to create tables in it, unless
  [migrations run separately](../self-hosting/operations/migrate-separately.md).
- **An object store or a folder,** used by no other registry. An S3-compatible bucket needs four permissions: `s3:GetObject`, `s3:PutObject`, `s3:DeleteObject` and `s3:ListBucket`. A folder has to be on a volume that outlives the container.
- **An `https` address in front.** Something else ends TLS and passes requests on to port 8080. Outside `Development` the registry refuses sign-in over plain HTTP, unless `PublicOrigin` or a trusted proxy's header says that the public address is `https`.

## Settings without which it is of no use

Secrets:

- `ConnectionStrings__registrydb`. Without a password in it, `PGPASSWORD` is used, and only that is secret.
- `OpenIddict__SigningCertificate__Base64` or `__Path`, and `__Password`.
- `OpenIddict__EncryptionCertificate__Base64` or `__Path`, and `__Password`.

Not secret:

- `PublicOrigin`, such as `https://registry.example.com`.
- `SignIn__Providers`, such as `passkey`.
- On S3, `ObjectStore__Bucket`, `ObjectStore__Region`, `ObjectStore__CreateBucket=false` and `ObjectStore__ForcePathStyle=false`.
- For a folder, `ObjectStore__Provider=filesystem` and `ObjectStore__Root`.

On AWS leave out `ObjectStore__AccessKey` and `ObjectStore__SecretKey`: the registry then uses the role it runs with. With `github` among the providers, `GitHub__ClientId` and `GitHub__ClientSecret` are
needed too, and the second is a secret. [Settings](./settings.md) has all of them, and [the token keys](../self-hosting/operations/token-keys.md) says how to make the two certificates.

With `PublicOrigin` set, `ForwardedHeaders__KnownNetworks` is not needed for the address to be right.

Settings and secrets are read at start. A changed one needs a restart.

## Health

| Path | Asks | Use it for |
|---|---|---|
| `/alive` | Does the process answer? | The load balancer, and any check that restarts or replaces the container |
| `/health` | Does the database answer too? | Monitoring, and a check by hand after an upgrade |

Do not restart on `/health`: when the database is away, that replaces healthy containers by others that cannot start. When the database does not answer at all, `/health` may not either, for 40 seconds or more (*tested*), so
give a monitor a timeout of its own.

The image has a Docker `HEALTHCHECK` on `/health`. Kubernetes and Amazon ECS ignore it.

Both paths are open to anybody and say one word. With an [origin secret](./settings.md#address-and-proxy) or a [sign-in key](./settings.md#sign-in), `/health` asks for more.

## Starting

In this order, before anything answers on port 8080:

1. It reads the token certificates. Without them it stops.
2. It brings the database up to date. A database that cannot be reached stops it at once, and it does not try again by itself. So does a database that a newer release migrated, without a change to it.
3. It checks that the object store belongs to this database. It waits up to 30 seconds for a store that does not answer, then stops.

"Stops" is a non-zero exit code, and the platform has to start it again.

`/alive` answers only after all three, so a long migration looks like a container that does not come up. Give it time before the platform gives up: five minutes is our suggestion, and more for a large database.

## How many copies

**One is enough, and is what we suggest.** More than one may run:

- Sign-in works across copies, because its state is in the database (*tested* with a person joining and signing in, each step on the other copy). No sticky sessions are needed.
- Every copy does the background work. It is written to overlap safely.
- The limit on telemetry requests is counted in each copy.

**Do not let two start at once on a database that has to be migrated.** In each of six tries, one did the work and the other failed on a table or column that existed already and exited (*tested*). Started again, it runs. To avoid it,
start one copy first, or [migrate as a step of its own](../self-hosting/operations/migrate-separately.md) and set `Database__Migrate=validate`.

In a rolling deploy the old copy goes on serving while the new one migrates. [Keeping data safe](../explanation/keeping-data-safe.md) says what guards the data meanwhile.

A folder as the store ties you to one machine, unless the folder is on a shared volume, which nobody has tested.

Each copy opens up to 100 database connections, Npgsql's own limit. `Maximum Pool Size` in the connection string lowers it.

## Connections it opens

- **PostgreSQL and the object store,** always. It does not start without them.
- **`github.com` and `api.github.com`,** over HTTPS, when people sign in with GitHub.
- **Public addresses,** over HTTPS, when a client such as claude.ai signs in: the registry reads the document that describes it. If it cannot, that client cannot sign in. The CLI is not affected.
- **Your OpenTelemetry collector,** when `OTEL_EXPORTER_OTLP_ENDPOINT` is set. If it is away, telemetry is lost and nothing else.

The registry does not call home. Reading a client's document ignores `HTTPS_PROXY` and refuses private addresses, so behind a network that lets traffic out only through a proxy, such clients cannot sign in.

## Logs

JSON lines on standard output. They name ids, counts, errors and the text of database queries without their values. [Telemetry](./telemetry.md) can go to a collector as well.

## Stopping

Send `SIGTERM`. It takes no new requests, finishes those it has, for at most 30 seconds, and exits with 0. An idle one stops in under a second, and one with a request that never ended took 31 seconds (*tested*).
**Allow more than 30 seconds** before the platform kills it.

Background work that is cut off is picked up at the next start. Telemetry that CLIs sent and that was still queued is lost.

## Commands

Inviting the first administrator, migrating and a few others are [commands of the same image](./commands.md). They run in the running container, or in one of their own with the same settings and secrets.
