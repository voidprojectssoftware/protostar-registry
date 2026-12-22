# 0015. The hosted registry runs on AWS Lambda, behind CloudFront, with Aurora Serverless v2 and S3

- **Status:** Proposed
- **Date:** 2026-12-16
- **Issue:** registry#246 (epic E12), the spike. Touches ADR 0001 and ADR 0013 (blob storage), ADR 0006 (token keys) and
  ADR 0011 (telemetry).

## Context

The owner, 2026-12-16:

> "I want it to be serverless so it can spin up and down as needed. It can be deployed as a container to a lambda and we
> can use RDS postgres. We want to use S3 for the file storage for sure. It should be on the voidprojects.ai domain."

A new private repo, `voidprojectssoftware/protostar-infra`, owns the Terraform and the deploy pipeline; the homelab
deployment is retired once AWS is live. The platform is decided. This record says what it takes: what in the registry
assumes a long-lived server, the shape that fits Lambda, and what the owner still has to choose.

The registry today is one long-lived ASP.NET Core process (`Program.cs:384`: "the registry runs as one instance
anyway"). Lambda breaks three assumptions at once: there may be many instances, each instance is frozen between
requests (no CPU, timers do not fire), and an instance can be thrown away at any time with whatever it held in memory.

## What assumes a long-lived server (audit of `main` at v0.16.0, cbadbc5)

Paths are under `src/Protostar.Registry.Api/` unless they say otherwise.

### Background work (stops when the function is frozen)

| What | Where | On Lambda | Fix |
|---|---|---|---|
| Telemetry relay forwarder (registry#175, #243): requests only queue, one `BackgroundService` forwards | `Telemetry/Infrastructure/TelemetryRelayForwarder.cs:23,50`; queue `Telemetry/Infrastructure/TelemetryRelay.cs:91`; enqueue `Telemetry/Application/TelemetryRelayService.cs:119` | The `202` goes out, the instance freezes, the export sits in memory until the next request thaws it, and is lost when the instance is recycled (`TelemetryRelayForwarder.cs:55` says so) | A `TelemetryRelay:Mode=inline` that forwards within the request (bounded by `ForwardTimeout`) and answers after it |
| Compaction worker and its in-memory queue | `Sessions/Application/TranscriptCompactor.cs:265-266` (channel, dedupe map), `:306` worker, `:346` startup recovery | Never runs while frozen; recovery rescans every transcript with loose chunks on every cold start | `Compaction:Enabled=false` (exists) on Lambda; `compact-sessions` (exists, `Program.cs:347`) on a schedule |
| Reprocessing pass, at start then hourly | `Sessions/Application/TranscriptReprocessor.cs:238,263` | A full pass on every cold start, then frozen mid-pass | `Reprocessing:Enabled=false` (exists); `reparse-sessions` (exists) after each deploy |
| Orphan chunk sweep, at start then every 6 h | `Sessions/Application/OrphanChunkBlobSweep.cs:74,89` | Lists the whole bucket on every cold start | `ObjectStore:OrphanSweepEnabled=false` (exists); `sweep-orphan-blobs` (exists) on a schedule |
| OpenIddict client seeder (`IHostedService`) | `Identity/Infrastructure/OpenIddictClientSeeder.cs:21,31` | Database round trips in every cold start | Acceptable; better run once by the deploy's `migrate` step |
| OpenTelemetry batch exporters (5 s schedule) and the 60 s metric reader | `src/Protostar.Registry.ServiceDefaults/Extensions.cs:197-202` | Spans and logs wait for the next thaw and are lost on recycle; metrics are irregular | Flush at the end of each request to a collector next to the function (see Decision) |

### Per-instance state

| What | Where | On Lambda |
|---|---|---|
| Telemetry relay rate limit (600 a minute per caller) | `Telemetry/Infrastructure/TelemetryRelay.cs:96` | Per instance, and Lambda runs one request per instance, so the limit is effectively off. Reserved concurrency becomes the real cap. Acceptable; say so in the docs. |
| Client metadata document cache (`IMemoryCache`) | `Program.cs:141`, `Identity/Infrastructure/ClientMetadataDocumentFetcher.cs:96` | Correct but colder: more fetches of claude.ai's metadata document. Acceptable. |
| S3 bucket gate (`SemaphoreSlim`) | `Infrastructure/BlobStorage.cs:182` | Harmless per instance. |
| Compaction dedupe map | `Sessions/Application/TranscriptCompactor.cs:266` | Off with compaction (above). |

No lock in the code assumes one instance for correctness: the orphan sweep is safe to overlap (ADR 0013), migrations take
a lock in the database, and the write paths rely on Postgres constraints. *Corrected 2026-12-22 (registry#317):* this said
EF Core's lock. On Postgres that lock ends with each migration's commit, so copies starting together both migrated and one
crashed on "already exists". The registry now holds its own advisory lock (`pg_advisory_xact_lock`, in a transaction on a
connection of its own) from the newer-schema check until the last migration has committed (`Infrastructure/MigrationLock.cs`).

### Keys

- **Data Protection keys are not configured anywhere.** ASP.NET Core falls back to the user's home; the `Dockerfile:42`
  creates `/home/app/.aspnet/DataProtection-Keys` for a volume. Lambda's filesystem is read-only apart from `/tmp`, so
  each instance gets its own in-memory key ring. These keys protect the sign-in cookie (`Identity/Infrastructure/
  SignInRegistration.cs:35`), the GitHub sign-in's state and correlation cookie, and the consent forms' antiforgery
  tokens (`Program.cs:145`). With two instances, the browser sign-in fails whenever GitHub's callback lands on an
  instance other than the one that started it, and every recycle signs browsers out. **Must fix before cutover.**
- **OpenIddict signing and encryption keys** come from two PFX files on disk (`Identity/Infrastructure/
  TokenCertificates.cs:61`, loaded at `Program.cs:44`). There is no volume on Lambda, and the 4 KB limit on all of a
  function's environment variables cannot hold two base64 PFX files. They must come from Secrets Manager or Parameter
  Store.

### Startup work

- Schema step before serving (`Program.cs:386`), default `apply`. With many instances starting together it is safe (the
  registry's migration lock; EF Core's, as first written here, was not: registry#317) but slow, and a cold start must never
  run a migration. Lambda runs `Database:Migrate=validate`; the
  deploy runs `migrate` once, before the new image takes traffic.
- `ObjectStoreFolderCheck` (`Program.cs:391`) does nothing for `s3`. *Update (registry#274):* it is now
  `ObjectStoreOwnership` and checks the bucket too, with one small `GetObject` on a cold start (ADR 0016).
- Bucket creation on first use: `S3BlobStore.EnsureBucketAsync` calls `PutBucket` (`Infrastructure/BlobStorage.cs:253,
  265`). On AWS the bucket belongs to Terraform and the function's role should not have `s3:CreateBucket`; with a
  least-privilege role this call fails and takes every put and list down with it. Needs a setting to skip it.
- `TokenCertificates.Load` and Npgsql's first connection are on the cold path. If Aurora is paused, the first
  connection waits for it to resume (below).

### Request and response sizes against Lambda's limits

Lambda takes at most 6 MB per buffered request and response. A binary body (`application/octet-stream`) arrives
base64-encoded in the event, so about 4.5 MB of raw bytes fit. A streamed response may be up to 200 MB, uncapped for the
first 6 MB and 2 MB/s after that.

| Route | Registry's limit (where) | What clients send | Fits 6 MB? |
|---|---|---|---|
| `POST /v1/transcripts/.../content` (append, binary, zstd) | 17 MiB (`Sessions/Application/SessionEndpoints.cs:225`, `Sessions/Domain/Transcript.cs:32`) | The CLI cuts 8 MiB of JSONL, a single line up to 16 MiB (`protostar-cli/src/Protostar.Cli/Sessions/SessionSyncService.cs:276,279`), then zstd | Usually (JSONL compresses well); not when a chunk is mostly embedded images. Needs a served limit and, for lines that will not fit compressed, a staged upload to S3. |
| `POST /v1/memory` (push, JSON) | ~35 MB (`Memory/Application/MemoryService.cs:21`) | Batches of at most min(8 MiB, the served `memoryRequestBytes`) (`protostar-cli/.../Registry/RegistryLimits.cs:38`) | Yes once the registry serves a lower `memoryRequestBytes`: the CLI already honours it. |
| `PUT /v1/memory/.../files`, `PUT /v1/memories/{id}` | 256 KiB a file | | Yes |
| `POST /v1/skills` / `/bulk` | 21 MiB / 100 MiB (`Skills/Application/SkillEndpoints.cs:37-38`) | Whole skills, files base64 in JSON | Typical skills yes; a skill version over ~4.5 MB or a large bulk no. Needs a served limit the CLI batches by. |
| `POST /v1/agents` | 1 MiB + 64 KiB (`Agents/Application/AgentEndpoints.cs:23`) | | Yes |
| `POST /v1/configurations`, `/v1/snapshots` | ~14.3 MB (`Configurations/Application/ConfigurationEndpoints.cs:17`, `SnapshotEndpoints.cs:20`) | Documents up to 10 MiB, usually far smaller | Usually; same served-limit treatment. |
| `POST /v1/telemetry/v1/{signal}` | 1 MiB (`Telemetry/Infrastructure/TelemetryRelay.cs:35`) | | Yes |
| `GET .../content` for a transcript | Unbounded stream (`Sessions/Application/SessionEndpoints.cs:454,534`) | | **No, buffered.** Needs response streaming. |
| `GET /v1/skills/{name}/files`, `/v1/memory/{project}/content`, configuration and snapshot content | Up to tens of MB | | Not always buffered; fine streamed. |
| `/mcp` (streamable HTTP) | Stateless (`Mcp/McpEndpoint.cs:61`): each JSON-RPC call is one POST, answered with JSON or a short SSE stream; no long-lived GET stream | | Yes either way; streaming keeps SSE replies incremental. |
| Backups | No HTTP route: `scripts/registry.sh` is a homelab host script | | Replaced by Aurora backups and S3 versioning. |

### Front door, host and sign-in

- The browser sign-in: the CLI opens `/connect/authorize` and receives the code on its own loopback listener
  (`http://127.0.0.1/callback`, `Identity/Infrastructure/OpenIddictClientSeeder.cs:61`), so that leg does not care
  where the registry runs. GitHub calls back to `/signin-github` on the request's scheme and host
  (`Identity/Infrastructure/SignInRegistration.cs:20-21`).
- Several things build the registry's origin from the request: the issuer when `OpenIddict:Issuer` is unset, the MCP
  resource identifier (`Mcp/McpSignIn.cs:32`), the MCP origin check (`Mcp/McpEndpoint.cs:186`), the OpenAPI auth
  document, and the GitHub callback. Behind CloudFront the function sees the function URL's host, not
  `registry.voidprojects.ai`. Forwarded headers are trusted from loopback, which is where the Lambda Web Adapter
  connects from, and `X-Forwarded-Host` is accepted (`Infrastructure/ForwardedHeadersRegistration.cs:38`), so a client
  could set it. The fix is one configured public origin applied before everything else.
- A GitHub OAuth app has one callback URL, so the AWS registry needs its own OAuth app (or the homelab's is moved at
  cutover).

### Local disk

- `FileSystemBlobStore` and the `ObjectStoreFolderCheck` marker (`Infrastructure/FileSystemBlobStore.cs`,
  `Infrastructure/ObjectStoreFolderCheck.cs:166-183`): not usable on Lambda (`/tmp` is per instance and temporary). The
  hosted registry uses `s3`. Nothing needs to change, but the docs should say the filesystem provider is not for
  Lambda.
- Data Protection keys (above). Token PFX files are read, not written. `src/Protostar.Registry.AppHost/
  DashboardTelemetry.cs:47` writes a temp file, development only.

### S3 settings

- Credentials: `BasicAWSCredentials(AccessKey, SecretKey)` (`Infrastructure/BlobStorage.cs:200`), and startup refuses
  `s3` without both (`Program.cs:174`). The Lambda role's credentials are temporary (with a session token) and come
  from the default chain. Needs: no keys configured means the SDK's default credential chain.
- `ForcePathStyle = true` (`Infrastructure/BlobStorage.cs:190`): AWS still serves path-style requests, but
  virtual-hosted style is AWS's default. A setting, `true` by default for RustFS and friends, `false` on AWS.
- Region: `ObjectStore:Region` with no `ServiceUrl` already selects the AWS endpoint (`BlobStorage.cs:196-198`).
- `PutBucket` on first use (above).

### Aspire ServiceDefaults

- `/health` runs every check, including the database check Aspire's Npgsql integration adds
  (`src/Protostar.Registry.ServiceDefaults/Extensions.cs:230`). Anything polling `/health` keeps Aurora awake. The Lambda
  Web Adapter's readiness check uses `/alive` (`Extensions.cs:233`), and no uptime monitor should poll `/health`.
- Service discovery and the standard resilience handler are harmless.
- The OTLP exporters (above).

## Decision (proposed)

**Compute: the released registry image, run by the AWS Lambda Web Adapter, as a Lambda container function on arm64.**
protostar-infra builds a thin image `FROM ghcr.io/voidprojectssoftware/protostar-registry:<pinned version>` that adds
the adapter as an extension (`COPY --from=public.ecr.aws/awsguru/aws-lambda-adapter:<pinned> /lambda-adapter
/opt/extensions/lambda-adapter`) and pushes it, as a single-architecture image, to a private ECR repository. Kestrel,
middleware and endpoints are unchanged, so the same code runs on Lambda, in compose and under Aspire. Adapter settings:
`AWS_LWA_PORT=8080`, `AWS_LWA_READINESS_CHECK_PATH=/alive`, `AWS_LWA_INVOKE_MODE=response_stream`,
`AWS_LWA_ASYNC_INIT=true` (a cold start that waits on a resuming database can pass Lambda's 10 second init limit).
Memory 1024 MB to start (CPU scales with memory), timeout 300 s, reserved concurrency 10.

**Front door: CloudFront on `registry.voidprojects.ai` in front of a function URL** with auth type `NONE` and invoke mode
`RESPONSE_STREAM`. CloudFront gives the custom domain (an ACM certificate in us-east-1 and one DNS-only CNAME in
Cloudflare, as `docs.voidprojects.ai` does), keeps streaming, and adds a secret origin header, `Protostar-Origin-Secret`, that the
registry checks against `OriginSecret__Current` (and `OriginSecret__Previous` during a rotation) so the bare function URL
answers 403 to everything but the readiness check on `/alive` (registry#268). Caching off, all methods, all headers,
cookies and query strings forwarded;
origin response timeout raised to 60 s to cover a cold start on a resuming database.

**Database: Aurora PostgreSQL Serverless v2 (PostgreSQL 18), minimum 0 ACU (auto-pause), maximum 2 ACU,** one writer, no
RDS Proxy, private subnets. Lambda uses Npgsql with a small pool (`Maximum Pool Size=2`), or no pooling (see
consequences), and `Database:Migrate=validate`.

**Blobs: one S3 bucket** owned by Terraform (block public access, SSE-S3, versioning with noncurrent versions expiring
after 30 days), reached through a free S3 gateway endpoint, with the `s3` provider on the role's credentials.

**Network: the function in the VPC's private subnets; egress through a NAT instance.** The registry must reach GitHub
(sign-in token exchange), claude.ai (client metadata documents), the OTLP endpoint and Secrets Manager. GitHub has no
IPv6, so an egress-only gateway is not enough.

**Secrets: Secrets Manager.** The registry has no AWS configuration source. The derived image in protostar-infra fetches
the secrets before it starts the registry and passes them as the process's environment variables, which the 4 KB limit on
the function's own variables does not cover (registry#266): the database password, the GitHub
OAuth secret, both token PFX files (as base64) and their passwords, the CloudFront origin secret.

**Keys: Data Protection keys in Postgres** (`PersistKeysToDbContext`, a `DataProtectionKeys` table by migration),
encrypted at rest with the token encryption certificate. This also removes the Data Protection volume from every other
deployment.

**Background work: off on Lambda, on a schedule instead.** `Compaction:Enabled`, `Reprocessing:Enabled` and
`ObjectStore:OrphanSweepEnabled` are `false` on Lambda. EventBridge Scheduler runs the existing operator commands as
ECS Fargate tasks from the same image: `compact-sessions` hourly, `sweep-orphan-blobs` every 6 hours, `reparse-sessions`
after each deploy. The deploy runs `migrate` the same way before it moves the function. The telemetry relay forwards
inline.

**Telemetry:** the registry flushes its exporters at the end of each request to a small forwarder in protostar-infra's
image (loopback, so the flush is cheap), which sends on. Logs also go to CloudWatch from stdout. The operator commands
export before they exit (registry#288). *Corrected 2026-12-21: this record first said an OpenTelemetry Collector running as a
Lambda extension.*

**Deploy: protostar-infra** (Terraform, plan on PR, apply on merge, GitHub OIDC to an AWS role; no stored AWS keys).
A release is: copy the pinned image to ECR, run `migrate`, publish a new function version and move the `live` alias,
smoke-test `/v1/meta` through the public URL, run `reparse-sessions`.

## Consequences

- Idle, the registry costs the database's storage, the NAT instance, secrets and a few cents (estimate below), and
  nothing scales up until a request arrives.
- **A cold request after a long idle period waits for two things:** the function's cold start (a .NET container: a few
  seconds) and Aurora's resume (about 15 s, 30 s or more after 24 hours paused). The CLI's tight timeouts will see this:
  the hook capture (15 s, `protostar-cli/.../Commands/CaptureCommand.cs:19`), the MCP bridge's `/v1/meta` (15 s,
  `.../Mcp/RegistryForwarding.cs:166`) and the status probe (3 s, `.../Status/SyncStatusService.cs:250`). Either those
  timeouts grow, or the CLI treats a first timeout as "waking up" and retries once. claude.ai's connector timeout is not
  documented; test it after a 24 hour pause.
- **Pooled connections in a frozen instance keep Aurora awake.** Npgsql prunes idle connections on a timer, and a frozen
  instance runs no timers, so an instance that served one request can hold a connection open (and the database awake)
  until Lambda recycles it. Start with `Pooling=false` and measure the cost per request; if it matters, use a short
  server-side `idle_session_timeout` with the pool instead.
- Anything polling `/health` (an uptime monitor, a load balancer) keeps the database awake. Monitor `/alive` or
  `/v1/meta`.
- Large uploads need client changes as well as registry ones (the served limits, then staged uploads to S3). Until then a
  transcript line over about 4.5 MB compressed cannot be pushed to the hosted registry.
- Streamed responses keep running and billing after a client disconnects; the 300 s timeout bounds that. Transcripts
  over 200 MB cannot be downloaded in one response.
- **Rollback is not "the previous image" when a release migrated the schema:** the registry refuses a database a newer
  build migrated (`Infrastructure/SchemaMigration.cs`). Rolling back across a migration means restoring Aurora to a point
  before the deploy as well (point-in-time restore), and the runbook must say so.
- The telemetry relay's per-caller rate limit is per instance and so no longer bounds a caller; reserved concurrency
  bounds the whole function.
- Sign-in providers (registry#92) are refined separately. On Lambda they need: client secrets from Secrets Manager;
  callback URLs from the configured public origin; shared Data Protection keys (correlation cookies and antiforgery,
  as above); a first-start setup code and brute-force counters stored in Postgres, not in memory or a single container
  log; and enough function memory for password hashing to be quick.
  *Update (registry#92):* ADR 0017 settles this. It needs no counters and no password hashing, and moves the hosted
  registry's Data Protection key from Postgres to a configured key.

## Options considered

- **`Amazon.Lambda.AspNetCoreServer.Hosting` instead of the Web Adapter.** It supports response streaming for .NET since
  August 2026, so capability is not the reason. Rejected because it replaces Kestrel with an in-process translation
  layer (different request features and body limits to test), puts AWS packages and a Lambda code path into the
  registry, and needs a Lambda-specific build. The adapter keeps the published image as it is.
- **Lambda Web Functions** (October 2026): the HTTP-native Lambda with concurrent requests per environment. Node.js only
  at launch. Revisit when it takes .NET or containers; it would remove the one-request-per-instance points above.
- **API Gateway HTTP API.** No response streaming and a 30 s integration timeout. Rejected.
- **API Gateway REST API with response streaming.** Works, with native custom domains, but costs per request, has a 29 s
  default timeout for buffered calls, and needs CloudFront anyway for anything cached later. Kept as the fallback if the
  function URL path fails a test (for example streaming from a VPC-attached function; the Lambda guide's wording on
  function URLs and VPCs is ambiguous and the infra story must prove it).
- **Function URL without CloudFront.** No custom domain. Rejected.
- **CloudFront origin access control (OAC) for the function URL.** OAC signs the request in the `Authorization` header,
  which the registry's bearer tokens use, and POST bodies would need a client-computed SHA-256. Rejected for a secret
  origin header.
- **A small provisioned RDS instance (db.t4g.micro).** Never pauses, so a constant cost, but no resume wait and it can be
  publicly reachable without waking anything. The fallback if the resume wait proves unacceptable.
- **Aurora with RDS Proxy.** The proxy keeps a connection to the instance open, so Aurora never auto-pauses, and the proxy
  bills a minimum of 8 ACUs for a serverless cluster. Rejected; a small pool and reserved concurrency keep connections
  bounded instead.
- **A publicly reachable database, function outside the VPC, no NAT.** Cheapest network, but a connection attempt resumes
  a paused Aurora instance even without valid credentials, and port scanners would keep it awake. Only sensible with
  the provisioned-instance option.
- **A managed NAT gateway.** About $33 a month before data. The NAT instance does the same job for this traffic for a
  fifth of that, at the cost of patching one small instance.
- **Background work inside Lambda** (EventBridge invoking the function through the adapter's pass-through path). The
  function URL serves every path, so the job endpoint would need its own authentication, and a job is bounded by the
  request timeout. Fargate runs the existing commands unchanged.
- **Keeping the Data Protection keys in S3 or Parameter Store.** Both work; Postgres is already there, already backed up,
  and works for self-hosters too.

## Cost estimate (us-east-1, monthly)

AWS list prices, checked 2026-12-16 where a source is given; the rest are recent list prices to confirm in the AWS
Pricing Calculator before the infra stories start.

| Item | Idle month | Light use (about 60 active hours) |
|---|---|---|
| Aurora Serverless v2, 0 to 2 ACU, $0.12 per ACU-hour, storage $0.10 per GB-month | under $1 (storage) | about $4 to $8 |
| NAT instance (t4g.nano) plus its public IPv4 address | about $7 | about $7 |
| Secrets Manager (5 secrets at $0.40) | $2 | $2 |
| Lambda, CloudFront, S3 gateway endpoint | $0 (always-free tiers) | under $1 |
| S3 storage ($0.023 per GB), ECR, CloudWatch Logs | under $1 | $1 to $2 |
| **Total** | **about $10** | **about $15 to $20** |

For comparison: a db.t4g.micro instance runs about $14 a month on its own (instance plus 20 GB gp3), a managed NAT
gateway about $33, and RDS Proxy on a serverless cluster at least $88.

## Open questions for the owner

1. **Database: Aurora Serverless v2 with auto-pause (recommended), or a small always-on RDS instance?** Aurora: under $1
   idle, about $4 to $8 in a light month, and a 15 to 30 s wait on the first request after idle. db.t4g.micro: about $14
   flat, no wait, and with it the function can skip the VPC and NAT (saves about $7).
2. **Hostname: `registry.voidprojects.ai` (recommended)?** Alternatives: `protostar.voidprojects.ai`,
   `api.voidprojects.ai`. The MCP connector URL becomes `https://<host>/mcp`. DNS stays in Cloudflare with one DNS-only
   CNAME added by hand, as for `docs.voidprojects.ai`; no cost.
3. **AWS account:** a new account for Void Projects production, in an AWS Organization (recommended: billing alarms and
   a clean blast radius; no cost), or an existing one? Which region? Recommended `us-east-1` (every service above, Aurora
   PostgreSQL 18, and the CloudFront certificate has to be there anyway).
4. **GitHub OIDC and Terraform state:** an IAM role trusting `repo:voidprojectssoftware/protostar-infra` (plan on pull
   requests with a read-only role, apply on `main` with the deploy role), and state in S3 with native locking in the
   same account (recommended, a few cents), or the existing Azure state backend that `terraform-platform` owns?
5. **Where telemetry goes.** The homelab LGTM stack is not reachable from AWS. Options: Grafana Cloud's free tier (OTLP
   over the internet, $0 at this volume; recommended), expose the homelab's OTLP endpoint through a tunnel ($0, but the
   hosted registry then depends on the homelab), or CloudWatch and X-Ray (pay per use, a second set of tools). The
   telemetry relay forwards to the same place.
6. **A separate GitHub OAuth app for the hosted registry** (recommended, so the homelab keeps working until cutover), or
   move the existing app's callback at cutover?
7. **Large uploads:** is it acceptable that, until staged uploads exist, a transcript line that does not compress below
   about 4.5 MB is refused by the hosted registry? Recommended: yes for the first cutover, after checking the homelab's
   largest stored chunk.

## Sources

- AWS Lambda quotas (6 MB buffered, 200 MB streamed, 2 MB/s after 6 MB, 4 KB of environment variables, 30 minute
  timeout): https://docs.aws.amazon.com/lambda/latest/dg/gettingstarted-limits.html (read 2026-12-16).
- Lambda response streaming (function URLs, API Gateway, Web Adapter for other runtimes, the VPC note):
  https://docs.aws.amazon.com/lambda/latest/dg/configuration-response-streaming.html (read 2026-12-16).
- Function URL request format (binary bodies base64-encoded):
  https://docs.aws.amazon.com/lambda/latest/dg/urls-invocation.html (read 2026-12-16).
- Function URLs versus API Gateway: https://docs.aws.amazon.com/lambda/latest/dg/furls-http-invoke-decision.html (read
  2026-12-16).
- API Gateway response streaming for Lambda proxy integrations:
  https://docs.aws.amazon.com/apigateway/latest/developerguide/response-transfer-mode-lambda.html (read 2026-12-16).
- AWS Lambda Web Adapter, v1.1.0 (settings `AWS_LWA_*`): https://github.com/awslabs/aws-lambda-web-adapter (read
  2026-12-16).
- Response streaming for .NET on Lambda, including `Amazon.Lambda.AspNetCoreServer.Hosting` (2026-08-05):
  https://aws.amazon.com/blogs/developer/announcing-response-streaming-for-net-on-aws-lambda/
- Lambda Web Functions, Node.js only at launch (InfoQ, 2026-10-23): https://infoq.com/news/2026/10/aws-lambda-web-functions
- Aurora Serverless v2 auto-pause (resume about 15 s, 30 s or more after 24 h, RDS Proxy prevents pausing, a connection
  attempt without valid credentials resumes it, PostgreSQL 13.15/14.12/15.7/16.3 or later):
  https://docs.aws.amazon.com/AmazonRDS/latest/AuroraUserGuide/aurora-serverless-v2-auto-pause.html (read 2026-12-16).
  Announced 2024-11-20: https://aws.amazon.com/about-aws/whats-new/2024/11/amazon-aurora-serverless-v2-scaling-zero-capacity
- Aurora PostgreSQL 18 generally available (2026-06-11):
  https://aws.amazon.com/about-aws/whats-new/2026/06/amazon-aurora-postgresql-major-version-18
- Aurora pricing ($0.12 per ACU-hour and $0.10 per GB-month, Aurora Standard, US East):
  https://aws.amazon.com/rds/aurora/pricing/ (read 2026-12-16).
- CloudFront origin access control for function URLs (POST bodies need `x-amz-content-sha256`):
  https://docs.aws.amazon.com/AmazonCloudFront/latest/DeveloperGuide/private-content-restricting-access-to-lambda.html
  (read 2026-12-16).
