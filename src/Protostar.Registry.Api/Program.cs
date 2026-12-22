using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Console;
using Microsoft.Extensions.Options;
using OpenIddict.Abstractions;
using Protostar.Registry.Api;
using Protostar.Registry.Api.Agents;
using Protostar.Registry.Api.Configurations;
using Protostar.Registry.Api.Clusters;
using Protostar.Registry.Api.Common;
using Protostar.Registry.Api.Identity;
using Protostar.Registry.Api.Infrastructure;
using Protostar.Registry.Api.Mcp;
using Protostar.Registry.Api.Memory;
using Protostar.Registry.Api.Projects;
using Protostar.Registry.Api.Search;
using Protostar.Registry.Api.Sessions;
using Protostar.Registry.Api.Skills;
using Protostar.Registry.Api.Sync;
using Protostar.Registry.Api.Telemetry;
using Scalar.AspNetCore;
using static OpenIddict.Abstractions.OpenIddictConstants;

var builder = WebApplication.CreateBuilder(args);

builder.AddServiceDefaults(ApiInfo.Version);

// The secret the front door adds to every request, if the registry has one. Read before anything is built, so a value that
// could not work stops the host here instead of leaving the registry open.
var originSecret = OriginSecret.From(builder.Configuration);

// Database:Migrate: apply (default), validate or off. Read once here; a value it does not take is logged and stops the
// host right after it is built, before the operator commands or the schema step.
var migrationModeRead = SchemaMigration.TryReadMode(builder.Configuration, out var migrationMode, out var migrationModeError);

// Startup:Checks: whether the checks before serving (the schema, the object store's owner) run now, the default, or wait for the first use
// of what they protect, so that a cold start on AWS Lambda opens no database connection (StartupGate). Only for serving: an operator command
// always checks for itself. A command missing from this list would be gated too, never unchecked.
var command = args is
    ["migrate" or "sweep-orphan-blobs" or "reparse-sessions" or "reindex-search" or "compact-sessions"
        or ObjectStoreOwnership.AdoptCommand or ObjectStoreOwnership.AdoptFolderCommand
        or AccountCommands.CreateInvite or AccountCommands.MakeAdmin or AccountCommands.CreateRecoveryLink
        or TokenKeysFolder.MakeCommand or CertificateFingerprint.Command, ..] ? args[0] : null;
var checksOnFirstUse = StartupGate.ChecksOnFirstUse(builder.Configuration) && command is null;
if (command is not null)
    OperatorCommand.ExportWithoutRetries(builder.Services);

// `migrate --script` writes SQL to stdout and `create-invite` and `create-recovery-link` a link and `certificate-fingerprint` a fingerprint, so these commands keep every log line on stderr.
if (args is ["migrate" or AccountCommands.CreateInvite or AccountCommands.MakeAdmin or AccountCommands.CreateRecoveryLink or CertificateFingerprint.Command, ..])
    builder.Services.Configure<ConsoleLoggerOptions>(options => options.LogToStandardErrorThreshold = LogLevel.Trace);

// A person reads what these print, a line or two, so EF Core's line for every statement stays out of their way.
if (args is [AccountCommands.CreateInvite or AccountCommands.MakeAdmin or AccountCommands.CreateRecoveryLink or CertificateFingerprint.Command, ..])
    builder.Logging.AddFilter("Microsoft.EntityFrameworkCore", LogLevel.Warning);

// Postgres + EF Core. Aspire injects the "registrydb" connection string. UseOpenIddict() adds
// OpenIddict's tables (applications, authorizations, scopes, tokens) to the same context.
// LogHandledFailuresAtDebug keeps failures EF and the services recover from (insert races, the migrations
// history probe on an empty database) out of the Error log.
builder.AddNpgsqlDbContext<RegistryDbContext>(
    "registrydb",
    configureDbContextOptions: options => options.UseOpenIddict().LogHandledFailuresAtDebug());

// Token signing and encryption keys. Loaded before anything else is built so a production host without them
// stops here with a message naming the settings, instead of failing on the first token request. With OpenIddict:KeysFolder the
// registry makes them on its first start (TokenKeysFolder, ADR 0019).
var tokenCertificates = TokenCertificates.Load(builder.Configuration, builder.Environment, giveUpLostKeys: command is TokenKeysFolder.MakeCommand);

// OpenIddict: the registry's own OAuth2/OIDC authorization server. It owns the User records and
// mints the tokens the CLI stores; the login step is federated to GitHub below.
builder.Services.AddOpenIddict()
    .AddCore(options => options
        .UseEntityFrameworkCore()
        .UseDbContext<RegistryDbContext>())
    .AddServer(options =>
    {
        options.SetAuthorizationEndpointUris("connect/authorize")
            .SetTokenEndpointUris("connect/token")
            .SetUserInfoEndpointUris("connect/userinfo")
            .SetEndSessionEndpointUris("connect/logout")
            // OpenID Connect discovery, and RFC 8414's path too: MCP clients look there first (MCP authorization, 2026-07-28).
            .SetConfigurationEndpointUris(".well-known/openid-configuration", ".well-known/oauth-authorization-server");

        options.AllowAuthorizationCodeFlow()
            .AllowRefreshTokenFlow()
            .RequireProofKeyForCodeExchange();

        // PKCE with S256 only (#151): plain sends the verifier's value as the challenge, so it protects nothing against anyone who
        // sees the authorization request. MCP's authorization specification requires S256. Every client is public, so the only
        // client authentication method is none.
        options.Configure(server =>
        {
            server.CodeChallengeMethods.Remove(CodeChallengeMethods.Plain);
            server.ClientAuthenticationMethods.Clear();
            server.ClientAuthenticationMethods.Add(ClientAuthenticationMethods.None);
        });

        // Clients the registry did not seed sign in by their metadata document URL, then ask the user on the consent page (#135).
        options.AddEventHandler(ClientMetadataDocumentClients.Descriptor)
            .AddEventHandler(ClientMetadataDocumentDiscovery.Descriptor);

        options.RegisterScopes(Scopes.OpenId, Scopes.Profile, Scopes.Email, RegistryAuthorization.FullScope, RegistryAuthorization.ReadScope,
            RegistryAuthorization.AdminScope);

        // The one resource (RFC 8707) a token can be issued for is the MCP endpoint, whose identifier is the registry's own origin
        // and so is only known per request. AuthEndpoints checks the resource against it instead of a list fixed at startup.
        options.DisableResourceValidation()
            .IgnoreResourcePermissions();

        // Configured PFX files in production (they outlive the container, so tokens survive restarts); the
        // per-machine development certificates only in Development when none are configured.
        if (tokenCertificates is null)
        {
            options.AddDevelopmentEncryptionCertificate()
                .AddDevelopmentSigningCertificate();
        }
        else
        {
            options.AddSigningCertificate(tokenCertificates.Signing)
                .AddEncryptionCertificate(tokenCertificates.Encryption);
        }

        // Normally the issuer is the request's origin (the public one, once forwarded headers apply).
        // OpenIddict:Issuer pins it, so a request that reaches the API another way cannot change it; PublicOrigin
        // pins it too, when OpenIddict:Issuer is unset.
        if (builder.Configuration["OpenIddict:Issuer"] is { Length: > 0 } issuer)
            options.SetIssuer(new Uri(issuer, UriKind.Absolute));
        else if (PublicOrigin.From(builder.Configuration) is { } publicOrigin)
            options.SetIssuer(PublicOrigin.Issuer(publicOrigin));

        // CLIs validate access tokens as plain JWTs, so don't encrypt them.
        options.DisableAccessTokenEncryption();

        // OpenIddict rejects plain HTTP. Locally the API uses its Aspire HTTPS endpoint backed by the ASP.NET Core
        // dev cert; only Development also accepts plain HTTP addressed to localhost (the single-computer trial).
        options.UseAspNetCore()
            .EnableAuthorizationEndpointPassthrough()
            .EnableTokenEndpointPassthrough()
            .EnableUserInfoEndpointPassthrough()
            .EnableEndSessionEndpointPassthrough();
        options.AllowPlainHttpOnLoopbackInDevelopment(builder.Environment);
    })
    .AddValidation(options =>
    {
        options.UseLocalServer();
        options.UseAspNetCore();
    });

// Cookie carries the interactive sign-in; GitHub is the upstream identity (no passwords here). The
// Development-only local dev user is registered there too, and nowhere else.
builder.Services.AddRegistrySignIn(builder.Configuration, builder.Environment);

// Data Protection keys (the cookies and antiforgery tokens above) live in the database, encrypted with the token
// encryption certificate, so every instance and every restart shares them (ADR 0015). With SignIn:Key they are made from
// that instead, and no cookie, real or made up, makes the registry read them (ADR 0017 section 8).
var signInKey = SignInKey.From(builder.Configuration);
builder.Services.AddRegistryDataProtection(tokenCertificates, signInKey);

// With SignIn:Key, a request opens a database connection only once something it carries proves the registry made it: a cookie, a
// tagged code or token, a signed token, or a code or refresh token that decrypts (ADR 0017 section 8). Before the startup gate, so a
// request without proof does not start the checks either.
if (signInKey is not null)
{
    builder.Services.AddProofGuard();
    builder.Services.AddOpenIddict().AddTokenProof();
}

// Behind a TLS-terminating proxy, believe X-Forwarded-* from the configured proxies only, so the issuer,
// discovery document and redirects carry the public https origin.
builder.Services.AddRegistryForwardedHeaders(builder.Configuration);

// The API accepts a signed-in client's token or one of the registry's own access tokens (ADR 0006), not the default
// cookie/GitHub login.
builder.Services.AddRegistryAuthorization();
builder.Services.AddScoped<AccessTokenService>();
builder.Services.AddScoped<AdministrationService>();

// Consent for clients the registry did not seed (#135): their metadata documents, fetched safely and cached, the consents
// themselves, and the antiforgery tokens of the consent forms, bound to the browser's sign-in.
builder.Services.AddOptions<ClientMetadataDocumentOptions>()
    .Bind(builder.Configuration.GetSection(ClientMetadataDocumentOptions.Section))
    .Validate(o => o.Timeout > TimeSpan.Zero && o.MaxBytes > 0, "ClientMetadataDocuments:Timeout and MaxBytes must be positive.")
    .ValidateOnStart();
builder.Services.AddMemoryCache();
builder.Services.AddSingleton<ClientMetadataDocumentHandler>();
builder.Services.AddSingleton<ClientMetadataDocumentFetcher>();
builder.Services.AddScoped<ClientConsentService>();
builder.Services.AddAntiforgery(options => options.Cookie.Name = "protostar.consent");
builder.Services.AddSingleton<Microsoft.AspNetCore.Antiforgery.IAntiforgeryAdditionalDataProvider, BrowserSession.AntiforgeryData>();

builder.Services.AddScoped<SkillPushService>();
builder.Services.AddScoped<SkillQueryService>();
builder.Services.AddScoped<SkillChangeService>();
builder.Services.AddScoped<SkillWriteService>();
builder.Services.AddScoped<SkillDeleteService>();
builder.Services.AddScoped<AgentPushService>();
builder.Services.AddScoped<AgentQueryService>();
builder.Services.AddScoped<AgentChangeService>();
builder.Services.AddScoped<AgentWriteService>();
builder.Services.AddScoped<AgentDeleteService>();
builder.Services.AddScoped<ClusterService>();
builder.Services.AddScoped<SnapshotService>();
builder.Services.AddScoped<ConfigurationService>();
builder.Services.AddScoped<ConfigurationDiffService>();
builder.Services.AddScoped<ConfigurationWriteService>();
builder.Services.AddScoped<ConfigurationDeleteService>();

// Sessions: transcript bookkeeping in Postgres, transcript bytes in the object store ObjectStore:Provider names (ADR 0013):
// any S3-compatible store (RustFS under Aspire, which sets ObjectStore__* for the API) or a folder, every call a span
// (TracedBlobStore).
builder.Services.AddOptions<ObjectStoreOptions>()
    .Bind(builder.Configuration.GetSection(ObjectStoreOptions.Section))
    .Validate(o => ObjectStoreProviders.Normalize(o.Provider) is ObjectStoreProviders.S3 or ObjectStoreProviders.FileSystem,
        ObjectStoreProviders.UnknownMessage)
    .Validate(o => ObjectStoreProviders.Normalize(o.Provider) != ObjectStoreProviders.S3 || ObjectStoreOptions.S3CredentialsAreWhole(o),
        ObjectStoreOptions.HalfCredentialsMessage)
    .Validate(o => ObjectStoreProviders.Normalize(o.Provider) != ObjectStoreProviders.FileSystem || !string.IsNullOrWhiteSpace(o.Root),
        "ObjectStore:Root is required for the filesystem provider.")
    .Validate(o => o.OrphanSweepInterval > TimeSpan.Zero && o.OrphanSweepGrace >= TimeSpan.Zero,
        "ObjectStore:OrphanSweepInterval must be positive and ObjectStore:OrphanSweepGrace must not be negative.")
    .ValidateOnStart();
builder.Services.AddObjectStore();
builder.Services.AddScoped<TranscriptService>();
builder.Services.AddScoped<SessionHistoryService>();
builder.Services.AddScoped<SessionDeleteService>();

// Chunk blobs orphaned by a lost append race are swept on an interval by every instance (safe to overlap,
// see OrphanChunkBlobSweep), unless ObjectStore:OrphanSweepEnabled is false. Not in the test host, which has
// no database or store.
builder.Services.AddScoped<BlobDeletionGuard>();
builder.Services.AddScoped<OrphanChunkBlobSweep>();
if (!builder.Environment.IsEnvironment("Testing") &&
    builder.Configuration.GetValue(ObjectStoreOptions.Section + ":" + nameof(ObjectStoreOptions.OrphanSweepEnabled), true))
{
    builder.Services.AddHostedService<OrphanChunkBlobSweepService>();
}

// Projects: the identity sessions (and later memory and search) share across machines (ADR 0002).
builder.Services.AddScoped<ProjectService>();
builder.Services.AddScoped<TranscriptProjects>();
builder.Services.AddScoped<MemoryService>();
builder.Services.AddScoped<MemoryWriteService>();
builder.Services.AddScoped<MemoryDeleteService>();
builder.Services.AddScoped<MemoryAnswerService>();
builder.Services.AddScoped<IFolderFilings, TranscriptFolderFilings>();
builder.Services.AddScoped<IFolderMemory, MemoryFollowsLinkedFolder>();
builder.Services.AddScoped<IDomainEventHandler<ProjectRemoteAttached>, RefileShallowClones>();
builder.Services.AddScoped<IDomainEventHandler<FolderLinkChanged>, RefileLinkedFolder>();
builder.Services.AddScoped<IDomainEventHandler<ProjectReplaced>, FollowReplacedProject>();
builder.Services.AddScoped<IDomainEventHandler<ProjectReplaced>, MemoryFollowsReplacedProject>();

// Search: an owner-scoped Postgres full-text index over redacted session, memory and agent text, kept current by
// domain event handlers as content arrives.
builder.Services.AddScoped<SearchService>();
builder.Services.AddSingleton<SecretPatternService>();
builder.Services.AddScoped<SyncStateService>();
builder.Services.AddScoped<SearchIndexer>();
builder.Services.AddScoped<IDomainEventHandler<TranscriptChunkAppended>, IndexAppendedChunk>();
builder.Services.AddScoped<IDomainEventHandler<MemoryFileChanged>, IndexChangedMemoryFile>();
builder.Services.AddScoped<IDomainEventHandler<AgentVersionPushed>, IndexPushedAgent>();

// Reprocessing: one pass that rebuilds what an older registry derived from stored content (transcript summaries below
// TranscriptSummary.CurrentParserVersion, search entries below SearchEntry.CurrentIndexVersion), at startup and then
// hourly, unless Reprocessing:Enabled is false. Not in the database-free test host.
builder.Services.AddOptions<ReprocessingOptions>()
    .Bind(builder.Configuration.GetSection(ReprocessingOptions.Section))
    .Validate(o => o.Interval > TimeSpan.Zero && o.BatchSize > 0 && o.BatchPause >= TimeSpan.Zero,
        "Reprocessing:Interval and Reprocessing:BatchSize must be positive and Reprocessing:BatchPause must not be negative.")
    .ValidateOnStart();
builder.Services.AddScoped<TranscriptReprocessor>();
builder.Services.AddScoped<SearchBackfill>();
if (!builder.Environment.IsEnvironment("Testing") &&
    builder.Configuration.GetValue(ReprocessingOptions.Section + ":" + nameof(ReprocessingOptions.Enabled), true))
{
    builder.Services.AddHostedService<ReprocessingService>();
}

// Compaction: a transcript's small zstd chunks are stored together as larger blobs (ADR 0014), by one worker draining a
// queue that appends feed (a session that ended, or enough loose chunks) and that startup recovery fills, unless
// Compaction:Enabled is false. Gzip chunks from before are left to the compact-sessions command. Not in the database-free
// test host.
builder.Services.AddOptions<CompactionOptions>()
    .Bind(builder.Configuration.GetSection(CompactionOptions.Section))
    .Validate(o => o.BatchSize > 0, "Compaction:BatchSize must be positive.")
    .ValidateOnStart();
builder.Services.AddSingleton<CompactionQueue>();
builder.Services.AddScoped<TranscriptCompactor>();
if (!builder.Environment.IsEnvironment("Testing") &&
    builder.Configuration.GetValue(CompactionOptions.Section + ":" + nameof(CompactionOptions.Enabled), true))
{
    builder.Services.AddHostedService<CompactionWorker>();
}

// Enums travel as camelCase strings ("session", not 0) in bodies, and bind from either form in queries.
// The OTLP relay (registry#175): a signed-in client's telemetry, forwarded to this registry's own OTLP/HTTP endpoint by one
// background forwarder through a bounded queue, or by the request itself with TelemetryRelay:Mode=inline (registry#252). Offered
// only when OTEL_EXPORTER_OTLP_ENDPOINT is set with an http/* protocol.
builder.Services.AddOptions<TelemetryRelayOptions>()
    .Bind(builder.Configuration.GetSection(TelemetryRelayOptions.Section))
    .Validate(o => o.MaxRequestBytes > 0 && o.RequestsPerMinute > 0 && o.QueueCapacity > 0 && o.ForwardTimeout > TimeSpan.Zero,
        "TelemetryRelay:MaxRequestBytes, RequestsPerMinute, QueueCapacity and ForwardTimeout must be positive.")
    .ValidateOnStart();
builder.Services.AddSingleton<TelemetryRelay>();
builder.Services.AddSingleton<TelemetryRelayUpstream>();
builder.Services.AddScoped<TelemetryRelayService>();
builder.Services.AddHostedService<TelemetryRelayForwarder>();

// Upload limits (registry#254): the largest request bodies the upload routes take, served in /v1/meta's limits. Today's bounds by
// default; a deployment behind a smaller front door (AWS Lambda) lowers them (docs/reference/settings.md).
builder.Services.AddOptions<UploadLimitOptions>()
    .Bind(builder.Configuration.GetSection(UploadLimitOptions.Section))
    .Validate(o => o.Problem() is null, "UploadLimits: every limit must be positive, and TranscriptChunkBytes at most 16 MiB.")
    .ValidateOnStart();

builder.Services.ConfigureHttpJsonOptions(options =>
    options.SerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter(System.Text.Json.JsonNamingPolicy.CamelCase)));

// The MCP face (ADR 0007): tools that call the services above in process, at /mcp.
builder.Services.AddRegistryMcp(builder.Configuration);

// Domain events: a dispatcher plus an open-generic logging handler as the placeholder consumer. Real
// handlers (evaluators, the refinement loop) register their own IDomainEventHandler<T> later.
builder.Services.AddScoped<IDomainEventDispatcher, DomainEventDispatcher>();
builder.Services.AddScoped(typeof(IDomainEventHandler<>), typeof(LoggingDomainEventHandler<>));

// OpenAPI document (served at /openapi/v1.json) + an interactive Scalar reference UI in dev. In
// Development, advertise the OAuth2 flow so the Scalar UI can sign in and call protected endpoints.
builder.Services.AddHttpContextAccessor();
builder.Services.AddOpenApi(options =>
{
    options.AddDocumentTransformer<RegistryDocumentTransformer>();
    options.AddDocumentTransformer<OAuthSecuritySchemeTransformer>();
    options.AddOperationTransformer<OAuthSecuritySchemeTransformer>();
});

// Seed the public CLI client outside the test host (which has no live database). With the checks on first use the gate seeds it after them.
if (checksOnFirstUse)
    builder.Services.AddStartupGate(migrationMode);
else if (!builder.Environment.IsEnvironment("Testing"))
    builder.Services.AddHostedService<OpenIddictClientSeeder>();

// Seed the browser client the Scalar UI logs in with. Development only; never seed it in production.
if (builder.Environment.IsDevelopment())
    builder.Services.AddHostedService<ScalarUiClientSeeder>();

var app = builder.Build();

int RefuseMigrationMode()
{
    app.Logger.InvalidMigrationMode(migrationModeError!);
    return 1;
}

// OperatorCommand.RunAsync, here and around each command below, exports the command's telemetry before the process ends.
if (!migrationModeRead)
    return command is null ? RefuseMigrationMode() : await OperatorCommand.RunAsync(app.Services, command, () => Task.FromResult(RefuseMigrationMode()));

// Operator entry point for a deployment that migrates as its own step (a Helm pre-upgrade Job, `docker run --rm`):
// `migrate` applies pending migrations and exits; `migrate --script` prints the idempotent SQL that would, and changes
// nothing. Both refuse a database a newer build migrated. They run whatever Database:Migrate says.
if (args is ["migrate", ..])
{
    return await OperatorCommand.RunAsync(app.Services, args[0], () => args.Contains("--script")
        ? SchemaMigration.ScriptCommandAsync(app.Services, Console.Out)
        : SchemaMigration.MigrateCommandAsync(app.Services));
}

// Operator and test entry point: `dotnet Protostar.Registry.Api.dll sweep-orphan-blobs` runs one sweep pass
// with this host's configuration and exits, without serving HTTP. Deliberately not an endpoint. It runs even
// when ObjectStore:OrphanSweepEnabled is false, so only point it at a bucket that belongs to this database.
// It checks the schema first: a build that does not know the schema cannot tell which blobs are referenced, and would
// delete live content (registry#271). Unlike the other commands it never migrates, even with Database:Migrate=apply: a
// command that deletes must not create the schema it judges against. Database:Migrate=off skips the check, as everywhere.
// Whatever Database:Migrate says, it runs only on a store this database already recognises, and never takes one
// (ObjectStoreOwnership).
// It exits 1 when the sweep stopped early: the database references no chunk blob at all, or a newer release migrated it
// while the pass ran (OrphanChunkBlobSweep).
if (args is ["sweep-orphan-blobs", ..])
{
    return await OperatorCommand.RunAsync(app.Services, args[0], async () =>
    {
        if (!await SchemaMigration.CheckForSweepAsync(app.Services, migrationMode) || !await ObjectStoreOwnership.CheckAsync(app.Services, mayTake: false))
            return 1;
        await using var scope = app.Services.CreateAsyncScope();
        var result = await scope.ServiceProvider.GetRequiredService<OrphanChunkBlobSweep>().RunAsync(CancellationToken.None);
        Console.WriteLine($"Listed {result.Listed} chunk blobs, deleted {result.Deleted} orphans.");
        return result.Stopped ? 1 : 0;
    });
}

// Operator entry point, like sweep-orphan-blobs: `dotnet Protostar.Registry.Api.dll reparse-sessions` runs one
// reprocessing pass (summaries and search entries) and exits. The service runs the same pass at startup and hourly;
// this is for doing it on demand. `reindex-search` (registry#67) is the same pass under its earlier name.
if (args is ["reparse-sessions" or "reindex-search", ..])
{
    return await OperatorCommand.RunAsync(app.Services, args[0], async () =>
    {
        if (!await SchemaMigration.PrepareForStartAsync(app.Services, migrationMode) || !await ObjectStoreOwnership.CheckAsync(app.Services))
            return 1;
        var (transcripts, search) = await ReprocessingService.RunPassAsync(app.Services, CancellationToken.None);
        Console.WriteLine(
            $"Rebuilt {transcripts.Summaries} transcript summaries and indexed {transcripts.Chunks} transcript chunks ({transcripts.Failed} transcripts failed); " +
            $"indexed {search.MemoryFiles} memory files and {search.Agents} agents; removed {search.Superseded} entries of earlier revisions.");
        return 0;
    });
}

// Operator entry point: `dotnet Protostar.Registry.Api.dll adopt-object-store` takes the configured folder or bucket as this
// database's object store, after the registry refused it at start (ObjectStoreOwnership, ADR 0016). A command, not a
// setting, so it cannot be left on and stop the check from catching the next unmounted volume or wrong bucket.
// `adopt-object-store-folder` is its earlier name, for folders only.
if (args is [ObjectStoreOwnership.AdoptCommand or ObjectStoreOwnership.AdoptFolderCommand, ..])
{
    return await OperatorCommand.RunAsync(app.Services, args[0], async () =>
    {
        if (!await SchemaMigration.PrepareForStartAsync(app.Services, migrationMode))
            return 1;
        return await ObjectStoreOwnership.AdoptAsync(app.Services, args[0], Console.Out);
    });
}

// Operator entry point, like reparse-sessions: `dotnet Protostar.Registry.Api.dll compact-sessions` compacts every
// transcript with anything to compact and recompresses the gzip chunks an earlier registry stored as zstd, which the
// registry never does on its own (ADR 0014). It deletes each blob it replaced as it goes.
if (args is ["compact-sessions", ..])
{
    return await OperatorCommand.RunAsync(app.Services, args[0], async () =>
    {
        if (!await SchemaMigration.PrepareForStartAsync(app.Services, migrationMode) || !await ObjectStoreOwnership.CheckAsync(app.Services))
            return 1;
        await using var scope = app.Services.CreateAsyncScope();
        var result = await scope.ServiceProvider.GetRequiredService<TranscriptCompactor>()
            .RunAsync(recompressGzip: true, CancellationToken.None);
        Console.WriteLine(
            $"Compacted {result.Chunks} chunks of {result.Transcripts} transcripts from {result.StoredBefore} to {result.StoredAfter} stored bytes " +
            $"({result.Failed} transcripts failed).");
        return result is { Failed: 0, Stopped: false } ? 0 : 1;
    });
}

// Operator entry point: `create-invite [--admin] [--url ORIGIN]` prints an invite's link, which is how a registry that needs invites gets its
// first administrator, and `make-admin ACCOUNT` makes someone who has an account one (AccountCommands, ADR 0017 section 3).
// `create-recovery-link ACCOUNT [--sign-out-everywhere]` prints a link that signs in to the account once, for someone who lost every way in (section 4).
if (args is [AccountCommands.CreateInvite or AccountCommands.MakeAdmin or AccountCommands.CreateRecoveryLink, ..])
    return await OperatorCommand.RunAsync(
        app.Services, args[0], () => AccountCommands.RunAsync(app.Services, migrationMode, args, Console.Out, Console.Error));

// Operator entry point: `make-token-keys` makes new token keys where OpenIddict:KeysFolder has none, although the database has accounts, which
// the registry refuses at start (TokenKeysFolder). A command, not a setting, so it cannot be left on. They were made above, where they are loaded.
if (args is [TokenKeysFolder.MakeCommand, ..])
{
    return await OperatorCommand.RunAsync(app.Services, args[0], () =>
    {
        Console.WriteLine(tokenCertificates?.Made == true
            ? "Made new token keys. Everybody signs in again; access tokens keep working. Start the registry, and take a backup."
            : "Nothing was changed: this registry has its token keys, or does not keep them in a folder (OpenIddict__KeysFolder).");
        return Task.FromResult(tokenCertificates?.Made == true ? 0 : 1);
    });
}

// Operator entry point: `certificate-fingerprint [SERVER]` prints the fingerprint the CLI shows for a certificate no authority signed. It uses neither
// the database nor the object store.
if (args is [CertificateFingerprint.Command, ..])
    return await OperatorCommand.RunAsync(app.Services, args[0], () => CertificateFingerprint.RunAsync(app.Configuration, args, Console.Out, Console.Error));

if (tokenCertificates?.Made == true)
    app.Logger.TokenKeysMade();

// Before anything else, so a request that did not come through the front door costs nothing: no sign-in, no rate limit, no
// body, no database connection (registry#268). Adds nothing unless OriginSecret is set.
app.UseOriginSecret(originSecret);

// Then, with SignIn:Key, a request that would open a database connection without proof is answered 401 (ProofGuardRegistration).
app.UseProofGuard();

// Around everything that may need the database: a request the startup checks refused is answered 503 (Startup:Checks=first-use only).
app.UseStartupGate();

// First of the rest, so everything after it (OpenIddict's HTTPS check, issuer, redirects) sees the public scheme and host:
// PublicOrigin when it is set, otherwise what a known proxy forwarded.
app.UseRegistryForwardedHeaders(app.Configuration);

// With SignIn:Key, /health runs its checks, which open a connection, only for a caller with a token; /alive stays open.
app.MapDefaultEndpoints(signInKey is null ? null : RegistryAuthorization.RequireTokenForHealth);

// Before authentication, so a request from a foreign origin is refused whatever it carries.
app.UseMcpOriginCheck();

// The browser pages' headers, also on what authentication answers itself: OpenIddict's refusals and the GitHub callback.
app.UseBrowserPageHeaders();

// Around authentication, where the GitHub callback signs in: someone without an account and an invite gets a page, not an account.
app.UseJoinRefusals();

// With SignIn:Key, the browser's sign-in is read before OpenIddict looks up the client at /connect/authorize and /connect/logout, so it is the
// request's proof; a browser that is not signed in goes from /connect/authorize to sign in first.
app.UseSignInBeforeClientLookup();

app.UseAuthentication();
app.UseStartupGateAfterAuthentication();
app.UseProofGuardAfterAuthentication();
app.UseAuthorization();

// After authorization, so it knows the caller: a read-only browser sign-in calling a write tool is asked to step up.
app.UseMcpScopeChallenge();

// Then a request may name its machine (Protostar-Machine), so its writes are that machine's and not its sign-in client's (registry#206).
app.UseMcpMachine();

// Then a body over its route's upload limit is refused before it is read (UploadLimitMiddleware).
app.UseUploadLimits();

// Prepare the schema before serving as Database:Migrate says (apply by default), in every environment but the
// database-free test host. It runs
// before app.Run starts the hosted services (the client seeders, the orphan sweep), so they always see the
// current schema. EF Core takes a database lock for the duration, so two instances starting together do not
// both migrate; the registry runs as one instance anyway (docs/explanation/keeping-data-safe.md). A database a newer build
// migrated is refused, untouched, with a non-zero exit (SchemaMigration). With Startup:Checks=first-use, StartupGate
// runs this and the next check instead, before the first connection and the first call to the store.
if (!checksOnFirstUse && !app.Environment.IsEnvironment("Testing") && !await SchemaMigration.PrepareForStartAsync(app.Services, migrationMode))
    return 1;

// Then, with the schema current, refuse an object store that is not this database's: an unmounted volume, an emptied
// bucket, or another registry's folder or bucket (ObjectStoreOwnership, ADR 0016). A new install takes its store here, and an
// install from before buckets had markers takes the bucket its blobs are in. On a recognised store this is one small read.
// Not skipped by Database:Migrate=off. The migrate command does not look at the store at all: where migrating is its own
// step, that step often has only the connection string.
if (!checksOnFirstUse && !app.Environment.IsEnvironment("Testing") && !await ObjectStoreOwnership.CheckAsync(app.Services))
    return 1;

if (app.Environment.IsDevelopment())
{
    // API docs: the raw OpenAPI document and an interactive Scalar reference (Swagger-UI successor).
    // The OAuth flow lets you sign in from the UI and call the protected skill endpoints with a token.
    app.MapOpenApi();
    app.MapScalarApiReference((options, context) =>
    {
        options.WithTitle("protostar registry API")
            .AddPreferredSecuritySchemes(OAuthSecuritySchemeTransformer.SchemeId)
            .AddAuthorizationCodeFlow(OAuthSecuritySchemeTransformer.SchemeId, flow =>
            {
                flow.ClientId = ScalarUiClientSeeder.ClientId;
                flow.Pkce = Pkce.Sha256;
                flow.SelectedScopes = ["openid", "profile", "email", "registry"];
                // Pin the redirect to the reference page on whatever port this stack runs on (7443 unless
                // PROTOSTAR_API_PORT moved it); some Scalar versions otherwise send the origin.
                var request = context.Request;
                flow.RedirectUri = $"{request.Scheme}://{request.Host}{request.PathBase}/scalar/v1";
            });
    });
}

app.MapAuthEndpoints();
app.MapLoginEndpoints();
app.MapJoinPageEndpoints();
app.MapPasskeyEndpoints();
app.MapPasswordEndpoints();
app.MapRecoveryEndpoints();
app.MapAccountPageEndpoints();
app.MapInvitePageEndpoints();
app.MapBrowserPageAssets();
app.MapAccessTokenEndpoints();
app.MapAdministrationEndpoints();
app.MapClientConsentEndpoints();
app.MapConsentPageEndpoints();
app.MapSkillEndpoints();
app.MapAgentEndpoints();
app.MapClusterEndpoints();
app.MapSessionEndpoints();
app.MapProjectEndpoints();
app.MapMemoryEndpoints();
app.MapSearchEndpoints();
app.MapSyncStateEndpoints();
app.MapSnapshotEndpoints();
app.MapConfigurationEndpoints();
app.MapTelemetryRelayEndpoints();
app.MapRegistryMcp();

// API-contract version surface. The CLI checks `apiMajors` on connect to decide compatibility, and `capabilities` before
// using a feature added within the major.
app.MapGet("/v1/meta", (TelemetryRelay relay, IOptions<UploadLimitOptions> uploads) =>
        new ApiMeta("protostar-registry", ApiInfo.Version, ApiInfo.ApiMajors, ApiCapabilities.Served(relay.Offered), ApiLimits.Of(uploads.Value)))
    .WithName("GetMeta")
    .WithTags(ApiTags.Meta)
    .WithSummary("Registry identity and API-compatibility surface")
    .WithDescription(
        "Public. Clients call this first and stop with an upgrade hint when their API major is not listed. `capabilities` " +
        "names the features this build serves within that major: " + string.Join(", ", ApiCapabilities.All.Select(c => $"`{c}`")) +
        " (`otlp-relay` only when the registry has an OTLP/HTTP endpoint). A client checks for a name before using its feature and asks for a registry upgrade when it is missing. Names " +
        "are added in the release that ships their feature and never removed within v1.")
    .Produces<ApiMeta>();

app.Run();
return 0;

// Exposed for WebApplicationFactory in the integration tests.
public partial class Program;
