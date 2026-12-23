using System.Buffers.Text;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.WebUtilities;
using Protostar.Registry.Acceptance.Support;
using Protostar.Registry.Api.Identity;
using Reqnroll;
using Xunit;

namespace Protostar.Registry.Acceptance.Steps;

/// <summary>Steps for ClosingAccounts.feature, beside the invites', passkeys', passwords' and recovery's own: the same browsers, authenticators and registry.</summary>
/// <remarks>
/// An administrator closes and opens accounts through the administrator's API with the CLI's sign-in, as the CLI does; everyone else signs in
/// through the pages, as a browser does. A client's tokens are what <c>/connect/token</c> gave it for a sign-in in the person's browser.
/// </remarks>
[Scope(Feature = "An administrator closes an account when somebody leaves, and opens it again")]
public sealed partial class InviteSteps
{
    private const string McpResource = "https://localhost/mcp";

    // The CLI's sign-in with registry:admin, and each person's MCP client's access token.
    private readonly Dictionary<string, string> _admin = [];
    private readonly Dictionary<string, string> _mcp = [];

    // ── the registry ──────────────────────────────────────────────────────────────

    [Given("a registry with a sign-in key that offers passkeys, a password and GitHub")]
    public Task GivenEveryWayIn()
    {
        OfferPasskeys("passkey,password,github");
        AddKey();
        return StartAsync(second: false);
    }

    // No passkeys and no password, so no recovery: nothing looks up a client's sign-in on a request to the API (ApiSignInTokenHandler).
    [Given("a registry with a sign-in key that offers GitHub only, open to anyone with GitHub")]
    public Task GivenGitHubOnly()
    {
        OfferPasskeys("github");
        _settings["GitHub:Registration"] = "open";
        AddKey();
        return StartAsync(second: false);
    }

    // ── its people ────────────────────────────────────────────────────────────────

    [Given("{string} has joined with a passkey as an administrator, and signed in to the CLI with the registry:admin scope")]
    public async Task GivenAdministratorWithPasskey(string person)
    {
        _code = await MakeAsync(true);
        Assert.Equal(Done, (await JoinWithPasskeyAsync(person, person, person, _code)).Location);
        _admin[person] = (await TokensAsync(person, "protostar-cli", "openid profile registry offline_access " + RegistryAuthorization.AdminScope, null)).Access;
    }

    [Given("{string} has joined with GitHub as an administrator, and signed in to the CLI with the registry:admin scope")]
    public async Task GivenAdministratorWithGitHub(string person)
    {
        await JoinWithNewInviteAsync(person, administrator: true);
        _admin[person] = (await TokensAsync(person, "protostar-cli", "openid profile registry offline_access " + RegistryAuthorization.AdminScope, null)).Access;
    }

    [Given("{string} has joined with GitHub")]
    public Task GivenJoinedWithGitHub(string person) => JoinWithNewInviteAsync(person, administrator: false);

    [Given("{string} has joined with GitHub, and signed in to the CLI and an MCP client")]
    public async Task GivenJoinedWithGitHubAndClients(string person)
    {
        await JoinWithNewInviteAsync(person, administrator: false);
        await SignInClientsAsync(person, personal: null);
    }

    [Given("{string} and {string} have each joined with a passkey, signed in to the CLI and an MCP client, and made an access token")]
    public async Task GivenBothHoldEverything(string first, string second)
    {
        foreach (var person in new[] { first, second })
        {
            await GivenJoinedWithPasskey(person);
            await SignInClientsAsync(person, personal: "ci");
            await AssertSignedInEverywhereAsync(person, still: true);
            await AssertMcpAsync(person, works: true);
        }
    }

    [Given("the operator has made a recovery link for {string}")]
    public async Task GivenALink(string person) => _link = await MakeLinkAsync(person);

    [Given("carol has pushed a skill called {string}")]
    public async Task GivenPushed(string name)
    {
        using var api = Api(_signIns["carol"].Access);
        Assert.Equal(HttpStatusCode.Created, (await new RegistryUser("carol", api).PushSkillAsync(name)).StatusCode);
    }

    [Given("a request made with carol's CLI access token is answered")]
    public async Task GivenCarolsTokenWorks()
    {
        using var api = Api(_signIns["carol"].Access);
        Assert.Equal(HttpStatusCode.OK, (await api.GetAsync("/v1/projects")).StatusCode);
    }

    // The CLI's and an MCP client's sign-ins in the person's browser, and an access token the CLI makes when personal names one.
    private async Task SignInClientsAsync(string person, string? personal)
    {
        var (access, refresh) = await TokensAsync(person, "protostar-cli", "openid profile registry offline_access", null);
        var token = "";
        if (personal is not null)
        {
            using var api = Api(access);
            var made = await api.PostAsJsonAsync("/v1/access-tokens", new { name = personal, readOnly = false });
            Assert.Equal(HttpStatusCode.Created, made.StatusCode);
            token = (await made.Content.ReadFromJsonAsync<JsonObject>())!["value"]!.GetValue<string>();
        }

        _signIns[person] = (access, refresh, token, _browsers[person].GetCookies(Origin)[CookieName]!.Value);
        _mcp[person] = (await TokensAsync(person, "protostar-mcp", "registry:read offline_access", McpResource)).Access;
    }

    // ── closing and opening ───────────────────────────────────────────────────────

    [When("{string} closes the account of {string}")]
    public async Task WhenCloses(string administrator, string person)
    {
        var account = await AdministerAsync(administrator, HttpMethod.Put, $"/v1/accounts/{await IdOfAsync(person)}/closed", HttpStatusCode.OK);
        Assert.NotNull(account["closedAt"]);
    }

    [When("{string} opens the account of {string} again")]
    public async Task WhenOpens(string administrator, string person)
    {
        var account = await AdministerAsync(administrator, HttpMethod.Delete, $"/v1/accounts/{await IdOfAsync(person)}/closed", HttpStatusCode.OK);
        Assert.Null(account["closedAt"]);
    }

    [Then("opening carol's account again changes nothing, and so does closing an account twice")]
    public async Task ThenNothingChangesTwice()
    {
        Assert.Null((await AdministerAsync("ada", HttpMethod.Delete, $"/v1/accounts/{await IdOfAsync("carol")}/closed", HttpStatusCode.OK))["closedAt"]);
        var path = $"/v1/accounts/{await IdOfAsync("dave")}/closed";
        var first = (await AdministerAsync("ada", HttpMethod.Put, path, HttpStatusCode.OK))["closedAt"]!.GetValue<DateTimeOffset>();
        Assert.Equal(first, (await AdministerAsync("ada", HttpMethod.Put, path, HttpStatusCode.OK))["closedAt"]!.GetValue<DateTimeOffset>());
    }

    [Then("closing an account nobody has is answered 404 {string}, and so is opening one")]
    public async Task ThenUnknown(string type)
    {
        foreach (var method in new[] { HttpMethod.Put, HttpMethod.Delete })
            Assert.Equal(ProblemType(type), (await AdministerAsync("ada", method, $"/v1/accounts/{Guid.NewGuid()}/closed", HttpStatusCode.NotFound))["type"]!.GetValue<string>());
    }

    [Then("{string} closing her own account is answered 409 {string}, and it stays open")]
    public async Task ThenNotTheLast(string person, string type)
    {
        Assert.Equal(ProblemType(type), (await AdministerAsync(person, HttpMethod.Put, $"/v1/accounts/{await IdOfAsync(person)}/closed", HttpStatusCode.Conflict))["type"]!.GetValue<string>());
        using var api = Api(_admin[person]);
        Assert.Null((await api.GetFromJsonAsync<JsonObject>("/v1/account"))!["closedAt"]);
    }

    [Then("{string} can take administering away from the closed {string}")]
    public async Task ThenTakesAwayFromClosed(string administrator, string person) =>
        Assert.False((await AdministerAsync(administrator, HttpMethod.Delete, $"/v1/accounts/{await IdOfAsync(person)}/administrator", HttpStatusCode.OK))
            ["isAdministrator"]!.GetValue<bool>());

    [Then("carol's CLI sign-in with the registry:admin scope is refused")]
    public async Task ThenCarolsAdminSignInIsRefused()
    {
        using var api = Api(_admin["carol"]);
        Assert.Equal(HttpStatusCode.Unauthorized, (await api.GetAsync("/v1/accounts")).StatusCode);
    }

    [Then("an administrator's recovery link for {string} is refused with 409 {string}")]
    public async Task ThenNoLinkForClosed(string person, string type) =>
        Assert.Equal(ProblemType(type), (await AdministerAsync("ada", HttpMethod.Post, $"/v1/accounts/{await IdOfAsync(person)}/recovery-link", HttpStatusCode.Conflict))
            ["type"]!.GetValue<string>());

    [Then("the accounts list {string} as closed, and {string} as open")]
    public async Task ThenListedClosedAndOpen(string closed, string open)
    {
        var accounts = await AccountsAsync();
        Assert.NotNull(accounts[closed]["closedAt"]);
        Assert.Null(accounts[open]["closedAt"]);
    }

    [Then("the accounts list {string} as open")]
    public async Task ThenListedOpen(string person) => Assert.Null((await AccountsAsync())[person]["closedAt"]);

    [Then("carol's skill {string} is still in the registry")]
    public async Task ThenSkillStays(string name) => Assert.Equal("1", (await scenario.QueryAsync(
        $"""SELECT count(*) FROM "Skills" WHERE "Name" = '{name}' AND "CreatorId" = '{await IdOfAsync("carol")}'"""))[0][0]);

    // ── the ways in ───────────────────────────────────────────────────────────────

    [Then("carol's passkey signs nobody in, and the page says {string}")]
    public async Task ThenPasskeyRefused(string says)
    {
        var browser = "carol's passkey " + Guid.NewGuid();
        await OpenSignInPageAsync(browser);
        var answer = await SignInWithPasskeyAsync(browser, "carol");
        Assert.True(answer.Status == HttpStatusCode.Forbidden, $"{answer.Status} {answer.Location}");
        Assert.Contains(says, answer.Page);
        Assert.False(IsSignedIn(browser));
    }

    [Then("carol's passkey signs her in again")]
    public Task ThenPasskeySignsIn() => AssertSignsInAsync("carol", Authenticator("carol").Credentials[0]);

    [Then("carol's passkey signs her in again, and her new CLI sign-in reads her skill {string}")]
    public async Task ThenSignsInAndReads(string name)
    {
        const string browser = "carol again";
        await OpenSignInPageAsync(browser);
        Assert.Equal(Done, (await SignInWithPasskeyAsync(browser, "carol")).Location);
        var (access, _) = await TokensAsync(browser, "protostar-cli", "openid profile registry", null);
        using var api = Api(access);
        Assert.Contains(name, await api.GetStringAsync("/v1/skills"));
    }

    [Then("carol's recovery code signs nobody in, the page says {string}, and it is not used up")]
    public async Task ThenCodeRefused(string says)
    {
        var answer = await UseCodeAsync("carol's code", _recoveryCodes["carol"][0]);
        Assert.Contains(says, answer.Page);
        Assert.False(IsSignedIn("carol's code"));
        Assert.Equal("8", (await scenario.QueryAsync($"""
            SELECT count(*) FROM "RecoveryCodes" WHERE "UserId" = '{await IdOfAsync("carol")}' AND "Kind" = 'Code' AND "UsedAt" IS NULL
            """))[0][0]);
    }

    [Then("the recovery link signs nobody in, and the page says {string}")]
    public async Task ThenLinkRefused(string says)
    {
        var answer = await UseCodeAsync("carol's link", _link);
        Assert.Contains(says, answer.Page);
        Assert.False(IsSignedIn("carol's link"));
        Assert.Equal("1", (await scenario.QueryAsync("""SELECT count(*) FROM "RecoveryCodes" WHERE "Kind" = 'Link' AND "UsedAt" IS NULL"""))[0][0]);
    }

    [Then("dave's password signs nobody in, and the page says {string}")]
    public async Task ThenPasswordRefused(string says)
    {
        var answer = await SignInWithPasswordAsync("dave's password", _passwords["dave"][^1]);
        Assert.Contains(says, answer.Page);
        Assert.False(IsSignedIn("dave's password"));
    }

    [Then("signing in with GitHub as {string} is answered 403, saying {string}, and her browser is not signed in")]
    public async Task ThenGitHubRefused(string person, string says)
    {
        var browser = person + " on GitHub";
        var answer = await FromGitHubAsync(person, await GetAsync(browser, CliRequest() + "&identity_provider=github"), browser);
        Assert.True(answer.Status == HttpStatusCode.Forbidden, $"{answer.Status} {answer.Location}");
        Assert.Contains(says, answer.Page);
        Assert.False(IsSignedIn(browser));
    }

    // ── what it held ──────────────────────────────────────────────────────────────

    [Then("carol's MCP client is refused")]
    public Task ThenCarolsMcpRefused() => AssertMcpAsync("carol", works: false);

    [Then("dave's MCP client still works")]
    public Task ThenDavesMcpWorks() => AssertMcpAsync("dave", works: true);

    [Then("a request made with carol's CLI access token is refused with 401, saying {string}")]
    public async Task ThenCarolsTokenRefused(string says)
    {
        using var api = Api(_signIns["carol"].Access);
        var answer = await api.GetAsync("/v1/projects");
        Assert.Equal(HttpStatusCode.Unauthorized, answer.StatusCode);
        Assert.Contains(says, answer.Headers.WwwAuthenticate.ToString());
    }

    [Then("carol's CLI refresh token is refused with {string}")]
    public async Task ThenCarolsRefreshRefused(string error)
    {
        using var http = scenario.CreateAnonymousClient(allowAutoRedirect: false);
        var refreshed = await http.PostAsync("/connect/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["client_id"] = "protostar-cli",
            ["refresh_token"] = _signIns["carol"].Refresh,
        }));
        Assert.Equal(HttpStatusCode.BadRequest, refreshed.StatusCode);
        Assert.Equal(error, (await refreshed.Content.ReadFromJsonAsync<JsonObject>())!["error"]!.GetValue<string>());
    }

    [Then("carol's CLI access token, refresh token and access token from before stay refused")]
    public Task ThenCarolsOldTokensStayRefused() => AssertSignedInEverywhereAsync("carol", still: false);

    // ── helpers ───────────────────────────────────────────────────────────────────

    // An MCP client's request to /mcp: answered when it works, 401 when it is refused before the endpoint is reached.
    private async Task AssertMcpAsync(string person, bool works)
    {
        if (works)
        {
            await using var client = await RegistryMcp.ConnectAsync(scenario, _mcp[person]);
            Assert.NotEmpty(await client.ListToolsAsync());
            return;
        }

        using var http = Api(_mcp[person]);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = new StringContent(
                """{"jsonrpc":"2.0","id":1,"method":"tools/list","params":{}}""", Encoding.UTF8, "application/json"),
        };
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.SendAsync(request)).StatusCode);
    }

    private async Task<JsonObject> AdministerAsync(string administrator, HttpMethod method, string path, HttpStatusCode expected)
    {
        using var api = Api(_admin[administrator]);
        using var request = new HttpRequestMessage(method, path);
        if (method == HttpMethod.Post)
            request.Content = JsonContent.Create(new { });
        var answer = await api.SendAsync(request);
        var body = await answer.Content.ReadAsStringAsync();
        Assert.True(answer.StatusCode == expected, $"{method} {path} answered {(int)answer.StatusCode}: {body}");
        return JsonNode.Parse(body)!.AsObject();
    }

    private async Task<Dictionary<string, JsonNode>> AccountsAsync()
    {
        using var api = Api(_admin["ada"]);
        return (await api.GetFromJsonAsync<JsonObject>("/v1/accounts"))!["accounts"]!.AsArray()
            .ToDictionary(a => a!["name"]!.GetValue<string>(), a => a!);
    }

    private async Task<Guid> IdOfAsync(string person) =>
        Guid.Parse((await scenario.QueryAsync($"""SELECT "Id" FROM "Users" WHERE "Login" = '{person}'"""))[0][0]!);

    private static string ProblemType(string type) => "https://protostar.dev/problems/" + type;

    // A client's sign-in in the browser, which is signed in, then the code exchanged for its tokens as the client exchanges it.
    private async Task<(string Access, string Refresh)> TokensAsync(string browser, string client, string scope, string? resource)
    {
        var verifier = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        var parameters = new Dictionary<string, string?>
        {
            ["response_type"] = "code",
            ["client_id"] = client,
            ["redirect_uri"] = CliRedirect,
            ["scope"] = scope,
            ["state"] = "waiting",
            ["code_challenge"] = Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))),
            ["code_challenge_method"] = "S256",
        };
        if (resource is not null)
            parameters["resource"] = resource;
        var sent = await GetAsync(browser, QueryHelpers.AddQueryString("/connect/authorize", parameters));
        Assert.True(sent.Location?.StartsWith(CliRedirect + "?", StringComparison.Ordinal) == true, $"{sent.Status} {sent.Location}");
        var form = new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["client_id"] = client,
            ["code"] = QueryHelpers.ParseQuery(new Uri(sent.Location!).Query)["code"].ToString(),
            ["redirect_uri"] = CliRedirect,
            ["code_verifier"] = verifier,
        };
        if (resource is not null)
            form["resource"] = resource;
        using var http = scenario.CreateAnonymousClient(allowAutoRedirect: false);
        var exchange = await http.PostAsync("/connect/token", new FormUrlEncodedContent(form));
        var tokens = (await exchange.Content.ReadFromJsonAsync<JsonObject>())!;
        Assert.True(exchange.IsSuccessStatusCode, tokens.ToJsonString());
        return (tokens["access_token"]!.GetValue<string>(), tokens["refresh_token"]?.GetValue<string>() ?? "");
    }
}
