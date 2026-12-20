---
title: Running the registry on AWS Lambda
---

# Running the registry on AWS Lambda

This page is the complete set of registry settings for running the released image on AWS Lambda, behind CloudFront,
with Aurora PostgreSQL Serverless v2 and S3. Why it runs that way, and what the infrastructure around it looks like (the
Lambda Web Adapter, the function URL, the VPC, EventBridge Scheduler), is in
[ADR 0015](../architecture/decisions/0015-the-registry-runs-on-aws-lambda.md). Every setting here is also described in
[Running the registry in production](./production.md), which stays the reference; this page says which value each one
takes on Lambda.

Settings are written as environment variables (`__` for each `:` in the configuration key). They can reach the registry
any way ASP.NET Core configuration does, but mind the 4 KB limit on all of a function's environment variables: the two
token certificates do not fit in it (below).

## At a glance

```bash
# Host
ASPNETCORE_ENVIRONMENT=Production                     # the image's default
PublicOrigin=https://registry.example.com
OriginSecret__Current=...                             # from a secret store; CloudFront sends it as Protostar-Origin-Secret

# Database
ConnectionStrings__registrydb=Host=<aurora endpoint>;Port=5432;Database=registry;Username=registry;Password=...;GSS Encryption Mode=Disable;Pooling=false
Database__Migrate=validate

# Token certificates (from a secret store, not function environment variables)
OpenIddict__SigningCertificate__Base64=...
OpenIddict__SigningCertificate__Password=...
OpenIddict__EncryptionCertificate__Base64=...
OpenIddict__EncryptionCertificate__Password=...

# GitHub sign-in
GitHub__ClientId=...
GitHub__ClientSecret=...

# Object store
ObjectStore__Provider=s3
ObjectStore__Bucket=<bucket>
ObjectStore__Region=<bucket's region>
ObjectStore__ForcePathStyle=false
ObjectStore__CreateBucket=false
# no ObjectStore__ServiceUrl, ObjectStore__AccessKey or ObjectStore__SecretKey

# Upload limits
UploadLimits__MemoryRequestBytes=4000000
UploadLimits__TranscriptChunkBytes=4000000
UploadLimits__SkillRequestBytes=4000000
UploadLimits__SkillBulkRequestBytes=4000000
UploadLimits__ConfigurationRequestBytes=4000000

# Background work (run as scheduled tasks instead)
Compaction__Enabled=false
Reprocessing__Enabled=false
ObjectStore__OrphanSweepEnabled=false

# Telemetry, to a collector in the same image
OTEL_EXPORTER_OTLP_ENDPOINT=http://localhost:4318
OTEL_EXPORTER_OTLP_PROTOCOL=http/protobuf
Telemetry__FlushEachRequest=true
TelemetryRelay__Mode=inline
```

Each group is explained below.

## Public origin

```bash
PublicOrigin=https://registry.example.com
```

The Lambda Web Adapter connects to the registry from loopback and passes the client's headers through, and the registry
trusts forwarded headers from loopback. Without `PublicOrigin`, a client could send `X-Forwarded-Host` and the registry
would name that host in its issuer, its GitHub callback and its MCP metadata. With it, every request carries the
configured scheme and host before anything else runs, only `X-Forwarded-For` is read, and the issuer is pinned to it.
No `ForwardedHeaders__KnownProxies` is needed: loopback is always trusted. The GitHub OAuth app's callback is
`<PublicOrigin>/signin-github`. See [One configured public origin](./production.md#one-configured-public-origin).

## Origin secret

```bash
OriginSecret__Current=...      # openssl rand -hex 32
OriginSecret__Previous=...     # only while rotating
```

The function URL is public, so without this anyone who learns it can skip CloudFront. Give CloudFront's origin a custom
header `Protostar-Origin-Secret` with the same value; CloudFront replaces a header of that name a client sends. The
registry then answers a bare `403` to every request without it, before sign-in, rate limits and any database work, so a
refused request does not wake a paused Aurora. Only exactly `/alive` answers without it, for the adapter's readiness check
(`AWS_LWA_READINESS_CHECK_PATH=/alive`, spelled exactly so). Both values can be accepted at once, so the secret can be
rotated without an outage: the steps are in
[Only through the front door](./production.md#only-through-the-front-door). Set but empty refuses to start.

## Token certificates

```bash
OpenIddict__SigningCertificate__Base64=...
OpenIddict__SigningCertificate__Password=...
OpenIddict__EncryptionCertificate__Base64=...
OpenIddict__EncryptionCertificate__Password=...
```

There is no volume to mount PFX files from, so each certificate is given as the PFX file's bytes in base64
(`base64 -w0 signing.pfx`) in place of `__Path`. Set one of `__Path` or `__Base64` for each certificate, not both. Two
base64 PFX files do not fit in a function's 4 KB of environment variables, so they come from a secret store (ADR 0015
names Secrets Manager). The registry does not read one itself: the deployment's image fetches the secrets before it starts
the registry and passes them as the process's environment variables, which that limit does not cover. Generate the certificates with
`scripts/generate-token-certificates.sh` as for any deployment, and back them up. See
[Token signing and encryption keys](./production.md#token-signing-and-encryption-keys).

## Data Protection keys

Nothing to set, and no volume. The keys that protect the browser sign-in cookie, in-flight GitHub sign-ins and the
consent form are kept in Postgres, in the `DataProtectionKeys` table, encrypted with the token encryption certificate,
so every instance shares them and a recycled instance signs nobody out. See
[Data that must persist](./production.md#data-that-must-persist).

## Object store

```bash
ObjectStore__Provider=s3
ObjectStore__Bucket=<bucket>
ObjectStore__Region=<bucket's region>
ObjectStore__ForcePathStyle=false
ObjectStore__CreateBucket=false
```

- **No keys.** Leave `ObjectStore__AccessKey` and `ObjectStore__SecretKey` both unset, and the AWS SDK's default
  credential chain uses the function's role. One without the other refuses to start.
- **No service URL.** With `ObjectStore__ServiceUrl` empty, `ObjectStore__Region` selects the AWS endpoint for the
  bucket's region (default `us-east-1`).
- **`ObjectStore__ForcePathStyle=false`**: AWS's own addressing, the bucket in the host name. The default `true` is for
  RustFS and other self-hosted stores.
- **`ObjectStore__CreateBucket=false`**: the bucket belongs to Terraform and must exist before the registry starts, which refuses a bucket it cannot read. The
  registry then makes only object calls, so the role needs `s3:GetObject`, `s3:PutObject`, `s3:DeleteObject` and
  `s3:ListBucket`, and no `s3:CreateBucket`.

The bucket belongs to this database alone: the orphan sweep deletes blobs the database does not reference. The registry
keeps a marker in the bucket, `.protostar-store-id`, and refuses a bucket whose marker is not its database's. A cold start
reads it: one `GetObject` of 37 bytes, no write and no listing. Only the first cold start on a bucket without a marker does
more (at most 13 small calls, one of them a write), and several at once agree on one marker. The deploy's `migrate` does not
look at the bucket. The scheduled `sweep-orphan-blobs` never marks one, so it exits with code 1 until the function has started
on it once. After restoring Aurora to a time before the bucket was marked, the registry refuses the bucket until you run
`adopt-object-store`. Run it the way you run `migrate`, also when the registry refuses a bucket you know is right
([why it refuses](../self-hosting/object-store.md#if-the-registry-refuses-to-start-on-its-folder-or-bucket)). See
[Use AWS S3 with a role](../self-hosting/object-store.md#use-aws-s3-with-a-role).

**The filesystem provider is not for Lambda.** `ObjectStore__Provider=filesystem` needs a folder that every instance
sees and that outlives them; a function has only `/tmp`, which belongs to one instance and is thrown away with it.

## Upload limits

```bash
UploadLimits__MemoryRequestBytes=4000000
UploadLimits__TranscriptChunkBytes=4000000
UploadLimits__SkillRequestBytes=4000000
UploadLimits__SkillBulkRequestBytes=4000000
UploadLimits__ConfigurationRequestBytes=4000000
```

Lambda takes at most 6 MB of buffered request, and a binary body arrives base64-encoded, a third larger. With these
limits a request too big for Lambda is refused by the registry with `413` and a problem a client understands, and
`/v1/meta` serves the lower limits so the CLI sizes its requests by them. What this profile costs is in
[Upload limits](./production.md#upload-limits).

## Database

```bash
ConnectionStrings__registrydb=Host=<aurora endpoint>;Port=5432;Database=registry;Username=registry;Password=...;GSS Encryption Mode=Disable;Pooling=false
Database__Migrate=validate
```

**Connection pooling.** Npgsql prunes idle pooled connections on a timer, and a frozen instance runs no timers, so an
instance that served one request can hold a connection open, and keep Aurora from pausing, until Lambda recycles it.
Start with Npgsql's `Pooling=false` in the connection string. If opening a connection per request costs too much, use a
small pool instead (`Maximum Pool Size=2`) together with a short server-side `idle_session_timeout` on the database, so
Postgres closes what a frozen instance left open. Both are Npgsql connection string keywords; the registry passes the
string through unchanged. Keep `GSS Encryption Mode=Disable` as for any deployment.

**Migrations as their own step.** `validate` serves only when no migration is pending; otherwise the instance logs one
`crit` line naming them and exits, changing nothing. A cold start therefore never migrates. The deploy runs the image's
`migrate` command once, with the same settings, before the new version takes traffic: `migrate` applies pending
migrations whatever `Database__Migrate` says. See [Choosing when it migrates](./production.md#choosing-when-it-migrates).

## Background work, as scheduled tasks

```bash
Compaction__Enabled=false
Reprocessing__Enabled=false
ObjectStore__OrphanSweepEnabled=false
```

A frozen instance runs no background work, and each of these would otherwise start over on every cold start. Turn all
three off on the function and run the image's operator commands as scheduled tasks (ADR 0015 runs them as ECS Fargate
tasks from EventBridge Scheduler), with the function's settings:

| Switch off | Run instead | When |
|---|---|---|
| `Compaction__Enabled` | `compact-sessions` | hourly |
| `ObjectStore__OrphanSweepEnabled` | `sweep-orphan-blobs` | every 6 hours |
| `Reprocessing__Enabled` | `reparse-sessions` | after each deploy |

Each command is an argument to the image's entry point (`dotnet Protostar.Registry.Api.dll <command>`), does one pass
and exits without serving HTTP. `sweep-orphan-blobs` runs even with `ObjectStore__OrphanSweepEnabled=false`.
All three honour `Database__Migrate=validate`, so they refuse a schema the deploy has not migrated yet, or one a newer
release migrated, and change nothing. `sweep-orphan-blobs` also exits with code 1, deleting nothing, when the database
references no session content but the bucket holds some ([why](./production.md#object-store-see-adr-0001-and-adr-0013)). See [Reprocessing](./production.md#reprocessing) and [Compaction](./production.md#compaction).

## Telemetry

```bash
OTEL_EXPORTER_OTLP_ENDPOINT=http://localhost:4318
OTEL_EXPORTER_OTLP_PROTOCOL=http/protobuf
Telemetry__FlushEachRequest=true
TelemetryRelay__Mode=inline
```

- **`Telemetry__FlushEachRequest=true`** flushes the registry's spans, logs and metrics once each response has
  completed, instead of in batches every few seconds that a frozen instance never sends. It needs a collector on
  loopback, such as the OpenTelemetry Lambda extension in the same image: the registry refuses to start with it on and
  an `OTEL_EXPORTER_OTLP_ENDPOINT` that is not `localhost`, `127.0.0.0/8` or `::1`. Each provider's flush waits at
  most `Telemetry__FlushTimeout` (default `00:00:05`). Off everywhere else.
- **`TelemetryRelay__Mode=inline`** forwards a CLI's relayed telemetry within its request (at most
  `TelemetryRelay__ForwardTimeout` later) instead of queuing it for a background forwarder that a frozen instance never
  runs.
- **`OTEL_EXPORTER_OTLP_PROTOCOL=http/protobuf`** (or `http/json`): the relay is only offered over HTTP, and the .NET
  default is `grpc`.

The relay's per-caller rate limit (`TelemetryRelay__RequestsPerMinute`) is counted per instance, and Lambda runs one
request per instance, so it no longer bounds a caller; the function's reserved concurrency does. See
[Telemetry](./production.md#telemetry) and [The OTLP relay for CLIs](./production.md#the-otlp-relay-for-clis).

## Health and monitoring

Monitor `/alive`, never `/health`. `/health` runs every health check, including the database's, so anything that polls
it (an uptime monitor, a load balancer) opens a connection each time and keeps Aurora from pausing. `/alive` checks
only the process. The adapter's readiness check uses `/alive` too (`AWS_LWA_READINESS_CHECK_PATH`, ADR 0015). The
image's Docker `HEALTHCHECK` probes `/health`; it matters only where Docker runs the image, not on Lambda. See
[Health](./production.md#health).
