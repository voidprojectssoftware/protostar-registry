# AGENTS.md

Guidance for AI coding agents working in protostar-registry. This is the canonical, tool-agnostic source
of conventions, read by Codex, Cursor, Copilot, Gemini CLI, and others. Claude Code reads it through a
one-line `CLAUDE.md` that imports this file. Human-facing onboarding lives in `README.md`.

## Project

protostar-registry is the registry side of protostar: the service identified users sync their skills to,
and that the refinement loop runs against. It is an ASP.NET Core minimal API (.NET 10) backed by Postgres
via EF Core, with OpenIddict (federated to GitHub) as its OAuth2/OIDC server, orchestrated locally by .NET
Aspire.

- `src/Protostar.Registry.Api/` — the API.
- `src/Protostar.Registry.AppHost/` — Aspire orchestrator (Postgres + the API, and the documentation site when a protostar-docs checkout is beside this one).
- `src/Protostar.Registry.ServiceDefaults/` — shared Aspire OTel / health / resilience defaults.
- `test/Protostar.Registry.Tests/` — unit tests asserting domain behavior in isolation (value objects, policies, aggregate behavior); no host, no database.
- `test/Protostar.Registry.Acceptance/` — BDD acceptance scenarios (Reqnroll) against the real API over a real Postgres and object store in Docker.

## Build and test

```bash
dotnet build protostar-registry.sln                                  # build everything
dotnet test test/Protostar.Registry.Tests                            # unit tests
dotnet test test/Protostar.Registry.Acceptance                       # acceptance scenarios (needs Docker)
dotnet test                                                          # both, as CI's build-test job runs them
```

The unit tests are fast and isolated: they assert the domain model's behavior directly (value objects,
policies, aggregate behavior) with no web host, no `WebApplicationFactory`, and no database. They are
authored contract-first, derived from each type's documented contract rather than its implementation.

The acceptance scenarios are end to end and user-focused: each `.feature` file in
`test/Protostar.Registry.Acceptance/Features/` states a claim about the registry in the user's words, and its
steps drive the real API over HTTP. Put a claim there when it is only true of the whole stack: owner
scoping, races, migrations, the search SQL, anything that depends on Postgres or the object store. Put it in
the unit tests when the domain model alone decides it. How the suite runs:

- One Postgres 18 and one RustFS 1.0.5 container per test run (Testcontainers; the images the AppHost and the
  production compose file use), labelled `dev.protostar.registry-acceptance` and removed at the end, or by
  Testcontainers' Ryuk reaper if the run dies.
- Every scenario gets its own empty database and bucket, and its own in-process API host
  (`WebApplicationFactory`), so scenarios are independent and run in any order.
- `PROTOSTAR_ACCEPTANCE_OBJECT_STORE=filesystem` runs the registry on the filesystem object store instead, a temporary
  folder per scenario (`Support/ScenarioObjectStore.cs`). CI runs the features tagged `@object-store` that way too
  (job `filesystem-features`), and the filesystem contract class on Windows (`filesystem-contract-windows`). Tag a
  feature `@object-store` when it puts, reads, lists or deletes blobs.
- `PROTOSTAR_ACCEPTANCE_SIGN_IN_KEY=on` gives every registry in the run a sign-in key, unless a scenario sets its own. CI runs the features
  tagged `@sign-in-key` that way (job `sign-in-key-features`): with the key, a request opens no database connection without proof (ADR 0017
  section 8), so a sign-in path that forgets to establish it fails there. Tag a feature `@sign-in-key` when it signs in through a browser,
  a passkey, a recovery code or a client's token, and does not assert what the key changes (token formats, for one).
- The host runs as `Production`: token certificates from PFX files (generated for the run), migrations at
  startup, no Development sign-in. Users sign in through the CLI's real OAuth flow (`/connect/authorize` with
  PKCE, then `/connect/token`); only the GitHub leg is replaced, by a test-only endpoint that exists in the
  test assembly alone (`Support/AcceptanceSignIn.cs`). Never add a test sign-in path to the API.
- No sleeps: wait on the thing itself (container health, a response). The registry indexes search and applies
  migrations before it answers, so a scenario can assert straight after the request.

EF Core migrations:

```bash
dotnet tool restore
dotnet ef migrations add <Name> --project src/Protostar.Registry.Api --startup-project src/Protostar.Registry.Api
```

A change to the model needs its migration in the same PR: CI runs `dotnet ef migrations has-pending-model-changes`
(dotnet-ef pinned in `.config/dotnet-tools.json`; `dotnet tool restore` installs it) and fails when they disagree, then
upgrades a database the latest release made to this build (`scripts/upgrade-test.sh`).

Never edit, squash or remove a migration that has shipped in a release. Any release must upgrade straight to the
latest, with no intermediate versions to install first; a migration changed after it shipped would differ from what
existing databases ran. If that ever has to change, it needs an ADR, and `scripts/registry.sh` must enforce the upgrade
path. CI refuses a branch that changes one (`scripts/check-shipped-migrations.sh`; run it locally before pushing).
The one kind of edit it lets through is pinned there file by file: an edit that changes nothing a database did when it
ran the migration, such as the `;` closing a `Sql()` statement that `migrate --script` needs (registry#327).
Close every statement in a `Sql()` call with `;`: the idempotent script wraps each migration's SQL in a `DO` block, and
Migrations.feature applies that script with psql.

A migration that moves where blob references are kept needs two releases, because instances of the release before it keep
running, sweeping and compacting until the deploy replaces them. `OrphanChunkBlobSweep` and `TranscriptCompactor` stop when
they see a migration their build does not know (`BlobDeletionGuard`, registry#273), but they can be in the middle of deleting
when it commits. So:

- The release that adds the new place keeps `TranscriptChunks.BlobKey` filled with every blob a chunk uses. Only the
  release after it may stop filling it or drop it.
- Its migration takes `LOCK TABLE "TranscriptChunks" IN SHARE ROW EXCLUSIVE MODE` before it copies the keys, so it waits for
  a compaction that is saving, and a compaction that starts saving later sees the migration and stops.

`dotnet ef migrations remove` connects to the database to check whether a migration was applied; for an
unapplied migration, delete its two files and `git checkout` the `RegistryDbContextModelSnapshot.cs`
instead, then re-add.

## Architecture: this API is Domain-Driven

Think about everything in this API in terms of DDD. The model carries the behavior; services and
endpoints stay thin.

The code is organized **by feature** (vertical slices), not by technical layer, in a single project. A
feature folder holds everything for that feature: its domain model, application service, endpoints, DTOs,
and EF configuration. This was a deliberate choice over the separate-project Clean Architecture template:
for a small, early codebase the only thing separate projects add over folders is compiler-enforced
dependency direction, which is not worth the ceremony yet. If that enforcement is wanted later, add an
architecture test (e.g. NetArchTest) rather than splitting projects; split into projects only when a second
bounded context or a larger team makes it pay off.

```
src/Protostar.Registry.Api/
  Common/          # shared kernel: AggregateRoot, IDomainEvent
  Skills/          # the Skills feature: aggregate + value objects + policy + events + service + endpoints + EF config
  Clusters/        # named groups of skills, agents and projects, which do not know about it (ADR 0005)
  Identity/        # the Identity feature: User, auth/OIDC endpoints, EF config
  Mcp/             # the MCP face at /mcp (ADR 0007): hosting, read-only classification, the tool result envelope
  Infrastructure/  # cross-cutting persistence: RegistryDbContext (unit of work) + Migrations
```

Each feature folder maps to its own namespace (`Protostar.Registry.Api.Skills`, `.Identity`, `.Common`,
`.Infrastructure`).

Inside a feature, group files by DDD role so the model is easy to navigate. These subfolders are for
navigation only: **everything in a feature keeps the single feature namespace** (e.g. all of `Skills/`
is `Protostar.Registry.Api.Skills`, regardless of subfolder), so there is no intra-feature `using`
churn. The Skills feature is the reference layout:

```
Skills/
  Domain/                         # the aggregate (root + entities), domain services, behavior results
    ValueObjects/                 # RelativePath, Sha256Hash, SkillManifest, ...
    Policies/                     # SkillCreatorPolicy, SkillSizePolicy
    Events/                       # SkillVersionPushed
    Exceptions/                   # domain exceptions
  Application/                    # application service, endpoints, request/response DTOs, result types
  Infrastructure/                 # this feature's EF IEntityTypeConfiguration
```

### DDD conventions

- **Behavior lives on aggregates, not in services.** No anemic models. Entities expose intent-revealing
  methods (e.g. `Skill.PushVersion(...)`); they do not expose open `set` accessors for callers to mutate.
- **Encapsulate state.** Entities use private setters and are created through factory methods
  (`Skill.Create`, `SkillVersion.Create`) or constructors that enforce invariants, so an invalid instance
  cannot be represented. Child entities inside an aggregate carry the foreign key but no back-reference
  navigation; the aggregate root is the only entry point.
- **Aggregate = consistency boundary.** Load it, mutate it through behavior, save it as a unit. Reach other
  aggregates by id, not by navigation.
- **Invariants live in the domain and are enforced at the write boundary.** Express a rule as an aggregate
  method or a domain policy (e.g. `SkillCreatorPolicy`). For a violation that should not happen through the
  normal path, throw a domain exception (e.g. `SkillCreatorViolationException`); the application service
  catches it and translates to a transport result.
- **Value objects over primitive obsession.** Wrap concepts that carry rules or formatting in immutable
  value objects (`RelativePath`, `Sha256Hash`) that validate on construction. Expose a `FromTrusted`
  factory only for the persistence layer to rehydrate already-validated data.
- **Domain events for cross-cutting reactions.** Aggregates raise events (`SkillVersionPushed`) via
  `AggregateRoot`; an application service persists with `SaveChangesAndDispatchAsync`, which dispatches them
  *after commit* (so handlers see persisted facts) to `IDomainEventHandler<T>` implementations resolved from
  DI. React to an event by registering a handler, not by editing the write path. A `LoggingDomainEventHandler`
  is the current placeholder consumer. (Dispatch lives at the call site, not an overridden `SaveChangesAsync`,
  because Aspire pools the context and a pooled context cannot take a scoped dispatcher.)
- **Application services are thin.** They build domain inputs, load or create the aggregate, call its
  behavior, own the transaction, and map the outcome to a result type. They hold no business rules.
- **EF mapping lives with the model.** Each entity gets an `IEntityTypeConfiguration<T>` co-located with it
  in its feature folder (e.g. `SkillConfiguration`, `UserConfiguration`); `RegistryDbContext` only applies
  them via `ApplyConfigurationsFromAssembly`. Value-object columns are mapped with `HasConversion` there.
- **Endpoints are thin.** An endpoint maps the request to a service call and shapes the response; it
  contains no logic. HTTP is one face of the registry and MCP tools are the next (ADR 0007), so every rule, including
  reading and refusing a malformed argument, sits in the application service where both get it. A handler builds a
  `RegistryCaller` with `RegistryCaller.From(user)` and passes it to the service; services take the caller, never a
  claim. `EndpointArchitectureTests` fails when an endpoint class calls a domain type's behavior, reaches
  `RegistryDbContext`, or reads claims itself.
- **A page in the browser goes through `BrowserPage`.** It gives every page one frame, one Content-Security-Policy and one
  style file (`Identity/Assets/pages.css`). The policy refuses anything inline, so a style goes in that file and a script goes
  in `pages.js` beside it. Encode every value with `BrowserPage.H`, add the page to `SignInPages.feature`, and look at it in a browser
  at phone width, in light and dark, and without JavaScript (ADR 0017 section 9).
- **A read endpoint is marked.** An endpoint that changes nothing calls `.AllowReadOnlyTokens()`; one without the mark
  refuses read-only access tokens (ADR 0006). Decide by what it does, not by its HTTP method, and add it to the table
  in `AccessTokens.feature`, which fails until every mapped endpoint is classified.
- **A tool is thin.** An MCP tool (`Application/<Feature>Tools.cs`, served at `/mcp` by the `Mcp/` module) is an endpoint
  for agents: it maps its arguments to a service call and shapes the result in `ToolResult`'s envelope (at most 80,000
  characters, a refusal as `isError` with the registry's problem type). It builds its caller with `McpEndpoint.Caller`.
  A rule in a tool is a defect, as in an endpoint, and `EndpointArchitectureTests` checks tool classes the same way.
- **A tool is classified.** A tool that changes nothing says so with the SDK's own mark,
  `[McpServerTool(ReadOnly = true)]`, which clients also see as `readOnlyHint`; a tool without it is a write, and a
  read-only token is refused it (`ReadOnlyTokens`). A delete is also marked `Destructive = true` (`destructiveHint`) and
  every other tool `Destructive = false`; it deletes one item, only when its `confirm` argument names it in full
  (`DeleteConfirmation`), and has a read-only `preview_delete_*` whose facts come from the same service as the HTTP
  `delete-preview` (ADR 0007). Decide by what it does, and add it to the table in `McpEndpoint.feature`, which fails
  until every served tool is classified.
- **Ubiquitous language.** Use the domain's words in code (push, skill, version, creator). "Creator" is
  provenance, not an ownership or permissions grant.

## Telemetry

Every action is one trace, from the CLI through the registry (ADR 0011, epic protostar-cli#252). The rules:

- **A span per service method.** Every public method of an application service that an endpoint or tool calls starts
  with `using var activity = ProtostarTelemetry.StartService<TheService>();`, which names the span
  `{Service}.{Method}` without `Async`. It sets `protostar.resource.kind` and the ids and names it has, and
  `protostar.outcome` before it returns. Domain event handlers (`{Handler}.Handle`) and background passes
  (`{Service}.Pass`) start their own. An operator command runs through `OperatorCommand.RunAsync` in `Program.cs`, which
  starts its root span and exports before the process ends. Never put a name, id or path in a span name; those are attributes.
- **Attributes come from `ProtostarAttributes` or a semantic convention.** Names, ids, versions, counts, sizes,
  durations and outcomes only. Never file contents, transcript, memory or search text, skill or agent bodies,
  configuration values, tokens, secrets, authorization headers, git remote URLs (record `protostar.remote.host`), or
  absolute local paths.
- **A refusal is not an error.** A 4xx answer leaves the span status Unset and records `protostar.outcome=refused` and
  `protostar.refusal`. A failure sets status Error through `ProtostarTelemetry.RecordFailure(activity, exception)`,
  which records the exception once and its message only when the type is ours (a library's message can quote input).
- **Logs go through `[LoggerMessage]` methods** in the feature's `*Log` class (`SessionsLog`, `SearchLog`, `IdentityLog`,
  `InfrastructureLog`), with PascalCase named properties that are ids, names, counts or outcomes, and the exception in
  its own parameter. Never log an object (`{DomainEvent}`), whose `ToString()` decides what leaks; the domain event log
  writes the event's type and Guids only. Trace and span ids are attached automatically inside a span; do not add them
  by hand. A library exception reaches no log without its message: ServiceDefaults strips it from OTLP records
  (`ForeignExceptionLogProcessor`) and console lines (`RedactingConsoleLoggerProvider`), ASP.NET Core's own
  unhandled-exception line included, and from a library's text around the exception too (EF's save-failed message
  holds the exception's `ToString()`; `ForeignExceptionMessages.Redact`). A library's own `exception` span event
  (HttpClient's, Npgsql's) loses the message as it is recorded (`ForeignExceptionSpanEvents`). Outside Development the
  console writes JSON lines with `TraceId` and `SpanId`. `System.Net.Http.HttpClient` and `Polly` ship at Warning in
  `appsettings.json`, so the OTLP exporter's own requests do not log each export. `OpenIddict.Server` and
  `OpenIddict.Validation` ship at Warning too, because they log each request with its parameters (a PKCE
  `code_verifier` in clear, #337); `OpenIddictRefusals` logs each refusal they answer, without the parameters; and
  `Microsoft.EntityFrameworkCore.Database.Command` ships at Warning, because EF logs every executed query at
  Information (#344), while a failed command still logs at Error.
- **The object store is reached through `IBlobStore` only,** which resolves to `TracedBlobStore` over the adapter
  `ObjectStore:Provider` names, `S3BlobStore` or `FileSystemBlobStore` (`AddObjectStore`, ADR 0013): one span per call,
  for S3 a Client span `S3.{Operation}` with `aws.s3.bucket` and `aws.s3.key`, for the filesystem an Internal span
  `FileSystem.{Operation}` with `protostar.blob.key`, each with `protostar.bytes` or `protostar.item.count`. Keys are
  recorded because they are made of ids; a key that ever includes a name a user typed must stop being recorded. A new
  adapter runs the contract suite (`test/Protostar.Registry.Acceptance/ObjectStore/BlobStoreContract.cs`).
- **Every path that uses the object store checks whose it is first,** with `ObjectStoreOwnership.CheckAsync` (ADR 0016): serving
  and each operator command. Background work that deletes blobs also asks `BlobDeletionGuard` just before it deletes.
- **Leave the redaction alone:** ServiceDefaults replaces every query value on server and client spans with `Redacted`
  (`Extensions.RedactQuery`; the instrumentations redact only signature keys). No
  `OTEL_DOTNET_EXPERIMENTAL_*_DISABLE_URL_QUERY_REDACTION`, no `EnableSensitiveDataLogging`, no Npgsql
  `Include Error Detail`, no MCP opt-in content attributes.
- **Checks** (they land with stories 11.1 to 11.4): `TelemetryArchitectureTests` fails on a service method an endpoint
  or tool calls without a span (a method that delegates to another starts its own), a domain event handler or
  background pass without one, an attribute key that is not a `ProtostarAttributes` constant, a
  `LoggerExtensions.Log*` call (11.3), or object store code outside `TracedBlobStore` (an AWS SDK call outside
  `S3BlobStore`, any other code reaching an adapter, a `TracedBlobStore` method without a span) (11.2).
  `Telemetry.feature` (11.4) runs the API on Kestrel exporting to a real OpenTelemetry Collector container (pinned by
  digest, `Support/TelemetryCollector`) and reads its OTLP JSON back (`Support/CollectedTelemetry`): it fails when a
  request's span tree loses a level, a failure is not Error with an `exception` event and an Error log in the same
  trace, a library's message is exported, or any exported value holds a canary or a token (a token request's
  `code_verifier` among them). A new scenario selects by its own trace id (several hosts share the collector and the
  process's listeners), and waits with `CollectedTelemetry.WaitForAsync`, never a sleep.

## API capabilities

`GET /v1/meta` lists `capabilities`: stable kebab-case names for the features added within API v1, defined in
`src/Protostar.Registry.Api/ApiCapabilities.cs` and listed in `docs/reference/capabilities.md`. The rule:

- **A name is added in the same PR that ships its feature.** A feature a client could branch on (a new endpoint,
  a new request field, a new refusal it should handle) gets a name; a fix to an existing feature does not.
- **A name is never removed or renamed within v1.** Removing a feature is a breaking change and a new API major.
- Adding one means: the `const` with a doc comment saying what a client may rely on, `ApiCapabilities.All`, the
  table in `docs/reference/capabilities.md`, both tables in `Capabilities.feature`, and a check that uses the feature in
  `CapabilitySteps`.

## C# conventions

- **No em dashes** in any output: code, comments, commit messages, docs. Restructure the sentence instead.
- **Constructors.** Primary constructors are for records (positional) and small lightweight types (DTOs,
  simple wrappers, exceptions). Logic-bearing classes use an explicit `private readonly` field plus a
  constructor, so injected dependencies are `readonly` and there is a place for guard clauses.
- **XML doc comments.** `<summary>` is one short sentence on *what* a thing is; rationale and design intent
  go in `<remarks>`. Document the non-obvious (units, nullability meaning, side effects, ordering), not the
  signature.

## Process

Work arrives as GitHub issues (board: voidprojectssoftware project #1, "Protostar"). Before working one,
read `docs/process/working-an-issue.md` (branches, commits, PRs, and who merges) and
`docs/process/review.md` (what "done" means: three lenses).

Agents never merge. PRs land only through `node scripts/merge-pr.mjs <n>`, which refuses unless the
required checks are green on an up-to-date branch.

Enforcement layers (`node scripts/check-setup.mjs` reports them):

- `scripts/merge-pr.mjs`: the sanctioned merge, refuses red or stale checks.
- `scripts/guard-merge.mjs`: PreToolUse hook in `.claude/settings.json`, denies raw merges and pushes to
  `main` in sessions that loaded it.
- `scripts/check-main-provenance.mjs`: run by `.github/workflows/provenance.yml` on every push to `main`,
  fails when something landed outside the above.
