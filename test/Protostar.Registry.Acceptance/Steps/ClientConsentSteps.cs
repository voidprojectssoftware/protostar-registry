using System.Buffers.Text;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using Protostar.Registry.Acceptance.Support;
using Protostar.Registry.Api.Identity;
using Reqnroll;
using Xunit;

namespace Protostar.Registry.Acceptance.Steps;

/// <summary>Steps for a client the registry did not seed: claude.ai's sign-in by metadata document, the consent page, and revoking.</summary>
/// <remarks>
/// claude.ai is played as it signs in: its client id URL, its one redirect URI, S256, <c>resource</c> and <c>offline_access</c>.
/// Its browser leg is the user's browser here, which keeps cookies (the sign-in and the consent form's antiforgery cookie) and
/// follows no redirects, so a step sees where the registry sends it.
/// </remarks>
[Binding]
public sealed partial class ClientConsentSteps
{
    private const string Resource = "https://localhost/mcp";

    private readonly RegistryScenario _scenario;
    private readonly AccessTokenSteps _tokens;
    private readonly ServedClientMetadataDocuments _documents = new();
    private readonly Dictionary<string, HttpClient> _browsers = new(StringComparer.Ordinal);
    private string _clientId = ServedClientMetadataDocuments.ClaudeAi;
    private string _redirectUri = ServedClientMetadataDocuments.ClaudeAiCallback;
    private string? _login;
    private string? _verifier;
    private HttpResponseMessage? _last;
    private string? _page;
    private string? _code;
    private string? _accessToken;
    private string? _refreshToken;

    public ClientConsentSteps(RegistryScenario scenario, AccessTokenSteps tokens)
    {
        _scenario = scenario;
        _tokens = tokens;
    }

    [Given("a running registry that serves claude.ai's metadata document")]
    public Task GivenRunning() => _scenario.StartAsync(services => services.AddSingleton<ClientMetadataDocumentHandler>(_documents));

    // ── discovery ─────────────────────────────────────────────────────────────────

    [Then("the authorization server metadata, at both well-known paths, offers client metadata documents to public clients")]
    public async Task ThenOffersDocuments()
    {
        foreach (var metadata in await ServerMetadataAsync())
        {
            Assert.True(metadata["client_id_metadata_document_supported"]!.GetValue<bool>());
            Assert.Equal(["none"], Strings(metadata["token_endpoint_auth_methods_supported"]));
            Assert.Contains("offline_access", Strings(metadata["scopes_supported"]));
            Assert.Null(metadata["registration_endpoint"]);
        }
    }

    [Then("it offers PKCE with {string} only")]
    public async Task ThenOnlyS256(string method)
    {
        foreach (var metadata in await ServerMetadataAsync())
            Assert.Equal([method], Strings(metadata["code_challenge_methods_supported"]));
    }

    // ── signing in ────────────────────────────────────────────────────────────────

    [When("claude.ai starts signing {string} in with the scope {string}")]
    public Task WhenClaudeStarts(string login, string scope) => StartAsync(login, scope, Resource);

    [When("claude.ai starts signing {string} in with the scope {string} and no resource")]
    public Task WhenClaudeStartsWithoutResource(string login, string scope) => StartAsync(login, scope, resource: null);

    [When("claude.ai starts signing {string} in with the redirect {string}")]
    public Task WhenClaudeStartsWithRedirect(string login, string redirect)
    {
        _redirectUri = redirect;
        return StartAsync(login, "registry:read offline_access", Resource);
    }

    [When("a client with the id {string} starts signing {string} in")]
    public Task WhenClientStarts(string clientId, string login)
    {
        _clientId = clientId;
        _redirectUri = "https://app.example/callback";
        return StartAsync(login, "registry:read", Resource);
    }

    [When("Claude Code starts signing {string} in by its metadata document on port {int}")]
    public Task WhenClaudeCodeStarts(string login, int port)
    {
        _clientId = "https://claude.ai/oauth/claude-code-client-metadata";
        _redirectUri = $"http://localhost:{port}/callback";
        return StartAsync(login, "registry:read offline_access", Resource);
    }

    [When("the CLI starts signing {string} in with the challenge method {string}")]
    public async Task WhenCliStarts(string login, string method)
    {
        _clientId = "protostar-cli";
        _redirectUri = "http://127.0.0.1/callback";
        _verifier = "verifier-verifier-verifier-verifier-verifier-1";
        var parameters = new Dictionary<string, string?>
        {
            ["response_type"] = "code",
            ["client_id"] = _clientId,
            ["redirect_uri"] = _redirectUri,
            ["scope"] = "openid registry",
            ["state"] = "cli",
            ["code_challenge"] = _verifier,
        };
        if (method != "none")
            parameters["code_challenge_method"] = method;
        _last = await (await BrowserAsync(login)).GetAsync(QueryHelpers.AddQueryString("/connect/authorize", parameters));
    }

    [Given("{string} has approved claude.ai with the scope {string}")]
    public async Task GivenApproved(string login, string scope)
    {
        await StartAsync(login, scope, Resource);
        await AnswerAsync("approve", withToken: true);
        Assert.NotNull(SentCode());
    }

    [Given("claude.ai has signed {string} in")]
    public async Task GivenSignedIn(string login)
    {
        await StartAsync(login, "registry:read offline_access", Resource);
        _code = SentCode() ?? throw new InvalidOperationException("The consent page was shown again.");
        await WhenExchanges();
    }

    // ── the consent page ──────────────────────────────────────────────────────────

    [Then("{string} is shown the consent page for {string}, which calls itself {string}, sending her to {string} with the scopes {string}")]
    public async Task ThenConsentPage(string login, string host, string name, string destination, string scopes)
    {
        Assert.Equal(login, _login);
        Assert.True(_last!.StatusCode == HttpStatusCode.OK, $"Expected the consent page, got {(int)_last.StatusCode} {_last.Headers.Location}");
        _page = await _last.Content.ReadAsStringAsync();
        Assert.Contains($"<span class=\"host\">{host}</span>", _page);
        Assert.Contains($"<em>{name}</em>", _page);
        Assert.Contains($"your browser goes to <strong>{destination}</strong>", _page);
        Assert.Contains($"as <strong>{login}</strong>", _page);
        foreach (var scope in scopes.Split(", "))
            Assert.Contains($"<li><code>{scope}</code>", _page);
        Assert.Equal("DENY", _last.Headers.GetValues("X-Frame-Options").Single());
        Assert.Contains("frame-ancestors 'none'", _last.Headers.GetValues("Content-Security-Policy").Single());
    }

    [Then("the consent page warns that any program on alice's computer could claim to be the client")]
    public async Task ThenLoopbackWarning()
    {
        Assert.Equal(HttpStatusCode.OK, _last!.StatusCode);
        var page = await _last.Content.ReadAsStringAsync();
        Assert.Contains("Any program running", page);
        Assert.Contains("<em>Claude Code</em>", page);
    }

    [Then("no code has been sent to claude.ai")]
    public void ThenNoCode() => Assert.Null(SentCode());

    [When("{string} approves")]
    public Task WhenApproves(string login) => AnswerAsync("approve", withToken: true);

    [When("{string} denies")]
    public Task WhenDenies(string login) => AnswerAsync("deny", withToken: true);

    [When("{string} approves with no antiforgery token")]
    public Task WhenApprovesWithoutToken(string login) => AnswerAsync("approve", withToken: false);

    [When("{string} signs in again in the same browser and approves with the token from before")]
    public async Task WhenApprovesAfterNewSignIn(string login)
    {
        var form = Form(_page!);
        (await _browsers[login].GetAsync($"{AcceptanceSignIn.Path}?login={login}")).EnsureSuccessStatusCode();
        form["consent"] = "approve";
        _last = await _browsers[login].PostAsync("/connect/authorize", new FormUrlEncodedContent(form));
    }

    [Then("the answer is refused with 400 and no code is sent")]
    public async Task ThenAnswerRefused()
    {
        Assert.True(_last!.StatusCode == HttpStatusCode.BadRequest, $"{(int)_last.StatusCode} {_last.Headers.Location}");
        Assert.Contains("Nothing was approved", await _last.Content.ReadAsStringAsync());
        Assert.Null(_last.Headers.Location);
    }

    // ── the redirect and the tokens ───────────────────────────────────────────────

    [Then("claude.ai is sent a code at {string}")]
    public void ThenCodeSent(string callback)
    {
        Assert.True(_last!.StatusCode == HttpStatusCode.Redirect, $"Expected a redirect, got {(int)_last.StatusCode}");
        Assert.StartsWith(callback + "?", _last.Headers.Location!.ToString());
        var query = QueryHelpers.ParseQuery(_last.Headers.Location.Query);
        Assert.Equal("claude-state", query["state"].ToString());
        Assert.Equal("https://localhost/", query["iss"].ToString());
        _code = SentCode();
        Assert.False(string.IsNullOrEmpty(_code));
    }

    [Then("claude.ai is sent the error {string} and no code")]
    [Then("the CLI is sent the error {string} and no code")]
    public void ThenErrorSent(string error)
    {
        Assert.True(_last!.StatusCode == HttpStatusCode.Redirect, $"Expected a redirect, got {(int)_last.StatusCode}");
        Assert.StartsWith(_redirectUri, _last.Headers.Location!.ToString());
        var query = QueryHelpers.ParseQuery(_last.Headers.Location.Query);
        Assert.Equal(error, query["error"].ToString());
        Assert.False(query.ContainsKey("code"));
    }

    [When("claude.ai exchanges the code with its PKCE verifier")]
    public async Task WhenExchanges()
    {
        var response = await TokenAsync(new()
        {
            ["grant_type"] = "authorization_code",
            ["client_id"] = _clientId,
            ["code"] = _code!,
            ["redirect_uri"] = _redirectUri,
            ["code_verifier"] = _verifier!,
            ["resource"] = Resource,
        });
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        Keep((await response.Content.ReadFromJsonAsync<JsonObject>())!);
    }

    [Then("claude.ai holds a token for the MCP endpoint with the scope {string} and a refresh token")]
    public void ThenHoldsToken(string scope)
    {
        var claims = JsonNode.Parse(Base64Url.DecodeFromChars(_accessToken!.Split('.')[1]))!.AsObject();
        Assert.Equal(Resource, claims["aud"]!.GetValue<string>());
        Assert.Equal(ServedClientMetadataDocuments.ClaudeAi, claims["client_id"]!.GetValue<string>());
        Assert.Equal([scope], claims["scope"]!.GetValue<string>().Split(' ').Where(s => s.StartsWith("registry", StringComparison.Ordinal)));
        Assert.False(string.IsNullOrEmpty(_refreshToken));
    }

    [Then("claude.ai's token lists the tools on the MCP endpoint")]
    public async Task ThenListsTools()
    {
        await using var client = await RegistryMcp.ConnectAsync(_scenario, _accessToken!);
        Assert.Contains("search", (await client.ListToolsAsync()).Select(t => t.Name));
    }

    [When("claude.ai refreshes its token")]
    public async Task WhenRefreshes()
    {
        var response = await RefreshAsync();
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        Keep((await response.Content.ReadFromJsonAsync<JsonObject>())!);
    }

    [Then("claude.ai's refresh is refused with {string}")]
    public async Task ThenRefreshRefused(string error)
    {
        var response = await RefreshAsync();
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(error, (await response.Content.ReadFromJsonAsync<JsonObject>())!["error"]!.GetValue<string>());
    }

    [Then("claude.ai's token is answered 401 at the MCP endpoint")]
    public async Task ThenTokenRefused()
    {
        using var http = _scenario.CreateAnonymousClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = JsonContent.Create(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "tools/list", ["params"] = new JsonObject() }),
        };
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        request.Headers.Add("Mcp-Method", "tools/list");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _accessToken);
        var response = await http.SendAsync(request);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Contains("error=\"invalid_token\"", Assert.Single(response.Headers.WwwAuthenticate).Parameter);
    }

    // ── approvals ─────────────────────────────────────────────────────────────────

    [Then("alice's approved clients are {string} with the scopes {string}")]
    public async Task ThenApprovedClients(string host, string scopes)
    {
        var consent = Assert.Single((await _scenario.User("alice").GetJsonAsync("/v1/client-consents")).AsArray())!;
        Assert.Equal(host, consent["host"]!.GetValue<string>());
        Assert.Equal("Claude", consent["name"]!.GetValue<string>());
        Assert.Equal(ServedClientMetadataDocuments.ClaudeAi, consent["clientId"]!.GetValue<string>());
        Assert.Equal(scopes.Split(", "), Strings(consent["scopes"]));
    }

    [Then("alice has approved no client")]
    public async Task ThenNoneApproved() => Assert.Empty((await _scenario.User("alice").GetJsonAsync("/v1/client-consents")).AsArray());

    [When("{string} revokes claude.ai over the API")]
    public async Task WhenRevokesOverApi(string login)
    {
        var user = _scenario.User(login);
        var consent = Assert.Single((await user.GetJsonAsync("/v1/client-consents")).AsArray())!;
        Assert.Equal(HttpStatusCode.NoContent, (await user.Http.DeleteAsync($"/v1/client-consents/{consent["id"]!.GetValue<string>()}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await user.Http.DeleteAsync($"/v1/client-consents/{consent["id"]!.GetValue<string>()}")).StatusCode);
    }

    [Then("alice's page of approved clients lists {string}")]
    public async Task ThenPageLists(string host)
    {
        var page = await ConsentListAsync("alice");
        Assert.Contains($"<strong>{host}</strong>", page);
        Assert.Contains("Revoke", page);
    }

    [Then("alice's page of approved clients lists nothing")]
    public async Task ThenPageListsNothing() => Assert.Contains("You have not approved any client.", await ConsentListAsync("alice"));

    [When("{string} revokes claude.ai on the page")]
    public async Task WhenRevokesOnPage(string login)
    {
        var page = await ConsentListAsync(login);
        var action = WebUtility.HtmlDecode(RevokeAction().Match(page).Groups[1].Value);

        // Without the page's token, nothing is revoked.
        var forged = await _browsers[login].PostAsync(action, new FormUrlEncodedContent(new Dictionary<string, string>()));
        Assert.Equal(HttpStatusCode.BadRequest, forged.StatusCode);
        Assert.Single((await _scenario.User(login).GetJsonAsync("/v1/client-consents")).AsArray());

        var response = await _browsers[login].PostAsync(action, new FormUrlEncodedContent(Hidden(page)));
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/client-consents?revoked=true", response.Headers.Location!.ToString());
    }

    [Then("listing approved clients with alice's token {string} is answered 403")]
    public async Task ThenTokenCannotList(string name)
    {
        using var http = _scenario.CreateAnonymousClient();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _tokens.Value(name));
        Assert.Equal(HttpStatusCode.Forbidden, (await http.GetAsync("/v1/client-consents")).StatusCode);
    }

    // ── documents ─────────────────────────────────────────────────────────────────

    [Given("{string} serves Claude Code's document")]
    public void GivenClaudeCode(string url) => _documents.Serve(url, new JsonObject
    {
        ["client_id"] = url,
        ["client_name"] = "Claude Code",
        ["client_uri"] = "https://claude.ai",
        ["redirect_uris"] = new JsonArray("http://localhost/callback", "http://127.0.0.1/callback"),
        ["grant_types"] = new JsonArray("authorization_code", "refresh_token"),
        ["response_types"] = new JsonArray("code"),
        ["token_endpoint_auth_method"] = "none",
    });

    [Given("{string} serves a document naming another client id")]
    public void GivenOtherId(string url) => _documents.Serve(url, Document(ServedClientMetadataDocuments.ClaudeAi));

    [Given("{string} serves a document with a redirect to another host")]
    public void GivenOtherHost(string url) => _documents.Serve(url, Document(url, "https://evil.example/callback"));

    [Given("{string} serves a document with an http redirect that is not loopback")]
    public void GivenHttpRedirect(string url) => _documents.Serve(url, Document(url, "http://app.example/callback"));

    [Given("{string} serves a document with no client name")]
    public void GivenNoName(string url)
    {
        var document = Document(url);
        document.Remove("client_name");
        _documents.Serve(url, document);
    }

    [Given("{string} serves a document asking for a client secret")]
    public void GivenSecret(string url)
    {
        var document = Document(url);
        document["token_endpoint_auth_method"] = "client_secret_basic";
        _documents.Serve(url, document);
    }

    [Given("{string} serves a document of {int} bytes")]
    public void GivenLarge(string url, int size)
    {
        var document = Document(url);
        document["client_uri"] = "https://app.example/" + new string('x', size);
        _documents.Serve(url, document);
    }

    [Given("{string} serves a 404")]
    public void Given404(string url) => _documents.Serve(url, HttpStatusCode.NotFound, "{}"u8.ToArray());

    [Given("{string} serves text that is not JSON")]
    public void GivenNotJson(string url) => _documents.Serve(url, HttpStatusCode.OK, "<html>hello</html>"u8.ToArray());

    [Then("the sign-in is refused with 400 {string} in the browser")]
    public async Task ThenRefusedInBrowser(string error)
    {
        var body = await _last!.Content.ReadAsStringAsync();
        Assert.True(_last.StatusCode == HttpStatusCode.BadRequest, $"{(int)_last.StatusCode} {_last.Headers.Location}: {body}");
        Assert.Null(_last.Headers.Location);
        Assert.Contains($"error:{error}", body);
    }

    [Then("the registry fetched nothing")]
    public void ThenFetchedNothing() => Assert.Equal(0, _documents.AllFetches);

    // ── helpers ───────────────────────────────────────────────────────────────────

    private async Task StartAsync(string login, string scope, string? resource)
    {
        _login = login;
        _verifier = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        var parameters = new Dictionary<string, string?>
        {
            ["response_type"] = "code",
            ["client_id"] = _clientId,
            ["redirect_uri"] = _redirectUri,
            ["scope"] = scope,
            ["state"] = "claude-state",
            ["code_challenge"] = Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(_verifier))),
            ["code_challenge_method"] = "S256",
        };
        if (resource is not null)
            parameters["resource"] = resource;
        _last = await (await BrowserAsync(login)).GetAsync(QueryHelpers.AddQueryString("/connect/authorize", parameters));
        if (_last.StatusCode == HttpStatusCode.OK)
            _page = await _last.Content.ReadAsStringAsync();
    }

    private async Task AnswerAsync(string decision, bool withToken)
    {
        var form = Form(_page!);
        if (!withToken)
            form.Remove("__RequestVerificationToken");
        form["consent"] = decision;
        _last = await _browsers[_login!].PostAsync("/connect/authorize", new FormUrlEncodedContent(form));
    }

    private string? SentCode() =>
        _last is { StatusCode: HttpStatusCode.Redirect, Headers.Location: { } location } &&
        QueryHelpers.ParseQuery(location.Query).TryGetValue("code", out var code)
            ? code.ToString()
            : null;

    private async Task<HttpClient> BrowserAsync(string login)
    {
        if (!_browsers.TryGetValue(login, out var browser))
            _browsers[login] = browser = await _scenario.CreateBrowserAsync(login);
        return browser;
    }

    private async Task<string> ConsentListAsync(string login)
    {
        var response = await (await BrowserAsync(login)).GetAsync("/client-consents");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsStringAsync();
    }

    private Task<HttpResponseMessage> RefreshAsync() => TokenAsync(new()
    {
        ["grant_type"] = "refresh_token",
        ["client_id"] = _clientId,
        ["refresh_token"] = _refreshToken!,
        ["resource"] = Resource,
    });

    private async Task<HttpResponseMessage> TokenAsync(Dictionary<string, string> form)
    {
        using var http = _scenario.CreateAnonymousClient();
        return await http.PostAsync("/connect/token", new FormUrlEncodedContent(form));
    }

    private void Keep(JsonObject tokens)
    {
        _accessToken = tokens["access_token"]!.GetValue<string>();
        _refreshToken = tokens["refresh_token"]?.GetValue<string>();
    }

    private async Task<List<JsonObject>> ServerMetadataAsync()
    {
        using var http = _scenario.CreateAnonymousClient();
        var documents = new List<JsonObject>();
        foreach (var path in new[] { "/.well-known/oauth-authorization-server", "/.well-known/openid-configuration" })
            documents.Add((await http.GetFromJsonAsync<JsonObject>(path))!);
        return documents;
    }

    private static JsonObject Document(string clientId, string redirect = "https://app.example/callback") => new()
    {
        ["client_id"] = clientId,
        ["client_name"] = "Example",
        ["redirect_uris"] = new JsonArray(redirect),
        ["token_endpoint_auth_method"] = "none",
    };

    private static List<string> Strings(JsonNode? array) => [.. array!.AsArray().Select(s => s!.GetValue<string>())];

    private static Dictionary<string, string> Form(string page) => Hidden(page);

    private static Dictionary<string, string> Hidden(string page)
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Match field in HiddenInput().Matches(page))
            fields[WebUtility.HtmlDecode(field.Groups[1].Value)] = WebUtility.HtmlDecode(field.Groups[2].Value);
        return fields;
    }

    [GeneratedRegex("<input type=\"hidden\" name=\"([^\"]*)\" value=\"([^\"]*)\">")]
    private static partial Regex HiddenInput();

    [GeneratedRegex("<form method=\"post\" action=\"(/client-consents/[^\"]+/revoke)\">")]
    private static partial Regex RevokeAction();
}
