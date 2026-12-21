using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Protostar.Registry.Acceptance.Support;
using Reqnroll;
using Xunit;

namespace Protostar.Registry.Acceptance.Steps;

/// <summary>Steps for <c>CommandTelemetry.feature</c>: each command runs twice as a process of its own, without an endpoint and with one, and the two are compared.</summary>
/// <remarks>
/// The run without an endpoint goes second and on the state the first left, except for <c>migrate</c>, where that would be
/// another command (nothing to apply): it exits 0 and prints nothing either way.
/// </remarks>
[Binding]
public sealed class CommandTelemetrySteps : IAsyncDisposable
{
    private const string Password = "canary-database-password";

    private readonly RegistryScenario _scenario;
    private readonly Dictionary<string, string> _settings = new() { ["Logging:LogLevel:Default"] = "Information" };
    private readonly string _instance = Guid.NewGuid().ToString("N");
    private RegistryScenario? _owner;
    private RecordingOtlpEndpoint? _endpoint;
    private CommandRun? _with;
    private CommandRun? _without;
    private CollectedSpan? _root;

    public CommandTelemetrySteps(RegistryScenario scenario) => _scenario = scenario;

    private CommandRun With => _with ?? throw new InvalidOperationException("No command has run.");

    private CommandRun Without => _without ?? throw new InvalidOperationException("No command has run.");

    [Given("a running registry, and an empty database whose registry is pointed at its bucket")]
    public async Task GivenAnotherRegistrysBucket()
    {
        _owner = new RegistryScenario();
        await _owner.StartAsync();
        await _scenario.CreateDatabaseAsync();
        _settings["ObjectStore:Bucket"] = _owner.Bucket;
    }

    [When("the operator runs {string} with a collector")]
    public Task WhenTheOperatorRuns(string command) => RunBothAsync(command, RegistryInfrastructure.CollectorUrl);

    [When("the operator runs {string} with a collector and a database that refuses connections")]
    public Task WhenTheDatabaseRefuses(string command)
    {
        _settings["ConnectionStrings:registrydb"] = $"Host=127.0.0.1;Port={ClosedPort()};Database=none;Username=none;Password={Password};GSS Encryption Mode=Disable";
        return RunBothAsync(command, RegistryInfrastructure.CollectorUrl);
    }

    [When("the operator stops {string} with SIGTERM while it waits for a database that does not answer")]
    public async Task WhenTheOperatorStops(string command)
    {
        using var database = new TcpListener(IPAddress.Loopback, 0);
        database.Start();
        var port = ((IPEndPoint)database.LocalEndpoint).Port;
        _settings["ConnectionStrings:registrydb"] = $"Host=127.0.0.1;Port={port};Database=none;Username=none;Password={Password};GSS Encryption Mode=Disable;Timeout=100";

        // Connected means the command is at work, so its telemetry has started.
        var connections = new List<TcpClient>();
        async Task Stop(int process)
        {
            using var bounded = new CancellationTokenSource(TimeSpan.FromMinutes(1));
            connections.Add(await database.AcceptTcpClientAsync(bounded.Token));
            using var kill = Process.Start("kill", ["-TERM", process.ToString(System.Globalization.CultureInfo.InvariantCulture)]);
            await kill.WaitForExitAsync(bounded.Token);
        }

        await RunBothAsync(command, RegistryInfrastructure.CollectorUrl, Stop);
        connections.ForEach(connection => connection.Dispose());
    }

    [When("the operator runs {string} with an endpoint that answers")]
    public Task WhenTheEndpointAnswers(string command) => RunAgainstOwnEndpointAsync(command, answers: true);

    [When("the operator runs {string} with an endpoint that accepts and never answers")]
    public Task WhenTheEndpointHangs(string command) => RunAgainstOwnEndpointAsync(command, answers: false);

    [When("the operator runs {string} with an endpoint that refuses connections")]
    public Task WhenTheEndpointRefuses(string command) => RunBothAsync(command, $"http://127.0.0.1:{ClosedPort()}");

    [Then("it exits as it does without a collector, with {int}")]
    public void ThenItExitsTheSameWith(int code)
    {
        Assert.True(With.ExitCode == code, $"It exited with {With.ExitCode}:\n{With.Output}{With.Error}");
        Assert.Equal(code, Without.ExitCode);
    }

    [Then("it exits as it does without a collector, and not with 0")]
    public void ThenItFailsTheSame()
    {
        Assert.NotEqual(0, With.ExitCode);
        Assert.Equal(Without.ExitCode, With.ExitCode);
    }

    [Then("the collector holds its trace: {string}, status {string}, over the database's spans")]
    public async Task ThenTheCollectorHoldsItsTraceOverTheDatabase(string name, string status)
    {
        await ThenTheCollectorHoldsItsTrace(name, status);
        Assert.Contains((await CollectedAsync()).Spans, span => span.TraceId == _root!.TraceId && span.Scope == "Npgsql");
    }

    [Then("the collector holds its trace: {string}, status {string}")]
    public async Task ThenTheCollectorHoldsItsTrace(string name, string status)
    {
        var collected = await CollectedAsync(c => c.Spans.Any(span => span.Name == name));
        _root = Assert.Single(collected.Spans, span => span.ParentSpanId == "");
        Assert.Equal(name, _root.Name);
        Assert.Equal(status, _root.Status);
        Assert.Equal(status == "Error" ? "failed" : "ok", _root.Attributes["protostar.outcome"]);
        Assert.All(collected.Spans, span => Assert.Equal(_root.TraceId, span.TraceId));
    }

    [Then("in that trace the log line {string}")]
    public Task ThenInThatTraceTheLogLine(string text) => ThenInThatTraceTheLogLineAt("Information", text);

    [Then("in that trace the {string} log line {string}")]
    public async Task ThenInThatTraceTheLogLineAt(string severity, string text)
    {
        bool Is(CollectedLog log) => log.TraceId == _root!.TraceId && log.Severity == severity && log.Body.Contains(text, StringComparison.Ordinal);
        Assert.Contains((await CollectedAsync(c => c.Logs.Any(Is))).Logs, log => Is(log));
    }

    [Then("the command served nothing and added no sign-in client")]
    public async Task ThenItServedNothing()
    {
        Assert.DoesNotContain("Now listening", With.Output + With.Error);
        Assert.DoesNotContain("Application started", With.Output + With.Error);
        Assert.Equal("0", (await _scenario.QueryAsync("""SELECT count(*)::text FROM "OpenIddictApplications" """))[0][0]);
    }

    [Then("nothing exported holds the database password")]
    public async Task ThenNoPassword() => Assert.Empty((await CollectedAsync()).Locate(Password));

    [Then("the endpoint received {string}")]
    public void ThenTheEndpointReceived(string signals) => Assert.Equal(signals, string.Join(", ", _endpoint!.Signals));

    [Then("it took at most {int} seconds longer than without one")]
    public void ThenItTookAtMost(int seconds) =>
        Assert.True(With.Elapsed - Without.Elapsed < TimeSpan.FromSeconds(seconds), $"{With.Elapsed} with the endpoint, {Without.Elapsed} without.");

    [Then("its standard output is the same, byte for byte")]
    public void ThenTheOutputIsTheSame()
    {
        Assert.NotEmpty(With.Output);
        Assert.Equal(Without.Output, With.Output);
    }

    public async ValueTask DisposeAsync()
    {
        if (_endpoint is not null)
            await _endpoint.DisposeAsync();
        if (_owner is not null)
            await _owner.DisposeAsync();
    }

    private async Task RunAgainstOwnEndpointAsync(string command, bool answers)
    {
        _endpoint = new RecordingOtlpEndpoint();
        await _endpoint.StartAsync(answers);
        await RunBothAsync(command, _endpoint.Url);
        // Or the scenario would pass with a command that never tried to export.
        Assert.NotEmpty(_endpoint.Signals);
    }

    private async Task RunBothAsync(string command, string endpoint, Func<int, Task>? whileRunning = null)
    {
        const string held = "600000";
        _with = await _scenario.RunCommandLineAsync(command.Split(' '), new Dictionary<string, string>(_settings)
        {
            ["OTEL_EXPORTER_OTLP_ENDPOINT"] = endpoint,
            ["OTEL_EXPORTER_OTLP_PROTOCOL"] = "http/protobuf",
            ["OTEL_RESOURCE_ATTRIBUTES"] = $"service.instance.id={_instance}",
            ["OTEL_BSP_SCHEDULE_DELAY"] = held,
            ["OTEL_BLRP_SCHEDULE_DELAY"] = held,
            ["OTEL_METRIC_EXPORT_INTERVAL"] = held,
        }, whileRunning);
        _without = await _scenario.RunCommandLineAsync(command.Split(' '), _settings, whileRunning);
    }

    // The command has ended, so what it exported is with the collector; only the collector's own file is waited for.
    private async Task<CollectedTelemetry> CollectedAsync(Func<CollectedTelemetry, bool>? until = null)
    {
        var waiting = Stopwatch.StartNew();
        while (true)
        {
            var collected = CollectedTelemetry.Parse(await RegistryInfrastructure.ReadCollectedAsync(), _instance);
            if (until is null || until(collected) || waiting.Elapsed > TimeSpan.FromSeconds(20))
                return collected;
            await Task.Delay(100);
        }
    }

    private static int ClosedPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
