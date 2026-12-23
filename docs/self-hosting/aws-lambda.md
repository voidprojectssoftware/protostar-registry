---
sidebar_position: 4
title: How to configure the registry for AWS Lambda
sidebar_label: On AWS Lambda
slug: /deploy/aws-lambda
---

# How to configure the registry for AWS Lambda

These are the settings for running the released image on AWS Lambda, behind CloudFront, with Aurora PostgreSQL Serverless v2 and S3. The infrastructure around it is yours to make:
[ADR 0015](../architecture/decisions/0015-the-registry-runs-on-aws-lambda.md) describes one, with the Lambda Web Adapter, a function URL and scheduled tasks.

[Why the Lambda settings are what they are](../explanation/lambda-settings.md) gives the reasons.

## At a glance

Settings are environment variables. All of a function's own variables together can hold 4 KB, which the two token certificates do not fit in, so keep the secrets in a secret store.

```bash
# Host
ASPNETCORE_ENVIRONMENT=Production                     # the image's default
PublicOrigin=https://registry.example.com
OriginSecret__Current=...                             # secret; CloudFront sends it as Protostar-Origin-Secret

# Database
ConnectionStrings__registrydb=Host=<aurora endpoint>;Port=5432;Database=registry;Username=registry;Password=...;GSS Encryption Mode=Disable;Pooling=false
Database__Migrate=validate
Startup__Checks=first-use                             # a cold start opens no database connection

# Token certificates (secret)
OpenIddict__SigningCertificate__Base64=...
OpenIddict__SigningCertificate__Password=...
OpenIddict__EncryptionCertificate__Base64=...
OpenIddict__EncryptionCertificate__Password=...

# Sign-in
SignIn__Key=...                                       # secret; set it before the first account
SignIn__Providers=passkey,github                      # passkeys belong to PublicOrigin's host name: never change it afterwards
GitHub__Registration=invite
GitHub__ClientId=...
GitHub__ClientSecret=...                              # secret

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

## Give it its secrets

The registry does not read a secret store itself. Have the image you deploy fetch the secrets before it starts the registry, and pass them in the process's environment. The 4 KB limit does not cover those.

- **Token certificates:** [make them](./operations/token-keys.md) as for any registry, and give each in base64 (`base64 -w0 signing.pfx`). For each one, set `__Base64` or `__Path`, not both.
- **Sign-in key:** `openssl rand -base64 32`. Set it before the first account is made. Later, it refuses every access token people have. See
  [How to set and replace the sign-in key](./operations/sign-in-key.md).

Back up both.

## Close the function URL

A function URL is public. Give CloudFront's origin a custom header `Protostar-Origin-Secret` with the value of `OriginSecret__Current`. CloudFront replaces a header of that name that a client sends. The registry answers everything else with a bare
`403`, before it touches the database.

Point the adapter's readiness check at exactly `/alive` (`AWS_LWA_READINESS_CHECK_PATH=/alive`), the one address that needs no header.

To change the secret without an outage, see [How to refuse requests that go around the proxy](./operations/origin-secret.md#change-the-secret-without-refusing-anybody).

## Set the address

`PublicOrigin` is required here, because the adapter passes on what the client sent. `ForwardedHeaders__KnownProxies` is not needed. A GitHub OAuth app's callback is `<PublicOrigin>/signin-github`.

## Give the function its bucket

The bucket has to exist before the registry starts, and belongs to this database alone. The function's role needs `s3:GetObject`, `s3:PutObject`, `s3:DeleteObject` and `s3:ListBucket`; the policy is in
[Use AWS S3 with a role](./operations/object-store.md#use-aws-s3-with-a-role). Set neither key: one without the other stops the registry.

Do not use `ObjectStore__Provider=filesystem`. A function has only `/tmp`, which belongs to one instance and goes with it.

**If you restore Aurora to a time before the bucket was first used,** the registry refuses the bucket until you run `adopt-object-store`, the way you run `migrate`.

## Migrate in the deploy

With `Database__Migrate=validate`, no instance ever changes the schema. Run the image's `migrate` command once in each deploy, with the same settings, before the new version takes traffic.

## Schedule the background work

A function does no work between requests. Run these commands from the same image, as tasks with the function's settings, for example as ECS Fargate tasks from EventBridge Scheduler:

| Command | When |
|---|---|
| `compact-sessions` | Each hour |
| `sweep-orphan-blobs` | Every 6 hours |
| `reparse-sessions` | After each deploy |

`sweep-orphan-blobs` exits with code 1 until the bucket has been marked, which the first request that needs the database does, or `reparse-sessions`. It also exits with 1 when the database refers to no session content but the bucket holds some.

These three and `migrate` do not need `SignIn__Key`. If they have one that is malformed, they stop.

## Make the first account

The first account needs no invite and is the administrator's, but on Lambda the registry has a `SignIn__Key`, so only a GitHub sign-in makes it that way:
with GitHub, run `protostar auth login --registry <PublicOrigin>` as soon as the function answers. With passkeys or a password, or with
`SignIn__FirstAccountIsAdministrator=false` (recommended for a registry the internet reaches at once), make an invite for it.

Run this once as a task, as you run `migrate`. It needs the database, the token certificates, `PublicOrigin` and the function's `SignIn__Key`:

```
create-invite --admin
```

The link is printed on a line of its own, to standard output, so it is in the task's log. Whoever reads the log first can use it. **Run it from your own terminal and not from a CI workflow, and open the link at once.** It works once, for 24 hours.

From then on, invite people at `<PublicOrigin>/invites`. `make-admin <account>` runs the same way.

**If somebody is locked out,** `create-recovery-link <account>` runs the same way too, with the same care about its log. With `--sign-out-everywhere`, run it only after a deploy has finished. See
[How to get somebody back into their account](./people/recover-an-account.md).

**If somebody leaves,** close their account from the CLI (`protostar registry accounts close <account>`), or run `close-account <account>` the same
way, after a deploy has finished. See [How to close an account when somebody leaves](./people/close-an-account.md).

## Send telemetry

A function that is frozen never sends what waits in a batch, so `Telemetry__FlushEachRequest=true` sends it after each response. It needs a collector or a small forwarder on loopback, in the same image: the registry refuses to
start with it and an address that is not `localhost`, `127.0.0.0/8` or `::1`.

The scheduled tasks send telemetry too. **If a task sends to an address that is not on loopback,** leave `Telemetry__FlushEachRequest` out of its settings. If it has the function's `localhost:4318`, run the forwarder in the task.

## Check a deploy

1. Ask for `/health` once through CloudFront, with an access token (read-only will do). It has to answer `200`:
   ```bash
   curl -s -o /dev/null -w '%{http_code}\n' -H "Authorization: Bearer $PROTOSTAR_TOKEN" https://registry.example.com/health
   ```
2. If it answers `503`, ask `/v1/access-tokens/current` with the same token. Its answer names the problem:
   [`startup-refused` or `registry-starting`](../explanation/lambda-settings.md#a-registry-that-checks-on-first-use).

A new registry has no account to make a token with. Until it has, `reparse-sessions` is the check: it exits with 1 when the database or the bucket is refused.

**Do not rely on `/alive` or `/v1/meta` for this.** Both answer while the database or the bucket is refused.

## Monitor it

- **Poll `/alive`, never `/health`.** `/health` opens a database connection each time and keeps Aurora from pausing.
- **Alarm on `"LogLevel":"Critical"`** in the function's log group, which is what a refused start writes, and on the function URL's `Url5xxCount`. Lambda's own `Errors` does not count a `503`. Checks that did not complete are logged as `Error`.
- **Set the function's reserved concurrency.** It is what limits a caller of the telemetry relay here.
