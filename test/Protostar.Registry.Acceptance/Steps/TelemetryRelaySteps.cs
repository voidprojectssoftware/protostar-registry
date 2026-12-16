using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Protostar.Registry.Acceptance.Support;
using Reqnroll;
using Xunit;

namespace Protostar.Registry.Acceptance.Steps;

/// <summary>Steps for <c>TelemetryRelay.feature</c>: OTLP sent to the registry's relay, read back from the run's collector by its own trace id.</summary>
/// <remarks>
/// The registry under test exports to the collector over <c>http/protobuf</c>, so it relays. Its own spans are not sampled and its
/// metrics not exported, so the collector holds little of it; the scenarios select by trace ids they made and wait with
/// <see cref="CollectedTelemetry.WaitForAsync"/>.
/// </remarks>
[Binding]
public sealed class TelemetryRelaySteps
{
    private const string Problems = "https://protostar.dev/problems/";
    private const string TracesPath = "/v1/telemetry/v1/traces";
    private const string LogsPath = "/v1/telemetry/v1/logs";

    private readonly RegistryScenario _scenario;
    private readonly AccessTokenSteps _tokens;
    private ActivityTraceId _traceId;
    private ActivitySpanId _spanId;
    private HttpResponseMessage? _response;
    private Guid? _machine;
    private RecordingOtlpEndpoint? _endpoint;
    private TimeSpan _answeredAfter;

    public TelemetryRelaySteps(RegistryScenario scenario, AccessTokenSteps tokens)
    {
        _scenario = scenario;
        _tokens = tokens;
    }

    /// <summary>Settings that make the registry relay to the run's collector while sending almost nothing of its own there.</summary>
    public static Dictionary<string, string> RelaySettings() => new()
    {
        ["OTEL_EXPORTER_OTLP_ENDPOINT"] = RegistryInfrastructure.CollectorUrl,
        ["OTEL_EXPORTER_OTLP_PROTOCOL"] = "http/protobuf",
        ["OTEL_TRACES_SAMPLER"] = "always_off",
        ["OTEL_METRICS_EXPORTER"] = "none",
    };

    [Given("a running registry that relays telemetry to the collector")]
    public Task GivenARelayingRegistry() => _scenario.StartAsync(settings: RelaySettings());

    [Given("a running registry that relays telemetry to the collector, taking at most {int} bytes a request")]
    public Task GivenASizeLimitedRelay(int bytes)
    {
        var settings = RelaySettings();
        settings["TelemetryRelay:MaxRequestBytes"] = bytes.ToString();
        return _scenario.StartAsync(settings: settings);
    }

    [Given("a running registry that relays telemetry to the collector, taking {int} requests a minute from each caller")]
    public Task GivenARateLimitedRelay(int requests)
    {
        var settings = RelaySettings();
        settings["TelemetryRelay:RequestsPerMinute"] = requests.ToString();
        return _scenario.StartAsync(settings: settings);
    }

    [Given("a running registry that relays telemetry to the collector inline")]
    public Task GivenAnInlineRelay()
    {
        var settings = RelaySettings();
        settings["TelemetryRelay:Mode"] = "inline";
        return _scenario.StartAsync(settings: settings);
    }

    [Given("an OTLP endpoint that records what it receives before it answers")]
    public Task GivenARecordingEndpoint() => StartEndpointAsync(answers: true);

    [Given("an OTLP endpoint that never answers")]
    public Task GivenASilentEndpoint() => StartEndpointAsync(answers: false);

    [Given("a running registry that relays telemetry inline to that endpoint")]
    public Task GivenAnInlineRelayToTheEndpoint() => StartInlineToEndpointAsync(null);

    [Given("a running registry that relays telemetry inline to that endpoint, giving up on a forward after {int} second(s)")]
    public Task GivenAnInlineRelayWithTimeout(int seconds) => StartInlineToEndpointAsync(TimeSpan.FromSeconds(seconds));

    [AfterScenario]
    public async Task StopEndpointAsync()
    {
        if (_endpoint is not null)
            await _endpoint.DisposeAsync();
    }

    [Given("{word} has registered a machine")]
    public async Task GivenRegisteredMachine(string login) => _machine = await _scenario.User(login).EnsureMachineAsync();

    // ---- sending --------------------------------------------------------------------------------------------------

    [When("{word}'s token {string} sends a span over OTLP protobuf claiming to be another owner and machine")]
    public async Task WhenTheTokenSendsASpan(string login, string token)
    {
        NewIds();
        using var http = TokenClient(_tokens.Value(token));
        var body = OtlpRequests.Traces(_traceId, _spanId, "hook.pre-tool-use",
            resource: [("protostar.owner.id", Guid.NewGuid().ToString()), ("protostar.machine.id", Guid.NewGuid().ToString())]);
        _response = await http.PostAsync(TracesPath, OtlpRequests.Content(body));
    }

    [When("{word} sends a log record as gzipped OTLP JSON naming that machine")]
    public async Task WhenSendsALogRecord(string login)
    {
        NewIds();
        var body = OtlpRequests.LogsJson(_traceId, _spanId, "hook finished", resource: [("protostar.machine.id", Guid.NewGuid().ToString())]);
        using var request = new HttpRequestMessage(HttpMethod.Post, LogsPath) { Content = OtlpRequests.Content(body, "application/json", gzip: true) };
        request.Headers.Add("Protostar-Machine", _machine!.Value.ToString());
        _response = await _scenario.User(login).Http.SendAsync(request);
    }

    [When("{word} sends a span")]
    public async Task WhenSendsASpan(string login)
    {
        NewIds();
        var started = Stopwatch.StartNew();
        _response = await _scenario.User(login).Http.PostAsync(TracesPath, OtlpRequests.Content(OtlpRequests.Traces(_traceId, _spanId, "hook.stop")));
        _answeredAfter = started.Elapsed;
    }

    [When("{word} sends {int} spans")]
    public async Task WhenSendsSpans(string login, int count)
    {
        for (var i = 0; i < count; i++)
            Assert.Equal(HttpStatusCode.Accepted, (await SendSpanAsync(_scenario.User(login).Http)).StatusCode);
    }

    [Then("the relay answered {int}")]
    public async Task ThenTheRelayAnswered(int status) =>
        Assert.True((int)_response!.StatusCode == status, $"The relay answered {(int)_response.StatusCode}: {await _response.Content.ReadAsStringAsync()}");

    [Then("the relay answered {int} after at least {int} second(s) and well within {int}")]
    public async Task ThenTheRelayAnsweredAfter(int status, int atLeast, int within)
    {
        await ThenTheRelayAnswered(status);
        Assert.True(_answeredAfter >= TimeSpan.FromSeconds(atLeast) && _answeredAfter < TimeSpan.FromSeconds(within),
            $"The relay answered after {_answeredAfter.TotalSeconds:0.0} s.");
    }

    // ---- what arrived ---------------------------------------------------------------------------------------------

    [Then("the collector holds that span, with its own trace and span ids, under {word}'s user id and the machine of the token {string}")]
    public async Task ThenTheCollectorHoldsTheSpan(string login, string token)
    {
        var span = await SpanAsync();
        Assert.Equal(_spanId.ToHexString(), span.SpanId);
        Assert.Equal("", span.ParentSpanId);
        Assert.Equal("hook.pre-tool-use", span.Name);
        Assert.Equal(await UserIdAsync(login), span.Resource["protostar.owner.id"]);
        Assert.Equal(_tokens.MachineIdOf(token).ToString(), span.Resource["protostar.machine.id"]);
    }

    [Then("the endpoint already held that span when the relay answered")]
    public void ThenTheEndpointAlreadyHeldTheSpan()
    {
        // Read straight after the answer, with no wait: inline mode forwards before it answers, so the span must be there.
        Span<byte> traceId = stackalloc byte[16];
        _traceId.CopyTo(traceId);
        Assert.True(_endpoint!.CountHolding(traceId) > 0, "The relay answered before the endpoint received the span.");
    }

    [Then("the endpoint received that span once")]
    public void ThenTheEndpointReceivedTheSpanOnce()
    {
        Span<byte> traceId = stackalloc byte[16];
        _traceId.CopyTo(traceId);
        Assert.Equal(1, _endpoint!.CountHolding(traceId));
    }

    [Then("the span kept the client's service name")]
    public async Task ThenTheSpanKeptItsServiceName() =>
        Assert.Equal(OtlpRequests.ServiceName, (await SpanAsync()).Resource["service.name"]);

    [Then("the collector holds that log record under {word}'s user id and that machine")]
    public async Task ThenTheCollectorHoldsTheLogRecord(string login)
    {
        var collected = await CollectedTelemetry.WaitForAsync(_scenario.Factory.Services, c => c.LogsOf(_traceId).Count > 0);
        var record = Assert.Single(collected.LogsOf(_traceId));
        Assert.Equal("hook finished", record.Body);
        Assert.Equal(_spanId.ToHexString(), record.SpanId);
        Assert.Equal(OtlpRequests.ServiceName, record.Resource["service.name"]);
        Assert.Equal(await UserIdAsync(login), record.Resource["protostar.owner.id"]);
        Assert.Equal(_machine!.Value.ToString(), record.Resource["protostar.machine.id"]);
    }

    // ---- refusals -------------------------------------------------------------------------------------------------

    [Then("a span sent without signing in is answered {int}")]
    public async Task ThenAnonymousIsRefused(int status)
    {
        using var http = _scenario.CreateAnonymousClient();
        Assert.Equal(status, (int)(await SendSpanAsync(http)).StatusCode);
    }

    [Then("a span naming a machine {word} has not registered is answered {int} with problem {string}")]
    public async Task ThenUnknownMachineIsRefused(string login, int status, string problem)
    {
        NewIds();
        using var request = new HttpRequestMessage(HttpMethod.Post, TracesPath) { Content = OtlpRequests.Content(OtlpRequests.Traces(_traceId, _spanId, "unknown")) };
        request.Headers.Add("Protostar-Machine", Guid.NewGuid().ToString());
        await AssertProblemAsync(await _scenario.User(login).Http.SendAsync(request), status, problem);
    }

    [Then("a span sent as {string} by {word} is answered {int} with problem {string}")]
    public async Task ThenWrongMediaTypeIsRefused(string mediaType, string login, int status, string problem)
    {
        NewIds();
        var content = OtlpRequests.Content(OtlpRequests.Traces(_traceId, _spanId, "wrong-type"), mediaType);
        await AssertProblemAsync(await _scenario.User(login).Http.PostAsync(TracesPath, content), status, problem);
    }

    [Then("a body from {word} that is not OTLP is answered {int} with problem {string}")]
    public async Task ThenNotOtlpIsRefused(string login, int status, string problem) =>
        await AssertProblemAsync(await _scenario.User(login).Http.PostAsync(TracesPath, OtlpRequests.Content([0x0A, 0x7F, 0x01])), status, problem);

    [Then("a span from {word} with {int} bytes of attributes is answered {int} with problem {string}")]
    public async Task ThenTooLargeIsRefused(string login, int bytes, int status, string problem) =>
        await AssertProblemAsync(await _scenario.User(login).Http.PostAsync(TracesPath, OtlpRequests.Content(LargeSpan(bytes))), status, problem);

    [Then("the same span from {word} gzipped below {int} bytes is answered {int} with problem {string}")]
    public async Task ThenTooLargeUncompressedIsRefused(string login, int limit, int status, string problem)
    {
        var content = OtlpRequests.Content(LargeSpan(limit + 1000), gzip: true);
        Assert.True((await content.ReadAsByteArrayAsync()).Length < limit, "The gzipped span must be under the limit as sent.");
        await AssertProblemAsync(await _scenario.User(login).Http.PostAsync(TracesPath, content), status, problem);
    }

    [Then("{word}'s next span is answered {int} with problem {string} and a Retry-After")]
    public async Task ThenRateLimited(string login, int status, string problem)
    {
        var response = await SendSpanAsync(_scenario.User(login).Http);
        Assert.True(response.Headers.RetryAfter?.Delta is { } delta && delta > TimeSpan.Zero, "A 429 carries Retry-After in seconds.");
        await AssertProblemAsync(response, status, problem);
    }

    [Then("{word}'s span is answered {int}")]
    public async Task ThenSpanAnswered(string login, int status) =>
        Assert.Equal(status, (int)(await SendSpanAsync(_scenario.User(login).Http)).StatusCode);

    [Then("the meta does not list the capability {string}")]
    public async Task ThenTheMetaDoesNotList(string capability)
    {
        using var http = _scenario.CreateAnonymousClient();
        var meta = (await http.GetFromJsonAsync<JsonObject>("/v1/meta"))!;
        Assert.DoesNotContain(capability, meta["capabilities"]!.AsArray().Select(c => c!.GetValue<string>()));
    }

    [Then("a span {word} sends is answered {int} with problem {string}")]
    public async Task ThenSpanRefused(string login, int status, string problem) =>
        await AssertProblemAsync(await SendSpanAsync(_scenario.User(login).Http), status, problem);

    [Then("a log record {word} sends is answered {int} with problem {string}")]
    public async Task ThenLogRecordRefused(string login, int status, string problem)
    {
        NewIds();
        var content = OtlpRequests.Content(OtlpRequests.LogsJson(_traceId, _spanId, "refused"), "application/json");
        await AssertProblemAsync(await _scenario.User(login).Http.PostAsync(LogsPath, content), status, problem);
    }

    // ---- helpers --------------------------------------------------------------------------------------------------

    /// <summary>Sends one small span through the relay with <paramref name="http"/> and returns the answer.</summary>
    public static Task<HttpResponseMessage> SendSpanAsync(HttpClient http) =>
        http.PostAsync(TracesPath, OtlpRequests.Content(OtlpRequests.Traces(ActivityTraceId.CreateRandom(), ActivitySpanId.CreateRandom(), "probe")));

    private async Task StartEndpointAsync(bool answers)
    {
        _endpoint = new RecordingOtlpEndpoint();
        await _endpoint.StartAsync(answers);
    }

    private Task StartInlineToEndpointAsync(TimeSpan? forwardTimeout)
    {
        var settings = RelaySettings();
        settings["OTEL_EXPORTER_OTLP_ENDPOINT"] = _endpoint!.Url;
        settings["TelemetryRelay:Mode"] = "inline";
        if (forwardTimeout is { } timeout)
            settings["TelemetryRelay:ForwardTimeout"] = timeout.ToString();
        return _scenario.StartAsync(settings: settings);
    }

    private void NewIds()
    {
        _traceId = ActivityTraceId.CreateRandom();
        _spanId = ActivitySpanId.CreateRandom();
    }

    private byte[] LargeSpan(int bytes)
    {
        NewIds();
        return OtlpRequests.Traces(_traceId, _spanId, "large", spanAttributes: [("padding", new string('a', bytes))]);
    }

    private async Task<CollectedSpan> SpanAsync()
    {
        var collected = await CollectedTelemetry.WaitForAsync(_scenario.Factory.Services, c => c.Trace(_traceId).Count > 0);
        return Assert.Single(collected.Trace(_traceId));
    }

    private async Task<string> UserIdAsync(string login) =>
        (await _scenario.QueryAsync($"""SELECT "Id" FROM "Users" WHERE "Login" = '{login}'"""))[0][0]!;

    private HttpClient TokenClient(string token)
    {
        var http = _scenario.CreateAnonymousClient();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return http;
    }

    private static async Task AssertProblemAsync(HttpResponseMessage response, int status, string problem)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True((int)response.StatusCode == status, $"Expected {status}, got {(int)response.StatusCode}: {body}");
        Assert.Equal(Problems + problem, JsonNode.Parse(body)!["type"]!.GetValue<string>());
    }
}
