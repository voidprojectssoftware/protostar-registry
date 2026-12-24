# 0011. Telemetry: one trace per action, from the CLI through the registry, with correlated structured logs

- **Status:** Accepted 2026-12-14. The direction is the owner's (protostar-cli#252); the owner answered the three
  questions on 2026-12-14, recorded on protostar-cli#252 and in "Owner decisions" below.
- **Date:** 2026-12-14
- **Issue:** protostar-cli#252 (epic E11). The CLI half is CLI ADR 0006, which adopts the conventions below. Stories:
  see "Decomposition".

## Context

The owner, 2026-12-14:

> "The CLI tool needs to be hooked up with proper telemetry. So should the registry. Traces should work properly with
> healthy spans as well. Any action that is taken on a given resource should be traceable through the world so we know
> where latency is at, if there is an error, we can see what trace it happened in, and logs are organized and structure
> passed through telemetry as well.
>
> Please e2e test the telemetry system as well so we can confirm it is working correctly. The patterns set here should
> be codified so we continue putting them in place moving forward."

What exists, checked on `main` (registry f1a4adb, CLI 5e81076):

- **ServiceDefaults already wires OpenTelemetry.** `ConfigureOpenTelemetry` adds OpenTelemetry logging
  (`IncludeFormattedMessage`, `IncludeScopes`), metrics (ASP.NET Core, HttpClient, runtime) and tracing (ASP.NET Core
  with `/health` and `/alive` filtered out, HttpClient, and one source named `builder.Environment.ApplicationName`, which
  is `Protostar.Registry.Api`). `UseOtlpExporter()` is added only when `OTEL_EXPORTER_OTLP_ENDPOINT` is set. Packages:
  `OpenTelemetry.Extensions.Hosting` and `.Exporter.OpenTelemetryProtocol` 1.15.3, `.Instrumentation.AspNetCore` 1.15.2,
  `.Instrumentation.Http` and `.Runtime` 1.15.1.
- **Database spans already exist.** `AddNpgsqlDbContext` (Aspire.Npgsql.EntityFrameworkCore.PostgreSQL 13.4.0) adds
  Npgsql's tracing (`Npgsql.OpenTelemetry` 10.0.2) unless `DisableTracing` is set. Npgsql 10 emits the stable database
  conventions: `db.system.name`, `db.namespace`, `db.query.text` (parameterized), `db.operation.name`,
  `db.collection.name`, `server.address`, `error.type`.
- **Nothing of ours is traced.** No `ActivitySource` is declared anywhere in the API, so the source ServiceDefaults
  registers is empty. A trace today is an ASP.NET Core server span with Npgsql and HttpClient spans directly under it:
  which service did what, and why it was slow, is invisible.
- **The object store is reached through `AWSSDK.S3` 4.x.** The SDK's own telemetry provider is a no-op by default
  (`AWSSDK.Core` ships `NoOpTracerProvider`), so S3 calls appear only as bare HttpClient spans, if at all.
- **The MCP face is traced by its SDK, but nobody listens.** `ModelContextProtocol.Core` 2.4.1 emits spans from the
  source `Experimental.ModelContextProtocol` (`mcp.method.name`, `gen_ai.tool.name`, `mcp.session.id`,
  `jsonrpc.request.id`, `error.type`) and reads `traceparent` from a request's `params._meta`. ServiceDefaults does not
  add that source.
- **Logging is twenty calls, all through `LoggerExtensions`** (`_logger.LogWarning(ex, "...{Id}...", id)`): message
  templates with named properties, which is good, but not source-generated. Two are risky:
  `LoggingDomainEventHandler` logs `{DomainEvent}`, the whole record's `ToString()`. `TranscriptChunkAppended` overrides
  `ToString()` to leave its text out, but `ProjectRemoteAttached` prints its `Remote`, a git remote URL, which can carry
  a username and token (`https://user:token@host/...`).
- **No exception handler middleware.** An unhandled exception is logged once by ASP.NET Core
  ("An unhandled exception has occurred while executing the request") inside the request's activity, and the server
  span gets status Error.
- **The dashboard is the dev receiver.** The AppHost runs the Aspire dashboard with its OTLP endpoint
  (`ASPIRE_DASHBOARD_OTLP_ENDPOINT_URL`, `https://localhost:21160` in the launch profile, a random port off 7443) and
  injects `OTEL_EXPORTER_OTLP_ENDPOINT` and the dashboard's API key header into the API, so the registry's telemetry
  already reaches it in development.
- **The acceptance suite runs the real API in process** (`WebApplicationFactory`, Production environment) over a real
  Postgres 18 and RustFS 1.0.5 (Testcontainers), and replaces only the GitHub sign-in leg in the test assembly.

## Owner decisions (2026-12-14, protostar-cli#252)

1. **The CLI sends telemetry whenever a valid OTLP endpoint is configured,** with no separate opt-in. No endpoint means
   nothing is sent and nothing is spent. (CLI ADR 0006 carries the details.)
2. **The registry relays OTLP from a signed-in CLI,** so containers and laptops need no direct collector access. Story
   11.10 below.
3. **The registry's telemetry goes to the homelab observability VM** (observability-vm.lan, Grafana with Tempo and Loki,
   where Alloy already ships this VM's logs). The orchestrator repairs that VM separately; no test depends on it. Tests
   use a local OTLP receiver.

## Decision

### Conventions (both programs; CLI ADR 0006 adopts this section)

**One trace per action.** The action's first span is the root: a CLI command, a hook, or an MCP tool call. Every HTTP
request carries W3C `traceparent`, and the registry continues that trace through its server span, the application
service, the database and the object store. A request with no `traceparent` (a browser, curl, a CLI with telemetry off)
starts its own trace at the registry's server span. Baggage is never set and never read.

**Sources.** One `ActivitySource` per program, a `static readonly` field, named for the assembly in dot-separated
UpperCamelCase, as the OpenTelemetry .NET guidance asks ([otel-net-trace]): `Protostar.Registry.Api` (the name
ServiceDefaults already registers) and `Protostar.Cli`. Library sources are added by name: `Npgsql`,
`Experimental.ModelContextProtocol`, and HttpClient through its instrumentation package.

**Span names and kinds.**

| Span | Name | Kind | Made by |
|---|---|---|---|
| CLI command | `protostar {command path}`, e.g. `protostar skills push`, `protostar capture` | Internal | CLI, once per process ([semconv-cli]) |
| HTTP client | `{method}` (no `url.template` is available) | Client | HttpClient instrumentation ([semconv-http]) |
| HTTP server | `{method} {http.route}`, e.g. `POST /v1/skills` | Server | ASP.NET Core instrumentation |
| MCP request | `{mcp.method.name} {gen_ai.tool.name}`, e.g. `tools/call list_skills` | Server (registry), Server (CLI stdio) | MCP SDK ([semconv-mcp]) |
| Application service | `{ServiceClass}.{Method}` without `Async`, e.g. `SkillPushService.Push` | Internal | our code, every public method an endpoint or tool calls |
| Domain event handler | `{HandlerClass}.Handle`, e.g. `IndexAppendedChunk.Handle` | Internal | our code |
| Operator command | `Command.{command}`, e.g. `Command.compact-sessions` (a fixed set of names) | Internal, a root | our code |
| Background pass | `{HostedService}.Pass`, e.g. `ReprocessingService.Pass`, `OrphanChunkBlobSweep.Pass` | Internal, a root | our code |
| Database | `db.query.summary`, else `{db.operation.name} {db.collection.name}` | Client | Npgsql ([semconv-db]) |
| Object store | `S3.{Operation}`, e.g. `S3.PutObject` | Client | our `IBlobStore` decorator ([semconv-s3]) |

Names are low-cardinality: never a resource name, id or path in a span name. Those go in attributes.

**Attributes.** Semantic conventions where they exist (HTTP, database, RPC for S3, MCP, CLI process). Our own are
`protostar.*`, declared once as constants (`ProtostarAttributes` in each program) with a doc comment that says what
the value is and why it is safe:

| Attribute | Value | Where |
|---|---|---|
| `protostar.resource.kind` | `skill`, `agent`, `memory`, `session`, `project`, `cluster`, `snapshot`, `machine`, `access-token`, `configuration`, `client-consent`, `sync-state`, `search`, `telemetry` | service spans, CLI steps |
| `protostar.resource.name` | the resource's name or relative path as the user named it (`code-review`, `notes/deploy.md`) | when one resource is acted on |
| `protostar.resource.id` | the resource's Guid | when known |
| `protostar.resource.version` | version number | pushes, reads of a version |
| `protostar.project.id` | project Guid | project-scoped actions |
| `protostar.machine.id` | machine Guid | when the caller has one |
| `protostar.owner.id` | the user's Guid | registry service spans |
| `protostar.outcome` | low-cardinality result: `ok`, `created`, `unchanged`, `refused`, `skipped`, `failed` | every service span and CLI root |
| `protostar.refusal` | the problem type's slug (`stale-base`, `name-taken`) when `outcome` is `refused` | refusals |
| `protostar.item.count`, `protostar.bytes` | counts and sizes | batches, uploads |
| `protostar.telemetry.signal` | `traces` or `logs` | the OTLP relay's spans and drop counter (11.10) |
| `protostar.telemetry.drop_reason` | `queue-full` or `upstream-refused`, `upstream-failed` | the OTLP relay's drop counter (11.10) |

**Never in an attribute, event, log property or log message:** file contents, transcript or memory text, search
query text, skill or agent bodies, configuration values, tokens of any kind, secret values, authorization headers,
git remote URLs (credentials ride in them; record the host only, `protostar.remote.host`), absolute local paths (they
carry the user's name), and exception messages from code we do not own (see Errors). The redaction rules for content
apply to telemetry too. Names, ids, versions, counts, sizes, durations and outcomes are what telemetry carries.

Three guards keep the libraries inside that rule and must stay on. ServiceDefaults replaces every query-string value
with `Redacted` on the ASP.NET Core and HttpClient spans (`url.query`, `url.full`), keeping the keys, which hides
`/v1/search?q=...`: the instrumentations' own redaction ([otel-http-redaction], [otel-aspnetcore-redaction]) covers only
a few signature keys (`sig`, `X-Amz-Signature` and the like), so on its own it recorded search text (found in 11.1).
Npgsql records parameterized query text and never parameter values, as the database conventions ask ([semconv-db]).
The MCP SDK does not record tool arguments or results, which the MCP conventions make opt-in
([semconv-mcp]). Nobody sets `OTEL_DOTNET_EXPERIMENTAL_*_DISABLE_URL_QUERY_REDACTION`, Npgsql's `Include Error Detail`,
EF Core's `EnableSensitiveDataLogging`, or the MCP SDK's opt-in content attributes.

**Status and errors.** Following "Recording errors" ([semconv-errors]):

- A span's status stays Unset unless its operation failed. A refusal is not a failure: the server answers 4xx, its
  span stays Unset (the HTTP conventions require it for server spans), and the service span records
  `protostar.outcome=refused` and `protostar.refusal`. The CLI's HTTP client span for that 4xx is Error, as the HTTP
  conventions ask of client spans; the CLI's root span is Error only when the command exits non-zero.
- A failure sets status Error and `error.type` (the exception's full type name, or a short code) on every span it
  leaves, and the status description to the message when the message is ours (below).
- The exception is recorded once, as an `exception` event (`Activity.AddException`) on the span where it was thrown or
  first caught, and once as an Error log record written at the boundary that turns it into a response (today ASP.NET
  Core's own unhandled-exception log). ASP.NET Core instrumentation's `RecordException` stays off, so it is not
  recorded twice. A failure that is retried or handled so the operation still succeeds is not recorded on that
  operation's span; it may be a Warning log.
- **Exception messages from code we do not own are not recorded.** A YamlDotNet or Npgsql message can quote the input
  it choked on. The helper that records a failure (`ProtostarTelemetry.RecordFailure(activity, exception)`) writes
  `exception.type` and `exception.stacktrace` always, and `exception.message` only when the exception's type is in a
  `Protostar.*` namespace, whose messages we write and review.
- **The same rule holds for log records** (decided in 11.3). Every exception a log line carries, ours, EF's or ASP.NET
  Core's own unhandled-exception line at the request boundary, reaches the OTLP exporter as `exception.type` and an
  `exception.stacktrace` without messages (ServiceDefaults' `ForeignExceptionLogProcessor`, which runs before the
  exporter) and the console as the same text (`RedactingConsoleLoggerProvider`), unless every exception in it is ours.
  ASP.NET Core's line is kept rather than replaced by exception handler middleware: it is the one Error record at the
  boundary, inside the request's span, so it carries the trace and span ids; only the library's message goes. The cost
  is an operator reading a 500 sees `Amazon.S3.AmazonS3Exception` and its stack, not "Access Denied"; the span's
  `error.type` and the store's own logs say the rest.

**Logs.** Through `ILogger` only, with `[LoggerMessage]` source-generated methods, message templates with PascalCase
named properties, and the exception in its dedicated parameter, as the OpenTelemetry .NET guidance asks ([otel-net-logs]).
A property is an id, name, version, count, size, duration or outcome, never an object (no `{DomainEvent}`, which
prints whatever `ToString()` prints). The OpenTelemetry logging provider correlates every record written inside an
activity with its trace and span id automatically, so a log line written in a failing service span carries that
span's ids without any code. Levels: Information for a state change an operator cares about, Warning for a handled or
retried failure, Error for a failure the operation did not survive, Debug for the rest. The console keeps logging for
`docker logs` and Alloy, switched to the JSON formatter with `TraceId` and `SpanId` (`ActivityTrackingOptions`) so a
console line can be found from a trace too.

### The registry

- **`ProtostarTelemetry`** in `Infrastructure/` holds the `ActivitySource` (`Protostar.Registry.Api`),
  `StartService<TService>([CallerMemberName] method)` which names the span `{TService}.{method minus Async}`, and
  `RecordFailure`. `ProtostarAttributes` holds the attribute names.
- **Every public method of an application service that an endpoint or tool calls starts its span first**, sets
  `protostar.resource.kind` and whatever ids and names it has, and sets `protostar.outcome` before it returns. The
  span is where the time between the server span and the database spans becomes visible, and where a failure is
  recorded. Services stay thin; the span is one `using` line and a few tags.
- **Domain event handlers and background passes** start their own spans as in the table, so indexing after a push
  shows under the push's trace (handlers run after commit, in the same request), and each reprocessing or sweep pass is
  a trace of its own.
- **Object store:** an `IBlobStore` decorator (`TracedBlobStore`) wraps `S3BlobStore` with one Client span per call:
  `rpc.system.name=aws-api` (the S3 conventions, in Development, have just renamed `rpc.system` and deprecated
  `rpc.service`), `rpc.method` (`PutObject`), `aws.s3.bucket`, `aws.s3.key` (keys are made of ids), `protostar.bytes`. A decorator adds no dependency and keeps the attributes under the rules above; the
  `OpenTelemetry.Instrumentation.AWS` plug-in for the SDK's telemetry provider is the alternative if the SDK's own
  retries need to be seen.
- **ServiceDefaults** adds the sources `Npgsql` (already added by the Aspire component; listed so it is explicit) and
  `Experimental.ModelContextProtocol`, sets `service.name=protostar-registry` and `service.version` from `ApiInfo`, and
  honours `OTEL_SDK_DISABLED`. The exporter stays off unless `OTEL_EXPORTER_OTLP_ENDPOINT` is set.
- **Where it goes:** production sets `OTEL_EXPORTER_OTLP_ENDPOINT` to the observability VM's collector
  (`docs/deploy/production.md` and the compose example gain the variables). In development the AppHost's dashboard
  already receives it. As built (#174): ServiceDefaults adds the OTLP exporter per signal and honours the
  specification's `OTEL_TRACES_EXPORTER`, `OTEL_METRICS_EXPORTER` and `OTEL_LOGS_EXPORTER` with the value `none`
  (the .NET SDK does not read them), so a deployment whose logs already reach Loki from the console sends them once,
  and one that sends to Tempo's own receiver sends traces only. The AppHost writes the dashboard's OTLP endpoint,
  protocol and API key for a CLI to a file only the user can read and prints the file's path, never the key.
- **Sampling** is the SDK default, parent-based always-on: a CLI that sends a sampled `traceparent` gets the
  registry's spans in its trace.

### Proving it: the registry's telemetry acceptance scenarios

A new feature file, `Telemetry.feature`, in the existing acceptance suite, so it runs in CI's `build-test` job with
the Postgres and RustFS containers already there.

- **Receiver:** an OpenTelemetry Collector container (`otel/opentelemetry-collector-contrib`, pinned by version) started
  once per run beside Postgres and RustFS, with an `otlp` receiver (HTTP, port 4318) and a `file` exporter writing
  OTLP JSON, one export request per line, to a directory the test reads. No batch processor, so a span is in the file
  as soon as the API exports it. The scenario's host gets `OTEL_EXPORTER_OTLP_ENDPOINT`, `OTEL_EXPORTER_OTLP_PROTOCOL=http/protobuf`
  and a short `OTEL_BSP_SCHEDULE_DELAY` through `UseSetting`, and the test calls `ForceFlush` on the host's
  `TracerProvider` and `LoggerProvider` before reading, rather than sleeping. A collector is used rather than the SDK's
  in-memory exporter because the claim includes the exporter configuration and the wire format. A test helper
  (`CollectedTelemetry`) parses the JSON into spans and log records and finds a trace by id.
- **Scenario 1, a push is one trace.** The test starts its own root activity, sends `POST /v1/skills` with that
  `traceparent` (as the CLI does), and asserts on the trace: the server span `POST /v1/skills` is a child of the test's
  span; `SkillPushService.Push` is its child with `protostar.resource.kind=skill`, `protostar.resource.name`,
  `protostar.resource.version`, `protostar.outcome=created`; at least one Npgsql Client span is under the service span
  with `db.system.name=postgresql`; every span is status Unset. A second scenario does the same for a session chunk
  append and asserts an `S3.PutObject` span under `TranscriptService.Append`.
- **Scenario 2, a failure is findable.** The scenario's host gets, through `ConfigureTestServices` in the test assembly
  only, an `IBlobStore` that throws on `PutAsync`. Appending a chunk answers 500, and the trace shows the server span
  with status Error, the service span with status Error, `error.type`, and an `exception` event, and the file holds an
  Error log record whose `traceId` and `spanId` are that trace's. A refused push (a stale base version) is the
  contrast: 409, spans Unset, `protostar.outcome=refused`, `protostar.refusal=stale-base`.
- **Scenario 3, no content leaves.** The scenario pushes a skill, a memory file and a session chunk whose bodies hold
  a canary (`canary-0b6f...`, a fresh Guid per run), searches for it, and signs in with a token; then asserts that no
  attribute value, event attribute, log body or log attribute anywhere in the run's telemetry contains the canary or
  the token. This is the mechanical "no content" check for everything the registry exports, including the libraries'.
- **Scenario 4, an MCP tool call is one trace.** The SDK client in the suite calls `list_skills` with `traceparent`
  in `_meta`; the trace holds `tools/call list_skills` with `SkillQueryService.List` under it.

As built (#173), four things differ from the plan above. **The registry runs on Kestrel** over HTTPS on a loopback
port (a self-signed certificate for the host, trusted only by the scenario's clients), not TestServer: TestServer hands
an unhandled exception to the client instead of answering 500, so the boundary's Error log record (Kestrel's) never
exists there. **The caller's span is an activity the scenario makes current**, not a hand-written header: the in-process
HttpClient instrumentation, which the host's tracer provider turns on for the whole process, replaced a hand-set
`traceparent` with its own client span's. So the chain asserted is the CLI's: the caller's span, its HTTP client span,
then the server span. The MCP scenario does the same, because the MCP SDK client also writes its own span's context into
`_meta`. **The failure is a real one**: the chunk's blob is deleted from the object store and the download fails with
`NoSuchKeyException`, so no test-only `IBlobStore` is needed and the library message that must not leave
("The specified key does not exist") is real. **The collector image is pinned by digest**, and its file is read through
Docker's archive API, because the image has no shell and no `/tmp`. A refused push and a canary in a remote URL's
password and an MCP search were added to the scenarios.

As built (#193), three more ways a library's message left the process were closed, each by the mechanism its kind
of output allows, and every Error record stays, with its trace and span ids:

- **Other libraries' own log text: reshaped.** EF Core's "An exception occurred in the database while saving changes"
  (written by `HandledFailureLogging` with EF's own text) puts the exception's `ToString()` into its message, so the log
  body carried the Npgsql message even though the record's exception was already stripped. Filtering the category
  would have lost an Error record, and lowering it would have hidden a real failure, so the text is reshaped instead:
  `ForeignExceptionMessages.Redact` swaps each library exception's `ToString()` in the text for its type-and-stack form,
  then any library message still found (and any string in the exception's `Data`, where Npgsql keeps `MessageText`)
  for its type name, ignoring messages under 8 characters. `ForeignExceptionLogProcessor` applies it to the OTLP
  record's body and string attributes, and turns an exception held as an attribute into its type and stack;
  `RedactingConsoleLoggerProvider` applies it to the console line and hands the formatter a redacted state, because the
  JSON formatter also writes the state's `ToString()` and properties. It covers any library that writes the exception
  or its message into its text alongside the exception (Polly's `Result` does too). A library line that quotes input
  without passing the exception is not covered; none is known.
- **Libraries' own `exception` span events: reshaped as recorded.** The runtime's `System.Net.Http` client spans (the
  AWS SDK's calls to the object store) and Npgsql's command spans call `Activity.AddException` themselves, which writes
  `exception.message` and a `ToString()` stack ("Name or service not known (objectstore:9000)", the database's error
  text). An event cannot be changed once it is on a span and the HttpClient instrumentation's own options do not reach
  the runtime's span, so ServiceDefaults installs one process-wide `ActivityListener` whose `ExceptionRecorder` runs
  inside every `AddException`, on every source, before the defaults are added (`ForeignExceptionSpanEvents`): a
  library exception's event gets a null `exception.message` (not exported) and the type-and-stack form as
  `exception.stacktrace`, the same shape `RecordFailure` gives our spans. It joins no sampling decision.
- **The exporter's own HttpClient lines: lowered.** Every OTLP export goes through an `IHttpClientFactory` client with
  the standard resilience handler, which at Information wrote two `System.Net.Http.HttpClient.*` lines and a `Polly`
  line per export. The shipped `appsettings.json` puts `System.Net.Http.HttpClient` and `Polly` at Warning, so a
  failed or retried call still shows; an operator can lower them again with `Logging__LogLevel__*`.
- **OpenIddict's request lines: raised, its refusals logged by us (#337).** OpenIddict's server and validation dispatchers
  log every request and response at Information with its parameters, and redact only those they know (`code`,
  `refresh_token`, `client_secret`, `access_token` and a few more): a token request's PKCE `code_verifier` went out in
  clear. Redacting it in the pipeline would mean naming every parameter that is a credential or a proof, now and in
  each OpenIddict release, inside a structured `Request` object whose `ToString()` OpenIddict owns, and it would still
  ship each request's other parameters for no reader. So the shipped `appsettings.json` puts `OpenIddict.Server` and
  `OpenIddict.Validation` at Warning, which drops the lines whole. OpenIddict logs a refusal (an `invalid_grant` for a
  redeemed or expired refresh token, the evidence of a sign-out) at Information only, so `OpenIddictRefusals` writes
  one Information line of our own for every error response the server or validation answers: the endpoint, the client
  id, the grant type, and the error with its description and URI, which are the server's own text. Never a
  parameter's value. A scenario signs in with a canary as the `code_verifier`, refreshes with a canary as the refresh
  token, and asserts the refusal's line is in that trace and the canary in no exported value or console line.
- **EF's command lines: raised (#344).** EF logs one `Executed DbCommand` line at Information for every query, with its
  SQL: about 48,000 lines in a 90-minute backup, nearly all of the registry's log volume, each paid for at ingest and
  burying the warnings. The shipped `appsettings.json` puts `Microsoft.EntityFrameworkCore.Database.Command` at Warning,
  so a failed command still shows (`HandledFailureLogging` writes it at Error). EF has no slow-command event, so slow
  queries are read from the Npgsql spans instead. The push scenario asserts its trace has no Information line of that
  category on the console, and the refused-save scenario that the failed command's Error line is there.

Two scenarios prove it: an EF save that Postgres refuses with a fresh canary as its error (a trigger), and an append
whose object store host does not resolve. Each asserts the failure is an Error trace with Kestrel's boundary Error
record carrying the server span's ids, that the message is in no exported value, and that the console (read from the
real console logger's output, `Support/CapturedConsole`) has the Error line with the trace id and not the message; the
first also asserts no exporter line at Information. The scenario's own setup SQL holds the canary, so it runs inside
`SuppressInstrumentationScope`: the host's tracer provider listens to Npgsql in the whole test process.

The cross-program end-to-end test (a real CLI binary against a real registry) is CLI ADR 0006's, because the trace
starts there.

### Codification

- **AGENTS.md** gains a "Telemetry" section (in this PR) stating the rules above in short form: a span per service
  method named `{Service}.{Method}`; attributes from `ProtostarAttributes` only; never content; refusals are not
  errors; `RecordFailure` for exceptions; `[LoggerMessage]` only.
- **Mechanical checks** (story 11.1 and 11.3), all in `Protostar.Registry.Tests/Architecture`, reusing the IL reader
  `EndpointArchitectureTests` already has:
  - `TelemetryArchitectureTests.Every_service_method_an_endpoint_or_tool_calls_starts_a_span`: for each method of an
    `*Service` class that an endpoint or tool class's IL calls, its IL (or its async state machine's) calls
    `ProtostarTelemetry.StartService`. Fails naming the method.
  - `Every_attribute_key_is_declared`: every `Activity.SetTag`/`AddTag` call in the API's IL takes its key from a
    `ldsfld`/`ldstr` that is a `ProtostarAttributes` constant or a semantic-convention name on a short allowlist.
  - `No_log_call_bypasses_the_source_generator`: no method in the API calls `LoggerExtensions.Log*`.
  - The canary scenario above is the check that no value leaks, whoever wrote the code.

## Decomposition

Stories filed with this record, as sub-issues of protostar-cli#252. "Depends on" is the order they must land.
Each issue carries its own "Watch out for" list.

| Story | Issue | What | Depends on |
|---|---|---|---|
| 11.1 | #170 | Registry spans: `ProtostarTelemetry`, `ProtostarAttributes`, a span in every service method endpoints and tools call, handler and background spans, MCP source, resource attributes, the span and attribute architecture tests | nothing |
| 11.2 | #171 | Object store spans: `TracedBlobStore` | 11.1 |
| 11.3 | #172 | Structured logs: `[LoggerMessage]` everywhere, the domain event log without `{DomainEvent}`, `RecordFailure`'s message rule, JSON console with trace ids, the log architecture test | 11.1 |
| 11.4 | #173 | `Telemetry.feature`: collector container, `CollectedTelemetry`, the four scenarios | 11.1, 11.2, 11.3 |
| 11.5 | #174 | Where it goes: production and compose variables for the observability VM, the AppHost printing how to point a CLI at the dashboard | 11.1 |
| 11.6 | protostar-cli#263 | CLI telemetry core: endpoint detection, nothing loaded when off, the command root span, HttpClient propagation, OTLP logs, one flush deadline, CLI architecture tests | nothing |
| 11.7 | protostar-cli#264 | Hooks, detached pushes and the stdio MCP server: capture spans, `TRACEPARENT` to the child, MCP spans | 11.6 |
| 11.8 | protostar-cli#265 | `protostar telemetry`: show and set the endpoint, so hooks have it without a shell's variables | 11.6 |
| 11.9 | protostar-cli#266 | The cross-program end-to-end test: CLI binary, registry image, collector | 11.4, 11.7 |
| 11.10 | #175 | The OTLP relay: the registry accepts OTLP from a signed-in caller and forwards it | 11.1 |
| 11.11 | protostar-cli#267 | The CLI sends through the relay when told to (`protostar telemetry endpoint registry`) | 11.8, 11.10 |
| 11.12 | protostar-cli#268 | The hook cost check in CI | 11.6 |

## Open questions (new, for the owner)

4. **Should a signed-in CLI use the relay without being told to,** whenever the registry offers it? Recommend no (CLI
   ADR 0006): the relay is an endpoint the user configures, which keeps answer 1's rule.
5. **Does the relay accept telemetry from every signed-in user, or only the owner's?** A self-hosted registry with
   other users would forward their names and ids into the operator's backend. Recommend every signed-in user, with the
   relay stamping `protostar.owner.id` on each resource so the operator can tell them apart, a size limit per request
   and a rate limit per token, and a sentence in the self-hosting docs saying so. Read-only tokens may send.
   Built as recommended in 11.10 (registry#175): every signed-in user, the restriction one expression
   (`TelemetryRelayService.MaySend`). The relay stamps the caller by rewriting the request's `Resource` at the protobuf
   wire level (and in the JSON form), not by forwarding the bytes unmodified with the caller in a header for the collector
   to map: a header needs every operator's collector configured to map it, and one that is not would trust whatever the
   client put in its resource. The rewrite reads three levels (`ResourceSpans`/`ResourceLogs`, `Resource`, its attribute
   keys) and copies every other byte, so it needs no vendored `.proto` files and passes fields it does not know through.

## Consequences

- **Every registry request costs a few more spans.** One service span per request, a handler span per domain event,
  one span per object store call. With no endpoint configured the SDK has no exporter and the cost is the in-process
  span objects; with one, the batch exporter sends in the background.
- **The telemetry backend holds names and ids.** Skill names, memory paths, project and machine ids and user ids reach
  the collector. With the relay, other users' CLIs add theirs. That is the same information the registry's database
  holds, and none of the content.
- **A new rule for every new service method and every log line,** enforced by tests. An agent adding a service method
  an endpoint calls without a span gets a failing build that names it.
- **The acceptance suite starts a fourth container** (the collector) per run, a few seconds.
- **The redaction defaults are now load-bearing.** Turning off query redaction or enabling sensitive data logging
  leaks content; the canary scenario fails if anyone does.

## Options considered

- **Exception events only, or logs only.** The latest error guidance prefers logs ([semconv-errors]); trace viewers
  still show an exception event on the span best. The owner asked for both a span you can see the error on and a log
  line carrying the trace id, so both, once each.
- **Wrap every service in a proxy instead of a line per method.** Services are concrete classes resolved by type;
  `DispatchProxy` needs interfaces, and a source generator is more machinery than one `using` per method. The
  architecture test gives the same guarantee.
- **The SDK's in-memory exporter in the acceptance suite.** Faster and no container, but it does not exercise the OTLP
  exporter, its configuration or the wire format, which is where a deployment breaks. Kept as an option for unit tests
  of `ProtostarTelemetry` itself.
- **An in-process OTLP receiver in the test.** No container, but the .NET OTLP exporter sends protobuf only, so the test
  would vendor the OTLP `.proto` files and generate code. The collector is one pinned image and reads the same.
- **The Aspire dashboard as the test receiver.** It is the dev receiver and has a query API (`aspire otel traces
  --dashboard-url`), but it keeps telemetry in memory behind an API key and its API is shaped for people. The collector's
  file is the plain OTLP format and nothing else.
- **`OpenTelemetry.Instrumentation.EntityFrameworkCore`.** Npgsql's spans already carry the SQL and timing; EF's would
  add a second span per command. Not now.

## References

- [otel-net-trace] OpenTelemetry .NET, "Tracing: best practices": https://github.com/open-telemetry/opentelemetry-dotnet/blob/main/docs/trace/README.md
- [otel-net-logs] OpenTelemetry .NET, "Logging: best practices": https://github.com/open-telemetry/opentelemetry-dotnet/blob/main/docs/logs/README.md
- [semconv-cli] Semantic conventions for CLI programs: https://opentelemetry.io/docs/specs/semconv/cli/cli-spans/
- [semconv-http] Semantic conventions for HTTP spans: https://opentelemetry.io/docs/specs/semconv/http/http-spans/
- [semconv-db] Semantic conventions for database client spans: https://opentelemetry.io/docs/specs/semconv/database/database-spans/
- [semconv-s3] Semantic conventions for AWS S3 (object stores): https://opentelemetry.io/docs/specs/semconv/object-stores/s3/
- [semconv-mcp] Semantic conventions for MCP: https://github.com/open-telemetry/semantic-conventions-genai/blob/main/docs/gen-ai/mcp.md
- [semconv-errors] Recording errors: https://opentelemetry.io/docs/specs/semconv/general/recording-errors/
- [otel-http-redaction] HttpClient instrumentation README (query redaction): https://github.com/open-telemetry/opentelemetry-dotnet-contrib/blob/main/src/OpenTelemetry.Instrumentation.Http/README.md
- [otel-aspnetcore-redaction] ASP.NET Core instrumentation README (query redaction, `RecordException`): https://github.com/open-telemetry/opentelemetry-dotnet-contrib/blob/main/src/OpenTelemetry.Instrumentation.AspNetCore/README.md
- [otel-otlp] OTLP exporter README (variables, defaults): https://github.com/open-telemetry/opentelemetry-dotnet/blob/main/src/OpenTelemetry.Exporter.OpenTelemetryProtocol/README.md
