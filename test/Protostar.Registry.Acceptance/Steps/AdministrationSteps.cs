using System.Buffers.Text;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Protostar.Registry.Acceptance.Support;
using Protostar.Registry.Api.Identity;
using Reqnroll;
using Xunit;

namespace Protostar.Registry.Acceptance.Steps;

/// <summary>Steps for Administration.feature: the administrator's API the CLI calls, and who it refuses (ADR 0021).</summary>
[Binding]
[Scope(Feature = "An administrator manages the registry from the CLI")]
[Scope(Feature = "The registry's first account administers it from the CLI at once")]
public sealed class AdministrationSteps(RegistryScenario scenario, ScenarioInfo info)
{
    private const string CliScopes = "openid profile registry";
    private const string AdminScopes = "openid profile registry " + RegistryAuthorization.AdminScope;
    private const string ProblemPrefix = "https://protostar.dev/problems/";

    // The CLI's sign-in of each person, the one with registry:admin, and an access token.
    private readonly Dictionary<string, HttpClient> _cli = [];
    private readonly Dictionary<string, HttpClient> _admin = [];
    private readonly Dictionary<string, Guid> _ids = [];
    private readonly List<string> _secrets = [];
    private HttpResponseMessage _last = null!;
    private JsonObject _answer = null!;
    private Guid _invite;
    private Uri? _redirect;

    // ── the registry and its people ───────────────────────────────────────────────

    [Given("a registry that offers a password and GitHub, open to anyone with GitHub")]
    public Task GivenARegistry()
    {
        var settings = new Dictionary<string, string> { ["SignIn:Providers"] = "password,github", ["GitHub:Registration"] = "open" };
        if (info.Tags.Contains("logs-everything"))
        {
            CapturedConsole.Install();
            settings["Logging:LogLevel:Default"] = "Trace";
            // OpenIddict (#337) and EF's commands (#344) ship at Warning; everything means their lines too, as an operator could set them.
            settings["Logging:LogLevel:OpenIddict.Server"] = "Trace";
            settings["Logging:LogLevel:OpenIddict.Validation"] = "Trace";
            settings["Logging:LogLevel:Microsoft.EntityFrameworkCore.Database.Command"] = "Trace";
        }

        return scenario.StartAsync(settings: settings);
    }

    [Given("a new registry that offers a password and GitHub, with the first account as its administrator")]
    public Task GivenANewRegistry() => scenario.StartAsync(settings: new Dictionary<string, string>
    {
        ["SignIn:Providers"] = "password,github",
        ["GitHub:Registration"] = "open",
        ["SignIn:FirstAccountIsAdministrator"] = RegistryFactory.Unset,
    });

    [When("{string} signs in to the CLI as the registry's first account")]
    [When("{string} signs in to the CLI after her")]
    public Task WhenSignsIn(string person) => SignInAsync(person);

    [Then("{string} signing in to the CLI asking for the registry:admin scope is sent {string}")]
    public async Task ThenAskingForTheScopeIsRefused(string person, string error)
    {
        await WhenSignsInAskingForTheScope(person);
        ThenTheCliIsSentAnError(error);
    }

    [Given("{string} is an administrator, signed in to the CLI with the registry:admin scope")]
    public async Task GivenAnAdministrator(string person)
    {
        if (!_cli.ContainsKey(person))
            await SignInAsync(person);
        await scenario.ExecuteAsync($"""UPDATE "Users" SET "IsAdministrator" = true WHERE "Id" = '{_ids[person]}'""");
        _admin[person] = Client(await scenario.IssueTokenAsync(person, "protostar-cli", AdminScopes));
    }

    [Given("{string} is signed in to the CLI, and is not an administrator")]
    [Given("{string} is signed in to the CLI")]
    public Task GivenSignedIn(string person) => SignInAsync(person);

    [Given("{string} was an administrator, signed in with the registry:admin scope, and is one no longer")]
    public async Task GivenAFormerAdministrator(string person)
    {
        await GivenAnAdministrator(person);
        await scenario.ExecuteAsync($"""UPDATE "Users" SET "IsAdministrator" = false WHERE "Id" = '{_ids[person]}'""");
    }

    private async Task SignInAsync(string person)
    {
        _cli[person] = (await scenario.SignInAsync(person)).Http;
        _ids[person] = (await _cli[person].GetFromJsonAsync<JsonObject>("/v1/account"))!["id"]!.GetValue<Guid>();
    }

    private HttpClient Client(string token)
    {
        var http = scenario.CreateAnonymousClient(allowAutoRedirect: false);
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return http;
    }

    private async Task<HttpClient> AccessTokenAsync(string person, bool readOnly)
    {
        var made = await _cli[person].PostAsJsonAsync("/v1/access-tokens", new { name = $"{person}-{Guid.NewGuid():N}", readOnly });
        Assert.Equal(HttpStatusCode.Created, made.StatusCode);
        return Client((await made.Content.ReadFromJsonAsync<JsonObject>())!["value"]!.GetValue<string>());
    }

    // ── who is refused ────────────────────────────────────────────────────────────

    [Then("each administrator's endpoint answers like this")]
    public async Task ThenEachEndpointAnswers(DataTable table)
    {
        var callers = new Dictionary<string, HttpClient>
        {
            ["without the scope"] = _cli["ada"],
            ["ordinary account"] = _cli["bob"],
            ["former administrator"] = _admin["eve"],
            ["access token"] = await AccessTokenAsync("ada", readOnly: false),
            ["no token"] = scenario.CreateAnonymousClient(allowAutoRedirect: false),
        };
        _before = await scenario.TableRowCountsAsync();

        // Every cell is tried, and every wrong answer reported together, so one missing check shows on each endpoint it leaves open.
        var wrong = new List<string>();
        foreach (var row in table.Rows)
        {
            // Every refusal first, then the administrator, whose answer may change what the next row finds.
            foreach (var (caller, http) in callers)
                wrong.AddRange(await ExpectAsync(http, row["method"], row["route"], row[caller], $"{caller}: {row["method"]} {row["route"]}"));
            if (await scenario.TableRowCountsAsync() != _before)
                wrong.Add($"refused callers changed the registry: {row["method"]} {row["route"]}");
            _invite = await MakeInviteIdAsync();
            wrong.AddRange(await ExpectAsync(_admin["ada"], row["method"], row["route"], row["administrator"], $"administrator: {row["method"]} {row["route"]}"));
            _before = await scenario.TableRowCountsAsync();
        }

        Assert.True(wrong.Count == 0, $"{wrong.Count} wrong answers:\n" + string.Join("\n", wrong));
    }

    private string _before = "";

    [Then("nothing the refused callers sent changed the registry")]
    public async Task ThenNothingChanged() => Assert.Equal(_before, await scenario.TableRowCountsAsync());

    private async Task<Guid> MakeInviteIdAsync()
    {
        var made = await _admin["ada"].PostAsJsonAsync("/v1/invites", new { });
        Assert.Equal(HttpStatusCode.Created, made.StatusCode);
        return (await made.Content.ReadFromJsonAsync<JsonObject>())!["id"]!.GetValue<Guid>();
    }

    // What was wrong with the answer, or nothing.
    private async Task<IEnumerable<string>> ExpectAsync(HttpClient http, string method, string route, string expected, string what)
    {
        var path = route.Replace("{carol}", _ids["carol"].ToString()).Replace("{invite}", _invite.ToString());
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (method == "POST")
            request.Content = JsonContent.Create(new { });
        var response = await http.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        var parts = expected.Split(' ');
        if (int.Parse(parts[0]) != (int)response.StatusCode)
            return [$"{what} answered {(int)response.StatusCode}, not {expected}: {body[..Math.Min(body.Length, 120)]}"];
        if (parts.Length == 1)
            return [];

        var type = JsonNode.Parse(body)!["type"]!.GetValue<string>();
        var problem = parts[1] switch
        {
            "scope" => AdministrationProblemTypes.AdminScopeRequired,
            "administrator" => AdministrationProblemTypes.NotAnAdministrator,
            _ => AccessTokenProblemTypes.SignInRequired,
        };
        if (type != problem)
            return [$"{what} answered {type}, not {problem}"];
        var challenge = $"Bearer error=\"insufficient_scope\", scope=\"{RegistryAuthorization.AdminScope}\"";
        return parts[1] == "scope" && !response.Headers.WwwAuthenticate.ToString().StartsWith(challenge, StringComparison.Ordinal)
            ? [$"{what} challenged {response.Headers.WwwAuthenticate}"]
            : [];
    }

    // ── who am I ──────────────────────────────────────────────────────────────────

    [Then("{string} is told she is an administrator, with her CLI sign-in, with the registry:admin scope and with a read-only access token")]
    public async Task ThenToldAdministratorEverywhere(string person)
    {
        foreach (var http in new[] { _cli[person], _admin[person], await AccessTokenAsync(person, readOnly: true) })
        {
            var account = (await http.GetFromJsonAsync<JsonObject>("/v1/account"))!;
            Assert.Equal((_ids[person], person, person, true), (account["id"]!.GetValue<Guid>(), account["name"]!.GetValue<string>(),
                account["gitHubLogin"]!.GetValue<string>(), account["isAdministrator"]!.GetValue<bool>()));
            Assert.NotNull(account["joinedAt"]);
        }
    }

    [Then("{string} is told she is an administrator")]
    [Then("{string} is told he is an administrator")]
    public Task ThenToldAdministrator(string person) => AssertAdministratorAsync(person, true);

    [Then("{string} is told she is not an administrator")]
    [Then("{string} is told he is not an administrator")]
    public Task ThenToldNotAdministrator(string person) => AssertAdministratorAsync(person, false);

    private async Task AssertAdministratorAsync(string person, bool expected) =>
        Assert.Equal(expected, (await _cli[person].GetFromJsonAsync<JsonObject>("/v1/account"))!["isAdministrator"]!.GetValue<bool>());

    [Then("asking who you are without a token is answered 401")]
    public async Task ThenWhoAmIWithoutToken() =>
        Assert.Equal(HttpStatusCode.Unauthorized, (await scenario.CreateAnonymousClient().GetAsync("/v1/account")).StatusCode);

    // ── the scope ─────────────────────────────────────────────────────────────────

    [When("{string} signs in to the CLI asking for the registry:admin scope")]
    public async Task WhenSignsInAskingForTheScope(string person) => _redirect = await AuthorizeAsync(person, "protostar-cli", AdminScopes, resource: null);

    [When("{string} signs in with the MCP client asking for the registry:admin scope")]
    public async Task WhenMcpAsksForTheScope(string person) =>
        _redirect = await AuthorizeAsync(person, "protostar-mcp", RegistryAuthorization.AdminScope, resource: new Uri(scenario.BaseAddress, "/mcp").ToString());

    // Null when the registry answered without sending the browser back to the client.
    private async Task<Uri?> AuthorizeAsync(string person, string clientId, string scope, string? resource)
    {
        using var browser = await scenario.CreateBrowserAsync(person);
        var challenge = Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32)))));
        var query = new Dictionary<string, string?>
        {
            ["response_type"] = "code",
            ["client_id"] = clientId,
            ["redirect_uri"] = "http://127.0.0.1/callback",
            ["scope"] = scope,
            ["state"] = "acceptance",
            ["code_challenge"] = challenge,
            ["code_challenge_method"] = "S256",
        };
        if (resource is not null)
            query["resource"] = resource;
        var response = await browser.GetAsync(QueryHelpers.AddQueryString("/connect/authorize", query));
        return response.StatusCode == HttpStatusCode.Redirect ? response.Headers.Location : null;
    }

    [Then("the CLI is sent {string} and no code")]
    public void ThenTheCliIsSentAnError(string error)
    {
        Assert.NotNull(_redirect);
        var answer = QueryHelpers.ParseQuery(_redirect!.Query);
        Assert.Equal(error, answer["error"].ToString());
        Assert.False(answer.ContainsKey("code"));
    }

    [Then("the client is sent no code")]
    public void ThenNoCode()
    {
        if (_redirect is not null)
        {
            Assert.StartsWith("http://127.0.0.1/callback", _redirect.ToString());
            Assert.False(QueryHelpers.ParseQuery(_redirect.Query).ContainsKey("code"), $"The client was sent a code: {_redirect}");
        }
    }

    [Given("the registry's CLI client does not have the registry:admin scope")]
    public async Task GivenTheClientLacksTheScope()
    {
        await scenario.ExecuteAsync($"""
            UPDATE "OpenIddictApplications" SET "Permissions" = replace("Permissions", ',"scp:{RegistryAuthorization.AdminScope}"', '')
            WHERE "ClientId" = 'protostar-cli'
            """);
        Assert.DoesNotContain(RegistryAuthorization.AdminScope, await CliPermissionsAsync());
    }

    [When("the registry is restarted")]
    public async Task WhenRestarted()
    {
        await scenario.StopAsync();
        await GivenARegistry();
    }

    [Then("{string} can sign in to the CLI with the registry:admin scope")]
    public async Task ThenCanSignInWithTheScope(string person)
    {
        Assert.Contains($"scp:{RegistryAuthorization.AdminScope}", await CliPermissionsAsync());
        var http = Client(await scenario.IssueTokenAsync(person, "protostar-cli", AdminScopes));
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/v1/accounts")).StatusCode);
    }

    private async Task<string> CliPermissionsAsync() =>
        (await scenario.QueryAsync("""SELECT "Permissions" FROM "OpenIddictApplications" WHERE "ClientId" = 'protostar-cli'"""))[0][0]!;

    // ── invites ───────────────────────────────────────────────────────────────────

    [When("{string} makes an invite for an administrator")]
    public async Task WhenMakesAnAdministratorsInvite(string person)
    {
        _last = await _admin[person].PostAsJsonAsync("/v1/invites", new { forAdministrator = true });
        Assert.Equal(HttpStatusCode.Created, _last.StatusCode);
        _answer = (await _last.Content.ReadFromJsonAsync<JsonObject>())!;
        _invite = _answer["id"]!.GetValue<Guid>();
        Assert.True(_answer["forAdministrator"]!.GetValue<bool>());
        var link = _answer["link"]!.GetValue<string>();
        _secrets.Add(link);
        _secrets.Add(link[(link.IndexOf('#') + 1)..]);
    }

    [Then("the answer has the invite's link, not to be cached, and the link works")]
    public async Task ThenTheInviteLinkWorks()
    {
        Assert.Equal("no-store", _last.Headers.CacheControl!.ToString());
        var link = _answer["link"]!.GetValue<string>();
        Assert.StartsWith($"{scenario.BaseAddress}join#", link);
        await using var scope = scenario.Factory.Services.CreateAsyncScope();
        var (code, refusal) = await scope.ServiceProvider.GetRequiredService<InviteService>().CheckAsync(link, CancellationToken.None);
        Assert.Null(refusal);
        Assert.NotNull(code);
    }

    [Then("the invites list it as open, made by {string}, for an administrator, without its code")]
    public async Task ThenListedAsOpen(string person)
    {
        var body = await _admin["ada"].GetStringAsync("/v1/invites");
        var invite = Listed(body);
        Assert.Equal(("open", person, true, (string?)null),
            (invite["state"]!.GetValue<string>(), invite["createdBy"]!.GetValue<string>(), invite["forAdministrator"]!.GetValue<bool>(), invite["usedBy"]?.GetValue<string>()));
        Assert.All(_secrets, secret => Assert.DoesNotContain(secret, body));
    }

    private JsonNode Listed(string body) =>
        JsonNode.Parse(body)!["invites"]!.AsArray().Single(i => i!["id"]!.GetValue<Guid>() == _invite)!;

    [When("{string} makes another invite and revokes it")]
    public async Task WhenMakesAndRevokes(string person)
    {
        _invite = await MakeInviteIdAsync();
        Assert.Equal(HttpStatusCode.NoContent, (await _admin[person].DeleteAsync($"/v1/invites/{_invite}")).StatusCode);
    }

    [Then("the invites list it as revoked")]
    public async Task ThenListedAsRevoked() =>
        Assert.Equal("revoked", Listed(await _admin["ada"].GetStringAsync("/v1/invites"))["state"]!.GetValue<string>());

    [Then("revoking it again is answered 409 {string}, and revoking an invite nobody made 404 {string}")]
    public async Task ThenRevokingAgain(string again, string unknown)
    {
        await AssertProblemAsync(await _admin["ada"].DeleteAsync($"/v1/invites/{_invite}"), 409, again);
        await AssertProblemAsync(await _admin["ada"].DeleteAsync($"/v1/invites/{Guid.NewGuid()}"), 404, unknown);
    }

    private static async Task AssertProblemAsync(HttpResponseMessage response, int status, string type)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(status == (int)response.StatusCode, $"Answered {(int)response.StatusCode}: {body}");
        Assert.Equal(ProblemPrefix + type, JsonNode.Parse(body)!["type"]!.GetValue<string>());
    }

    // ── administrators ────────────────────────────────────────────────────────────

    [When("{string} makes {string} an administrator")]
    public async Task WhenMakesAdministrator(string person, string other)
    {
        _last = await _admin[person].PutAsync($"/v1/accounts/{_ids[other]}/administrator", null);
        Assert.Equal(HttpStatusCode.OK, _last.StatusCode);
        Assert.True((await _last.Content.ReadFromJsonAsync<JsonObject>())!["isAdministrator"]!.GetValue<bool>());
    }

    [When("{string} takes administering away from {string}")]
    public async Task WhenTakesAway(string person, string other) =>
        _last = await _admin[person].DeleteAsync($"/v1/accounts/{_ids[other]}/administrator");

    [Then("it is answered 409 {string}")]
    public Task ThenAnswered409(string type) => AssertProblemAsync(_last, 409, type);

    [Then("the accounts list {string} and {string} as administrators, and {string} not")]
    public async Task ThenAccountsList(string first, string second, string not)
    {
        var accounts = (await _admin["ada"].GetFromJsonAsync<JsonObject>("/v1/accounts"))!["accounts"]!.AsArray()
            .ToDictionary(a => a!["name"]!.GetValue<string>(), a => a!["isAdministrator"]!.GetValue<bool>());
        Assert.Equal((true, true, false), (accounts[first], accounts[second], accounts[not]));
        Assert.Equal(["ada", "bob", "eve", "carol"], accounts.Keys);
    }

    [Then("making an account nobody has an administrator is answered 404 {string}")]
    public async Task ThenUnknownAccount(string type) =>
        await AssertProblemAsync(await _admin["ada"].PutAsync($"/v1/accounts/{Guid.NewGuid()}/administrator", null), 404, type);

    [Then("{int} times, when {string} and {string} remove each other at once, exactly one of them is removed and the other is refused")]
    public async Task ThenRemoveEachOther(int times, string first, string second)
    {
        for (var i = 0; i < times; i++)
        {
            await scenario.ExecuteAsync($"""UPDATE "Users" SET "IsAdministrator" = ("Id" IN ('{_ids[first]}', '{_ids[second]}'))""");
            var answers = await Task.WhenAll(
                _admin[first].DeleteAsync($"/v1/accounts/{_ids[second]}/administrator"),
                _admin[second].DeleteAsync($"/v1/accounts/{_ids[first]}/administrator"));
            // The second to take the lock finds itself no administrator any more (403), or, had it been first, the last one (409).
            Assert.Single(answers, a => a.StatusCode == HttpStatusCode.OK);
            Assert.Single(answers, a => a.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Conflict);
            Assert.Equal("1", (await scenario.QueryAsync("""SELECT count(*)::text FROM "Users" WHERE "IsAdministrator" """))[0][0]);
        }
    }

    [Then("{int} times, when {string} and {string} close each other's accounts at once, exactly one of them is closed and the other is refused")]
    public async Task ThenCloseEachOther(int times, string first, string second)
    {
        for (var i = 0; i < times; i++)
        {
            // Both open administrators again, with their sign-ins as they were: closing one ended its CLI sign-in, so each round signs in anew.
            await scenario.ExecuteAsync($"""UPDATE "Users" SET "IsAdministrator" = ("Id" IN ('{_ids[first]}', '{_ids[second]}')), "ClosedAt" = NULL""");
            foreach (var person in new[] { first, second })
                _admin[person] = Client(await scenario.IssueTokenAsync(person, "protostar-cli", AdminScopes));
            var answers = await Task.WhenAll(
                _admin[first].PutAsync($"/v1/accounts/{_ids[second]}/closed", null),
                _admin[second].PutAsync($"/v1/accounts/{_ids[first]}/closed", null));
            // The second to take the lock finds itself closed (401 or 403, as its request may already be past the token's check), or, had it been
            // first, the last open administrator (409).
            Assert.Single(answers, a => a.StatusCode == HttpStatusCode.OK);
            Assert.Single(answers, a => a.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.Conflict);
            Assert.Equal("1", (await scenario.QueryAsync("""SELECT count(*)::text FROM "Users" WHERE "IsAdministrator" AND "ClosedAt" IS NULL"""))[0][0]);
        }
    }

    // ── recovery links ────────────────────────────────────────────────────────────

    [When("{string} makes a recovery link for {string} that signs her out everywhere")]
    public Task WhenMakesARecoveryLinkSigningOut(string person, string other) => MakeRecoveryLinkAsync(person, other, signOutEverywhere: true);

    [When("{string} makes a recovery link for {string}")]
    public Task WhenMakesARecoveryLink(string person, string other) => MakeRecoveryLinkAsync(person, other, signOutEverywhere: false);

    private async Task MakeRecoveryLinkAsync(string person, string other, bool signOutEverywhere)
    {
        _last = await _admin[person].PostAsJsonAsync($"/v1/accounts/{_ids[other]}/recovery-link", new { signOutEverywhere });
        Assert.Equal(HttpStatusCode.Created, _last.StatusCode);
        _answer = (await _last.Content.ReadFromJsonAsync<JsonObject>())!;
        Assert.Equal(_ids[other], _answer["accountId"]!.GetValue<Guid>());
        Assert.Equal(signOutEverywhere, _answer["signedOut"] is not null);
        var link = _answer["link"]!.GetValue<string>();
        _secrets.Add(link);
        _secrets.Add(link[(link.IndexOf('#') + 1)..]);
    }

    [Then("the answer has the recovery link, not to be cached, and the link works")]
    public async Task ThenTheRecoveryLinkWorks()
    {
        Assert.Equal("no-store", _last.Headers.CacheControl!.ToString());
        var link = _answer["link"]!.GetValue<string>();
        Assert.StartsWith($"{scenario.BaseAddress}recover#", link);
        Assert.True(_answer["signedOut"]!["clientSignIns"]!.GetValue<long>() >= 1);
        await using var scope = scenario.Factory.Services.CreateAsyncScope();
        var (account, refusal) = await scope.ServiceProvider.GetRequiredService<RecoveryService>().SignInAsync(link, CancellationToken.None);
        Assert.Null(refusal);
        Assert.Equal(_ids["carol"], account!.Id);
    }

    [Then("carol's CLI sign-in is refused from then on")]
    public async Task ThenCarolIsSignedOut() =>
        Assert.Equal(HttpStatusCode.Unauthorized, (await _cli["carol"].GetAsync("/v1/account")).StatusCode);

    // ── logs ──────────────────────────────────────────────────────────────────────

    [Then("the registry logged that a recovery link was made for {string}, by {string}")]
    public void ThenLogged(string other, string person)
    {
        var line = Assert.Single(scenario.Factory.Logs.Entries, e => e.EventId.Name == "RecoveryLinkMadeByAdministrator");
        Assert.Contains(_ids[other].ToString(), line.Message);
        Assert.Contains(_ids[person].ToString(), line.Message);
        // The capture saw everything, request lines included: a link in any of them would be found below.
        Assert.Contains(scenario.Factory.Logs.Entries, e => e.Level == Microsoft.Extensions.Logging.LogLevel.Trace);
    }

    [Then("no log line and no console line has either link or its code")]
    public void ThenNoLogHasTheLinks()
    {
        Assert.Equal(4, _secrets.Count);
        foreach (var secret in _secrets)
        {
            Assert.DoesNotContain(scenario.Factory.Logs.Entries, e => e.Message.Contains(secret, StringComparison.OrdinalIgnoreCase)
                || e.Exception?.ToString().Contains(secret, StringComparison.OrdinalIgnoreCase) == true);
            Assert.DoesNotContain(CapturedConsole.Lines, line => line.Contains(secret, StringComparison.OrdinalIgnoreCase));
        }
    }
}
