---
sidebar_position: 1
title: Settings
---

# Settings

Every setting the registry reads, with its default. Settings are environment variables. In any other ASP.NET Core configuration
source, `:` replaces `__`: `ObjectStore__Bucket` is `ObjectStore:Bucket`.

"Required" means that the registry refuses to start, or cannot do its job, without it. Times are written `d.hh:mm:ss` or `hh:mm:ss`.
Sizes are bytes. Unless an entry says otherwise, a value the registry cannot use stops it at startup with a message that names the setting.

## Host

- **`ASPNETCORE_ENVIRONMENT`**, default `Production` in the image<br/>Anything but `Development` requires the [token keys](#token-certificates) and never offers the dev sign-in.
- **`ASPNETCORE_HTTP_PORTS`**, default `8080` in the image<br/>The plain HTTP port inside the container.
- **`ASPNETCORE_HTTPS_PORTS`**, unset by default<br/>An HTTPS port inside the container, for a registry that serves HTTPS itself. Needs a certificate, below.
- **`ASPNETCORE_Kestrel__Certificates__Default__Path`**, unset by default<br/>The PFX file with the HTTPS certificate.
- **`ASPNETCORE_Kestrel__Certificates__Default__Password`**, unset by default<br/>Its password.
- **`ASPNETCORE_URLS`**, unset by default<br/>Overrides both port settings when set, for example `http://+:8080`.
- **`AllowedHosts`**, default `*`<br/>Host names the registry answers to, separated by `;`. ASP.NET Core's own setting.

## Address and proxy

- **`PublicOrigin`**, unset by default<br/>The address the registry names itself by: scheme, host and optional port, such as `https://registry.example.com`. A path, query, fragment, user name or another scheme is refused. With it set, every request carries this address before anything else runs, `X-Forwarded-Proto` and `X-Forwarded-Host` are not read, and the issuer is pinned to it unless `OpenIddict__Issuer` is set. Required with `passkey`, unless `OpenIddict__Issuer` is set. Unset, the address comes from each request.
- **`OpenIddict__Issuer`**, default `PublicOrigin`, else each request's address<br/>The OpenID Connect issuer.
- **`ForwardedHeaders__KnownProxies`**, unset by default<br/>IP addresses of the proxies whose forwarded headers are believed, as the registry sees them, separated by `,` or `;`. Loopback is always believed. This or the next is required behind a proxy on another address.
- **`ForwardedHeaders__KnownNetworks`**, unset by default<br/>The same as CIDR ranges, such as `192.0.2.0/28`.
- **`OriginSecret__Current`**, unset by default<br/>The value every request must carry in the `Protostar-Origin-Secret` header. A request without it is answered `403`, except exactly `/alive`. Visible ASCII characters only. Set but empty is refused.
- **`OriginSecret__Previous`**, unset by default<br/>A second accepted value, while rotating. Refused without `OriginSecret__Current`.

To set these up, see [How to run a registry on a public address](../self-hosting/public-server.md) and
[How to refuse requests that go around the proxy](../self-hosting/operations/origin-secret.md).

## Database

- **`ConnectionStrings__registrydb`**, required<br/>The Npgsql connection string for Postgres. The database must exist; the registry makes its tables. The image has no Kerberos library, so `GSS Encryption Mode=Disable` avoids a load error in the log. Example: `Host=postgres;Port=5432;Database=registry;Username=registry;Password=...;GSS Encryption Mode=Disable`.
- **`Database__Migrate`**, default `apply`<br/>What happens to the schema at startup. `apply`: pending migrations are applied. `validate`: the registry starts only when none is pending, otherwise it logs one `crit` line naming them and exits with code 1. `off`: the schema is not looked at.
- **`Startup__Checks`**, default `start`<br/>When the schema and the owner of the object store are checked. `start`: before serving, and a refusal ends the process. `first-use`: before the first request that needs either, and a refusal is answered `503`.

`apply` and `validate` refuse a database that a newer release migrated. `off` does not.

## Object store

- **`ObjectStore__Provider`**, default `s3`<br/>Where session content is kept: `s3` for any S3-compatible store, `filesystem` for a folder.
- **`ObjectStore__Root`**, unset by default<br/>`filesystem` only, and required there. The folder. The image makes `/var/lib/protostar-registry/blobs` writable by its user.
- **`ObjectStore__ServiceUrl`**, unset by default, which means AWS S3<br/>`s3` only. The store's base URL, such as `http://objectstore:9000`.
- **`ObjectStore__AccessKey`**, unset by default<br/>`s3` only. The access key. For RustFS, its `RUSTFS_ACCESS_KEY`. With this and the next both unset, the AWS SDK's credential chain is used: a role, `AWS_*` variables or a profile. One without the other is refused.
- **`ObjectStore__SecretKey`**, unset by default<br/>`s3` only. The secret key. For RustFS, its `RUSTFS_SECRET_KEY`.
- **`ObjectStore__Bucket`**, default `protostar-registry`<br/>`s3` only. The bucket. It belongs to one database.
- **`ObjectStore__CreateBucket`**, default `true`<br/>`s3` only. Whether the registry creates the bucket on first use. `false`: it makes only object calls (`s3:GetObject`, `s3:PutObject`, `s3:DeleteObject`, `s3:ListBucket`), and the bucket must exist.
- **`ObjectStore__ForcePathStyle`**, default `true`<br/>`s3` only. `true` puts the bucket in the path (`host/bucket/key`), as RustFS and other self-hosted stores expect. `false` puts it in the host name, as AWS does.
- **`ObjectStore__Region`**, default `us-east-1`<br/>`s3` only. The signing region, and without `ObjectStore__ServiceUrl` the AWS region of the bucket. RustFS ignores it.
- **`ObjectStore__OrphanSweepEnabled`**, default `true`<br/>Whether this instance deletes content that no session uses any more.
- **`ObjectStore__OrphanSweepInterval`**, default `06:00:00`<br/>The time between sweeps.
- **`ObjectStore__OrphanSweepGrace`**, default `1.00:00:00`<br/>How old unused content must be before a sweep deletes it.

The registry waits up to 30 seconds at startup for a store that does not answer, then exits. The keys and the bucket's marker are
described in [How to choose where session content is stored](../self-hosting/operations/object-store.md).

## Sign-in

- **`SignIn__Providers`**, default chosen from the other settings, below<br/>The ways to sign in, separated by commas, in the order the page shows them: `passkey`, `password`, `github`.
- **`GitHub__ClientId`**, unset by default<br/>The client id of the registry's GitHub OAuth app. Required with `github`.
- **`GitHub__ClientSecret`**, unset by default<br/>That app's client secret. Required with `github`.
- **`GitHub__Registration`**, default `open` when `SignIn__Providers` is unset, otherwise `invite`<br/>Who may join with GitHub. `open`: any GitHub account. `invite`: only someone with an invite. An existing account signs in either way.
- **`SignIn__FirstAccountIsAdministrator`**, default `true`<br/>While the registry has no account, the first one made, with any provider, needs no invite and is an administrator, even with `GitHub__Registration=invite`. Every account after it follows the settings above. `false`: the first account is like any other, as before this setting, and the operator makes the first administrator with `create-invite --admin`. Use `false` for a registry the internet can reach before you sign in to it. Anything but `true`, `false` or empty stops startup. With `SignIn__Key` too, only GitHub makes the first account without an invite. See [ADR 0020](../architecture/decisions/0020-the-first-account-is-the-administrator.md).
- **`SignIn__Key`**, unset by default<br/>32 random bytes in base64. With it, the registry recognises its own cookies, tokens and invites without the database. Set but empty is refused.
- **`SignIn__PreviousKey`**, unset by default<br/>The key before it, after a replacement. Tokens and invites made with it still work; browser sign-ins do not. Refused without `SignIn__Key`, or when the two are the same.

When `SignIn__Providers` is unset:

| `GitHub__ClientId` | The registry's address | Offered |
|---|---|---|
| set | any | GitHub, open to any GitHub account unless `GitHub__Registration` is `invite` |
| unset | `https` with a host name, or `localhost` | A passkey, by invite |
| unset | `https` with a name only a private network knows | A passkey or a password the registry makes, by invite |
| unset | an IP address, plain `http`, or none configured | A password the registry makes, by invite |

The address is `PublicOrigin`, else `OpenIddict__Issuer`. A name only a private network knows has no dot, or ends in `.local`, `.internal`, `.home.arpa`, `.lan`,
`.home`, `.localdomain`, `.intranet`, `.corp` or `.private`. No public authority certifies one, and a browser makes no passkey there until the machine trusts the
certificate. With `GitHub__ClientId` set and its secret missing, the registry starts, nobody can
sign in, and a warning in the log says so. When `SignIn__Providers` lists `github`, a missing id or secret stops startup, and
so does `passkey` without an `https` host name. In `Development` with `SignIn__Providers` unset, the registry offers GitHub and the local dev user.

One line in the log at startup says what is offered and who may join. For what each way means, see
[Accounts, invites and tokens](./accounts.md).

## Token certificates

Two certificates: one signs access and identity tokens, the other encrypts authorization codes and refresh tokens. Outside `Development` the registry needs both. It
makes them itself in a folder, or takes the two you give it. The two you give win over the folder.

- **`OpenIddict__KeysFolder`**, unset by default<br/>A folder where the registry keeps the certificates it makes, as `current/signing.pfx` and `current/encryption.pfx`. The first start makes them. Only the registry's user can read them, and they have no password, so a copy of the folder is a copy of the keys. Keep it: without it everybody signs in again. The image makes `/var/lib/protostar-registry/keys` writable by its user.
- **`OpenIddict__SigningCertificate__Path`**, required without a folder, or its `__Base64`<br/>The signing PFX file, such as `/token-certs/signing.pfx`.
- **`OpenIddict__SigningCertificate__Password`**, unset by default<br/>Its password.
- **`OpenIddict__SigningCertificate__Base64`**, unset by default<br/>The PFX file's bytes in base64, instead of `__Path`.
- **`OpenIddict__EncryptionCertificate__Path`**, required without a folder, or its `__Base64`<br/>The encryption PFX file, such as `/token-certs/encryption.pfx`.
- **`OpenIddict__EncryptionCertificate__Password`**, unset by default<br/>Its password.
- **`OpenIddict__EncryptionCertificate__Base64`**, unset by default<br/>The PFX file's bytes in base64, instead of `__Path`.

A missing file, a wrong password, a certificate without its private key, or both `__Path` and `__Base64` for one certificate stops
startup. A base64 value is never written to a message or a log.

With `OpenIddict__KeysFolder`, an empty folder beside a database that has accounts stops startup too, because new keys would sign everybody out: the volume is not mounted, or the
keys are lost. Restore the folder from a backup. If there is none, the command `make-token-keys` makes new ones. Several instances that start together on one folder use one set.

## MCP and the clients that connect to it

- **`Mcp__AllowedOrigins__0`, `Mcp__AllowedOrigins__1`, ...**, empty by default<br/>Web pages on other addresses that may call `/mcp` from a browser, one address (`https://host[:port]`) for each number. A value set as `Mcp__AllowedOrigins`, without a number, has no effect.
- **`ClientMetadataDocuments__Enabled`**, default `true`<br/>Whether a client the registry did not create, such as claude.ai, may sign in by its metadata document's address.
- **`ClientMetadataDocuments__AllowPrivateAddresses`**, default `false`<br/>Whether such a document may be fetched from a loopback, private or reserved address.
- **`ClientMetadataDocuments__Timeout`**, default `00:00:05`<br/>How long one fetch may take.
- **`ClientMetadataDocuments__MaxBytes`**, default `5120`<br/>The largest document.

## Upload limits

The largest request body each upload route takes. A request that declares a larger length is refused with `413` before its body is read;
one that does not is cut off at the limit. `GET /v1/meta` serves four of these in `limits`, for clients to size requests by.

- **`UploadLimits__MemoryRequestBytes`**, default `36001109` (100 files of 256 KiB in base64, and 1 MiB)<br/>`POST /v1/memory`. In `limits` as `memoryRequestBytes`.
- **`UploadLimits__TranscriptChunkBytes`**, default `16777216` (16 MiB), also the most it takes<br/>`POST /v1/transcripts/.../content`, as sent. A chunk is at most 16 MiB uncompressed whatever this says. In `limits` as `transcriptChunkBytes`.
- **`UploadLimits__SkillRequestBytes`**, default `22020096` (20 MiB, and 1 MiB)<br/>`POST /v1/skills`. In `limits` as `skillRequestBytes`.
- **`UploadLimits__SkillBulkRequestBytes`**, default `104857600` (100 MiB)<br/>`POST /v1/skills/bulk`. Not served in `limits`.
- **`UploadLimits__ConfigurationRequestBytes`**, default `15029589` (10 MiB in base64, and 1 MiB)<br/>`POST /v1/configurations`, `/v1/snapshots`, `/v1/snapshots/diff`. In `limits` as `configurationRequestBytes`.

The other upload routes have fixed limits: about 400 KiB for writing one memory file, about 1 MiB for an agent.

## Background work

- **`Reprocessing__Enabled`**, default `true`<br/>Whether this instance rereads stored sessions after a release that reads them better. One pass runs at startup.
- **`Reprocessing__Interval`**, default `01:00:00`<br/>The time between passes.
- **`Reprocessing__BatchSize`**, default `20`<br/>Sessions in a batch. Memory does not depend on it: one chunk, at most 16 MiB, is read at a time.
- **`Reprocessing__BatchPause`**, default `00:00:02`<br/>The pause after each full batch.
- **`Compaction__Enabled`**, default `true`<br/>Whether this instance stores a session's small chunks together as they arrive.
- **`Compaction__BatchSize`**, default `100`<br/>Sessions read in one query when looking for work. Memory does not depend on it.

The sweep of unused content is under [Object store](#object-store). [Operator commands](./commands.md) do the same work on demand, whatever these say.

## Telemetry

Nothing is sent until `OTEL_EXPORTER_OTLP_ENDPOINT` is set. [Telemetry](./telemetry.md) says what is sent.

- **`OTEL_EXPORTER_OTLP_ENDPOINT`**, unset by default<br/>The collector's OTLP base URL. With `http/protobuf`, `/v1/traces`, `/v1/logs` and `/v1/metrics` are appended.
- **`OTEL_EXPORTER_OTLP_PROTOCOL`**, default `grpc`<br/>`http/protobuf` for port 4318, `grpc` for port 4317.
- **`OTEL_EXPORTER_OTLP_HEADERS`**, empty by default<br/>Headers for the collector, as `key=value` pairs separated by commas.
- **`OTEL_EXPORTER_OTLP_TIMEOUT`**, default `10000` (milliseconds)<br/>How long one export may take.
- **`OTEL_RESOURCE_ATTRIBUTES`**, empty by default<br/>Attributes on everything sent, such as `deployment.environment.name=production`.
- **`OTEL_SERVICE_NAME`**, default `protostar-registry`<br/>The `service.name` everything is sent under.
- **`OTEL_TRACES_SAMPLER`**, default `parentbased_always_on`<br/>Which traces are kept.
- **`OTEL_TRACES_SAMPLER_ARG`**, empty by default<br/>The ratio for the `traceidratio` samplers, from 0 to 1.
- **`OTEL_TRACES_EXPORTER`**, default `otlp`<br/>`none` sends no traces.
- **`OTEL_LOGS_EXPORTER`**, default `otlp`<br/>`none` sends no logs. The console still has them.
- **`OTEL_METRICS_EXPORTER`**, default `otlp`<br/>`none` sends no metrics.
- **`OTEL_SDK_DISABLED`**, default `false`<br/>`true` turns telemetry off completely.
- **`Telemetry__FlushEachRequest`**, default `false`<br/>Sends what a request recorded as soon as its response is complete. Refused with an endpoint that is not on loopback.
- **`Telemetry__FlushTimeout`**, default `00:00:05`<br/>The longest that flush waits for the traces, and again for the logs. Metrics take up to `OTEL_EXPORTER_OTLP_TIMEOUT`. A value that is not a positive time counts as the default.
- **`Telemetry__CommandFlushTimeout`**, default `00:00:03`<br/>The longest an operator command waits, for all signals together, before it ends. A value that is not a positive time of at most a day counts as the default.

The batching variables `OTEL_BSP_*` and `OTEL_BLRP_*` work as OpenTelemetry specifies.

### The relay for CLIs

On when the endpoint above is set and its protocol is `http/protobuf` or `http/json`.

- **`TelemetryRelay__Enabled`**, default `true`<br/>`false` turns the relay off. The registry's own telemetry is still sent.
- **`TelemetryRelay__Mode`**, default `queue`<br/>`queue`: the request is answered once its export is queued. `inline`: the export is forwarded within the request.
- **`TelemetryRelay__MaxRequestBytes`**, default `1048576`<br/>The largest request, as sent and uncompressed. A larger one is answered `413`.
- **`TelemetryRelay__RequestsPerMinute`**, default `600`<br/>Requests a minute from one access token or signed-in user, counted in each instance. More are answered `429` with `Retry-After`.
- **`TelemetryRelay__QueueCapacity`**, default `64`<br/>Exports that may wait, in `queue` mode. More are answered `503` and dropped.
- **`TelemetryRelay__ForwardTimeout`**, default `00:00:10`<br/>How long one forward may take before it is dropped.

## Logging

- **`Logging__LogLevel__Default`**, default `Information`<br/>The lowest level that is logged.
- **`Logging__LogLevel__` and a category**, default `Warning` for `Microsoft.AspNetCore`, `System.Net.Http.HttpClient` and `Polly`<br/>The level for one category. `Logging__LogLevel__Microsoft.EntityFrameworkCore.Database.Command=Warning` leaves out the SQL commands, which are logged at `Information`.

## Settings read by the libraries

ASP.NET Core, Npgsql, OpenTelemetry and the AWS SDK read settings of their own that this page does not repeat. .NET Aspire's Postgres
component reads `Aspire__Npgsql__EntityFrameworkCore__PostgreSQL__*`, such as `CommandTimeout`. No page here needs them.
