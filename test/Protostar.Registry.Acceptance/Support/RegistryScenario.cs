using System.Buffers.Text;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Mvc.Testing.Handlers;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Protostar.Registry.Api.Infrastructure;
using Npgsql;
using Xunit;

namespace Protostar.Registry.Acceptance.Support;

/// <summary>One scenario's registry: its own empty database and bucket, the in-process API over them, and its signed-in users.</summary>
/// <remarks>
/// <para>
/// A fresh database per scenario, not per feature: scenarios stay independent whatever order they run in, the
/// migrations scenario needs a database nothing has touched, and creating a database on the shared server takes
/// milliseconds. The host is built per scenario too, because a host is bound to one database. Reqnroll creates one
/// of these per scenario and <see cref="ScenarioHooks"/> disposes it, dropping the database.
/// </para>
/// <para>
/// Users sign in the way the CLI does: the browser leg (here <see cref="AcceptanceSignIn"/> in place of GitHub), then
/// <c>/connect/authorize</c> with PKCE for the public <c>protostar-cli</c> client the registry seeds, then the code
/// exchanged at <c>/connect/token</c>. The access token is the registry's own, validated by its own middleware.
/// </para>
/// </remarks>
public sealed class RegistryScenario
{
    private static readonly Uri TestServerAddress = new("https://localhost");

    private readonly Dictionary<string, RegistryUser> _users = new(StringComparer.Ordinal);
    private readonly ScenarioObjectStore _objectStore = new();
    private RegistryFactory? _factory;
    private RegistryFactory? _secondFactory;
    private IReadOnlyDictionary<string, string> _settings = new Dictionary<string, string>();
    private bool _databaseCreated;

    /// <summary>This scenario's bucket on the shared object store, when the run's provider is <c>s3</c> (<see cref="ScenarioObjectStore"/>).</summary>
    public string Bucket => _objectStore.Bucket;

    /// <summary>This scenario's database on the shared server.</summary>
    public string Database { get; } = "acceptance_" + Guid.NewGuid().ToString("N");

    /// <summary>The running registry. Throws until <see cref="StartAsync"/> has run.</summary>
    public RegistryFactory Factory =>
        _factory ?? throw new InvalidOperationException("The registry has not been started in this scenario.");

    /// <summary>Creates this scenario's database, empty.</summary>
    public async Task CreateDatabaseAsync()
    {
        await using var connection = new NpgsqlConnection(RegistryInfrastructure.AdminConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand($"CREATE DATABASE \"{Database}\"", connection);
        await command.ExecuteNonQueryAsync();
        _databaseCreated = true;
    }

    /// <summary>Creates this scenario's database as a copy of <paramref name="database"/>, as a dump restored elsewhere is. No registry may be running on it.</summary>
    public async Task CreateDatabaseFromAsync(string database)
    {
        await using (var pooled = new NpgsqlConnection(RegistryInfrastructure.ConnectionString(database)))
            NpgsqlConnection.ClearPool(pooled);
        await using var connection = new NpgsqlConnection(RegistryInfrastructure.AdminConnectionString);
        await connection.OpenAsync();
        // Postgres copies only a database nobody is connected to; a host's last connections may still be closing.
        await using var close = new NpgsqlCommand("SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = @database", connection);
        close.Parameters.AddWithValue("database", database);
        await close.ExecuteNonQueryAsync();
        await using var command = new NpgsqlCommand($"CREATE DATABASE \"{Database}\" TEMPLATE \"{database}\"", connection);
        await command.ExecuteNonQueryAsync();
        _databaseCreated = true;
    }

    /// <summary>How many tables this scenario's database has in its <c>public</c> schema.</summary>
    public async Task<long> CountTablesAsync()
    {
        await using var connection = new NpgsqlConnection(RegistryInfrastructure.ConnectionString(Database));
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT count(*) FROM information_schema.tables WHERE table_schema = 'public'", connection);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    /// <summary>How many rows of this scenario's database hold <paramref name="text"/>: memory file content and search index text.</summary>
    /// <remarks>Read straight from Postgres, so a scenario can show erased content is gone from the tables and not only from the API.</remarks>
    public async Task<long> CountRowsHoldingAsync(string text)
    {
        await using var connection = new NpgsqlConnection(RegistryInfrastructure.ConnectionString(Database));
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            SELECT (SELECT count(*) FROM "MemoryFileVersions" WHERE position(convert_to(@text, 'UTF8') IN "Content") > 0)
                 + (SELECT count(*) FROM "SearchEntries" WHERE strpos("Text", @text) > 0)
            """, connection);
        command.Parameters.AddWithValue("text", text);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    /// <summary>Starts the registry over this scenario's database, creating the database first if needed.</summary>
    /// <remarks>
    /// Returns once Program has migrated the database and the hosted services (the client seeder) have started.
    /// <paramref name="settings"/> adds to or overrides the production configuration <see cref="RegistryFactory"/> sets.
    /// </remarks>
    /// <param name="services">Test-only services to add to the host; <c>null</c> for the registry as it ships.</param>
    /// <param name="settings">Settings to add or override, such as <c>Database:Migrate</c>; <c>null</c> for none.</param>
    /// <param name="kestrel">Serve on Kestrel over HTTPS on a loopback port, as a deployment does, instead of TestServer (see <see cref="RegistryFactory"/>).</param>
    public async Task StartAsync(
        Action<Microsoft.Extensions.DependencyInjection.IServiceCollection>? services = null,
        IReadOnlyDictionary<string, string>? settings = null,
        bool kestrel = false)
    {
        if (!_databaseCreated)
            await CreateDatabaseAsync();
        _settings = settings ?? new Dictionary<string, string>();
        _factory = Started(new RegistryFactory(Database, _objectStore, services, settings, kestrel));
        _factory.StartServer();
    }

    /// <summary>Runs an operator command as an operator does, <c>dotnet Protostar.Registry.Api.dll &lt;command&gt;</c>, and waits for it to exit.</summary>
    /// <remarks>
    /// A process of its own, because <c>WebApplicationFactory</c> cannot pass Program a command. It gets the settings the
    /// scenario's registry last started with, as environment variables, and may run while that registry serves.
    /// </remarks>
    /// <param name="command">The command, such as <c>sweep-orphan-blobs</c>.</param>
    /// <param name="settings">Settings to add or override for this command only; <c>null</c> for none.</param>
    /// <returns>The exit code, and standard output and error together.</returns>
    public async Task<(int ExitCode, string Output)> RunCommandAsync(string command, IReadOnlyDictionary<string, string>? settings = null)
    {
        var ended = await RunCommandLineAsync([command], settings);
        return (ended.ExitCode, ended.Output + ended.Error);
    }

    /// <summary><see cref="RunCommandAsync"/> with arguments, standard output and error apart, and something to do while the command runs.</summary>
    /// <param name="arguments">The command and its arguments, such as <c>migrate --script</c>.</param>
    /// <param name="settings">Settings to add or override for this command only; <c>null</c> for none.</param>
    /// <param name="whileRunning">Called with the process id once the process has started; <c>null</c> to only wait.</param>
    public async Task<CommandRun> RunCommandLineAsync(
        IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string>? settings = null, Func<int, Task>? whileRunning = null)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            ArgumentList = { typeof(Program).Assembly.Location },
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            Environment = { ["ASPNETCORE_ENVIRONMENT"] = "Production", ["DOTNET_ENVIRONMENT"] = "Production" },
        };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        foreach (var (key, value) in RegistryFactory.HostSettings(Database, _objectStore, _settings).Concat(settings ?? new Dictionary<string, string>()))
            start.Environment[key.Replace(":", "__")] = value;

        var running = Stopwatch.StartNew();
        using var process = Process.Start(start)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var error = process.StandardError.ReadToEndAsync(timeout.Token);
            if (whileRunning is not null)
                await whileRunning(process.Id);
            await process.WaitForExitAsync(timeout.Token);
            return new CommandRun(process.ExitCode, await output, await error, running.Elapsed);
        }
        finally
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
    }

    /// <summary>The second registry, over the same database and object store as the first. Throws until <see cref="StartSecondInstance"/> has run.</summary>
    public RegistryFactory SecondFactory =>
        _secondFactory ?? throw new InvalidOperationException("No second registry has been started in this scenario.");

    /// <summary>Starts a second registry, on TestServer, over this scenario's database and object store: one more instance of one deployment.</summary>
    /// <remarks>Started after the first has migrated the database and returned, as a deployment scales out.</remarks>
    /// <param name="services">Test-only services to add to the second host; <c>null</c> for the registry as it ships.</param>
    /// <param name="settings">Settings to add or override on the second host; <c>null</c> for none.</param>
    public void StartSecondInstance(
        Action<Microsoft.Extensions.DependencyInjection.IServiceCollection>? services = null, IReadOnlyDictionary<string, string>? settings = null)
    {
        _ = Factory;
        _secondFactory = Started(new RegistryFactory(Database, _objectStore, services, settings));
        _secondFactory.StartServer();
    }

    private readonly List<RegistryFactory> _everyFactory = [];

    private RegistryFactory Started(RegistryFactory factory)
    {
        _everyFactory.Add(factory);
        return factory;
    }

    /// <summary>
    /// Every log entry of every registry this scenario started, restarted ones included, whose exception is a query warning
    /// <see cref="QueryWarningsThrow"/> turned into one: a query the registry ran where the exception was caught and logged instead of failing
    /// the request.
    /// </summary>
    public IReadOnlyList<CapturedLogEntry> CaughtQueryWarnings() =>
        _everyFactory.SelectMany(f => f.Logs.Entries).Where(e => QueryWarningsThrow.IsOne(e.Exception)).ToList();

    /// <summary>The registries <see cref="StartTogetherAsync"/> started, in the order it made them.</summary>
    public IReadOnlyList<RegistryFactory> TogetherFactories => _together;

    private readonly List<RegistryFactory> _together = [];

    /// <summary>Starts <paramref name="count"/> registries over this scenario's database and object store at the same moment, as a deployment of several copies does.</summary>
    /// <remarks>
    /// Each host is built first, then all of them are released together to run Program, which prepares the schema before it
    /// serves. A start that throws is returned, not thrown, so a scenario can say which copies failed and why. The bucket is made
    /// first (<see cref="ScenarioObjectStore.CreateBucketAsync"/>), as these scenarios are about the database.
    /// </remarks>
    /// <param name="count">How many registries to start.</param>
    /// <param name="settings">Settings to add or override on every one of them; <c>null</c> for none.</param>
    /// <returns>For each registry, in order, the exception its start threw, or <c>null</c>.</returns>
    public async Task<IReadOnlyList<Exception?>> StartTogetherAsync(int count, IReadOnlyDictionary<string, string>? settings = null)
    {
        if (!_databaseCreated)
            await CreateDatabaseAsync();
        await _objectStore.CreateBucketAsync();
        _settings = settings ?? new Dictionary<string, string>();
        var factories = Enumerable.Range(0, count).Select(_ => Started(new RegistryFactory(Database, _objectStore, null, settings))).ToList();
        _together.AddRange(factories);
        using var ready = new Barrier(count);
        var starts = factories.Select(factory => Task.Run(() =>
        {
            ready.SignalAndWait();
            try
            {
                factory.StartServer();
                return null;
            }
            catch (Exception failure)
            {
                return failure;
            }
        }));
        return await Task.WhenAll(starts);
    }

    /// <summary>A browser (no automatic redirects) on <paramref name="factory"/>'s TestServer that keeps its cookies in <paramref name="cookies"/>.</summary>
    /// <remarks>
    /// Two of these over one <see cref="CookieContainer"/>, one per instance, are one browser whose requests a load balancer
    /// sends to either instance: both answer at <c>https://localhost</c>, so every cookie one instance sets goes to the other.
    /// </remarks>
    public static HttpClient CreateBrowserOn(RegistryFactory factory, CookieContainer cookies) =>
        factory.CreateDefaultClient(TestServerAddress, new CookieContainerHandler(cookies));

    /// <summary>The registry's origin as its clients address it: <c>https://localhost</c> on TestServer, Kestrel's loopback address otherwise.</summary>
    public Uri BaseAddress => Factory.Certificate is null ? TestServerAddress : Factory.KestrelAddress;

    /// <summary>A client of the registry with the given options, over TestServer's handler or, on Kestrel, a socket that trusts only the host's certificate.</summary>
    private HttpClient CreateClient(WebApplicationFactoryClientOptions options)
    {
        if (Factory.Certificate is not { } certificate)
            return Factory.CreateClient(options);

        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = options.AllowAutoRedirect,
            UseCookies = options.HandleCookies,
            SslOptions = { RemoteCertificateValidationCallback = (_, presented, _, _) => presented is not null && presented.GetCertHashString() == certificate.GetCertHashString() },
        };
        return new HttpClient(handler) { BaseAddress = BaseAddress };
    }

    /// <summary>Stops the registry and keeps its database, so the scenario can change the database and start it again.</summary>
    public async Task StopAsync()
    {
        foreach (var user in _users.Values)
            user.Http.Dispose();
        _users.Clear();
        if (_factory is not null)
            await _factory.DisposeAsync();
        _factory = null;
        if (_secondFactory is not null)
            await _secondFactory.DisposeAsync();
        _secondFactory = null;
    }

    /// <summary>Applies only this build's first migration to this scenario's database, without a registry: a database far behind.</summary>
    public async Task MigrateToFirstMigrationAsync()
    {
        var options = new DbContextOptionsBuilder<RegistryDbContext>()
            .UseNpgsql(RegistryInfrastructure.ConnectionString(Database))
            .UseOpenIddict()
            .Options;
        await using var db = new RegistryDbContext(options);
        await db.GetService<IMigrator>().MigrateAsync(db.Database.GetMigrations().First());
    }

    /// <summary>Migrates this scenario's database up or down to <paramref name="migration"/>, without a registry.</summary>
    public async Task MigrateToAsync(string migration)
    {
        var options = new DbContextOptionsBuilder<RegistryDbContext>()
            .UseNpgsql(RegistryInfrastructure.ConnectionString(Database))
            .UseOpenIddict()
            .Options;
        await using var db = new RegistryDbContext(options);
        await db.GetService<IMigrator>().MigrateAsync(migration);
    }

    /// <summary>The migrations this build ships, oldest first.</summary>
    public IReadOnlyList<string> ShippedMigrations()
    {
        var options = new DbContextOptionsBuilder<RegistryDbContext>()
            .UseNpgsql(RegistryInfrastructure.ConnectionString(Database))
            .UseOpenIddict()
            .Options;
        using var db = new RegistryDbContext(options);
        return db.Database.GetMigrations().ToList();
    }

    /// <summary>Runs the query <paramref name="sql"/> against this scenario's database and returns each row's columns as text.</summary>
    public async Task<IReadOnlyList<string?[]>> QueryAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(RegistryInfrastructure.ConnectionString(Database));
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<string?[]>();
        while (await reader.ReadAsync())
            rows.Add(Enumerable.Range(0, reader.FieldCount).Select(i => reader.IsDBNull(i) ? null : reader.GetValue(i).ToString()).ToArray());
        return rows;
    }

    /// <summary>Runs <paramref name="sql"/> against this scenario's database.</summary>
    public async Task ExecuteAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(RegistryInfrastructure.ConnectionString(Database));
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>The applied migrations, in the order the history table holds them.</summary>
    public async Task<IReadOnlyList<string>> AppliedMigrationsAsync()
    {
        await using var connection = new NpgsqlConnection(RegistryInfrastructure.ConnectionString(Database));
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""SELECT "MigrationId" FROM "__EFMigrationsHistory" ORDER BY "MigrationId" """, connection);
        await using var reader = await command.ExecuteReaderAsync();
        var applied = new List<string>();
        while (await reader.ReadAsync())
            applied.Add(reader.GetString(0));
        return applied;
    }

    /// <summary>Every table in the <c>public</c> schema with its row count, as one comparable string.</summary>
    /// <remarks>A coarse fingerprint: enough to show a refused start created, dropped and wrote nothing.</remarks>
    public async Task<string> TableRowCountsAsync()
    {
        await using var connection = new NpgsqlConnection(RegistryInfrastructure.ConnectionString(Database));
        await connection.OpenAsync();
        var tables = new List<string>();
        await using (var list = new NpgsqlCommand(
            "SELECT table_name FROM information_schema.tables WHERE table_schema = 'public' ORDER BY table_name", connection))
        await using (var reader = await list.ExecuteReaderAsync())
            while (await reader.ReadAsync())
                tables.Add(reader.GetString(0));

        var counts = new StringBuilder();
        foreach (var table in tables)
        {
            await using var count = new NpgsqlCommand($"SELECT count(*) FROM \"{table}\"", connection);
            counts.Append(table).Append('=').Append((long)(await count.ExecuteScalarAsync())!).Append('\n');
        }

        return counts.ToString();
    }

    /// <summary>An HTTP client with no credentials.</summary>
    /// <param name="allowAutoRedirect">Follow redirects; <c>false</c> to read a redirect's <c>Location</c>.</param>
    public HttpClient CreateAnonymousClient(bool allowAutoRedirect = true) =>
        CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = BaseAddress, AllowAutoRedirect = allowAutoRedirect });

    /// <summary>Signs <paramref name="login"/> in through the OAuth flow the CLI uses and returns them with their access token.</summary>
    public async Task<RegistryUser> SignInAsync(string login)
    {
        var accessToken = await IssueTokenAsync(login, "protostar-cli", "openid profile registry");
        var http = CreateAnonymousClient();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        var user = new RegistryUser(login, http);
        _users[login] = user;
        return user;
    }

    /// <summary>A browser (cookies, no automatic redirects) in which <paramref name="login"/> has signed in to the registry.</summary>
    /// <remarks>The sign-in is the test-only GitHub stand-in; the browser then goes through <c>/connect/authorize</c> as a real one does.</remarks>
    public async Task<HttpClient> CreateBrowserAsync(string login)
    {
        var browser = CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = BaseAddress,
            AllowAutoRedirect = false,
            HandleCookies = true,
        });
        (await browser.GetAsync($"{AcceptanceSignIn.Path}?login={Uri.EscapeDataString(login)}")).EnsureSuccessStatusCode();
        return browser;
    }

    /// <summary>Signs <paramref name="login"/> in with the browser for <paramref name="clientId"/> (code flow with PKCE) and returns the access token.</summary>
    /// <param name="resource">The <c>resource</c> (RFC 8707) to send to both endpoints, or <c>null</c> for none, as the CLI signs in.</param>
    /// <param name="verifier">The PKCE code verifier (43 to 128 unreserved characters), or <c>null</c> for a random one.</param>
    public async Task<string> IssueTokenAsync(string login, string clientId, string scope, string? resource = null, string? verifier = null)
    {
        using var browser = await CreateBrowserAsync(login);

        const string redirectUri = "http://127.0.0.1/callback";
        verifier ??= Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        var challenge = Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var authorize = QueryHelpers.AddQueryString("/connect/authorize", new Dictionary<string, string?>
        {
            ["response_type"] = "code",
            ["client_id"] = clientId,
            ["redirect_uri"] = redirectUri,
            ["scope"] = scope,
            ["state"] = "acceptance",
            ["code_challenge"] = challenge,
            ["code_challenge_method"] = "S256",
        }.Concat(resource is null ? [] : [new KeyValuePair<string, string?>("resource", resource)]));

        var redirect = await browser.GetAsync(authorize);
        Assert.Equal(HttpStatusCode.Redirect, redirect.StatusCode);
        var callback = redirect.Headers.Location!;
        Assert.StartsWith(redirectUri, callback.ToString());
        var code = QueryHelpers.ParseQuery(callback.Query)["code"].ToString();
        Assert.False(string.IsNullOrEmpty(code), $"The authorize request was refused: {callback.Query}");

        var form = new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["client_id"] = clientId,
            ["code"] = code,
            ["redirect_uri"] = redirectUri,
            ["code_verifier"] = verifier,
        };
        if (resource is not null)
            form["resource"] = resource;
        var exchange = await browser.PostAsync("/connect/token", new FormUrlEncodedContent(form));
        exchange.EnsureSuccessStatusCode();
        return (await exchange.Content.ReadFromJsonAsync<JsonObject>())!["access_token"]!.GetValue<string>();
    }

    /// <summary>A user signed in earlier in this scenario.</summary>
    public RegistryUser User(string login) =>
        _users.TryGetValue(login, out var user) ? user : throw new InvalidOperationException($"{login} has not signed in in this scenario.");

    /// <summary>Stops the registry, drops this scenario's database and removes its blob folder, if it had one.</summary>
    public async Task DisposeAsync()
    {
        foreach (var user in _users.Values)
            user.Http.Dispose();
        if (_factory is not null)
            await _factory.DisposeAsync();
        if (_secondFactory is not null)
            await _secondFactory.DisposeAsync();
        foreach (var factory in _together)
            await factory.DisposeAsync();
        _objectStore.Remove();
        if (!_databaseCreated)
            return;

        await using var connection = new NpgsqlConnection(RegistryInfrastructure.AdminConnectionString);
        await connection.OpenAsync();
        // FORCE ends the host's pooled connections, which outlive the host.
        await using var command = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{Database}\" WITH (FORCE)", connection);
        await command.ExecuteNonQueryAsync();
    }
}

/// <summary>How an operator command that ran as a process of its own ended.</summary>
/// <param name="ExitCode">The exit code; 128 and the signal's number when a signal ended it.</param>
/// <param name="Output">Standard output.</param>
/// <param name="Error">Standard error.</param>
/// <param name="Elapsed">From starting the process to its end.</param>
public sealed record CommandRun(int ExitCode, string Output, string Error, TimeSpan Elapsed);
