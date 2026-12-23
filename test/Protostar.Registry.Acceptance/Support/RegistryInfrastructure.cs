using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Npgsql;
using Testcontainers.PostgreSql;

namespace Protostar.Registry.Acceptance.Support;

/// <summary>The Docker containers and token certificates one test run shares: Postgres 18, RustFS 1.0.5 and an OpenTelemetry Collector.</summary>
/// <remarks>
/// <para>
/// Started once per run, before the first feature (see <see cref="TestRunHooks"/>), because a container start costs seconds and a database or a
/// bucket costs milliseconds: every scenario gets its own database and bucket on these (see
/// <see cref="RegistryScenario"/>), so sharing the servers does not share state. The images are the ones the AppHost
/// and the production compose file run.
/// </para>
/// <para>
/// Docker may be shared with other work, so the containers get Docker's random names plus the
/// <see cref="Label"/> label, and are only ever removed by this class or by Testcontainers' Ryuk reaper, which removes
/// them if the run dies before disposing them.
/// </para>
/// </remarks>
public static class RegistryInfrastructure
{
    /// <summary>The label on every container this suite starts.</summary>
    public const string Label = "dev.protostar.registry-acceptance";

    private const int S3Port = 9000;
    private const string ObjectStoreAccessKey = "acceptance-access-key";
    private const string ObjectStoreSecretKey = "acceptance-secret-key-0123456789abcdefghij";

    private static PostgreSqlContainer? _postgres;
    private static IContainer? _objectStore;
    private static IContainer? _collector;

    /// <summary>The token signing and encryption certificates, as the production host loads them.</summary>
    public static TokenCertificateFiles Certificates { get; private set; } = null!;

    private static readonly Lock StartLock = new();
    private static Task? _started;

    /// <summary>Starts the containers the first time it is called; every later call waits for that same start.</summary>
    /// <remarks>Features run in parallel, and each calls it before its first scenario.</remarks>
    public static Task StartAsync()
    {
        lock (StartLock)
            return _started ??= StartContainersAsync();
    }

    private static async Task StartContainersAsync()
    {
        Certificates = TokenCertificateFiles.Create();

        _postgres = new PostgreSqlBuilder("postgres:18")
            .WithLabel(Label, "postgres")
            .Build();

        _objectStore = new ContainerBuilder("rustfs/rustfs:1.0.5")
            .WithLabel(Label, "objectstore")
            .WithEnvironment("RUSTFS_ACCESS_KEY", ObjectStoreAccessKey)
            .WithEnvironment("RUSTFS_SECRET_KEY", ObjectStoreSecretKey)
            .WithPortBinding(S3Port, assignRandomHostPort: true)
            // Not /health, which answers 200 while S3 requests still get 503. Serving, S3 refuses an anonymous listing.
            .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(r => r.ForPort(S3Port).ForPath("/").ForStatusCode(System.Net.HttpStatusCode.Forbidden)))
            .Build();

        _collector = TelemetryCollector.Build(Label);

        await Task.WhenAll(_postgres.StartAsync(), _objectStore.StartAsync(), _collector.StartAsync());
    }

    public static async Task StopAsync()
    {
        if (_postgres is not null)
            await _postgres.DisposeAsync();
        if (_objectStore is not null)
            await _objectStore.DisposeAsync();
        if (_collector is not null)
            await _collector.DisposeAsync();
        Certificates?.Dispose();
    }

    /// <summary>A connection string for <paramref name="database"/> on the shared Postgres server.</summary>
    public static string ConnectionString(string database) =>
        new NpgsqlConnectionStringBuilder(Postgres.GetConnectionString()) { Database = database }.ConnectionString;

    /// <summary>Runs <paramref name="script"/> against <paramref name="database"/> with psql inside the Postgres container, as an operator applies a script.</summary>
    /// <remarks>psql stops at the first error (<c>ON_ERROR_STOP</c>) and then exits non-zero.</remarks>
    /// <returns>psql's exit code, and its standard output and error together.</returns>
    public static async Task<(long ExitCode, string Output)> RunPsqlAsync(string database, string script)
    {
        var path = $"/tmp/{Guid.NewGuid():N}.sql";
        await Postgres.CopyAsync(System.Text.Encoding.UTF8.GetBytes(script), path);
        var username = new NpgsqlConnectionStringBuilder(Postgres.GetConnectionString()).Username!;
        var result = await Postgres.ExecAsync(
            ["psql", "--no-psqlrc", "--set", "ON_ERROR_STOP=1", "--username", username, "--dbname", database, "--file", path]);
        return (result.ExitCode ?? -1, result.Stdout + result.Stderr);
    }

    /// <summary>A connection string for the server's maintenance database, to create and drop scenario databases from.</summary>
    public static string AdminConnectionString => ConnectionString("postgres");

    public static string ObjectStoreUrl =>
        $"http://{ObjectStore.Hostname}:{ObjectStore.GetMappedPublicPort(S3Port)}";

    public static string AccessKey => ObjectStoreAccessKey;

    public static string SecretKey => ObjectStoreSecretKey;

    /// <summary>The collector's OTLP/HTTP base URL, for <c>OTEL_EXPORTER_OTLP_ENDPOINT</c>.</summary>
    public static string CollectorUrl => TelemetryCollector.Url(Collector);

    /// <summary>Everything the collector has written so far: OTLP JSON, one export request per line.</summary>
    public static Task<string> ReadCollectedAsync() => TelemetryCollector.ReadAsync(Collector);

    private static IContainer Collector =>
        _collector ?? throw new InvalidOperationException("The test run's containers have not been started.");

    private static PostgreSqlContainer Postgres =>
        _postgres ?? throw new InvalidOperationException("The test run's containers have not been started.");

    private static IContainer ObjectStore =>
        _objectStore ?? throw new InvalidOperationException("The test run's containers have not been started.");
}
