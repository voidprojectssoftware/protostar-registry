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
Startup__Checks=first-use                             # a cold start opens no database connection

# Token certificates (from a secret store, not function environment variables)
OpenIddict__SigningCertificate__Base64=...
OpenIddict__SigningCertificate__Password=...
OpenIddict__EncryptionCertificate__Base64=...
OpenIddict__EncryptionCertificate__Password=...

# Sign-in: a passkey, or GitHub
SignIn__Providers=passkey,github                      # passkeys belong to PublicOrigin's host name: never change it afterwards
GitHub__ClientId=...
GitHub__ClientSecret=...
GitHub__Registration=invite                           # a new account needs an invite

# Sign-in key (from a secret store), before the first account
SignIn__Key=...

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

# Telemetry, to a forwarder in the same image
OTEL_EXPORTER_OTLP_ENDPOINT=http://localhost:4318
OTEL_EXPORTER_OTLP_PROTOCOL=http/protobuf
Telemetry__FlushEachRequest=true
Telemetry__FlushTimeout=00:00:00.2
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

## Sign-in key

```bash
SignIn__Key=...              # openssl rand -base64 32
SignIn__PreviousKey=...      # only after replacing it
```

**Set it before the first account is made.** Set later, it refuses every access token made before it, and people have those in
configuration files. Keep it in the secret store with the token certificates, and back it up like them.

Without it, anyone can wake a paused Aurora with one made-up cookie or `protostar_pat_` token, and keep it awake with one every five
minutes. With it, the registry refuses both without a connection, on every instance. It replaces the Data Protection keys that are otherwise kept in
Postgres, so browser sign-ins, GitHub sign-ins in progress and the consent form open without the database too, and a recycled instance signs
nobody out.

| First request to a new instance, with `Startup__Checks=first-use` | Connections without the key | With it |
|---|---|---|
| `/login` with a made-up cookie | 3 | 0 |
| `/login` with a real cookie | 2 | 0 |
| An API call with a made-up access token | 2 | 0 |
| `/join` given a made-up invite | 2 | 0 |
| `/join` given a real invite | 3 | 2 |
| Starting a passkey sign-in or join | not measured (the keys are read) | 0 |
| A passkey answer that names no account the key made | not measured | 0 |
| `/recover` given a made-up recovery code, tagged or not | not measured | 0 |
| `/account`, or any change on it, from a signed-out browser | not measured | 0 |
| `/connect/authorize` from a signed-out browser | 3 | 0 |
| `/connect/token` with a made-up code or refresh token | 2 (ADR 0017's measurement) | 0 |
| `/health` | 2 | 0 (it needs a token) |
| Any other request without a cookie, token or code the registry made | | 0 |

**No proof, no database.** With the key, a request opens a connection only once something it carries proves the registry made it. The guard
is where a connection opens, as the startup gate is, so a route that forgets to ask is answered `401` (`proof-required`) instead of
waking Aurora, and logs a warning naming the route. A signed-out browser at `/connect/authorize` is sent to sign in before the client is looked
up, so a misconfigured client is told so only after the sign-in.

**What still wakes the database:** a completed GitHub or passkey sign-in, invited or not, because the account has to be looked up, and every
request from someone signed in or with a token. GitHub's callback with a made-up or replayed state does not.

**Deploying the release that adds this** (registry#286): a code a client got from one release and exchanges on the other is refused, so a
CLI or claude.ai sign-in that spans the switch is asked to sign in again.

The scheduled tasks do not need it: `migrate`, `compact-sessions`, `sweep-orphan-blobs` and `reparse-sessions` make and check no credentials. `create-invite` and `create-recovery-link` do need it ([below](#the-first-account-and-invites)). Given a
malformed one, they stop like the function does. What else changes, and what to do if the key leaks, is in
[The sign-in key](./production.md#the-sign-in-key). Set but empty refuses to start.

## The first account and invites

```bash
GitHub__Registration=invite
```

A new account then needs an invite. A new registry has no accounts, so its first administrator's invite comes from the image's
`create-invite` command, run once as a task, as `migrate` is:

```
create-invite --admin
```

- **It needs:** the database, the token certificates (which every command of a production registry loads), `PublicOrigin`, and **the
  function's `SignIn__Key`**. An invite made without that key is refused by the function. With `Database__Migrate=validate` it refuses
  a schema the deploy has not migrated yet. It does not use the bucket.
- **It prints the link** on a line of its own to standard output. Everything else, log lines included, is on standard error; a task's log
  group has both. The link works once and for 24 hours, so it is worthless in the log after that. Whoever can read the log can use it first: open it at once,
  and run the task from an operator's terminal, not from a CI workflow, whose log more people can read.
- The registry never prints such a link on its own. Its first log line says that joining needs an invite and names this command.
- `make-admin <account>` runs the same way and makes someone who already has an account an administrator.

From then on administrators invite people at `<PublicOrigin>/invites`. See [Invites](./production.md#invites).

## Passkeys

```bash
SignIn__Providers=passkey,github
```

Someone with an invite then joins with a passkey, or with GitHub. The passkey belongs to `PublicOrigin`'s host name, the one CloudFront
serves. **Changing that host name later disables every passkey**: browsers offer a passkey only on the host it was made for, so
every passkey account then needs a recovery code or a recovery link to get back in. Choose the name before the first person joins. A function without `PublicOrigin`, or
with an IP address in it, stops at startup with a message naming the setting.

With `SignIn__Key`, starting a passkey ceremony and refusing a made-up answer wake no database. A passkey sign-in that is real
does, as a GitHub sign-in does: the passkey has to be looked up and its use recorded. See [Passkeys](./production.md#passkeys).

### Getting back in

Each passkey account gets eight recovery codes when it is made, and manages its passkeys and codes at `<PublicOrigin>/account`
([Getting back in](./production.md#getting-back-in)). With `SignIn__Key`, a made-up recovery code is refused, and `/account` answers a
signed-out browser, without a connection. Someone who lost their codes too gets a link from the operator, run as a task like
`create-invite`, with the same settings and **the function's `SignIn__Key`**:

```
create-recovery-link <account>
create-recovery-link <account> --sign-out-everywhere     # a stolen device: also ends every sign-in the account has
```

It prints the link on its own line to standard output, as `create-invite` does, and the same care applies: whoever reads the task's log
first can use it. The link works once and for 24 hours. **Run it with `--sign-out-everywhere` only once the deploy has finished:**
until the function's last instance of the release before is gone, that instance still takes the account's old browser sign-ins and client
tokens. Run it again after a deploy if a deploy was in progress, and give out the newest link.

On a function that offers passkeys, every API call made with a CLI's token reads that sign-in's record, one query, so a sign-in the
operator ended is refused at once. Calls with an access token (`protostar_pat_`) look the token up as before.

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
- **`ObjectStore__CreateBucket=false`**: the bucket belongs to Terraform and must exist before the registry
  starts, which refuses a bucket it cannot read. The registry then makes only object calls, so the role needs
  `s3:GetObject`, `s3:PutObject`, `s3:DeleteObject` and `s3:ListBucket`, and no `s3:CreateBucket`.

The bucket belongs to this database alone: the orphan sweep deletes blobs the database does not reference. The registry
keeps a marker in the bucket, `.protostar-store-id`, and refuses a bucket whose marker is not its database's. Each instance
reads it before it first uses the database or the bucket: one `GetObject` of 37 bytes, no write and no listing. Only the first instance on a bucket without a marker does
more (at most 13 small calls, one of them a write), and several at once agree on one marker. The deploy's `migrate` does not
look at the bucket. The scheduled `sweep-orphan-blobs` never marks one, so it exits with code 1 until the function has answered
one request that needs the database, such as `/health` with a token, or `reparse-sessions` has run. After restoring Aurora to a time before the bucket was marked, the registry refuses the bucket until you run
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

**Migrations as their own step.** `validate` uses the database only when no migration is pending; otherwise the instance logs
one `Critical` line naming them and refuses, changing nothing ([below](#startup-checks)). An instance therefore never migrates. The deploy runs the image's
`migrate` command once, with the same settings, before the new version takes traffic: `migrate` applies pending
migrations whatever `Database__Migrate` says. See [Choosing when it migrates](./production.md#choosing-when-it-migrates).

## Startup checks

```bash
Startup__Checks=first-use
```

Before it serves, a registry normally checks its schema and that the object store is its database's, adds its own sign-in
clients if they are missing and reads its Data Protection keys: 6 database connections (5 with a sign-in key, which replaces those keys), whatever the first request asks for. Any
connection wakes a paused Aurora for at least five minutes. With `first-use` an instance starts without one, and
does the same checks before the first connection or bucket call that a request needs. Everything it does then shares 1 connection,
so the first such request opens one more than later ones do. Requests that ask for nothing in the database (`/alive`,
`/v1/meta`, `/login`, discovery, a call without a token) open none.

Nothing reads or writes the database or the bucket before the checks have passed. The gate is where a connection opens and where the bucket
is called, not a list of routes, so no request, MCP call or background worker can go around it. Requests that arrive together
wait for one run of the checks. What a request sees when they do not pass:

| | Answer | Then |
|---|---|---|
| **Refused:** a migration is pending or unknown, or the bucket is not this database's | `503`, problem `startup-refused` | Every request that needs either gets the same answer at once, without a connection. After a minute the next one checks again, so a fix takes hold without a new deploy. |
| **Not completed:** the database or S3 did not answer, or the checks took over a minute | `503`, problem `registry-starting`, `Retry-After: 5` | The next request tries again. A database that is still resuming is waited for, so this is rare. |

**The process does not exit.** Without this setting a failed check ends the process with code 1, so Lambda reports an error and nothing
answers. With it, `/alive` stays green on purpose: it says the process runs, and the adapter would otherwise never pass on a request.
`/v1/meta` still answers too. So a deploy that checks only those two **no longer notices** a refused database or bucket, and Lambda's
own `Errors` metric does not count a `503`. Use instead:

- **In the deploy's smoke test:** one `GET /health` through CloudFront, which must answer `200`. It runs the checks and wakes the
  database, so make it part of a deploy, never a monitor. With `SignIn__Key` it needs an access token (`Authorization: Bearer
  protostar_pat_...`, read-only will do) and answers `401` without one. With one, a refusal of the checks is `503 Unhealthy`, which names
  no reason; the same token on `GET /v1/access-tokens/current` gets the problem `startup-refused` or `registry-starting`, as any request
  does. A signed-out `/connect/authorize` no longer needs the database, so it cannot stand in. A new registry has no account to make a token with, so until
  it has, the after-deploy `reparse-sessions` task is the check: it checks the schema and the bucket, takes a new bucket, and exits `1`
  when either is refused.
- **As alarms:** a metric filter on the function's log group for `"LogLevel":"Critical"`, the same line a refused start logs, saying
  what is wrong (one for each run of the checks); and the function URL's `Url5xxCount`. Checks that were not completed log `Error`.

Only serving waits. The operator commands (`migrate` and the scheduled tasks below) check for themselves and exit with code 1, so
they can have the same settings as the function. Any other value than `start` (the default) or `first-use` refuses to start.
Leave the background work off, as below: a worker that is on uses the database as the instance starts.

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
Telemetry__FlushTimeout=00:00:00.2
TelemetryRelay__Mode=inline
```

- **`Telemetry__FlushEachRequest=true`** flushes the registry's spans, logs and metrics once each response has
  completed, instead of in batches every few seconds that a frozen instance never sends. It needs an OTLP endpoint on
  loopback, such as a small forwarder in the same image: the registry refuses to start with it on and
  an `OTEL_EXPORTER_OTLP_ENDPOINT` that is not `localhost`, `127.0.0.0/8` or `::1`. Off everywhere else.
- **`Telemetry__FlushTimeout=00:00:00.2`** is how long the flush after a request waits for the traces and for the logs. The
  default is 5 seconds, which is too long here: OpenTelemetry's .NET library sometimes misses that a flush has finished and
  waits a second before it looks again, and Lambda bills that second. Reaching the timeout does not cancel an export
  that is under way. It does not bound the metrics: a forwarder that accepts and never answers holds them for
  `OTEL_EXPORTER_OTLP_TIMEOUT`, 10 seconds by default.
- **`TelemetryRelay__Mode=inline`** forwards a CLI's relayed telemetry within its request (at most
  `TelemetryRelay__ForwardTimeout` later) instead of queuing it for a background forwarder that a frozen instance never
  runs.
- **`OTEL_EXPORTER_OTLP_PROTOCOL=http/protobuf`** (or `http/json`): the relay is only offered over HTTP, and the .NET
  default is `grpc`.

**The scheduled tasks export too.** `migrate`, `compact-sessions`, `sweep-orphan-blobs`, `reparse-sessions`,
`adopt-object-store`, `create-invite`, `make-admin` and `create-recovery-link` each send one trace, their log lines and metrics before they exit, whether they succeeded or not, when
`OTEL_EXPORTER_OTLP_ENDPOINT` is set. The endpoint must be one the task can reach: with the function's `localhost:4318`, the
forwarder has to run in the task as well. With `Telemetry__FlushEachRequest=true` a task refuses an endpoint that is not on
loopback, as the function does, so leave that setting out of a task that sends elsewhere. A command's flush has its own limit,
`Telemetry__CommandFlushTimeout`, and ignores `Telemetry__FlushTimeout`. See
[Operator commands](./production.md#operator-commands).

The relay's per-caller rate limit (`TelemetryRelay__RequestsPerMinute`) is counted per instance, and Lambda runs one
request per instance, so it no longer bounds a caller; the function's reserved concurrency does. See
[Telemetry](./production.md#telemetry) and [The OTLP relay for CLIs](./production.md#the-otlp-relay-for-clis).

## Health and monitoring

Monitor `/alive`, never `/health`. `/health` runs every health check, including the database's, so anything that polls
it (an uptime monitor, a load balancer) opens a connection each time and keeps Aurora from pausing. With `SignIn__Key` it needs a token,
and answers `401` without one. `/alive` checks
only the process. The adapter's readiness check uses `/alive` too (`AWS_LWA_READINESS_CHECK_PATH`, ADR 0015). The
image's Docker `HEALTHCHECK` probes `/health`; it matters only where Docker runs the image, not on Lambda. See
[Health](./production.md#health).
