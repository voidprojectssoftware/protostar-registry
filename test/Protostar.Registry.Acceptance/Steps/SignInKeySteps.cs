using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.OpenApi;
using Protostar.Registry.Acceptance.Support;
using Protostar.Registry.Api.Identity;
using Reqnroll;
using Xunit;

namespace Protostar.Registry.Acceptance.Steps;

/// <summary>Steps for SignInKey.feature: what alice was given before a registry got, changed or lost its sign-in key, and whether it still works.</summary>
[Binding]
[Scope(Feature = "A registry with a sign-in key recognises what it made without asking its database")]
public sealed class SignInKeySteps(RegistryScenario scenario) : IAsyncDisposable
{
    private const string CliSignIn =
        "/connect/authorize?response_type=code&client_id=protostar-cli&redirect_uri=http%3A%2F%2F127.0.0.1%2Fcallback&scope=openid%20registry" +
        "&code_challenge=E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM&code_challenge_method=S256";

    private readonly string _marker = "/sign-in-key-" + Guid.NewGuid().ToString("N");
    private readonly Dictionary<string, string> _keys = [];
    private readonly Dictionary<string, JsonObject> _tokens = [];
    private readonly List<string> _answers = [];
    private Dictionary<string, string> _settings = [];
    private string _cookie = "";
    private string _cli = "";
    private JsonObject? _replaced;
    private RecordingOtlpEndpoint? _telemetry;
    private Exception? _startError;

    [Given("a registry with the sign-in key {string}")]
    [When("the registry is restarted with the sign-in key {string}")]
    public Task StartWithKeyAsync(string key) => RestartAsync(new() { [SignInKey.Setting] = Key(key) });

    [Given("a registry with no sign-in key")]
    [When("the registry is restarted with no sign-in key")]
    public Task StartWithoutKeyAsync() => RestartAsync([]);

    [When("the registry is restarted with the sign-in key {string}, and {string} as the previous one")]
    public Task StartWithBothAsync(string key, string previous) =>
        RestartAsync(new() { [SignInKey.Setting] = Key(key), [SignInKey.PreviousSetting] = Key(previous) });

    [Given("a registry on Kestrel with a sign-in key and a previous one, logging everything and exporting its telemetry")]
    public async Task GivenARegistryThatRecordsEverything()
    {
        CapturedConsole.Install();
        _telemetry = new RecordingOtlpEndpoint();
        await _telemetry.StartAsync(answers: true);
        await scenario.StartAsync(kestrel: true, settings: new Dictionary<string, string>
        {
            [SignInKey.Setting] = Key("key"),
            [SignInKey.PreviousSetting] = Key("previous"),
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

    [When("a second instance with the same settings starts")]
    public void WhenASecondInstanceStarts() => scenario.StartSecondInstance(settings: _settings);

    [Given("alice has signed in with her browser and the CLI, and made the access token {string}")]
    public async Task GivenAliceUsesIt(string name)
    {
        _cli = (await scenario.SignInAsync("alice")).Http.DefaultRequestHeaders.Authorization!.Parameter!;
        using var browser = scenario.CreateAnonymousClient(allowAutoRedirect: false);
        using var signedIn = await browser.GetAsync($"{AcceptanceSignIn.Path}?login=alice");
        _cookie = signedIn.Headers.GetValues("Set-Cookie").Single().Split(';')[0];
        await MakeTokenAsync(name);
    }

    [When("she makes the access token {string}")]
    public async Task MakeTokenAsync(string name)
    {
        using var http = Client(_cli);
        using var response = await http.PostAsJsonAsync("/v1/access-tokens", new { name });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        _tokens[name] = (await response.Content.ReadFromJsonAsync<JsonObject>())!;
    }

    [When("she revokes the access token {string} with her CLI and makes it again")]
    public async Task WhenSheReplacesIt(string name)
    {
        using var http = Client(_cli);
        _replaced = _tokens[name];
        Assert.Equal(HttpStatusCode.NoContent, (await http.DeleteAsync($"/v1/access-tokens/{_replaced["accessToken"]!["id"]}")).StatusCode);
        await MakeTokenAsync(name);
    }

    [Then("it knows her browser")]
    public Task ThenItKnowsHerBrowser() => AssertBrowserAsync(scenario.Factory, known: true);

    [Then("the second instance knows her browser")]
    public Task ThenTheSecondKnowsHerBrowser() => AssertBrowserAsync(scenario.SecondFactory, known: true);

    [Then("her browser has to sign in again")]
    public Task ThenSheSignsInAgain() => AssertBrowserAsync(scenario.Factory, known: false);

    [Then("it takes the access token {string}")]
    public Task ThenItTakes(string name) => AssertTakesAsync(scenario.Factory, name);

    [Then("the second instance takes the access token {string}")]
    public Task ThenTheSecondTakes(string name) => AssertTakesAsync(scenario.SecondFactory, name);

    [Then("the access token {string} is refused on the API and on \\/mcp, with the advice to make a new one")]
    public async Task ThenItIsRefused(string name)
    {
        using var http = Client(Value(name));
        using var api = await http.GetAsync("/v1/access-tokens/current");
        using var mcp = await http.PostAsJsonAsync("/mcp", new { jsonrpc = "2.0", id = 1, method = "tools/list" });
        foreach (var refused in new[] { api, mcp })
        {
            Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
            var problem = (await refused.Content.ReadFromJsonAsync<JsonObject>())!;
            Assert.Equal(AccessTokenProblemTypes.Refused, problem["type"]!.GetValue<string>());
            Assert.Contains("make a new one", problem["title"]!.GetValue<string>());
        }
    }

    [Then("her CLI is still signed in")]
    public async Task ThenHerCliIsSignedIn()
    {
        using var http = Client(_cli);
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/v1/projects")).StatusCode);
    }

    [Then("the new access token has the machine of the old one")]
    public void ThenTheSameMachine() =>
        Assert.Equal(_replaced!["accessToken"]!["machineId"]!.GetValue<Guid>(), Assert.Single(_tokens).Value["accessToken"]!["machineId"]!.GetValue<Guid>());

    // At Information, not Warning: every cold start says it, and it matters only at the first with the key (registry#335).
    [Then("its log says that access tokens made without {string} are refused")]
    public void ThenTheLogSays(string settings) =>
        Assert.Single(scenario.Factory.Logs.Entries, e => e.Level == LogLevel.Information && e.Message.Contains($"Access tokens made without {settings} are refused"));

    [Then("no Data Protection key was ever put in the database")]
    public async Task ThenNoKeyInTheDatabase() => Assert.Empty(await scenario.QueryAsync("""SELECT "Id" FROM "DataProtectionKeys" """));

    [When("^a registry is started with (SignIn:\\w+) set to \"(.*)\"$")]
    public async Task WhenStartedWith(string setting, string value)
    {
        var settings = new Dictionary<string, string> { [SignInKey.Setting] = Key("key") };
        settings[setting] = value;
        _startError = await Record.ExceptionAsync(() => scenario.StartAsync(settings: settings));
    }

    [Then("it does not start, and the error names {string} and does not show {string}")]
    public void ThenItDoesNotStart(string name, string value)
    {
        var error = Assert.IsType<InvalidOperationException>(_startError);
        Assert.Contains($"{name} is set but is not", error.Message);
        if (value.Length > 0)
            Assert.DoesNotContain(value, error.ToString());
    }

    [When("her browser, the access token {string}, a made-up cookie and a made-up access token are sent to it")]
    public async Task WhenTheseAreSent(string name)
    {
        var madeUp = new string('a', Value(name).Length - AccessTokenSecret.Prefix.Length);
        foreach (var (cookie, token, path, status) in new (string?, string?, string, HttpStatusCode)[]
                 {
                     (_cookie, null, CliSignIn, HttpStatusCode.Redirect),
                     (_cookie[..^8] + "AAAAAAAA", null, CliSignIn, HttpStatusCode.Redirect),
                     (null, Value(name), "/v1/access-tokens/current", HttpStatusCode.OK),
                     (null, AccessTokenSecret.Prefix + madeUp, "/v1/access-tokens/current", HttpStatusCode.Unauthorized),
                     (null, null, _marker, HttpStatusCode.NotFound),
                 })
        {
            using var http = Client(token);
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            if (cookie is not null)
                request.Headers.Add("Cookie", cookie);
            using var response = await http.SendAsync(request);
            Assert.Equal(status, response.StatusCode);
            _answers.Add($"{response.Headers}{await response.Content.ReadAsStringAsync()}");
        }
    }

    [Then("the logs, the console and the telemetry hold those requests, and neither key nor the access token {string}")]
    public async Task ThenNothingHoldsTheKeys(string name)
    {
        // The last request's span ends after its answer has gone out.
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (_telemetry!.CountHolding(Encoding.UTF8.GetBytes(_marker)) == 0 && DateTime.UtcNow < deadline)
            await Task.Delay(50);
        CollectedTelemetry.Flush(scenario.Factory.Services);

        Assert.True(_telemetry!.CountHolding(Encoding.UTF8.GetBytes(_marker)) > 0, "The requests were not exported.");
        Assert.Contains(scenario.Factory.Logs.Entries, e => e.Message.Contains(_marker));
        Assert.Contains(CapturedConsole.Lines, l => l.Contains(_marker));
        foreach (var secret in Secrets().Append(Value(name)))
        {
            Assert.DoesNotContain(scenario.Factory.Logs.Entries, e => e.Message.Contains(secret) || e.Exception?.ToString().Contains(secret) == true);
            Assert.DoesNotContain(CapturedConsole.Lines, l => l.Contains(secret));
            Assert.Equal(0, _telemetry.CountHolding(Encoding.UTF8.GetBytes(secret)));
        }
    }

    [Then("the answers and the API document hold neither key")]
    public async Task ThenTheApiDocumentHoldsNeither()
    {
        var provider = scenario.Factory.Services.GetRequiredKeyedService<IOpenApiDocumentProvider>("v1");
        var json = await (await provider.GetOpenApiDocumentAsync(CancellationToken.None)).SerializeAsJsonAsync(OpenApiSpecVersion.OpenApi3_1);

        Assert.Contains("/v1/meta", json);
        Assert.NotEmpty(_answers);
        foreach (var secret in Secrets())
            Assert.All(_answers.Append(json), text => Assert.DoesNotContain(secret, text));
    }

    public async ValueTask DisposeAsync()
    {
        if (_telemetry is not null)
            await _telemetry.DisposeAsync();
    }

    // Each key as it is configured, and in the hexadecimal a log would show bytes in.
    private IEnumerable<string> Secrets() =>
        _keys.Values.SelectMany(k => new[] { k, Convert.ToHexString(Convert.FromBase64String(k)), Convert.ToHexStringLower(Convert.FromBase64String(k)) });

    private string Key(string name) => _keys.TryGetValue(name, out var key) ? key : _keys[name] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    private string Value(string name) => _tokens[name]["value"]!.GetValue<string>();

    private async Task RestartAsync(Dictionary<string, string> settings)
    {
        await scenario.StopAsync();
        // The registry's own Information lines too, such as the one saying which access tokens the key refuses.
        settings["Logging:LogLevel:Protostar"] = "Information";
        _settings = settings;
        await scenario.StartAsync(settings: settings);
    }

    private HttpClient Client(string? token)
    {
        var http = scenario.CreateAnonymousClient(allowAutoRedirect: false);
        if (token is not null)
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return http;
    }

    // A browser it knows gets the CLI's code at once; any other is sent to sign in.
    private async Task AssertBrowserAsync(RegistryFactory instance, bool known)
    {
        using var http = instance.CreateDefaultClient(new Uri("https://localhost"));
        using var request = new HttpRequestMessage(HttpMethod.Get, CliSignIn) { Headers = { { "Cookie", _cookie } } };
        using var response = await http.SendAsync(request);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal(known, response.Headers.Location!.ToString().StartsWith("http://127.0.0.1/callback?code=", StringComparison.Ordinal));
    }

    private async Task AssertTakesAsync(RegistryFactory instance, string name)
    {
        using var http = instance.CreateDefaultClient(new Uri("https://localhost"));
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Value(name));
        var current = await http.GetFromJsonAsync<JsonObject>("/v1/access-tokens/current");
        Assert.Equal("alice", current!["login"]!.GetValue<string>());
        Assert.Equal(name, current["accessToken"]!["name"]!.GetValue<string>());
    }
}
