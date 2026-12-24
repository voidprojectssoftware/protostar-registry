using System.Buffers.Text;
using System.Net;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.OpenApi;
using Protostar.Registry.Acceptance.Support;
using Protostar.Registry.Api.Infrastructure;
using Reqnroll;
using Xunit;

namespace Protostar.Registry.Acceptance.Steps;

/// <summary>Steps for OriginSecret.feature: what does not carry the front door's secret is refused before it costs anything.</summary>
[Binding]
public sealed class OriginSecretSteps : IAsyncDisposable
{
    private const string CurrentCanary = "origin-canary-current-5b1f0c";
    private const string PreviousCanary = "origin-canary-previous-77ae21";
    private const string WrongCanary = "origin-canary-wrong-c09d4e";

    private readonly RegistryScenario _scenario;
    private readonly string _marker = "/marker-" + Guid.NewGuid().ToString("N");
    private CountingDatabaseRelay? _database;
    private RecordingOtlpEndpoint? _telemetry;
    private string? _secret;
    private int _connectionsBefore;
    private int _connectionsAfter;
    private List<Request> _requests = [];
    private List<Answer> _answers = [];
    private Exception? _startError;

    public OriginSecretSteps(RegistryScenario scenario) => _scenario = scenario;

    private sealed record Request(string Method, string Path);

    private sealed record Answer(Request Request, int Status, string Body, IReadOnlyList<string> Headers, bool BodyRead);

    [Given("a running registry whose origin secret is {string}")]
    public Task GivenAnOriginSecret(string secret) => StartAsync(secret, previous: null);

    [Given("a running registry whose origin secret is {string}, and was {string}")]
    public Task GivenARotatedOriginSecret(string secret, string previous) => StartAsync(secret, previous);

    [Given("a running registry with no origin secret")]
    public Task GivenNoOriginSecret() => StartAsync(secret: null, previous: null);

    [Given("a running registry on Kestrel with an origin secret, logging everything and exporting its telemetry")]
    public async Task GivenARegistryThatRecordsEverything()
    {
        CapturedConsole.Install();
        _telemetry = new RecordingOtlpEndpoint();
        await _telemetry.StartAsync(answers: true);
        await _scenario.StartAsync(kestrel: true, settings: new Dictionary<string, string>
        {
            ["OriginSecret:Current"] = CurrentCanary,
            ["OriginSecret:Previous"] = PreviousCanary,
            ["OTEL_EXPORTER_OTLP_ENDPOINT"] = _telemetry.Url,
            ["OTEL_EXPORTER_OTLP_PROTOCOL"] = "http/protobuf",
            ["OTEL_BSP_SCHEDULE_DELAY"] = "100",
            ["OTEL_BLRP_SCHEDULE_DELAY"] = "100",
            ["Logging:LogLevel:Default"] = "Trace",
            ["Logging:LogLevel:Microsoft.AspNetCore"] = "Trace",
            // OpenIddict (#337) and EF's commands (#344) ship at Warning; everything means their lines too.
            ["Logging:LogLevel:OpenIddict.Server"] = "Trace",
            ["Logging:LogLevel:OpenIddict.Validation"] = "Trace",
            ["Logging:LogLevel:Microsoft.EntityFrameworkCore.Database.Command"] = "Trace",
        });
    }

    [When("these requests arrive without the origin secret, each with a forged browser cookie, a token and a body")]
    public async Task WhenRequestsArriveWithoutTheSecret(DataTable requests)
    {
        _requests = requests.Rows.Select(r => new Request(r["method"], r["path"])).ToList();
        await SendAllAsync(secret: null);
    }

    [When("the readiness check on {string} arrives without the origin secret, with a forged browser cookie and a token")]
    public async Task WhenTheReadinessCheckArrives(string path)
    {
        _requests = [new Request("GET", path)];
        await SendAllAsync(secret: null);
    }

    [When("a registry is started with the origin secret setting {string} set to {string}")]
    public async Task WhenARegistryIsStartedWith(string setting, string value) =>
        _startError = await Record.ExceptionAsync(() => _scenario.StartAsync(settings: new Dictionary<string, string> { [setting] = value.Replace("\\t", "\t") }));

    [When("a request with the origin secret, one with the previous one and one with a wrong one are sent to it")]
    public async Task WhenThreeRequestsAreSent()
    {
        using var http = _scenario.CreateAnonymousClient();
        foreach (var (value, status) in new[]
                 {
                     (CurrentCanary, HttpStatusCode.NotFound), (PreviousCanary, HttpStatusCode.NotFound), (WrongCanary, HttpStatusCode.Forbidden),
                 })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, _marker + (int)status);
            request.Headers.Add(OriginSecret.Header, value);
            Assert.Equal(status, (await http.SendAsync(request)).StatusCode);
        }
    }

    [Then("requests are answered by what they present as the origin secret")]
    public async Task ThenRequestsAreAnswered(DataTable expected)
    {
        using var http = _scenario.CreateAnonymousClient();
        foreach (var row in expected.Rows)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/v1/meta");
            // Each value is a header line of its own, which TestServer hands over as separate values.
            foreach (var value in row["presented"].Split(", ", StringSplitOptions.RemoveEmptyEntries))
                request.Headers.Add(OriginSecret.Header, value);
            var response = await http.SendAsync(request);
            Assert.True(int.Parse(row["status"]) == (int)response.StatusCode, $"'{row["presented"]}' was answered {(int)response.StatusCode}");
        }
    }

    [Then("{string} answers {int} without the origin secret")]
    public async Task ThenAnswersWithoutTheSecret(string path, int status)
    {
        using var http = _scenario.CreateAnonymousClient();
        Assert.Equal(status, (int)(await http.GetAsync(path)).StatusCode);
    }

    [Then("each was answered 403 with no body and nothing saying why")]
    public void ThenEachWasRefused()
    {
        Assert.NotEmpty(_answers);
        Assert.All(_answers, a =>
        {
            Assert.True(a.Status == StatusCodes.Status403Forbidden, $"{a.Request} was answered {a.Status}");
            Assert.Empty(a.Body);
            Assert.Empty(a.Headers);
        });
    }

    [Then("it was answered {int}")]
    public void ThenItWasAnswered(int status) => Assert.Equal(status, Assert.Single(_answers).Status);

    [Then("none of their bodies were read")]
    public void ThenNoBodyWasRead() => Assert.All(_answers, a => Assert.False(a.BodyRead, $"{a.Request} had its body read"));

    [Then("the registry opened no database connection for them")]
    [Then("the registry opened no database connection for it")]
    public void ThenNoConnectionWasOpened()
    {
        Assert.True(_connectionsBefore > 0, "The registry did not start through the counting relay.");
        Assert.Equal(_connectionsBefore, _connectionsAfter);
    }

    // The control: what the refusals are compared with is a registry that does all of this for the same requests.
    [Then("the same requests with the origin secret are let through, and do read bodies and open database connections")]
    public async Task ThenTheSameRequestsAreLetThrough()
    {
        await SendAllAsync(_secret);

        Assert.All(_answers, a => Assert.True(a.Status != StatusCodes.Status403Forbidden, $"{a.Request} was answered 403"));
        Assert.Contains(_answers, a => a.BodyRead);
        Assert.True(_connectionsAfter > _connectionsBefore, "No request opened a database connection, so the count shows nothing.");
    }

    [Then("it did not start, and the error names {string}")]
    public void ThenItDidNotStart(string name)
    {
        var error = Assert.IsType<InvalidOperationException>(_startError);
        Assert.Contains(name, error.Message);
    }

    [Then("the telemetry holds the three requests")]
    public async Task ThenTheTelemetryHoldsTheRequests()
    {
        // A request's span ends after its answer has gone out, so wait for the last one's (the refused one's) to arrive.
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (_telemetry!.CountHolding("origin-secret"u8) == 0 && DateTime.UtcNow < deadline)
            await Task.Delay(50);
        CollectedTelemetry.Flush(_scenario.Factory.Services);

        Assert.True(_telemetry!.CountHolding(Encoding.UTF8.GetBytes(_marker + 404)) > 0, "The accepted requests were not exported.");
        Assert.True(_telemetry.CountHolding(Encoding.UTF8.GetBytes(_marker + 403)) > 0, "The refused request was not exported.");
        Assert.True(_telemetry.CountHolding("origin-secret"u8) > 0, "The refusal was not recorded on its span.");
        Assert.Contains(_scenario.Factory.Logs.Entries, e => e.Message.Contains(_marker));
        Assert.Contains(CapturedConsole.Lines, l => l.Contains(_marker));
    }

    [Then("neither the logs, the console nor the telemetry hold any of the three values")]
    public void ThenNothingHoldsTheValues()
    {
        foreach (var value in new[] { CurrentCanary, PreviousCanary, WrongCanary })
        {
            Assert.DoesNotContain(_scenario.Factory.Logs.Entries, e => e.Message.Contains(value) || e.Exception?.ToString().Contains(value) == true);
            Assert.DoesNotContain(CapturedConsole.Lines, l => l.Contains(value));
            Assert.Equal(0, _telemetry!.CountHolding(Encoding.UTF8.GetBytes(value)));
        }
    }

    [Then("the API document holds neither accepted value")]
    public async Task ThenTheApiDocumentHoldsNeither()
    {
        var provider = _scenario.Factory.Services.GetRequiredKeyedService<IOpenApiDocumentProvider>("v1");
        var json = await (await provider.GetOpenApiDocumentAsync(CancellationToken.None)).SerializeAsJsonAsync(OpenApiSpecVersion.OpenApi3_1);

        Assert.Contains("/v1/meta", json);
        Assert.DoesNotContain(CurrentCanary, json);
        Assert.DoesNotContain(PreviousCanary, json);
    }

    private async Task StartAsync(string? secret, string? previous)
    {
        await _scenario.CreateDatabaseAsync();
        _secret = secret;
        _database = new CountingDatabaseRelay(RegistryInfrastructure.ConnectionString(_scenario.Database));
        var settings = new Dictionary<string, string> { ["ConnectionStrings:registrydb"] = _database.ConnectionString };
        if (secret is not null)
            settings["OriginSecret:Current"] = secret;
        if (previous is not null)
            settings["OriginSecret:Previous"] = previous;
        await _scenario.StartAsync(settings: settings);
    }

    // Straight into TestServer, because an HttpClient's own sending of the body would hide whether the registry read it.
    private async Task SendAllAsync(string? secret)
    {
        var cookie = await ForgedCookieAsync();
        _answers = [];
        _connectionsBefore = _database!.Connections;
        foreach (var request in _requests)
        {
            var body = new WatchedBody(Encoding.UTF8.GetBytes("grant_type=authorization_code&client_id=protostar-cli&code=none"));
            HttpContext context;
            try
            {
                context = await _scenario.Factory.Server.SendAsync(http =>
                {
                    http.Request.Method = request.Method;
                    http.Request.Scheme = "https";
                    http.Request.Host = new HostString("localhost");
                    http.Request.Path = request.Path;
                    http.Request.Headers.Cookie = cookie;
                    http.Request.Headers.Authorization = "Bearer not-a-token";
                    http.Request.ContentType = "application/x-www-form-urlencoded";
                    http.Request.ContentLength = body.Length;
                    http.Request.Body = body;
                    if (secret is not null)
                        http.Request.Headers[OriginSecret.Header] = secret;
                });
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                // TestServer hands over what Kestrel would answer 500 to, such as a GitHub callback nobody started. It was let through.
                _answers.Add(new Answer(request, StatusCodes.Status500InternalServerError, e.Message, [], body.WasRead));
                continue;
            }

            using var reader = new StreamReader(context.Response.Body);
            var text = await reader.ReadToEndAsync();
            _answers.Add(new Answer(request, context.Response.StatusCode, text, context.Response.Headers.Select(h => h.Key).ToList(), body.WasRead));
        }

        _connectionsAfter = _database.Connections;
    }

    // A sign-in cookie that names a Data Protection key nobody has, which anyone can make. A registry that looks at it reads its keys
    // from the database again, in case another instance added that key; a real cookie's key is already in memory and would show
    // nothing. The test-only sign-in that makes the real one runs in front of the registry's pipeline, so it needs no origin secret.
    private async Task<string> ForgedCookieAsync()
    {
        using var http = _scenario.Factory.CreateDefaultClient(new Uri("https://localhost"));
        var response = await http.GetAsync($"{AcceptanceSignIn.Path}?login=ada");
        response.EnsureSuccessStatusCode();
        var (name, value) = response.Headers.GetValues("Set-Cookie").Select(c => c.Split(';')[0].Split('=', 2)).Select(c => (c[0], c[1])).Single();

        // Four bytes of header, then the key's id.
        var ticket = Base64Url.DecodeFromChars(value);
        Guid.NewGuid().TryWriteBytes(ticket.AsSpan(4));
        return $"{name}={Base64Url.EncodeToString(ticket)}";
    }

    public async ValueTask DisposeAsync()
    {
        if (_telemetry is not null)
            await _telemetry.DisposeAsync();
        if (_database is not null)
            await _database.DisposeAsync();
    }

    private sealed class WatchedBody(byte[] content) : MemoryStream(content)
    {
        public bool WasRead { get; private set; }

        public override int Read(byte[] buffer, int offset, int count)
        {
            WasRead = true;
            return base.Read(buffer, offset, count);
        }

        public override int Read(Span<byte> buffer)
        {
            WasRead = true;
            return base.Read(buffer);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            WasRead = true;
            return base.ReadAsync(buffer, offset, count, cancellationToken);
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            WasRead = true;
            return base.ReadAsync(buffer, cancellationToken);
        }
    }
}
