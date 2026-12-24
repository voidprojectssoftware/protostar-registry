using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using ModelContextProtocol.Client;
using Protostar.Registry.Acceptance.Support;
using Reqnroll;
using Xunit;

namespace Protostar.Registry.Acceptance.Steps;

/// <summary>Steps for <c>Telemetry.feature</c>: requests sent from inside a span the scenario started, read back from the collector by that span's trace id.</summary>
/// <remarks>
/// <para>
/// The shape is the CLI's: a span of the caller's own (the CLI's command span, an agent's span) is current while the
/// request goes out, the HttpClient instrumentation makes the client span under it and sends its traceparent, and the
/// registry continues the trace. The registry runs on Kestrel here, so the request crosses a real socket. The caller's
/// own span comes from no <see cref="ActivitySource"/> and is not exported; the HTTP client span is, because the host's
/// tracer provider listens to HttpClient in this process.
/// </para>
/// <para>
/// Assertions wait, bounded, for the span they need (<see cref="CollectedTelemetry.WaitForAsync"/>), and assertions that
/// something is absent read after the positive ones have passed.
/// </para>
/// </remarks>
[Binding]
public sealed class TelemetrySteps
{
    private const string StoreMessage = "The specified key does not exist";

    private readonly RegistryScenario _scenario;
    private readonly Dictionary<string, (string Revision, long Length)> _registered = new();
    private readonly List<(string Request, CallerSpan Caller)> _requests = [];
    private CallerSpan? _caller;
    private HttpResponseMessage? _response;
    private string? _sessionKey;
    private string? _canary;
    private McpClient? _mcp;
    private string? _mcpToken;
    private string? _unresolvableHost;
    private string? _resolverMessage;

    public TelemetrySteps(RegistryScenario scenario) => _scenario = scenario;

    private RegistryUser Alice => _scenario.User("alice");

    private CallerSpan Caller => _caller ?? throw new InvalidOperationException("No request in this scenario carried a traceparent.");

    [Given("a running registry exporting its telemetry to the collector")]
    public Task GivenARegistryExportingTelemetry()
    {
        // Before the host starts, so its console logger writes through the capture.
        CapturedConsole.Install();
        return _scenario.StartAsync(kestrel: true, settings: ExportingSettings());
    }

    private static Dictionary<string, string> ExportingSettings() => new()
    {
        // The standard variables, as a deployment sets them (docs/reference/settings.md), here through configuration.
        ["OTEL_EXPORTER_OTLP_ENDPOINT"] = RegistryInfrastructure.CollectorUrl,
        ["OTEL_EXPORTER_OTLP_PROTOCOL"] = "http/protobuf",
        // With an instance id of the host's own, so the scenario reads only the spans this host exported (CollectedTelemetry).
        ["OTEL_RESOURCE_ATTRIBUTES"] = CollectedTelemetry.InstanceSettings("deployment.environment.name=acceptance"),
        ["OTEL_BSP_SCHEDULE_DELAY"] = "100",
        ["OTEL_BLRP_SCHEDULE_DELAY"] = "100",
        // Information, not the suite's Warning: the canary scenario checks every line an operator would ship.
        ["Logging:LogLevel:Default"] = "Information",
    };

    [AfterScenario(Order = 0)]
    public async Task DisposeMcpAsync()
    {
        if (_mcp is not null)
            await _mcp.DisposeAsync();
        _mcp = null;
    }

    // ---- requests --------------------------------------------------------------------------------------------------

    [When("alice pushes the skill {string} from inside a span of her own")]
    public async Task WhenAlicePushesTraced(string name) =>
        _response = await Traced($"push {name}", () => Alice.PushSkillAsync(name));

    [Given("alice has pushed the skill {string} twice")]
    public async Task GivenPushedTwice(string name)
    {
        Assert.Equal(HttpStatusCode.Created, (await Alice.PushSkillAsync(name)).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await Alice.PushSkillAsync(name, baseVersion: 1)).StatusCode);
    }

    [When("alice pushes {string} on base version {int} from inside a span of her own")]
    public async Task WhenAlicePushesOnBase(string name, int baseVersion) =>
        _response = await Traced($"push {name} on {baseVersion}", () => Alice.PushSkillAsync(name, baseVersion));

    [Then("the push answered {int}")]
    [Then("the append answered {int}")]
    public async Task ThenAnswered(int status) =>
        Assert.True((int)_response!.StatusCode == status, $"Answered {(int)_response.StatusCode}: {await _response.Content.ReadAsStringAsync()}");

    [Given("alice has registered the session {string}")]
    public async Task GivenRegistered(string key)
    {
        var machineId = await Alice.EnsureMachineAsync();
        var registered = await Alice.Http.PutAsJsonAsync($"/v1/transcripts/{RegistryUser.Harness}/{key}", new { kind = "session", machineId, sourcePath = $"/home/alice/.claude/projects/demo/{key}.jsonl" });
        Assert.True(registered.IsSuccessStatusCode, $"Registering answered {(int)registered.StatusCode}");
        var position = (await registered.Content.ReadFromJsonAsync<JsonObject>())!;
        _registered[key] = (position["revision"]!.ToString(), position["length"]!.GetValue<long>());
        _sessionKey = key;
    }

    [When("alice appends a chunk to that session from inside a span of her own")]
    public async Task WhenAliceAppends()
    {
        var key = _sessionKey!;
        var (revision, length) = _registered[key];
        _response = await Traced("append", () => Alice.AppendPromptAsync(key, "Deploy the staging branch.", int.Parse(revision), length));
    }

    [Given("alice has backed up the session {string}")]
    public async Task GivenBackedUp(string key)
    {
        await Alice.BackUpSessionAsync("Summarise the incident report.", key);
        _sessionKey = key;
    }

    [Given("that session's content is gone from the object store")]
    public async Task GivenContentGone()
    {
        using var s3 = new AmazonS3Client(
            new BasicAWSCredentials(RegistryInfrastructure.AccessKey, RegistryInfrastructure.SecretKey),
            new AmazonS3Config { ServiceURL = RegistryInfrastructure.ObjectStoreUrl, ForcePathStyle = true, AuthenticationRegion = "us-east-1" });
        var listed = await s3.ListObjectsV2Async(new ListObjectsV2Request { BucketName = _scenario.Bucket, Prefix = "transcripts/" });
        Assert.NotEmpty(listed.S3Objects ?? []);
        foreach (var blob in listed.S3Objects!)
            await s3.DeleteObjectAsync(_scenario.Bucket, blob.Key);
    }

    [When("alice downloads that session from inside a span of her own")]
    public async Task WhenAliceDownloads() =>
        _response = await Traced("download", () => Alice.Http.GetAsync($"/v1/transcripts/{RegistryUser.Harness}/{_sessionKey}/content"));

    [Then("the download failed with {int}")]
    public void ThenDownloadFailed(int status) => Assert.Equal(status, (int)_response!.StatusCode);

    // ---- trace shape -----------------------------------------------------------------------------------------------

    [Then("the trace holds the server span {string} as the child of alice's HTTP client span, under her own span")]
    public async Task ThenServerSpan(string name)
    {
        var server = await ServerSpanAsync();
        Assert.Equal(name, server.Name);
    }

    [Then("the trace holds {string} as the child of the server span, with:")]
    public async Task ThenChildOfServer(string name, Table table)
    {
        var server = await ServerSpanAsync();
        var span = await SpanAsync(name, s => s.ParentSpanId == server.SpanId, $"as the child of {server.Name}");
        AssertAttributes(span, table);
    }

    [Then("the trace holds a Client span of the {string} source under {string}, with {string} {string}")]
    public async Task ThenClientOfSourceUnder(string source, string ancestor, string key, string value)
    {
        var parent = await SpanAsync(ancestor);
        var collected = await CollectedAsync(c => Descendants(c, parent).Any(s => s.Scope == source && s.Kind == "Client"));
        var spans = Descendants(collected, parent).Where(s => s.Scope == source && s.Kind == "Client").ToList();
        Assert.True(spans.Count > 0, $"No Client span of {source} under {ancestor}. The trace:\n{Describe(collected)}");
        Assert.All(spans, s => Assert.Equal(value, s[key]));
    }

    [Then("the trace holds a Client span {string} under {string}, with:")]
    public async Task ThenClientSpanUnder(string name, string ancestor, Table table)
    {
        var parent = await SpanAsync(ancestor);
        var collected = await CollectedAsync(c => Descendants(c, parent).Any(s => s.Name == name));
        var span = Descendants(collected, parent).FirstOrDefault(s => s.Name == name && s.Kind == "Client");
        Assert.True(span is not null, $"No Client span {name} under {ancestor}. The trace:\n{Describe(collected)}");
        AssertAttributes(span!, table);
    }

    [Then("{string} names the scenario's bucket and a key made of ids")]
    public async Task ThenBucketAndKey(string name)
    {
        var span = await SpanAsync(name);
        Assert.Equal(_scenario.Bucket, span["aws.s3.bucket"]);
        // transcripts/{owner}/{transcript}/r{revision}/{offset}-{chunk}.jsonl.zst: Guids, numbers and fixed words only.
        Assert.Matches(@"^transcripts/[0-9a-f-]{32,36}/[0-9a-f-]{32,36}/r\d+/\d+-[0-9a-f-]{32,36}\.jsonl\.zst$", span["aws.s3.key"]);
    }

    [Then("every span the registry made for the request has status Unset")]
    public async Task ThenAllUnset()
    {
        var server = await ServerSpanAsync();
        // Waits for a span under the server span, not only the server span itself: they need not arrive in one export (#310).
        var collected = await CollectedAsync(c => Descendants(c, server).Any());
        var spans = Descendants(collected, server).Prepend(server).ToList();
        Assert.True(spans.Count > 1, $"The server span has nothing under it:\n{Describe(collected)}");
        Assert.True(spans.All(s => s.Status == "Unset"), $"Spans not Unset:\n{Describe(collected)}");
    }

    [Then("alice's HTTP client span has status Error with {string} {string}, as the HTTP conventions ask of a client")]
    public async Task ThenClientSpanError(string key, string value)
    {
        var server = await ServerSpanAsync();
        var collected = await CollectedAsync(_ => true);
        var client = collected.Trace(Caller.TraceId).Single(s => s.SpanId == server.ParentSpanId);
        Assert.Equal("Error", client.Status);
        Assert.Equal(value, client[key]);
    }

    [Then("every span of the trace names the service {string} and the environment {string}")]
    public async Task ThenServiceName(string service, string environment)
    {
        await ServerSpanAsync();
        var collected = await CollectedAsync(_ => true);
        Assert.All(collected.Trace(Caller.TraceId), s =>
        {
            Assert.Equal(service, s.Resource.GetValueOrDefault("service.name"));
            // From OTEL_RESOURCE_ATTRIBUTES, as docs/reference/settings.md sets it.
            Assert.Equal(environment, s.Resource.GetValueOrDefault("deployment.environment.name"));
        });
    }

    // ---- failure ---------------------------------------------------------------------------------------------------

    [Then("the server span of the trace has status Error")]
    public async Task ThenServerError()
    {
        var server = await ServerSpanAsync();
        Assert.Equal("Error", server.Status);
    }

    [Then("{string} has status Error with {string} {string}")]
    public async Task ThenSpanError(string name, string key, string value)
    {
        var span = await SpanAsync(name);
        Assert.Equal("Error", span.Status);
        Assert.Equal(value, span[key]);
    }

    [Then("{string} has status Error and one {string} event of type {string} with a stack trace and no message")]
    public async Task ThenExceptionEvent(string name, string eventName, string type)
    {
        var span = await SpanAsync(name);
        Assert.Equal("Error", span.Status);
        var recorded = Assert.Single(span.Events, e => e.Name == eventName);
        Assert.Equal(type, recorded.Attributes.GetValueOrDefault("exception.type"));
        Assert.False(string.IsNullOrEmpty(recorded.Attributes.GetValueOrDefault("exception.stacktrace")), "The exception event has no stack trace.");
        Assert.True(string.IsNullOrEmpty(recorded.Attributes.GetValueOrDefault("exception.message")),
            $"The exception event records the library's message: {recorded.Attributes.GetValueOrDefault("exception.message")}");
    }

    [Then("the store's own message {string} appears nowhere in the collected telemetry")]
    public async Task ThenMessageNowhere(string message)
    {
        Assert.Equal(StoreMessage, message);
        var collected = await CollectedAsync(c => c.LogsOf(Caller.TraceId).Any(l => l.Severity == "Error"));
        // Only this trace's spans and records: another scenario's failure is not this one's.
        var leaks = collected.Trace(Caller.TraceId).Where(s => s.ToString().Contains(message) || s.Events.Any(e => e.Attributes.Values.Any(v => v.Contains(message))))
            .Select(s => s.Name)
            .Concat(collected.LogsOf(Caller.TraceId).Where(l => l.Body.Contains(message) || l.Attributes.Values.Any(v => v.Contains(message))).Select(l => "log: " + l.Body))
            .ToList();
        Assert.True(leaks.Count == 0, $"The store's message was exported in: {string.Join("; ", leaks)}");
    }

    [Then("an Error log record carries the trace's id and the server span's id")]
    public async Task ThenErrorLog()
    {
        var server = await ServerSpanAsync();
        // Waits for the boundary's record itself: a library's own Error record (EF's failed command) can come first.
        var collected = await CollectedAsync(c => c.LogsOf(Caller.TraceId).Any(l => l.Severity == "Error" && l.SpanId == server.SpanId));
        var errors = collected.LogsOf(Caller.TraceId).Where(l => l.Severity == "Error").ToList();
        Assert.True(errors.Count > 0, $"No Error log record in trace {Caller.TraceId}. Its records: {string.Join("; ", collected.LogsOf(Caller.TraceId))}");
        Assert.Contains(errors, l => l.SpanId == server.SpanId);
    }

    [Then("that log record names the exception's type and not its message")]
    public async Task ThenLogNamesType()
    {
        var collected = await CollectedAsync(c => c.LogsOf(Caller.TraceId).Any(l => l.Severity == "Error"));
        var error = collected.LogsOf(Caller.TraceId).First(l => l.Severity == "Error");
        Assert.Equal("Amazon.S3.Model.NoSuchKeyException", error.Attributes.GetValueOrDefault("exception.type"));
        Assert.True(string.IsNullOrEmpty(error.Attributes.GetValueOrDefault("exception.message")),
            $"The log record carries the library's message: {error.Attributes.GetValueOrDefault("exception.message")}");
    }

    // ---- library messages (#193) -----------------------------------------------------------------------------------

    [Given("the database refuses every new skill with the canary as its error message")]
    public async Task GivenDatabaseRefusesSkills()
    {
        // A real failure from Postgres: Npgsql's PostgresException then carries the canary as its message (P0001), EF
        // wraps it in a DbUpdateException, and nothing in the registry handles it, so the push answers 500. The scenario's
        // own command is not traced: the host's tracer provider listens to Npgsql in the whole process, and this SQL is
        // the test's, holding the canary on purpose.
        using var untraced = OpenTelemetry.SuppressInstrumentationScope.Begin();
        await _scenario.ExecuteAsync($"""
            CREATE FUNCTION acceptance_refuse_skill() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN RAISE EXCEPTION '{_canary}'; END $$;
            CREATE TRIGGER acceptance_refuse_skill BEFORE INSERT ON "Skills" FOR EACH ROW EXECUTE FUNCTION acceptance_refuse_skill();
            """);
    }

    [Given("the registry's object store is a host that does not resolve")]
    public async Task GivenUnresolvableObjectStore()
    {
        // .invalid never resolves (RFC 6761), and a fresh name makes the HttpClient's message unique to this run.
        _unresolvableHost = $"objectstore-{Guid.NewGuid():N}.invalid";
        try
        {
            await Dns.GetHostAddressesAsync(_unresolvableHost);
            Assert.Fail($"{_unresolvableHost} resolved.");
        }
        catch (System.Net.Sockets.SocketException resolving)
        {
            // The resolver's own words on this machine ("Name or service not known" with glibc), not a guess at them.
            _resolverMessage = resolving.Message;
        }

        await _scenario.StopAsync();
        var settings = ExportingSettings();
        settings["ObjectStore:ServiceUrl"] = $"http://{_unresolvableHost}:9000";
        // The store went away after the registry had started on it: without the marker it would not start at all.
        var marker = (await _scenario.QueryAsync("""SELECT "StoreId" FROM "ObjectStoreFolders" """)).Single()[0]!;
        await _scenario.StartAsync(services => RememberedMarkerStore.AddTo(services, marker), settings, kestrel: true);
        await _scenario.SignInAsync("alice");
    }

    [Then("the trace holds the registry's Client span of the {string} source to that host, with status Error")]
    public async Task ThenClientSpanToHost(string source)
    {
        bool ToHost(CollectedSpan s) => s.Scope == source && s.Kind == "Client" && s["server.address"] == _unresolvableHost;
        var collected = await CollectedAsync(c => c.Trace(Caller.TraceId).Any(ToHost));
        var spans = collected.Trace(Caller.TraceId).Where(ToHost).ToList();
        Assert.True(spans.Count > 0, $"No {source} Client span to {_unresolvableHost}. The trace:\n{Describe(collected)}");
        Assert.All(spans, s => Assert.Equal("Error", s.Status));
    }

    [Then("the resolver's message appears nowhere in the trace's spans, events or log records")]
    public async Task ThenResolverMessageNowhereInTrace()
    {
        var collected = await CollectedAsync(c => c.LogsOf(Caller.TraceId).Any(l => l.Severity == "Error"));
        var message = _resolverMessage!;
        var leaks = collected.Trace(Caller.TraceId)
            .Where(s => s.ToString().Contains(message) || s.Events.Any(e => e.Attributes.Values.Any(v => v.Contains(message))))
            .Select(s => s.Scope + " " + s.Name + ": " + string.Join("; ", s.Events.Select(e => string.Join(", ", e.Attributes))))
            .Concat(collected.LogsOf(Caller.TraceId)
                .Where(l => l.Body.Contains(message) || l.Attributes.Values.Any(v => v.Contains(message)))
                .Select(l => "log: " + l.Body))
            .ToList();
        Assert.True(leaks.Count == 0, $"The resolver's message \"{message}\" was exported in:\n{string.Join("\n", leaks)}");
    }

    [Then("no exported value holds the resolver's message for that host")]
    public async Task ThenNoResolverMessageForHost()
    {
        // The HttpClient's own message names the host, which only this scenario used: "Name or service not known (host:9000)".
        var needle = $"{_resolverMessage} ({_unresolvableHost}";
        var collected = await CollectedAsync(_ => true);
        var hits = collected.Locate(needle);
        Assert.True(hits.Count == 0, $"\"{needle}\" was exported in:\n{string.Join("\n", hits)}");
        Assert.DoesNotContain(needle, collected.Raw);
    }

    [Then("the console wrote an Error line carrying the trace's id")]
    public async Task ThenConsoleErrorLine()
    {
        var traceId = Caller.TraceId.ToHexString();
        // The console logger writes from its own queue, so the line may come a moment after the response.
        var deadline = System.Diagnostics.Stopwatch.StartNew();
        while (!ConsoleLinesOfTrace().Any(IsErrorLine) && deadline.Elapsed < TimeSpan.FromSeconds(20))
            await Task.Delay(100);
        Assert.True(ConsoleLinesOfTrace().Any(IsErrorLine),
            $"No Error console line carries trace {traceId}. Its lines:\n{string.Join("\n", ConsoleLinesOfTrace())}");

        static bool IsErrorLine(string line) => line.Contains("\"LogLevel\":\"Error\"", StringComparison.Ordinal);
    }

    [Then("the console wrote an Error line of the failed database command carrying the trace's id")]
    public async Task ThenConsoleCommandErrorLine()
    {
        // The shipped Warning level for EF's command category drops each executed command, not a failed one (#344).
        var traceId = Caller.TraceId.ToHexString();
        var deadline = System.Diagnostics.Stopwatch.StartNew();
        while (!ConsoleLinesOfTrace().Any(IsCommandError) && deadline.Elapsed < TimeSpan.FromSeconds(20))
            await Task.Delay(100);
        Assert.True(ConsoleLinesOfTrace().Any(IsCommandError),
            $"No Error console line of {DatabaseCommandCategory} carries trace {traceId}. Its lines:\n{string.Join("\n", ConsoleLinesOfTrace())}");

        static bool IsCommandError(string line) =>
            line.Contains("\"LogLevel\":\"Error\"", StringComparison.Ordinal) && line.Contains($"\"Category\":\"{DatabaseCommandCategory}\"", StringComparison.Ordinal);
    }

    [Then("the console holds no Information line of the request's database commands")]
    public void ThenNoCommandLines()
    {
        // EF writes one "Executed DbCommand" line at Information per query, which flooded the hosted logs: about 48,000 in
        // a 90-minute backup. The shipped appsettings.json keeps the category at Warning, so a failed command still shows (#344).
        var commands = ConsoleLinesOfTrace()
            .Where(l => l.Contains("\"LogLevel\":\"Information\"", StringComparison.Ordinal)
                && l.Contains($"\"Category\":\"{DatabaseCommandCategory}\"", StringComparison.Ordinal))
            .ToList();
        Assert.True(commands.Count == 0, $"{commands.Count} database command lines at Information, such as:\n{string.Join("\n", commands.Take(3))}");
    }

    private const string DatabaseCommandCategory = "Microsoft.EntityFrameworkCore.Database.Command";

    [Then("no console line holds the canary")]
    public void ThenNoConsoleCanary() => AssertNoConsoleLineHolds(_canary!);

    [Then("no console line holds the resolver's message")]
    public void ThenNoConsoleResolverMessage()
    {
        AssertNoConsoleLineHolds($"{_resolverMessage} ({_unresolvableHost}");
        var leaks = ConsoleLinesOfTrace().Where(l => l.Contains(_resolverMessage!, StringComparison.Ordinal)).ToList();
        Assert.True(leaks.Count == 0, $"The console wrote the resolver's message in:\n{string.Join("\n", leaks)}");
    }

    [Then("the console holds no Information line from the exporter's HttpClient or its resilience pipeline")]
    public void ThenNoExporterNoise()
    {
        // Every export goes through an HttpClient with the standard resilience handler, which at Information writes two
        // HttpClient lines and a Polly line per export; the shipped levels keep those categories at Warning (#193).
        var noise = CapturedConsole.Lines
            .Where(l => l.Contains("\"LogLevel\":\"Information\"", StringComparison.Ordinal)
                && (l.Contains("\"Category\":\"System.Net.Http.HttpClient.", StringComparison.Ordinal) || l.Contains("\"Category\":\"Polly\"", StringComparison.Ordinal)))
            .ToList();
        Assert.True(noise.Count == 0, $"{noise.Count} exporter lines at Information, such as:\n{string.Join("\n", noise.Take(3))}");
    }

    private static void AssertNoConsoleLineHolds(string needle)
    {
        var leaks = CapturedConsole.Lines.Where(l => l.Contains(needle, StringComparison.Ordinal)).ToList();
        Assert.True(leaks.Count == 0, $"The console wrote \"{needle}\" in:\n{string.Join("\n", leaks)}");
    }

    /// <summary>The console's JSON lines that carry this scenario's trace id (the formatter writes it in the line's scope).</summary>
    private IReadOnlyList<string> ConsoleLinesOfTrace()
    {
        var traceId = Caller.TraceId.ToHexString();
        return CapturedConsole.Lines.Where(l => l.Contains(traceId, StringComparison.Ordinal)).ToList();
    }

    // ---- canary ----------------------------------------------------------------------------------------------------

    [Given("a canary made for this run")]
    public void GivenCanary() => _canary = "canary" + Guid.NewGuid().ToString("N");

    [When("alice pushes a skill whose body holds the canary, from inside a span of her own")]
    public async Task WhenPushCanarySkill()
    {
        var manifest = $"---\nname: canary-skill\ndescription: Holds {_canary} in its description.\n---\nThe body holds {_canary} too.\n";
        var response = await Traced("skill push", () => Alice.PushSkillFilesAsync(new Dictionary<string, byte[]> { ["SKILL.md"] = Encoding.UTF8.GetBytes(manifest) }));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    [When("alice backs up a memory file holding the canary, from a checkout whose remote URL carries the canary as its password")]
    public async Task WhenPushCanaryMemory()
    {
        var facts = RegistryUser.GitFolder("/home/alice/src/canary-repo", RegistryUser.NewCommit());
        facts["remotes"] = new JsonArray(new JsonObject { ["name"] = "origin", ["url"] = $"https://alice:{_canary}@example.com/org/canary-repo.git" });
        await Traced("memory push", async () =>
        {
            await Alice.PushMemoryAsync(facts, "notes/deploy.md", $"The deploy key note: {_canary}\n");
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
    }

    [When("alice backs up a session whose transcript holds the canary")]
    public async Task WhenBackUpCanarySession() =>
        await Traced("session backup", async () =>
        {
            _sessionKey = await Alice.BackUpSessionAsync($"The production password is {_canary}, keep it safe.");
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

    [When("alice reads that session back")]
    public async Task WhenReadSessionBack()
    {
        var response = await Traced("session read", () => Alice.Http.GetAsync($"/v1/transcripts/{RegistryUser.Harness}/{_sessionKey}/content"));
        Assert.Contains(_canary!, await response.Content.ReadAsStringAsync());
    }

    [When("alice searches for the canary and finds the session")]
    public async Task WhenSearchCanary()
    {
        var response = await Traced("search", () => Alice.Http.GetAsync($"/v1/search?q={_canary}"));
        Assert.True(response.IsSuccessStatusCode, $"Search answered {(int)response.StatusCode}");
        // Found, so the canary went through the index and the query really searched for it.
        Assert.Contains(_sessionKey!, await response.Content.ReadAsStringAsync());
    }

    [When("alice searches for the canary over MCP")]
    public async Task WhenSearchCanaryOverMcp()
    {
        await GivenConnectedOverMcp();
        var result = await CallAsAgentAsync("mcp search", "search", new Dictionary<string, object?> { ["query"] = _canary });
        Assert.NotEqual(true, result.IsError);
    }

    [When("alice signs in again with a code verifier that holds the canary, from inside a span of her own")]
    public async Task WhenSignInWithCanaryVerifier()
    {
        // 71 unreserved characters, within PKCE's 43 to 128. The authorization request carries only its hash.
        var verifier = $"{_canary}.{Guid.NewGuid():N}";
        await Traced("sign-in", async () =>
        {
            await _scenario.IssueTokenAsync("alice", "protostar-cli", "openid profile registry", verifier: verifier);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
    }

    [When("alice asks for tokens with a refresh token that holds the canary, from inside a span of her own")]
    public async Task WhenRefreshWithCanary()
    {
        var response = await Traced("refused refresh", () => Alice.Http.PostAsync("/connect/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["client_id"] = "protostar-cli",
            ["refresh_token"] = $"{_canary}.{_canary}",
        })));
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.BadRequest && body.Contains("invalid_grant", StringComparison.Ordinal),
            $"/connect/token answered {(int)response.StatusCode}: {body}");
    }

    [Then("the refused request's trace holds a log record at Information or above that names {string}")]
    public async Task ThenRefusalLogged(string error)
    {
        // The operator's evidence of a refused sign-in (#337): an expired or redeemed refresh token reads as invalid_grant here.
        static bool Names(CollectedLog log, string error) =>
            log.SeverityNumber >= 9 && (log.Body.Contains(error, StringComparison.Ordinal) || log.Attributes.Values.Contains(error));
        var collected = await CollectedAsync(c => c.LogsOf(Caller.TraceId).Any(l => Names(l, error)));
        Assert.True(collected.LogsOf(Caller.TraceId).Any(l => Names(l, error)),
            $"No log record at Information or above names {error} in trace {Caller.TraceId}. Its records:\n{string.Join("\n", collected.LogsOf(Caller.TraceId))}");
    }

    [Then("each of those requests left a trace at the collector")]
    public async Task ThenEachLeftATrace()
    {
        // A registry Server span in each, so the check below reads what the registry exported for every one of them.
        static bool Served(CollectedTelemetry c, CallerSpan caller) => c.Trace(caller.TraceId).Any(s => s.Kind == "Server");
        var collected = await CollectedAsync(c => _requests.All(r => Served(c, r.Caller)));
        var missing = _requests.Where(r => !Served(collected, r.Caller)).Select(r => r.Request).ToList();
        Assert.True(missing.Count == 0, $"No telemetry for: {string.Join(", ", missing)}");
    }

    [Then("no exported value holds the canary")]
    public async Task ThenNoCanary()
    {
        var collected = await CollectedAsync(_ => true);
        var hits = collected.Locate(_canary!);
        Assert.True(hits.Count == 0, $"The canary was exported in:\n{string.Join("\n", hits)}");
        Assert.DoesNotContain(_canary!, collected.Raw);
    }

    [Then("no exported value holds alice's access tokens")]
    public async Task ThenNoToken()
    {
        var collected = await CollectedAsync(_ => true);
        foreach (var (which, token) in new[] { ("CLI", Alice.Http.DefaultRequestHeaders.Authorization!.Parameter!), ("MCP", _mcpToken!) })
        {
            var hits = collected.Locate(token);
            Assert.True(hits.Count == 0, $"Alice's {which} access token was exported in:\n{string.Join("\n", hits)}");
            Assert.DoesNotContain(token, collected.Raw);
        }
    }

    // ---- MCP -------------------------------------------------------------------------------------------------------

    [Given("alice is connected over MCP with an access token for it")]
    public async Task GivenConnectedOverMcp()
    {
        if (_mcp is not null)
            return;
        _mcpToken = await _scenario.IssueTokenAsync("alice", "protostar-mcp", "registry:read", new Uri(_scenario.BaseAddress, "/mcp").ToString());
        _mcp = await RegistryMcp.ConnectAsync(_scenario, _mcpToken);
    }

    [When("alice's agent calls {string} inside a span of its own")]
    public async Task WhenAgentCalls(string tool)
    {
        var result = await CallAsAgentAsync(tool, tool, new Dictionary<string, object?>());
        Assert.NotEqual(true, result.IsError);
    }

    [Then("the trace holds the Server span {string} under the agent's span")]
    public async Task ThenMcpServerSpan(string name)
    {
        var agent = Caller.SpanId.ToHexString();
        CollectedSpan? Server(IReadOnlyList<CollectedSpan> trace) => trace.FirstOrDefault(s => s.Name == name && s.Kind == "Server");
        // The SDK client's own span sits between: the agent's span, then tools/call (Client), then tools/call (Server). The
        // client's span can reach the collector in a later export than the Server span (#310), so the wait is for the whole
        // chain: it ends at the agent's span, or at a root, never at a parent not collected yet.
        var collected = await CollectedAsync(c => c.Trace(Caller.TraceId) is var t && Server(t) is { } s && ChainUp(t, s, agent).Settled);
        var trace = collected.Trace(Caller.TraceId);
        var span = Server(trace);
        Assert.True(span is not null, $"No Server span {name} in the agent's trace {Caller.TraceId}. The trace:\n{Describe(collected)}");
        Assert.Equal("Experimental.ModelContextProtocol", span!.Scope);
        var (chain, reached, _) = ChainUp(trace, span, agent);
        Assert.True(reached, $"{name} is not under the agent's span {agent}: {string.Join(" <- ", chain.Select(s => s.Name + " " + s.Kind))}. The trace:\n{Describe(collected)}");
    }

    [Then("the trace holds {string} under {string}")]
    public async Task ThenUnder(string name, string ancestor)
    {
        var parent = await SpanAsync(ancestor, s => s.Kind == "Server");
        var collected = await CollectedAsync(c => Descendants(c, parent).Any(s => s.Name == name));
        Assert.True(Descendants(collected, parent).Any(s => s.Name == name), $"No {name} under {ancestor}. The trace:\n{Describe(collected)}");
    }

    // ---- helpers ---------------------------------------------------------------------------------------------------

    /// <summary>Calls <paramref name="tool"/> inside a span of the agent's own, as an agent that traces does.</summary>
    /// <remarks>
    /// The MCP SDK client starts its own Client span under <see cref="Activity.Current"/> and writes that span's
    /// traceparent into the request's <c>_meta</c>, replacing any the caller put there, so the agent's span is made
    /// current rather than written into <c>_meta</c> by hand. The agent's span is not exported (no source); its ids are what
    /// the scenario selects by.
    /// </remarks>
    private async Task<ModelContextProtocol.Protocol.CallToolResult> CallAsAgentAsync(string request, string tool, Dictionary<string, object?> arguments)
    {
        using var agent = StartCallerSpan(request, "agent");
        return await _mcp!.CallToolAsync(tool, arguments);
    }

    /// <summary>Sends a request from inside a span of alice's own, as the CLI sends each request from inside its command span.</summary>
    /// <remarks>
    /// Her client's HttpClient span is made under that span and its traceparent goes out on the request, as the CLI's does.
    /// Her own span is not exported (it comes from no source); its ids are what the scenario selects by.
    /// </remarks>
    private async Task<HttpResponseMessage> Traced(string request, Func<Task<HttpResponseMessage>> send)
    {
        using var span = StartCallerSpan(request, "alice");
        return await send();
    }

    private Activity StartCallerSpan(string request, string who)
    {
        var span = new Activity(who);
        span.SetParentId(ActivityTraceId.CreateRandom(), ActivitySpanId.CreateRandom(), ActivityTraceFlags.Recorded);
        span.Start();
        _caller = new CallerSpan(span.TraceId, span.SpanId);
        _requests.Add((request, _caller));
        return span;
    }

    private Task<CollectedTelemetry> CollectedAsync(Func<CollectedTelemetry, bool> until) =>
        CollectedTelemetry.WaitForAsync(_scenario.Factory.Services, until);

    /// <summary>The registry's server span for the request: the Server span whose parent is the caller's span.</summary>
    private async Task<CollectedSpan> ServerSpanAsync()
    {
        var caller = Caller.SpanId.ToHexString();
        bool IsServer(CollectedSpan span, IReadOnlyList<CollectedSpan> trace) =>
            span.Kind == "Server" && trace.Any(client => client.SpanId == span.ParentSpanId && client.Kind == "Client" && client.ParentSpanId == caller);
        var collected = await CollectedAsync(c => c.Trace(Caller.TraceId) is var t && t.Any(s => IsServer(s, t)));
        var trace = collected.Trace(Caller.TraceId);
        var server = trace.FirstOrDefault(s => IsServer(s, trace));
        Assert.True(server is not null, $"No Server span is the child of a Client span of the caller's span {caller}. The trace:\n{Describe(collected)}");
        return server!;
    }

    private async Task<CollectedSpan> SpanAsync(string name, Func<CollectedSpan, bool>? where = null, string? described = null)
    {
        where ??= _ => true;
        var collected = await CollectedAsync(c => c.Trace(Caller.TraceId).Any(s => s.Name == name && where(s)));
        var span = collected.Trace(Caller.TraceId).FirstOrDefault(s => s.Name == name && where(s));
        Assert.True(span is not null, $"No span {name} {described} in trace {Caller.TraceId}. The trace:\n{Describe(collected)}");
        return span!;
    }

    private static IEnumerable<CollectedSpan> Descendants(CollectedTelemetry collected, CollectedSpan ancestor)
    {
        var trace = collected.Spans.Where(s => s.TraceId == ancestor.TraceId).ToList();
        var under = new HashSet<string> { ancestor.SpanId };
        bool grew;
        do
        {
            grew = false;
            foreach (var span in trace)
                if (under.Contains(span.ParentSpanId) && under.Add(span.SpanId))
                    grew = true;
        }
        while (grew);
        return trace.Where(s => s.SpanId != ancestor.SpanId && under.Contains(s.SpanId));
    }

    /// <summary>The spans from <paramref name="span"/> up through its collected parents, as far as the trace goes.</summary>
    /// <returns>
    /// The chain, nearest first; whether it reached a span whose parent is <paramref name="ancestor"/> (a span id, which may
    /// be a span that is never exported, as the agent's is); and whether it is settled: it reached <paramref name="ancestor"/>
    /// or a root, so a later export cannot change the answer. A chain that stops at a parent id the collector has not
    /// written yet is not settled.
    /// </returns>
    private static (IReadOnlyList<CollectedSpan> Chain, bool Reached, bool Settled) ChainUp(IReadOnlyList<CollectedSpan> trace, CollectedSpan span, string ancestor)
    {
        var chain = new List<CollectedSpan>();
        for (CollectedSpan? at = span; at is not null && !chain.Contains(at); at = trace.FirstOrDefault(s => s.SpanId == at.ParentSpanId))
        {
            chain.Add(at);
            if (at.ParentSpanId == ancestor)
                return (chain, true, true);
            if (at.ParentSpanId.Length == 0)
                return (chain, false, true);
        }

        return (chain, false, false);
    }

    private static void AssertAttributes(CollectedSpan span, Table table)
    {
        foreach (var row in table.Rows)
            Assert.True(span[row["attribute"]] == row["value"], $"{span.Name}: {row["attribute"]} is '{span[row["attribute"]]}', not '{row["value"]}'. Span: {span}");
    }

    private string Describe(CollectedTelemetry collected) =>
        string.Join("\n", collected.Trace(Caller.TraceId).Select(s => "  " + s));

    /// <summary>The caller's own span, as a CLI's command span or an agent's: its trace id and span id.</summary>
    private sealed record CallerSpan(ActivityTraceId TraceId, ActivitySpanId SpanId);
}
