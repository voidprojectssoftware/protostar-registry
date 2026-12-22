using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Protostar.Registry.Acceptance.Support;
using Protostar.Registry.Api.Identity;
using Protostar.Registry.Api.Infrastructure;
using Protostar.Registry.Api.Sessions;
using Reqnroll;
using Xunit;

namespace Protostar.Registry.Acceptance.Steps;

/// <summary>Steps for StartupOnFirstUse.feature: a cold start that opens no connection, and the checks that still come before everything.</summary>
[Binding]
[Scope(Feature = "A registry that checks on first use opens no database connection until a request needs one")]
public sealed partial class StartupOnFirstUseSteps(RegistryScenario scenario) : IAsyncDisposable
{
    private const string ForgetfulRoute = "/acceptance/forgets-proof";

    private const string Problems = "https://protostar.dev/problems/";
    private const string NewerMigration = "29991231000000_FromTheFuture";
    private const string Orphan = TranscriptChunk.BlobKeyPrefix + "nobody/orphan";

    private readonly MovableClock _clock = new();
    private readonly WatchedStore _store = new();
    private CountingDatabaseRelay? _relay;
    private string _token = "";
    private string _mcpToken = "";
    private string _accessToken = "";
    private string _invite = "";
    private string? _signInKey;
    private string _cookie = "";
    private string _signInState = "";
    private string _joinState = "";
    private readonly Queue<string> _refreshTokens = new();
    private readonly List<string> _unanswered = [];
    private HttpResponseMessage? _answer;
    private string _session = "";
    private string _tables = "";
    private string _storeId = "";
    private string _removed = "";
    private List<HttpResponseMessage> _answers = [];
    private (int ExitCode, string Output) _command;
    private Exception? _startError;

    [Given("a database and object store the registry has used, and alice's token and browser")]
    public Task GivenAUsedRegistry() => UseRegistryAsync();

    [Given("a database and object store the registry has used with a sign-in key, and alice's token and browser")]
    public Task GivenAUsedRegistryWithAKey()
    {
        _signInKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        return UseRegistryAsync();
    }

    private async Task UseRegistryAsync()
    {
        await scenario.StartAsync(_store.Install, SignInKeySettings());
        var alice = await scenario.SignInAsync("alice");
        var made = await alice.Http.PostAsJsonAsync("/v1/access-tokens", new { name = "ci" });
        _accessToken = (await made.Content.ReadFromJsonAsync<JsonObject>())!["value"]!.GetValue<string>();
        _token = alice.Http.DefaultRequestHeaders.Authorization!.Parameter!;
        _mcpToken = await scenario.IssueTokenAsync("alice", "protostar-mcp", "openid registry", resource: "https://localhost/mcp");
        _session = await alice.BackUpSessionAsync("hello");
        await using (var scope = scenario.Factory.Services.CreateAsyncScope())
            _invite = (await scope.ServiceProvider.GetRequiredService<InviteService>().MakeForOperatorAsync(false, CancellationToken.None)).Code.Value;
        using var browser = scenario.Factory.CreateDefaultClient(scenario.BaseAddress);
        var signedIn = await browser.GetAsync($"{AcceptanceSignIn.Path}?login=alice");
        _cookie = signedIn.Headers.GetValues("Set-Cookie").Single().Split(';')[0];
        if (_signInKey is not null)
        {
            // A passkey ceremony's state from another instance, which opens with the same key.
            _signInState = StateOf(await browser.PostAsync("/login/passkey/options", new FormUrlEncodedContent([])));
            _joinState = StateOf(await browser.PostAsync("/join/passkey/options",
                new FormUrlEncodedContent(new Dictionary<string, string> { ["code"] = _invite, ["name"] = "carol" })));
            // One for each run of its row: a refresh token is used up.
            _refreshTokens.Enqueue(await RefreshTokenAsync());
            _refreshTokens.Enqueue(await RefreshTokenAsync());
        }

        await scenario.StopAsync();
        _storeId = (await scenario.QueryAsync("""SELECT "StoreId" FROM "ObjectStoreFolders" """)).Single()[0]!;
        _tables = await scenario.TableRowCountsAsync();
        _relay = new CountingDatabaseRelay(RegistryInfrastructure.ConnectionString(scenario.Database));
    }

    [Given("a newer registry has migrated the database")]
    public Task GivenANewerSchema() => ChangeAsync(
        $"""INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion") VALUES ('{NewerMigration}', '10.0.8')""");

    [Given("the database lacks a migration")]
    public async Task GivenAPendingMigration()
    {
        _removed = (await scenario.AppliedMigrationsAsync())[^1];
        await ChangeAsync($"""DELETE FROM "__EFMigrationsHistory" WHERE "MigrationId" = '{_removed}'""");
    }

    [Given("the object store belongs to another database")]
    public Task GivenAForeignStore() => ChangeAsync($"""UPDATE "ObjectStoreFolders" SET "StoreId" = '{Guid.NewGuid()}'""");

    [Given("the object store holds a blob the database does not reference")]
    public async Task GivenAnOrphan()
    {
        await StartAsync("start");
        await _store.Inner!.PutAsync(Orphan, "orphan"u8.ToArray(), CancellationToken.None);
        await scenario.StopAsync();
    }

    [Given("a new instance that checks on first use")]
    public async Task GivenANewInstance()
    {
        await StartAsync("first-use");
        Assert.Equal(0, _relay!.Connections);
    }

    [Given("a new instance that checks on first use, over a database that is still waking")]
    public async Task GivenAWakingDatabase()
    {
        _relay!.Asleep = true;
        await StartAsync("first-use");
    }

    [Given("^a new instance that checks on first use, over a (database|object store) that does not answer$")]
    public async Task GivenNoAnswer(string what)
    {
        if (what == "database")
            await AllowConnectionsAsync(false);
        else
            _store.Silent = true;
        await StartAsync("first-use");
    }

    [When("it answers again")]
    public async Task WhenItAnswersAgain()
    {
        _store.Silent = false;
        await AllowConnectionsAsync(true);
    }

    [Given("an empty database the operator has migrated, with validate and first-use set")]
    public async Task GivenAMigratedDatabase()
    {
        await scenario.CreateDatabaseAsync();
        _relay = new CountingDatabaseRelay(RegistryInfrastructure.ConnectionString(scenario.Database));
        _command = await scenario.RunCommandAsync("migrate", new Dictionary<string, string> { ["Startup:Checks"] = "first-use", ["Database:Migrate"] = "validate" });
        Assert.True(_command.ExitCode == 0, _command.Output);
    }

    [Given("a new instance that checks on first use, with a route that forgets to ask for proof")]
    public async Task GivenAForgetfulRoute()
    {
        await StartAsync("first-use", forgetful: true);
        Assert.Equal(0, _relay!.Connections);
    }

    [When("that route is asked without proof")]
    public async Task WhenTheForgetfulRouteIsAsked()
    {
        using var http = Client(token: null);
        _answer = await http.GetAsync(ForgetfulRoute);
    }

    [When("that route is asked with alice's cookie")]
    public async Task WhenTheForgetfulRouteIsAskedWithACookie()
    {
        using var http = Client(token: null);
        using var request = new HttpRequestMessage(HttpMethod.Get, ForgetfulRoute);
        request.Headers.Add("Cookie", _cookie);
        _answer = await http.SendAsync(request);
    }

    [Then("it is answered {int} {string}, and the log says a route queried without proof")]
    public async Task ThenTheForgetfulRouteIsRefused(int status, string problem)
    {
        var body = await _answer!.Content.ReadAsStringAsync();
        Assert.True((int)_answer.StatusCode == status, $"Answered {(int)_answer.StatusCode}: {body}");
        Assert.Equal(Problems + problem, JsonNode.Parse(body)!["type"]!.GetValue<string>());
        Assert.False(_answer.Headers.Contains("Set-Cookie"));
        Assert.Contains(scenario.Factory.Logs.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("without proof", StringComparison.Ordinal));
    }

    [Then("it is answered {int}")]
    public async Task ThenTheForgetfulRouteIsAnswered(int status) =>
        Assert.True((int)_answer!.StatusCode == status, $"Answered {(int)_answer.StatusCode}: {await _answer.Content.ReadAsStringAsync()}");

    // The made-up credentials: none, a cookie sealed with a key nobody has, an altered one, a JWT whose signature is wrong, and access tokens
    // with and without a tag.
    [When("every mapped endpoint is asked without proof")]
    public async Task WhenEveryEndpointIsAsked()
    {
        var endpoints = scenario.Factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .SelectMany(e => (e.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods ?? ["GET"]).Select(method => (Method: method, Endpoint: e)))
            .ToList();
        Assert.True(endpoints.Count > 100, $"Only {endpoints.Count} endpoints were found.");
        var credentials = new (string Name, Action<HttpRequestMessage> Add)[]
        {
            ("nothing", _ => { }),
            ("a made-up cookie", r => r.Headers.Add("Cookie", ForgedCookie())),
            ("an altered cookie", r => r.Headers.Add("Cookie", _cookie[..^8] + new string('A', 8))),
            ("a made-up JWT", r => r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token[..^20] + new string('a', 20))),
            ("a made-up access token", r => r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "protostar_pat_" + new string('a', 43))),
            ("a made-up tagged access token", r => r.Headers.Authorization =
                new AuthenticationHeaderValue("Bearer", "protostar_pat_" + new string('a', _accessToken.Length - "protostar_pat_".Length))),
        };

        using var http = Client(token: null);
        foreach (var (method, endpoint) in endpoints)
        {
            var path = "/" + RouteParameter().Replace(endpoint.RoutePattern.RawText!.TrimStart('/'), m =>
                m.Value.Contains(":guid", StringComparison.Ordinal) ? Guid.NewGuid().ToString()
                : m.Value.Contains(":int", StringComparison.Ordinal) ? "1"
                : "unknown");
            foreach (var (name, add) in credentials)
            {
                using var request = new HttpRequestMessage(new HttpMethod(method), path) { Content = Body(method, endpoint) };
                add(request);
                var answer = await http.SendAsync(request);
                var body = await answer.Content.ReadAsStringAsync();
                if ((int)answer.StatusCode >= 500 || body.Contains(RequestProof.ProblemType, StringComparison.Ordinal))
                    _unanswered.Add($"{method} {path} with {name}: {(int)answer.StatusCode} {body[..Math.Min(body.Length, 200)]}");
            }
        }
    }

    [Then("none of them was answered 5xx or refused for want of proof")]
    public void ThenNoneWasRefused() => Assert.True(_unanswered.Count == 0, string.Join('\n', _unanswered));

    // What the endpoint reads: routing answers 415 to another type before anything else runs.
    private static HttpContent? Body(string method, RouteEndpoint endpoint)
    {
        if (method is "GET" or "HEAD" or "DELETE")
            return null;
        var accepted = endpoint.Metadata.GetMetadata<IAcceptsMetadata>()?.ContentTypes.FirstOrDefault() ?? "application/json";
        if (accepted.StartsWith("multipart", StringComparison.Ordinal))
            return new MultipartFormDataContent { { new StringContent("x"), "unknown" } };
        if (accepted == "application/x-www-form-urlencoded")
        {
            return new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["code"] = "hello", ["credential"] = "{}", ["password"] = "hello", ["name"] = "carol", ["grant_type"] = "refresh_token", ["refresh_token"] = "hello", ["client_id"] = "protostar-cli",
            });
        }

        return new StringContent("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/list\"}", MediaTypeHeaderValue.Parse(accepted));
    }

    [GeneratedRegex(@"\{[^}]+\}")]
    private static partial Regex RouteParameter();

    [When("a new instance that checks on first use serves it")]
    public Task WhenItServes() => GivenANewInstance();

    [When("a new instance that checks on first use starts with its sweep, compaction and reprocessing on")]
    public Task WhenItStartsWithBackgroundWork() => StartAsync("first-use", new Dictionary<string, string>
    {
        ["ObjectStore:OrphanSweepEnabled"] = "true",
        ["ObjectStore:OrphanSweepGrace"] = "00:00:00",
        ["Compaction:Enabled"] = "true",
        ["Reprocessing:Enabled"] = "true",
    });

    [When("{int} of alice's requests arrive at once")]
    public async Task WhenRequestsArriveAtOnce(int count)
    {
        using var http = Client(_token);
        _answers = [.. await Task.WhenAll(Enumerable.Range(0, count).Select(_ => http.GetAsync("/v1/projects")))];
    }

    [When("alice asks for her projects, and the database wakes once it has {int} connection waiting")]
    public async Task WhenTheDatabaseWakes(int waiting)
    {
        using var http = Client(_token);
        var asking = http.GetAsync("/v1/projects");
        while (_relay!.Connections < waiting && !asking.IsCompleted)
            await Task.Delay(20);
        Assert.False(asking.IsCompleted, "The registry answered while its database was still waking.");
        _relay.Asleep = false;
        _answers = [await asking];
    }

    [When("every kind of request that needs the database arrives")]
    public async Task WhenEveryKindArrives()
    {
        _answers = [];
        using var http = Client(token: null);
        async Task SendAsync(string method, string path, string? token = null, string? cookie = null, HttpContent? body = null)
        {
            using var request = new HttpRequestMessage(new HttpMethod(method), path) { Content = body };
            if (token is not null)
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            if (cookie is not null)
                request.Headers.Add("Cookie", cookie);
            _answers.Add(await http.SendAsync(request));
        }

        await SendAsync("GET", "/v1/projects", _token);
        await SendAsync("GET", $"/v1/transcripts/{RegistryUser.Harness}/{_session}/content", _token);
        await SendAsync("PUT", $"/v1/machines/{Guid.NewGuid()}", _token, body: JsonContent.Create(new { name = "new", os = "linux", harness = "claude-code" }));
        await SendAsync("DELETE", $"/v1/transcripts/{RegistryUser.Harness}/{_session}", _token);
        await SendAsync("GET", "/v1/projects", "protostar_pat_" + new string('a', 43));
        await SendAsync("GET", "/login", cookie: _cookie);
        await SendAsync("GET", CliSignIn);
        await SendAsync("GET", CliSignIn, cookie: _cookie);
        // A callback whose sealed state names a key: it cannot be opened without reading the keys, as a cookie cannot.
        await SendAsync("GET", "/signin-github?code=none&state=" + ForgedCookie().Split('=', 2)[1]);
        await SendAsync("POST", "/connect/token", body: new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code", ["client_id"] = "protostar-cli", ["code"] = "none", ["redirect_uri"] = "http://127.0.0.1/callback", ["code_verifier"] = new string('a', 43),
        }));

        foreach (var tool in new[] { "list_projects", "create_cluster" })
        {
            var call = JsonContent.Create(new { jsonrpc = "2.0", id = 1, method = "tools/call", @params = new { name = tool, arguments = new { name = "new" } } });
            await SendAsync("POST", "/mcp", _mcpToken, body: call);
        }

        // Health checks have a body of their own; it says no more than that the registry is unhealthy.
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await http.GetAsync("/health")).StatusCode);

    }

    [Then("the first request to a new instance opens this many database connections, checking at start and on first use")]
    public async Task ThenConnectionCounts(DataTable expected)
    {
        var measured = new List<string>();
        foreach (var row in expected.Rows)
        {
            var counts = new List<int>();
            foreach (var checks in new[] { "start", "first-use" })
            {
                var before = _relay!.Connections;
                await StartAsync(checks);
                await SendNamedAsync(row["request"]);
                counts.Add(_relay.Connections - before);
                await scenario.StopAsync();
            }

            measured.Add($"{row["request"]}: {counts[0]}, {counts[1]}");
        }

        var wanted = expected.Rows.Select(r => $"{r["request"]}: {r["at start"]}, {r["first use"]}").ToList();
        Assert.True(wanted.SequenceEqual(measured), "Measured, where they differ:\n" + string.Join("\n", measured.Where((m, i) => m != wanted[i])));
    }

    [Then("all of them are answered")]
    [Then("alice is answered")]
    public void ThenAllAnswered()
    {
        Assert.NotEmpty(_answers);
        Assert.All(_answers, a => Assert.True(a.IsSuccessStatusCode, $"Answered {(int)a.StatusCode}. The log:\n" +
            string.Join("\n", scenario.Factory.Logs.Entries.Select(e => $"{e} {e.Exception}"))));
    }

    [Then("all of them are refused")]
    public async Task ThenAllRefused()
    {
        Assert.NotEmpty(_answers);
        foreach (var answer in _answers)
            await AssertProblemAsync(answer, "startup-refused");
    }

    [Then("each is answered 503 {string}")]
    public async Task ThenEachIsRefused(string type)
    {
        foreach (var answer in _answers)
            await AssertProblemAsync(answer, type);
    }

    [Then("alice's request is answered 503 {string}, with Retry-After")]
    public async Task ThenTryAgain(string type)
    {
        using var http = Client(_token);
        var answer = await http.GetAsync("/v1/projects");
        await AssertProblemAsync(answer, type);
        Assert.NotNull(answer.Headers.RetryAfter);
    }

    [Then("alice's next request is answered")]
    public async Task ThenTheNextIsAnswered()
    {
        using var http = Client(_token);
        var answer = await http.GetAsync($"/v1/transcripts/{RegistryUser.Harness}/{_session}/content");
        Assert.True(answer.IsSuccessStatusCode, await answer.Content.ReadAsStringAsync());
    }

    [Then("the store's marker was read once")]
    public void ThenOneMarkerRead() => Assert.Equal(1, _store.MarkerReads);

    [Then("the database saw {int} connections")]
    [Then("all of them together opened {int} database connection")]
    public void ThenConnections(int count) => Assert.Equal(count, _relay!.Connections);

    [Then("none of them stays open, which would keep it awake")]
    public async Task ThenNoneStaysOpen()
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (_relay!.Open > 0 && DateTime.UtcNow < deadline)
            await Task.Delay(20);
        Assert.Equal(0, _relay.Open);
    }

    [Then("{string} and {string} still answer 200")]
    public async Task ThenStillAnswer(string first, string second)
    {
        using var http = Client(token: null);
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync(first)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync(second)).StatusCode);
    }

    [Then("the log holds one critical line saying {string}")]
    public void ThenTheLogSays(string why)
    {
        Assert.Contains(why, Assert.Single(scenario.Factory.Logs.Entries, e => e.Level == LogLevel.Critical).Message);
        Assert.Contains("answers 503", Assert.Single(scenario.Factory.Logs.Entries, e => e.Level == LogLevel.Error && e.Category == typeof(StartupGate).FullName).Message);
    }

    [Then("the database and the object store are as they were")]
    public async Task ThenNothingChanged()
    {
        Assert.Equal(_tables, await scenario.TableRowCountsAsync());
        Assert.Empty(_store.Touched);
    }

    [When("the problem is fixed and a minute has passed")]
    public async Task WhenFixed()
    {
        await scenario.ExecuteAsync($"""DELETE FROM "__EFMigrationsHistory" WHERE "MigrationId" = '{NewerMigration}'""");
        if (_removed.Length > 0)
            await scenario.ExecuteAsync($"""INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion") VALUES ('{_removed}', '10.0.8')""");
        await scenario.ExecuteAsync($"""UPDATE "ObjectStoreFolders" SET "StoreId" = '{_storeId}'""");
        _clock.Ahead = StartupGate.RefusalStands;
    }

    [Then("each of the three logs that it was refused")]
    public async Task ThenEachWorkerWasRefused()
    {
        var names = new[] { "OrphanSweepFailed", "CompactionRecoveryFailed", "ReprocessingFailed" };
        var deadline = DateTime.UtcNow.AddSeconds(30);
        List<CapturedLogEntry> refused;
        do
        {
            await Task.Delay(50);
            refused = scenario.Factory.Logs.Entries.Where(e => e.Exception is StartupRefusedException && names.Contains(e.EventId.Name)).ToList();
        }
        while (refused.Count < names.Length && DateTime.UtcNow < deadline);
        Assert.Equal(names.Order(), refused.Select(e => e.EventId.Name!).Order());
    }

    [Then("code outside any request cannot open a connection, sync or async, or call the object store")]
    public async Task ThenEveryPathIsShut()
    {
        await using var scope = scenario.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<RegistryDbContext>();
        var blobs = scope.ServiceProvider.GetRequiredService<IBlobStore>();
        Assert.Throws<StartupRefusedException>(() => db.Users.Any());
        Assert.Throws<StartupRefusedException>(() => db.Database.OpenConnection());
        Assert.Throws<StartupRefusedException>(() => db.Database.BeginTransaction());
        await Assert.ThrowsAsync<StartupRefusedException>(() => db.Database.ExecuteSqlRawAsync("""DELETE FROM "Users" """));
        await Assert.ThrowsAsync<StartupRefusedException>(() => db.Users.ExecuteDeleteAsync());
        await Assert.ThrowsAsync<StartupRefusedException>(() => blobs.PutAsync("a/b", new byte[1], default));
        await Assert.ThrowsAsync<StartupRefusedException>(() => blobs.CopyToAsync("a/b", new MemoryStream(), default));
        await Assert.ThrowsAsync<StartupRefusedException>(() => blobs.ListPageAsync("", null, default));
        await Assert.ThrowsAsync<StartupRefusedException>(() => blobs.DeleteAsync("a/b", default));
        await Assert.ThrowsAsync<StartupRefusedException>(() => blobs.ReadMarkerAsync(default));
        await Assert.ThrowsAsync<StartupRefusedException>(() => blobs.WriteMarkerAsync("x", default));
    }

    [Then("alice can sign in with the CLI, store a session and read it back")]
    public async Task ThenAliceUsesIt()
    {
        // The browser's cookie, then the client, then the code: all of it on the instance that has checked nothing yet.
        var alice = await scenario.SignInAsync("alice");
        var session = await alice.BackUpSessionAsync("on a new install");
        Assert.Contains("on a new install", await alice.Http.GetStringAsync($"/v1/transcripts/{RegistryUser.Harness}/{session}/content"));
    }

    [Then("the database and the object store hold the same store id")]
    public async Task ThenTheStoreIsTaken()
    {
        var row = Assert.Single(await scenario.QueryAsync("""SELECT "StoreId", "MarkedAt" FROM "ObjectStoreFolders" """));
        Assert.Equal(row[0], (await _store.Inner!.ReadMarkerAsync(CancellationToken.None))!.Trim());
        Assert.NotNull(row[1]);
    }

    [When("the operator runs {string} with first-use set")]
    public async Task WhenTheOperatorRuns(string command) =>
        _command = await scenario.RunCommandAsync(command, new Dictionary<string, string> { ["Startup:Checks"] = "first-use" });

    [Then("the command exits {int}, having said {string}")]
    public void ThenTheCommandExits(int code, string why)
    {
        Assert.True(_command.ExitCode == code, $"It exited {_command.ExitCode}: {_command.Output}");
        Assert.Contains(why, _command.Output);
    }

    [When("the registry is started with Startup:Checks set to {string}")]
    public async Task WhenStartedWith(string value) =>
        _startError = await Record.ExceptionAsync(() => scenario.StartAsync(settings: new Dictionary<string, string> { ["Startup:Checks"] = value }));

    [Then("it does not start, and the error says {string}")]
    public void ThenItDoesNotStart(string message) => Assert.Contains(message, Assert.IsType<InvalidOperationException>(_startError).Message);

    private const string CliSignIn =
        "/connect/authorize?response_type=code&client_id=protostar-cli&redirect_uri=http%3A%2F%2F127.0.0.1%2Fcallback&scope=openid%20registry" +
        "&code_challenge=E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM&code_challenge_method=S256";

    private async Task SendNamedAsync(string request)
    {
        if (request == "none")
            return;
        using var http = Client(token: null);
        var message = request.StartsWith("GET the CLI's sign-in", StringComparison.Ordinal)
            ? new HttpRequestMessage(HttpMethod.Get, CliSignIn)
            : new HttpRequestMessage(new HttpMethod(request.Split(' ')[0]), request.Split(' ')[1]);
        if (request.StartsWith("POST /connect/token", StringComparison.Ordinal))
        {
            var (form, real) = request switch
            {
                "POST /connect/token with a made-up code" => (CodeForm(MadeUpEncrypted()), false),
                "POST /connect/token with alice's access token as a code" => (CodeForm(_token), false),
                "POST /connect/token with a made-up refresh token" => (RefreshForm(MadeUpEncrypted()), false),
                "POST /connect/token with alice's refresh token" => (RefreshForm(_refreshTokens.Dequeue()), true),
                _ => throw new ArgumentException(request),
            };
            message.Content = new FormUrlEncodedContent(form);
            var exchanged = await http.SendAsync(message);
            var body = await exchanged.Content.ReadAsStringAsync();
            Assert.True(exchanged.StatusCode == (real ? HttpStatusCode.OK : HttpStatusCode.BadRequest), $"{request} was answered {(int)exchanged.StatusCode}: {body}");
            if (!real)
                Assert.Equal("invalid_grant", JsonNode.Parse(body)!["error"]!.GetValue<string>());
            return;
        }

        if (request == "GET the CLI's sign-in, signed out" && _signInKey is not null)
        {
            var redirected = await http.SendAsync(message);
            Assert.Equal(HttpStatusCode.Redirect, redirected.StatusCode);
            Assert.StartsWith("/login?returnUrl=", redirected.Headers.Location!.OriginalString);
            return;
        }
        if (request.EndsWith("made-up state"))
        {
            message.RequestUri = new Uri($"/signin-github?code=none&state={ForgedCookie().Split('=', 2)[1]}", UriKind.Relative);
            var page = await http.SendAsync(message);
            Assert.Equal(HttpStatusCode.BadRequest, page.StatusCode);
            Assert.Contains("<h1>Start the sign-in again</h1>", await page.Content.ReadAsStringAsync());
            return;
        }

        if (request.Contains("/password") && !request.Contains("/account"))
        {
            var check = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
            const string alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
            var form = request switch
            {
                "POST /login/password with a made-up password" => new Dictionary<string, string> { ["password"] = RandomNumberGenerator.GetString(alphabet, 26) },
                "POST /login/password with a made-up tagged password" => new() { ["password"] = RandomNumberGenerator.GetString(alphabet, 34) },
                "POST /join/password with a made-up tagged invite" => new() { ["code"] = new string('A', 42), ["name"] = "carol" },
                "POST /join/password with text that is no invite" => new() { ["code"] = "hello", ["name"] = "carol" },
                _ => new() { ["password"] = "hello" },
            };
            form["check"] = check;
            message.Content = new FormUrlEncodedContent(form);
            if (!request.EndsWith("without the form's cookie"))
                message.Headers.Add("Cookie", $"__Host-protostar.form-check={check}");
            var answer = await http.SendAsync(message);
            Assert.True(answer.StatusCode == HttpStatusCode.BadRequest, $"{request} was answered {(int)answer.StatusCode}: {await answer.Content.ReadAsStringAsync()}");
            return;
        }

        if (request.Contains("/recover"))
        {
            if (message.Method == HttpMethod.Get)
            {
                Assert.Equal(HttpStatusCode.OK, (await http.SendAsync(message)).StatusCode);
                return;
            }

            var check = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
            var code = request switch
            {
                "POST /recover with a made-up code" => RandomNumberGenerator.GetString("0123456789ABCDEFGHJKMNPQRSTVWXYZ", 20),
                "POST /recover with a made-up tagged code" => RandomNumberGenerator.GetString("0123456789ABCDEFGHJKMNPQRSTVWXYZ", 28),
                _ => "hello",
            };
            message.Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["code"] = code, ["check"] = check });
            if (!request.EndsWith("without the form's cookie"))
                message.Headers.Add("Cookie", $"__Host-protostar.form-check={check}");
            Assert.Equal(HttpStatusCode.BadRequest, (await http.SendAsync(message)).StatusCode);
            return;
        }

        if (request.Contains("/account"))
        {
            if (request.EndsWith("made-up cookie"))
                message.Headers.Add("Cookie", ForgedCookie());
            if (message.Method == HttpMethod.Post)
                message.Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["name"] = "laptop", ["credential"] = "{}" });
            var answer = await http.SendAsync(message);
            if (message.Method == HttpMethod.Get)
                Assert.StartsWith("/login?returnUrl=", answer.Headers.Location?.OriginalString);
            else
                Assert.Equal(HttpStatusCode.BadRequest, answer.StatusCode);
            return;
        }

        if (request.Contains("/passkey"))
        {
            var (form, cookie, status) = request switch
            {
                "POST /login/passkey/options" => (new Dictionary<string, string>(), "", HttpStatusCode.OK),
                "POST /login/passkey with a made-up answer" => (new() { ["credential"] = MadeUpAnswer(tagged: false) }, _signInState, HttpStatusCode.Forbidden),
                "POST /login/passkey with a made-up tagged answer" => (new() { ["credential"] = MadeUpAnswer(tagged: true) }, _signInState, HttpStatusCode.Forbidden),
                "POST /join/passkey/options" => (new() { ["code"] = _invite, ["name"] = "carol" }, "", HttpStatusCode.OK),
                "POST /join/passkey with a made-up answer" => (new() { ["credential"] = MadeUpAnswer(tagged: true) }, _joinState, HttpStatusCode.BadRequest),
                _ => throw new ArgumentException(request),
            };
            message.RequestUri = new Uri(request.Split(' ')[1], UriKind.Relative);
            message.Content = new FormUrlEncodedContent(form);
            if (cookie.Length > 0)
                message.Headers.Add("Cookie", cookie);
            var answer = await http.SendAsync(message);
            Assert.True(answer.StatusCode == status, $"{request} was answered {(int)answer.StatusCode}: {await answer.Content.ReadAsStringAsync()}");
            return;
        }

        if (request.StartsWith("POST /join"))
        {
            var code = request switch
            {
                "POST /join with an invite" => _invite,
                "POST /join with a made-up invite" => new string('A', 26),
                "POST /join with a made-up tagged invite" => new string('A', 42),
                _ => "hello",
            };
            message.Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["code"] = code, ["provider"] = "github" });
            Assert.Equal(code == _invite ? HttpStatusCode.Redirect : HttpStatusCode.BadRequest, (await http.SendAsync(message)).StatusCode);
            return;
        }

        if (request.EndsWith("alice's MCP token"))
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _mcpToken);
        else if (request.EndsWith("alice's token"))
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        else if (request.EndsWith("made-up access token"))
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "protostar_pat_" + new string('a', 43));
        else if (request.EndsWith("made-up tagged access token"))
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "protostar_pat_" + new string('a', _accessToken.Length - "protostar_pat_".Length));
        else if (request.EndsWith("alice's access token"))
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _accessToken);
        else if (request.EndsWith("made-up JWT"))
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token[..^20] + new string('a', 20));
        else if (request.EndsWith("alice's cookie"))
            message.Headers.Add("Cookie", _cookie);
        else if (request.EndsWith("made-up cookie"))
            message.Headers.Add("Cookie", ForgedCookie());
        else if (request.EndsWith("altered cookie"))
            message.Headers.Add("Cookie", _cookie[..^8] + new string('A', 8));
        if (message.Method == HttpMethod.Post)
        {
            message.Content = JsonContent.Create(new { jsonrpc = "2.0", id = 1, method = "tools/list" });
            message.Headers.Accept.ParseAdd("application/json, text/event-stream");
        }
        var sent = await http.SendAsync(message);
        Assert.NotEqual(HttpStatusCode.NotFound, sent.StatusCode);
        if (request.Contains("alice's", StringComparison.Ordinal))
            Assert.True(sent.IsSuccessStatusCode || sent.StatusCode == HttpStatusCode.Redirect, $"{request} was answered {(int)sent.StatusCode}: {await sent.Content.ReadAsStringAsync()}");
        else if (_signInKey is not null && request.StartsWith("GET /health", StringComparison.Ordinal))
            Assert.Equal(HttpStatusCode.Unauthorized, sent.StatusCode);
    }

    private static Dictionary<string, string> CodeForm(string code) => new()
    {
        ["grant_type"] = "authorization_code", ["client_id"] = "protostar-cli", ["code"] = code, ["redirect_uri"] = "http://127.0.0.1/callback",
        ["code_verifier"] = new string('a', 43),
    };

    private static Dictionary<string, string> RefreshForm(string token) => new()
    {
        ["grant_type"] = "refresh_token", ["client_id"] = "protostar-cli", ["refresh_token"] = token,
    };

    // Shaped like the registry's codes and refresh tokens, a JWT encrypted for it, but made by nobody.
    private static string MadeUpEncrypted() =>
        string.Join('.', Enumerable.Range(0, 5).Select(_ => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32))));

    // The CLI's sign-in in alice's browser, which is signed in, then the code exchanged for a refresh token.
    private async Task<string> RefreshTokenAsync()
    {
        using var browser = scenario.CreateAnonymousClient(allowAutoRedirect: false);
        var verifier = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        var challenge = Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        using var authorize = new HttpRequestMessage(HttpMethod.Get,
            "/connect/authorize?response_type=code&client_id=protostar-cli&redirect_uri=http%3A%2F%2F127.0.0.1%2Fcallback" +
            $"&scope=openid%20registry%20offline_access&code_challenge={challenge}&code_challenge_method=S256");
        authorize.Headers.Add("Cookie", _cookie);
        var sent = await browser.SendAsync(authorize);
        Assert.True(sent.StatusCode == HttpStatusCode.Redirect, await sent.Content.ReadAsStringAsync());
        var form = CodeForm(QueryHelpers.ParseQuery(sent.Headers.Location!.Query)["code"].ToString());
        form["code_verifier"] = verifier;
        var exchange = await browser.PostAsync("/connect/token", new FormUrlEncodedContent(form));
        var tokens = (await exchange.Content.ReadFromJsonAsync<JsonObject>())!;
        Assert.True(exchange.IsSuccessStatusCode, tokens.ToJsonString());
        return tokens["refresh_token"]!.GetValue<string>();
    }

    // Names a Data Protection key nobody has, so the registry reads its keys again in case another instance made it.
    private string ForgedCookie()
    {
        var parts = _cookie.Split('=', 2);
        var ticket = Base64Url.DecodeFromChars(parts[1]);
        Guid.NewGuid().TryWriteBytes(ticket.AsSpan(4));
        return $"{parts[0]}={Base64Url.EncodeToString(ticket)}";
    }

    private static async Task AssertProblemAsync(HttpResponseMessage answer, string type)
    {
        var body = await answer.Content.ReadAsStringAsync();
        Assert.True(answer.StatusCode == HttpStatusCode.ServiceUnavailable, $"{answer.RequestMessage?.RequestUri} was answered {(int)answer.StatusCode}: {body}");
        Assert.Equal(Problems + type, JsonNode.Parse(body)!["type"]!.GetValue<string>());
        Assert.False(answer.Headers.Contains("Set-Cookie"));
    }

    private HttpClient Client(string? token)
    {
        var http = scenario.CreateAnonymousClient(allowAutoRedirect: false);
        if (token is not null)
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return http;
    }

    private async Task ChangeAsync(string sql)
    {
        await scenario.ExecuteAsync(sql);
        _tables = await scenario.TableRowCountsAsync();
    }

    // As a database that answers and refuses: not a failure EF Core retries, so the request is answered at once.
    private async Task AllowConnectionsAsync(bool allow)
    {
        await using var connection = new NpgsqlConnection(RegistryInfrastructure.AdminConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand($"ALTER DATABASE \"{scenario.Database}\" WITH ALLOW_CONNECTIONS {allow}", connection);
        await command.ExecuteNonQueryAsync();
    }

    private Task StartAsync(string checks, IReadOnlyDictionary<string, string>? more = null, bool forgetful = false)
    {
        _store.Forget();
        var settings = new Dictionary<string, string>(more ?? new Dictionary<string, string>())
        {
            ["Startup:Checks"] = checks,
            ["Database:Migrate"] = "validate",
            ["ConnectionStrings:registrydb"] = _relay!.ConnectionString,
        };
        foreach (var (key, value) in SignInKeySettings())
            settings[key] = value;
        return scenario.StartAsync(services =>
        {
            _store.Install(services);
            services.AddSingleton<TimeProvider>(_clock);
            if (forgetful)
                services.AddTransient<IStartupFilter, ForgetfulRouteFilter>();
        }, settings);
    }

    // With the key, the registry offers passkeys and a password too, so the table can say what their ceremonies and forms open.
    private Dictionary<string, string> SignInKeySettings() => _signInKey is null ? [] : new()
    {
        [SignInKey.Setting] = _signInKey,
        ["SignIn:Providers"] = "passkey,password,github",
        ["GitHub:Registration"] = "open",
        ["PublicOrigin"] = "https://localhost",
    };

    private static string StateOf(HttpResponseMessage options)
    {
        Assert.Equal(HttpStatusCode.OK, options.StatusCode);
        return options.Headers.GetValues("Set-Cookie").Single().Split(';')[0];
    }

    // An answer naming an account by a handle nobody made: an id alone, or with a tag the key did not make.
    private static string MadeUpAnswer(bool tagged)
    {
        byte[] handle = [.. Guid.NewGuid().ToByteArray(bigEndian: true), .. tagged ? RandomNumberGenerator.GetBytes(16) : []];
        return new JsonObject
        {
            ["id"] = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(16)),
            ["type"] = "public-key",
            ["clientExtensionResults"] = new JsonObject(),
            ["response"] = new JsonObject
            {
                ["clientDataJSON"] = "e30",
                ["authenticatorData"] = "AAAA",
                ["signature"] = "AAAA",
                ["userHandle"] = Base64Url.EncodeToString(Encoding.UTF8.GetBytes(Base64Url.EncodeToString(handle))),
            },
        }.ToJsonString();
    }

    public async ValueTask DisposeAsync()
    {
        if (_relay is not null)
            await _relay.DisposeAsync();
    }

    /// <summary>A route somebody forgot to make ask for proof: it counts the accounts for anyone who asks.</summary>
    /// <remarks>After the registry's own pipeline, where a request no route answered ends up, so it runs behind everything the registry puts in front of its routes.</remarks>
    private sealed class ForgetfulRouteFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            next(app);
            app.Run(async context =>
            {
                if (context.Request.Path != ForgetfulRoute)
                {
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                    return;
                }

                var accounts = await context.RequestServices.GetRequiredService<RegistryDbContext>().Users.CountAsync(context.RequestAborted);
                await context.Response.WriteAsync(accounts.ToString(System.Globalization.CultureInfo.InvariantCulture));
            });
        };
    }

    private sealed class MovableClock : TimeProvider
    {
        public TimeSpan Ahead { get; set; }

        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + Ahead;
    }

    /// <summary>The adapter under the registry's own store, so it records only the calls that got past everything in front of it.</summary>
    private sealed class WatchedStore
    {
        private readonly ConcurrentQueue<string> _calls = new();

        public IBlobStore? Inner { get; private set; }

        public bool Silent { get; set; }

        public int MarkerReads => _calls.Count(c => c == "marker");

        /// <summary>Every call but the check's own reading of the marker.</summary>
        public IEnumerable<string> Touched => _calls.Where(c => c != "marker");

        public void Forget() => _calls.Clear();

        public void Install(IServiceCollection services)
        {
            var registered = services.Last(s => s.ServiceType == typeof(IBlobStore));
            services.Remove(registered);
            services.AddSingleton(provider =>
            {
                var store = (IBlobStore)registered.ImplementationFactory!(provider);
                var gate = provider.GetService<StartupGate>();
                if (gate is null)
                {
                    Inner = store;
                    return new Recording(store, this);
                }

                Assert.IsType<GatedBlobStore>(store);
                // Behind the gate, as the registry's own TracedBlobStore is.
                return (IBlobStore)new GatedBlobStore(new Recording(Inner = Unwrap(store), this), gate);
            });
        }

        private static IBlobStore Unwrap(IBlobStore gated) => (IBlobStore)typeof(GatedBlobStore)
            .GetFields(System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
            .Single(f => f.FieldType == typeof(IBlobStore)).GetValue(gated)!;

        private sealed class Recording(IBlobStore inner, WatchedStore watched) : IBlobStore
        {
            private T Call<T>(string name, Func<T> call)
            {
                watched._calls.Enqueue(name);
                return watched.Silent ? throw new BlobStoreUnavailableException(new HttpRequestException("silent")) : call();
            }

            public Task PutAsync(string key, ReadOnlyMemory<byte> content, CancellationToken cancellationToken) =>
                Call("put", () => inner.PutAsync(key, content, cancellationToken));

            public Task CopyToAsync(string key, Stream destination, CancellationToken cancellationToken) =>
                Call("get", () => inner.CopyToAsync(key, destination, cancellationToken));

            public Task<BlobPage> ListPageAsync(string prefix, string? continuationToken, CancellationToken cancellationToken) =>
                Call("list", () => inner.ListPageAsync(prefix, continuationToken, cancellationToken));

            public Task DeleteAsync(string key, CancellationToken cancellationToken) => Call("delete", () => inner.DeleteAsync(key, cancellationToken));

            public Task<string?> ReadMarkerAsync(CancellationToken cancellationToken) => Call("marker", () => inner.ReadMarkerAsync(cancellationToken));

            public Task WriteMarkerAsync(string content, CancellationToken cancellationToken) =>
                Call("write marker", () => inner.WriteMarkerAsync(content, cancellationToken));
        }
    }
}
