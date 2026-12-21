using System.Buffers.Text;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Protostar.Registry.Acceptance.Support;
using Reqnroll;
using Xunit;

namespace Protostar.Registry.Acceptance.Steps;

/// <summary>Steps for UpgradingSignIn.feature: a GitHub-only registry before, during and after the upgrade to accounts that need no GitHub id.</summary>
[Binding]
[Scope(Feature = "A registry that signs people in with GitHub is upgraded with no step")]
public sealed partial class UpgradingSignInSteps
{
    // The last migration of release 0.19.0, the last one whose accounts all need a GitHub id.
    private const string LastMigrationBefore = "20261220102407_ObjectStoreBuckets";
    private const string CliRedirect = "http://127.0.0.1/callback";
    private const string AliceGitHubId = "583231";
    private const string CarolGitHubId = "700001";

    // Written out, not taken from the registry's code: these are what release 0.19.0 puts in its cookie.
    private const string CookieName = ".AspNetCore.Cookies";
    private const string SessionClaim = "registry_session";
    private const string AccountClaim = "registry_account";

    private readonly RegistryScenario _scenario;
    private readonly ServedGitHub _gitHub = new();
    private readonly string _verifier = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));

    private CookieContainer _cookies = new();
    private Func<string>? _cookieFromBefore;
    private JsonObject? _tokensBefore;
    private JsonObject? _tokens;
    private string? _accountBefore;
    private HttpResponseMessage? _last;
    private HttpStatusCode[]? _answers;

    public UpgradingSignInSteps(RegistryScenario scenario) => _scenario = scenario;

    [Given("a registry of the release before, where {string} signed in with GitHub and pushed the skill {string}")]
    public async Task GivenRegistryOfTheReleaseBefore(string login, string skill)
    {
        await StartAsync();
        _gitHub.Set("alice", long.Parse(AliceGitHubId), login, "Alice A.");
        _tokensBefore = await SignInWithGitHubAsync("alice");
        _accountBefore = Claims(_tokensBefore)["sub"]!.GetValue<string>();
        using var http = ClientWith(_tokensBefore);
        (await new RegistryUser(login, http).PushSkillAsync(skill)).EnsureSuccessStatusCode();
        await _scenario.StopAsync();

        await _scenario.MigrateToAsync(LastMigrationBefore);
        Assert.Equal([["GitHubId", "NO"]], await _scenario.QueryAsync(
            """SELECT column_name, is_nullable FROM information_schema.columns WHERE table_name = 'Users' AND column_name LIKE 'GitHub%'"""));
        _cookieFromBefore = () => CookieOfTheReleaseBefore(AliceGitHubId, login, "Alice A.");
    }

    [Given("the registry has been upgraded with no change to its settings")]
    [Given("a registry that signs people in with GitHub")]
    public Task StartAsync() => _scenario.StartAsync(services =>
    {
        _gitHub.AddTo(services);
        services.AddSingleton<Api.Identity.ClientMetadataDocumentHandler>(new ServedClientMetadataDocuments());
    });

    [Given("an instance of the release before, still serving, has made an account for {string}")]
    public async Task GivenTheReleaseBeforeMadeAnAccount(string login)
    {
        // The columns release 0.19.0 inserts; it does not know the one this release added.
        _accountBefore = Guid.NewGuid().ToString();
        await _scenario.ExecuteAsync(
            $"""
            INSERT INTO "Users" ("Id", "AvatarUrl", "CreatedAt", "GitHubId", "Login", "Name")
            VALUES ('{_accountBefore}', NULL, now(), '{CarolGitHubId}', '{login}', NULL)
            """);
        _cookieFromBefore = () => CookieOfTheReleaseBefore(CarolGitHubId, login, null);
    }

    [When("her account is as the release before stores it")]
    public Task WhenHerAccountIsAsBefore() => _scenario.ExecuteAsync("""UPDATE "Users" SET "GitHubLogin" = NULL""");

    [Then("her CLI is told she is {string}, with the GitHub login {string}")]
    public Task ThenHerCliIsTold(string login, string gitHubLogin) => AssertUserInfoAsync(login, gitHubLogin);

    [Given("two accounts without GitHub, {string} and {string}")]
    public Task GivenAccountsWithoutGitHub(string first, string second) => _scenario.ExecuteAsync(
        $"""
        INSERT INTO "Users" ("Id", "CreatedAt", "Login") VALUES ('{Guid.NewGuid()}', now(), '{first}'), ('{Guid.NewGuid()}', now(), '{second}')
        """);

    [When("her browser, with the cookie from before, starts the CLI's sign-in")]
    public async Task WhenHerOldBrowserSignsIn()
    {
        UseCookie(_cookieFromBefore!());
        _last = await Browser().GetAsync(Authorize());
        _tokens = await ExchangeAsync(_last);
    }

    [When("her CLI refreshes with the refresh token from before")]
    public async Task WhenHerCliRefreshes() => _tokens = await TokenAsync(new Dictionary<string, string>
    {
        ["grant_type"] = "refresh_token",
        ["client_id"] = "protostar-cli",
        ["refresh_token"] = _tokensBefore!["refresh_token"]!.GetValue<string>(),
    });

    [When("she signs in to the CLI with GitHub in a new browser")]
    public async Task WhenSheSignsInWithGitHub() => _tokens = await SignInWithGitHubAsync("alice");

    [When("{string} signs in to the CLI with GitHub in a new browser")]
    public async Task WhenSomeoneSignsInWithGitHub(string login)
    {
        _gitHub.Set(login, login == "carol" ? long.Parse(CarolGitHubId) : 700002, login, login);
        _tokens = await SignInWithGitHubAsync(login);
    }

    [When("someone new signs in with GitHub in {int} browsers at once")]
    public async Task WhenSomeoneNewSignsInAtOnce(int browsers) => _answers = await Task.WhenAll(Enumerable.Range(0, browsers).Select(async _ =>
        (await RegistryScenario.CreateBrowserOn(_scenario.Factory, new CookieContainer()).GetAsync($"{AcceptanceSignIn.Path}?login=bob")).StatusCode));

    [Then("every one of those browsers is signed in")]
    public void ThenEveryBrowserIsSignedIn() => Assert.All(_answers!, status => Assert.Equal(HttpStatusCode.OK, status));

    [When("she renames herself {string} on GitHub and signs in to the CLI in a new browser")]
    public async Task WhenSheRenamesHerself(string login)
    {
        _gitHub.Set("alice", long.Parse(AliceGitHubId), login, "Alice A.");
        _tokens = await SignInWithGitHubAsync("alice");
    }

    [When("the browser of {string}, signed in without GitHub, starts the CLI's sign-in")]
    public async Task WhenABrowserWithoutGitHubSignsIn(string login)
    {
        var id = Assert.Single(await _scenario.QueryAsync($"""SELECT "Id" FROM "Users" WHERE "Login" = '{login}'"""))[0]!;
        UseCookie(Protect(new Claim(AccountClaim, id), new Claim(SessionClaim, "session")));
        _tokens = await ExchangeAsync(await Browser().GetAsync(Authorize()));
    }

    [When("a browser whose account is gone starts the CLI's sign-in")]
    public async Task WhenABrowserWhoseAccountIsGoneSignsIn()
    {
        UseCookie(Protect(
            new Claim(ClaimTypes.NameIdentifier, AliceGitHubId), new Claim(ClaimTypes.Name, "alice"),
            new Claim(AccountClaim, Guid.NewGuid().ToString()), new Claim(SessionClaim, "session")));
        _last = await Browser().GetAsync(Authorize());
    }

    [When("her browser, with the cookie from before, approves claude.ai")]
    public async Task WhenHerOldBrowserApproves()
    {
        UseCookie(_cookieFromBefore!());
        var page = await Browser().GetAsync(Authorize(
            ServedClientMetadataDocuments.ClaudeAi, ServedClientMetadataDocuments.ClaudeAiCallback, "registry:read offline_access", "https://localhost/mcp"));
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        var form = HiddenInput().Matches(await page.Content.ReadAsStringAsync())
            .ToDictionary(field => WebUtility.HtmlDecode(field.Groups[1].Value), field => WebUtility.HtmlDecode(field.Groups[2].Value));
        form["consent"] = "approve";
        _last = await Browser().PostAsync("/connect/authorize", new FormUrlEncodedContent(form));
    }

    [Then("claude.ai is sent a code for the same account")]
    public async Task ThenClaudeIsSentACode()
    {
        var tokens = await ExchangeAsync(_last!, ServedClientMetadataDocuments.ClaudeAi, ServedClientMetadataDocuments.ClaudeAiCallback, "https://localhost/mcp");
        Assert.Equal(_accountBefore, Claims(tokens)["sub"]!.GetValue<string>());
    }

    [Then("her browser's page of approved clients lists claude.ai")]
    public async Task ThenThePageListsClaude()
    {
        var page = await Browser().GetAsync("/client-consents");
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Contains("claude.ai", await page.Content.ReadAsStringAsync());
    }

    [Then("the CLI is signed in as the same account, with the same claims")]
    public async Task ThenTheSameAccountAndClaims()
    {
        // Everything but what differs between any two tokens of one account.
        static SortedDictionary<string, string> Lasting(JsonObject claims) => new(claims
            .Where(claim => claim.Key is not ("iat" or "exp" or "jti") && !claim.Key.StartsWith("oi_", StringComparison.Ordinal))
            .ToDictionary(claim => claim.Key, claim => claim.Value!.ToJsonString()));

        var claims = Claims(_tokens!);
        Assert.Equal(Lasting(Claims(_tokensBefore!)), Lasting(claims));
        AssertNamed(claims, "alice", "Alice A.");
        Assert.Equal(_accountBefore, claims["sub"]!.GetValue<string>());
        await AssertUserInfoAsync("alice", "alice");
    }

    [Then("the CLI is signed in as the same account, now called {string}")]
    [Then("the CLI is signed in as the account the other instance made, called {string}")]
    public async Task ThenTheSameAccountCalled(string login)
    {
        var claims = Claims(_tokens!);
        Assert.Equal(_accountBefore, claims["sub"]!.GetValue<string>());
        AssertNamed(claims, login);
        await AssertUserInfoAsync(login, login);
    }

    [Then("the CLI is signed in as another account, called {string}")]
    public async Task ThenAnotherAccountCalled(string login)
    {
        var claims = Claims(_tokens!);
        Assert.NotEqual(_accountBefore, claims["sub"]!.GetValue<string>());
        AssertNamed(claims, login);
        await AssertUserInfoAsync(login, login);
    }

    [Then("the CLI is signed in as {string}, with no GitHub login")]
    public async Task ThenSignedInWithNoGitHubLogin(string login)
    {
        var claims = Claims(_tokens!);
        Assert.Equal(login, claims["preferred_username"]!.GetValue<string>());
        Assert.False(claims.ContainsKey("github_login"));
        await AssertUserInfoAsync(login, null);
    }

    [Then("her browser, already signed in from then on, still gives the name {string}")]
    public async Task ThenHerBrowserStillGivesTheName(string login) =>
        AssertNamed(Claims(await ExchangeAsync(await Browser().GetAsync(Authorize()))), login);

    [Then("her new token reads the skill {string}")]
    public Task ThenHerNewTokenReads(string skill) => AssertReadsAsync(_tokens!, skill);

    [Then("her access token from before reads the skill {string}")]
    public Task ThenHerOldTokenReads(string skill) => AssertReadsAsync(_tokensBefore!, skill);

    [Then("the registry has {int} account(s)")]
    public async Task ThenTheRegistryHasAccounts(int count) =>
        Assert.Equal(count.ToString(), Assert.Single(await _scenario.QueryAsync("""SELECT count(*) FROM "Users" """))[0]);

    [Then("it is sent to GitHub to sign in")]
    public void ThenSentToGitHub() =>
        Assert.StartsWith("https://github.com/login/oauth/authorize?", _last!.Headers.Location!.ToString());

    [Then("her cookie has her GitHub id where the release before reads it, and names her registry account beside it")]
    public void ThenTheCookieServesBoth()
    {
        var cookie = _cookies.GetCookies(new Uri("https://localhost"))[CookieName]!.Value;
        var principal = Tickets().Unprotect(cookie)!.Principal;
        Assert.Equal(CarolGitHubId, principal.FindFirstValue(ClaimTypes.NameIdentifier));
        Assert.Equal("carol", principal.FindFirstValue(ClaimTypes.Name));
        Assert.Equal(Claims(_tokens!)["sub"]!.GetValue<string>(), principal.FindFirstValue(AccountClaim));
    }

    // The whole sign-in in a new browser: straight to GitHub, back to the callback with a code, on to the authorize request, a code for the CLI.
    private async Task<JsonObject> SignInWithGitHubAsync(string person)
    {
        _cookies = new CookieContainer();
        var browser = Browser();
        var toGitHub = await browser.GetAsync(Authorize());
        Assert.Equal("https://github.com/login/oauth/authorize", toGitHub.Headers.Location!.GetLeftPart(UriPartial.Path));
        var state = QueryHelpers.ParseQuery(toGitHub.Headers.Location.Query)["state"].ToString();

        var back = await browser.GetAsync(QueryHelpers.AddQueryString("/signin-github", new Dictionary<string, string?> { ["code"] = person, ["state"] = state }));
        Assert.Equal(HttpStatusCode.Redirect, back.StatusCode);
        Assert.StartsWith("/connect/authorize?", back.Headers.Location!.ToString());
        return await ExchangeAsync(await browser.GetAsync(back.Headers.Location));
    }

    private string Authorize(string clientId = "protostar-cli", string redirect = CliRedirect, string scope = "openid profile registry offline_access", string? resource = null)
    {
        var parameters = new Dictionary<string, string?>
        {
            ["response_type"] = "code",
            ["client_id"] = clientId,
            ["redirect_uri"] = redirect,
            ["scope"] = scope,
            ["state"] = "upgrade",
            ["code_challenge"] = Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(_verifier))),
            ["code_challenge_method"] = "S256",
        };
        if (resource is not null)
            parameters["resource"] = resource;
        return QueryHelpers.AddQueryString("/connect/authorize", parameters);
    }

    private Task<JsonObject> ExchangeAsync(HttpResponseMessage answer, string clientId = "protostar-cli", string redirect = CliRedirect, string? resource = null)
    {
        Assert.True(answer.StatusCode == HttpStatusCode.Redirect, $"Expected a redirect with a code, got {(int)answer.StatusCode}.");
        Assert.StartsWith(redirect, answer.Headers.Location!.ToString());
        var form = new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["client_id"] = clientId,
            ["code"] = QueryHelpers.ParseQuery(answer.Headers.Location.Query)["code"].ToString(),
            ["redirect_uri"] = redirect,
            ["code_verifier"] = _verifier,
        };
        if (resource is not null)
            form["resource"] = resource;
        return TokenAsync(form);
    }

    private async Task<JsonObject> TokenAsync(Dictionary<string, string> form)
    {
        using var http = _scenario.CreateAnonymousClient();
        var response = await http.PostAsync("/connect/token", new FormUrlEncodedContent(form));
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"/connect/token answered {(int)response.StatusCode}: {body}");
        return JsonNode.Parse(body)!.AsObject();
    }

    private async Task AssertReadsAsync(JsonObject tokens, string skill)
    {
        using var http = ClientWith(tokens);
        var response = await http.GetAsync($"/v1/skills/{skill}/files");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private async Task AssertUserInfoAsync(string login, string? gitHubLogin)
    {
        using var http = ClientWith(_tokens!);
        var user = (await http.GetFromJsonAsync<JsonObject>("/connect/userinfo"))!;
        Assert.Equal(Claims(_tokens!)["sub"]!.GetValue<string>(), user["sub"]!.GetValue<string>());
        Assert.Equal(login, user["preferred_username"]!.GetValue<string>());
        Assert.Equal(gitHubLogin, user["github_login"]?.GetValue<string>());
    }

    private static void AssertNamed(JsonObject claims, string login, string? name = null)
    {
        Assert.Equal(login, claims["preferred_username"]!.GetValue<string>());
        Assert.Equal(login, claims["github_login"]!.GetValue<string>());
        if (name is not null)
            Assert.Equal(name, claims["name"]!.GetValue<string>());
    }

    private static JsonObject Claims(JsonObject tokens) =>
        JsonNode.Parse(Base64Url.DecodeFromChars(tokens["access_token"]!.GetValue<string>().Split('.')[1]))!.AsObject();

    private HttpClient ClientWith(JsonObject tokens)
    {
        var http = _scenario.CreateAnonymousClient();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", tokens["access_token"]!.GetValue<string>());
        return http;
    }

    private HttpClient Browser() => RegistryScenario.CreateBrowserOn(_scenario.Factory, _cookies);

    private void UseCookie(string value)
    {
        _cookies = new CookieContainer();
        _cookies.Add(new Uri("https://localhost"), new Cookie(CookieName, value) { Secure = true });
    }

    // What release 0.19.0 puts in the cookie of a GitHub sign-in: the GitHub claims and a session id, and no registry account.
    private string CookieOfTheReleaseBefore(string gitHubId, string login, string? name)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, gitHubId),
            new(ClaimTypes.Name, login),
            new("urn:github:url", $"https://github.com/{login}"),
            new(SessionClaim, Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16))),
        };
        if (name is not null)
        {
            claims.Add(new Claim("urn:github:name", name));
            claims.Add(new Claim("urn:github:avatar", $"https://avatars.example/{gitHubId}"));
        }

        return Protect([.. claims]);
    }

    // Sealed with the registry's own keys, which are in its database and outlive the upgrade.
    private string Protect(params Claim[] claims) => Tickets().Protect(new AuthenticationTicket(
        new ClaimsPrincipal(new ClaimsIdentity(claims, "GitHub")),
        new AuthenticationProperties { IssuedUtc = DateTimeOffset.UtcNow.AddHours(-1), ExpiresUtc = DateTimeOffset.UtcNow.AddDays(13) },
        CookieAuthenticationDefaults.AuthenticationScheme));

    private ISecureDataFormat<AuthenticationTicket> Tickets() => _scenario.Factory.Services
        .GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get(CookieAuthenticationDefaults.AuthenticationScheme).TicketDataFormat;

    [GeneratedRegex("<input type=\"hidden\" name=\"([^\"]*)\" value=\"([^\"]*)\">")]
    private static partial Regex HiddenInput();
}
