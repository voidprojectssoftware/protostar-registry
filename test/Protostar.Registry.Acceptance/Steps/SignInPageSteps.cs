using System.Buffers.Text;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Protostar.Registry.Acceptance.Support;
using Reqnroll;
using Xunit;

namespace Protostar.Registry.Acceptance.Steps;

/// <summary>Steps for SignInPages.feature: what the registry's pages hold, and what a browser is shown when GitHub did not finish a sign-in.</summary>
[Binding]
[Scope(Feature = "Every page of a sign-in is safe to show, and a sign-in that GitHub did not finish says what to do next")]
public sealed partial class SignInPageSteps(RegistryScenario scenario)
{
    // Written out, not taken from the registry's code: ADR 0017 section 9 gives it.
    private const string Policy =
        "default-src 'none'; script-src 'self'; connect-src 'self'; style-src 'self'; base-uri 'none'; frame-ancestors 'none'";

    private const string CliRedirect = "http://127.0.0.1:43117/callback";

    // Put in every part of a callback's address that anyone could write.
    private const string Made = "REPEATED";

    private readonly ServedGitHub _gitHub = new();
    private readonly string _verifier = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));

    private CookieContainer _cookies = new();
    private string? _state;
    private HttpResponseMessage? _last;
    private string _page = "";

    [Given("a registry whose GitHub is served here")]
    public Task GivenARegistry() => StartAsync(new Dictionary<string, string>());

    [Given("a registry in Development, with its dev sign-in, whose GitHub is served here")]
    public Task GivenADevelopmentRegistry() => StartAsync(new Dictionary<string, string> { [HostDefaults.EnvironmentKey] = Environments.Development });

    private Task StartAsync(Dictionary<string, string> settings)
    {
        _gitHub.Set("alice", 583231, "alice", "Alice A.");
        return scenario.StartAsync(services =>
        {
            _gitHub.AddTo(services);
            services.AddSingleton<Api.Identity.ClientMetadataDocumentHandler>(new ServedClientMetadataDocuments());
        }, settings);
    }

    // ── the pages ─────────────────────────────────────────────────────────────────

    [When("a browser opens {string}")]
    public Task WhenABrowserOpens(string address) => ShowAsync(Browser().GetAsync(address));

    [Then("it is shown a page with the status {int} and the heading {string}")]
    public void ThenItIsShownAPage(int status, string heading)
    {
        Assert.Equal((status, "text/html"), ((int)_last!.StatusCode, _last.Content.Headers.ContentType?.MediaType));
        Assert.Equal(heading, WebUtility.HtmlDecode(Tag().Replace(Assert.Single(Heading().Matches(_page)).Groups[1].Value, "")));
    }

    [Then("it is shown plain text with the status {int}")]
    public void ThenItIsShownPlainText(int status) =>
        Assert.Equal((status, "text/plain"), ((int)_last!.StatusCode, _last.Content.Headers.ContentType?.MediaType));

    [Then("the page is as strict as every page of the registry")]
    public async Task ThenThePageIsStrict()
    {
        ThenTheAnswerHasTheHeaders();
        Assert.DoesNotMatch(Inline(), _page);
        var files = PageFile().Matches(_page).Select(file => file.Groups[1].Value).ToList();
        Assert.NotEmpty(files);
        foreach (var file in files)
        {
            Assert.StartsWith("/", file);
            var answer = await Browser().GetAsync(file);
            Assert.Equal((HttpStatusCode.OK, "text/css"), (answer.StatusCode, answer.Content.Headers.ContentType?.MediaType));
            Assert.Equal("nosniff", answer.Headers.GetValues("X-Content-Type-Options").Single());
        }
    }

    [Then("the answer has the headers of every page of the registry")]
    public void ThenTheAnswerHasTheHeaders()
    {
        Assert.Equal(Policy, _last!.Headers.GetValues("Content-Security-Policy").Single());
        Assert.True(_last.Headers.CacheControl!.NoStore);
        Assert.Equal("nosniff", _last.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("DENY", _last.Headers.GetValues("X-Frame-Options").Single());
    }

    // ── an approval ───────────────────────────────────────────────────────────────

    [Given("{string} is signed in to the registry in her browser")]
    public async Task GivenSignedIn(string login) => (await Browser().GetAsync($"{AcceptanceSignIn.Path}?login={login}")).EnsureSuccessStatusCode();

    [When("claude.ai asks her browser for a sign-in")]
    public Task WhenClaudeAsks() => ShowAsync(Browser().GetAsync(ClaudeRequest()));

    [When("she answers with a form that is not from this sign-in")]
    public Task WhenSheAnswersWithAnotherForm()
    {
        var form = Form();
        form.Remove("__RequestVerificationToken");
        form["consent"] = "approve";
        return ShowAsync(Browser().PostAsync("/connect/authorize", new FormUrlEncodedContent(form)));
    }

    [When("she approves claude.ai and opens her approved clients")]
    public async Task WhenSheApproves()
    {
        await ShowAsync(Browser().GetAsync(ClaudeRequest()));
        var form = Form();
        form["consent"] = "approve";
        var approved = await Browser().PostAsync("/connect/authorize", new FormUrlEncodedContent(form));
        Assert.StartsWith(ServedClientMetadataDocuments.ClaudeAiCallback, approved.Headers.Location!.ToString());
        await ShowAsync(Browser().GetAsync("/client-consents"));
    }

    // ── at GitHub ─────────────────────────────────────────────────────────────────

    [Given("the CLI's sign-in has sent a browser to GitHub")]
    public async Task GivenSentToGitHub() => _state = StateOf(await Browser().GetAsync(CliRequest()));

    [Given("the CLI's sign-in has chosen GitHub")]
    public async Task GivenChoseGitHub()
    {
        var chooser = await Browser().GetAsync(CliRequest());
        Assert.StartsWith("/login?returnUrl=", chooser.Headers.Location!.ToString());
        await ShowAsync(Browser().GetAsync(chooser.Headers.Location));
        _state = StateOf(await Browser().GetAsync(LinkTo("/login/challenge?provider=github&")));
    }

    [When("the person presses Cancel at GitHub")]
    public Task WhenCancelled() => ComeBackAsync(new() { ["error"] = "access_denied", ["error_description"] = Made, ["error_uri"] = Made });

    [When("GitHub answers the callback with an error")]
    public Task WhenGitHubAnswersWithAnError() => ComeBackAsync(new() { ["error"] = Made, ["error_description"] = Made });

    [When("another browser opens the callback")]
    public Task WhenAnotherBrowserComesBack()
    {
        _cookies = new CookieContainer();
        return ComeBackAsync(new() { ["code"] = Made });
    }

    [When("GitHub cannot be reached when the browser comes back")]
    public Task WhenGitHubIsDown() => ComeBackWhileAsync(_ => throw new HttpRequestException("No route to github.com."));

    [When("GitHub refuses the code")]
    public Task WhenGitHubRefuses() => ComeBackWhileAsync(request => request.RequestUri!.AbsolutePath == "/login/oauth/access_token"
        ? new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent($$"""{"error":"incorrect_client_credentials","error_description":"{{Made}}"}""", Encoding.UTF8, "application/json"),
        }
        : null);

    [When("GitHub gives no profile")]
    public Task WhenGitHubGivesNoProfile() => ComeBackWhileAsync(request =>
        request.RequestUri!.AbsolutePath == "/user" ? new HttpResponseMessage(HttpStatusCode.BadGateway) : null);

    [Then("the page repeats nothing of the callback's address")]
    public void ThenThePageRepeatsNothing()
    {
        Assert.DoesNotContain(Made, _page);
        Assert.DoesNotContain("access_denied", _page);
        if (_state is not null)
            Assert.DoesNotContain(_state, _page);
    }

    [Then("the page links to nothing")]
    public void ThenThePageLinksToNothing() => Assert.DoesNotMatch(Link(), _page);

    [When("the browser tries again from that page and signs in at GitHub")]
    public async Task WhenTheBrowserTriesAgain()
    {
        _state = StateOf(await Browser().GetAsync(LinkTo("/login/challenge?provider=github&")));
        await ComeBackAsync(new() { ["code"] = "alice" });
        Assert.StartsWith("/connect/authorize?", _last!.Headers.Location!.ToString());
        _last = await Browser().GetAsync(_last.Headers.Location);
    }

    [When("the browser chooses another way from that page, and takes the dev sign-in")]
    public async Task WhenTheBrowserChoosesAnotherWay()
    {
        await ShowAsync(Browser().GetAsync(LinkTo("/login?returnUrl=")));
        var signedIn = await Browser().GetAsync(LinkTo("/login/challenge?provider=dev&"));
        _last = await Browser().GetAsync(signedIn.Headers.Location);
    }

    [Then("the CLI is sent a code for the request it was waiting with, and exchanges it")]
    public async Task ThenTheCliIsSentACode()
    {
        Assert.StartsWith(CliRedirect + "?", _last!.Headers.Location!.ToString());
        var query = QueryHelpers.ParseQuery(_last.Headers.Location.Query);
        Assert.Equal("cli-waits", query["state"].ToString());
        using var http = scenario.CreateAnonymousClient();
        var tokens = await http.PostAsync("/connect/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["client_id"] = "protostar-cli",
            ["code"] = query["code"].ToString(),
            ["redirect_uri"] = CliRedirect,
            ["code_verifier"] = _verifier,
        }));
        Assert.True(tokens.IsSuccessStatusCode, await tokens.Content.ReadAsStringAsync());
    }

    [Then("the registry has warned about GitHub with the error code {string}")]
    public void ThenTheRegistryHasWarned(string code)
    {
        var warning = scenario.Factory.Logs.Entries.Last(entry => entry.Level >= LogLevel.Warning);
        Assert.Equal($"GitHub did not finish a sign-in. Its error code: {code}.", warning.Message);
        Assert.NotNull(warning.Exception);
    }

    // ── helpers ───────────────────────────────────────────────────────────────────

    private HttpClient Browser() => RegistryScenario.CreateBrowserOn(scenario.Factory, _cookies);

    private async Task ShowAsync(Task<HttpResponseMessage> answer)
    {
        _last = await answer;
        _page = await _last.Content.ReadAsStringAsync();
    }

    private async Task ComeBackWhileAsync(Func<HttpRequestMessage, HttpResponseMessage?> gitHub)
    {
        _gitHub.Answer = gitHub;
        await ComeBackAsync(new() { ["code"] = Made });
        _gitHub.Answer = null;
    }

    private Task ComeBackAsync(Dictionary<string, string?> answer)
    {
        answer["state"] = _state;
        return ShowAsync(Browser().GetAsync(QueryHelpers.AddQueryString("/signin-github", answer)));
    }

    private static string StateOf(HttpResponseMessage toGitHub)
    {
        Assert.Equal("https://github.com/login/oauth/authorize", toGitHub.Headers.Location!.GetLeftPart(UriPartial.Path));
        return QueryHelpers.ParseQuery(toGitHub.Headers.Location.Query)["state"].ToString();
    }

    private string LinkTo(string start) =>
        Assert.Single(Link().Matches(_page).Select(link => WebUtility.HtmlDecode(link.Groups[1].Value)), href => href.StartsWith(start, StringComparison.Ordinal));

    private Dictionary<string, string> Form() => HiddenInput().Matches(_page)
        .ToDictionary(field => WebUtility.HtmlDecode(field.Groups[1].Value), field => WebUtility.HtmlDecode(field.Groups[2].Value));

    private string CliRequest() => Request("protostar-cli", CliRedirect, "openid profile registry offline_access", null);

    private string ClaudeRequest() => Request(
        ServedClientMetadataDocuments.ClaudeAi, ServedClientMetadataDocuments.ClaudeAiCallback, "registry:read offline_access", "https://localhost/mcp");

    private string Request(string client, string redirect, string scope, string? resource)
    {
        var parameters = new Dictionary<string, string?>
        {
            ["response_type"] = "code",
            ["client_id"] = client,
            ["redirect_uri"] = redirect,
            ["scope"] = scope,
            ["state"] = "cli-waits",
            ["code_challenge"] = Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(_verifier))),
            ["code_challenge_method"] = "S256",
        };
        if (resource is not null)
            parameters["resource"] = resource;
        return QueryHelpers.AddQueryString("/connect/authorize", parameters);
    }

    // A style element, a script element without a file, a style attribute, an event handler or a javascript: address.
    [GeneratedRegex("<style|<script(?![^>]*\\ssrc=)|<[^>]*\\s(style|on[a-z]+)\\s*=|=\\s*[\"']?javascript:", RegexOptions.IgnoreCase)]
    private static partial Regex Inline();

    [GeneratedRegex("<(?:link|script)\\s[^>]*?(?:href|src)=\"([^\"]*)\"")]
    private static partial Regex PageFile();

    [GeneratedRegex("<a\\s[^>]*?href=\"([^\"]*)\"")]
    private static partial Regex Link();

    [GeneratedRegex("<h1>(.*?)</h1>", RegexOptions.Singleline)]
    private static partial Regex Heading();

    [GeneratedRegex("<[^>]*>")]
    private static partial Regex Tag();

    [GeneratedRegex("<input type=\"hidden\" name=\"([^\"]*)\" value=\"([^\"]*)\">")]
    private static partial Regex HiddenInput();
}
