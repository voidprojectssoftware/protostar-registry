using System.Text.Json.Nodes;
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
public sealed partial class SignInPageSteps(RegistryScenario scenario) : IAsyncDisposable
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
    private RecordingOtlpEndpoint? _telemetry;

    [Given("a registry whose GitHub is served here")]
    public Task GivenARegistry() => StartAsync(new Dictionary<string, string>());

    [Given("a registry with a sign-in key, whose GitHub is served here")]
    public Task GivenARegistryWithAKey() =>
        StartAsync(new Dictionary<string, string> { ["SignIn:Key"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)) });

    [Given("a registry that needs an invite, whose GitHub is served here")]
    public Task GivenARegistryThatNeedsAnInvite() => StartAsync(new Dictionary<string, string> { ["GitHub:Registration"] = "invite" });

    [Given("a registry that offers passkeys and needs an invite, whose GitHub is served here")]
    public Task GivenARegistryWithPasskeys() => StartAsync(new Dictionary<string, string>
    {
        ["SignIn:Providers"] = "passkey,github",
        ["PublicOrigin"] = "https://localhost",
    });

    [Given("a new registry that offers passkeys, whose first account is its administrator's, whose GitHub is served here")]
    public Task GivenANewRegistryWithPasskeys() => StartAsync(new Dictionary<string, string>
    {
        ["SignIn:Providers"] = "passkey,github",
        ["PublicOrigin"] = "https://localhost",
        [Api.Identity.SignInSettings.FirstAccountSetting] = RegistryFactory.Unset,
    });

    [Given("a registry that offers passkeys and lets anyone join with GitHub, whose GitHub is served here")]
    public Task GivenARegistryWithPasskeysOpenToGitHub() => StartAsync(new Dictionary<string, string>
    {
        ["SignIn:Providers"] = "passkey,github",
        ["GitHub:Registration"] = "open",
        ["PublicOrigin"] = "https://localhost",
    });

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

    // Other features write to the same console at the same time, but none of them writes what is looked for here.
    [Given("a registry that logs as a deployment does and exports its telemetry, whose GitHub is served here")]
    public async Task GivenARegistryThatTells()
    {
        CapturedConsole.Install();
        _telemetry = new RecordingOtlpEndpoint();
        await _telemetry.StartAsync(answers: true);
        await StartAsync(new Dictionary<string, string>
        {
            // What appsettings.json has; the suite's own registry is quieter.
            ["Logging:LogLevel:Default"] = "Information",
            ["OTEL_EXPORTER_OTLP_ENDPOINT"] = _telemetry.Url,
            ["OTEL_EXPORTER_OTLP_PROTOCOL"] = "http/protobuf",
            ["OTEL_BSP_SCHEDULE_DELAY"] = "100",
            ["OTEL_BLRP_SCHEDULE_DELAY"] = "100",
        });
    }

    public async ValueTask DisposeAsync()
    {
        if (_telemetry is not null)
            await _telemetry.DisposeAsync();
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
            Assert.Equal((HttpStatusCode.OK, file.EndsWith(".js", StringComparison.Ordinal) ? "text/javascript" : "text/css"), (answer.StatusCode, answer.Content.Headers.ContentType?.MediaType));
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

    // ── joining and inviting ──────────────────────────────────────────────────────

    [When("someone called {string} on GitHub signs in without an invite")]
    public async Task WhenSomeoneWithoutAnInvite(string login)
    {
        _gitHub.Set("mallory", 666, login, login);
        _state = StateOf(await Browser().GetAsync(CliRequest()));
        await ComeBackAsync(new() { ["code"] = "mallory" });
        Assert.Contains(WebUtility.HtmlEncode(login), _page);
    }

    [When("a browser gives the join page {string} as an invite")]
    public Task WhenGivesAnInvite(string code) => ShowAsync(GiveAsync(code));

    [When("{string} joins with an administrator's invite")]
    public Task WhenJoins(string person) => JoinAsync(person, administrator: true);

    [When("she makes an invite")]
    public async Task WhenSheMakesAnInvite()
    {
        await ShowAsync(Browser().GetAsync("/invites"));
        await ShowAsync(Browser().PostAsync("/invites", new FormUrlEncodedContent(new Dictionary<string, string> { ["__RequestVerificationToken"] = AnyToken() })));
        Assert.Contains("https://localhost/join#", _page);
    }

    [When("she makes an invite with a form that is not from this sign-in")]
    public Task WhenSheMakesAnInviteWithAnotherForm() => ShowAsync(Browser().PostAsync("/invites", new FormUrlEncodedContent([])));

    [When("someone who joined with an invite opens the page of invites")]
    public async Task WhenSomeoneElseOpensTheInvites()
    {
        _gitHub.Set("bob", 777, "bob", "Bob");
        _cookies = new CookieContainer();
        await JoinAsync("bob", administrator: false);
        await ShowAsync(Browser().GetAsync("/invites"));
    }

    private async Task JoinAsync(string person, bool administrator)
    {
        await using var scope = scenario.Factory.Services.CreateAsyncScope();
        var (_, code) = await scope.ServiceProvider.GetRequiredService<Api.Identity.InviteService>().MakeForOperatorAsync(administrator, CancellationToken.None);
        _state = StateOf(await GiveAsync(code.Value));
        await ComeBackAsync(new() { ["code"] = person });
        await ShowAsync(Browser().GetAsync(_last!.Headers.Location));
    }

    private Task<HttpResponseMessage> GiveAsync(string code) =>
        Browser().PostAsync("/join", new FormUrlEncodedContent(new Dictionary<string, string> { ["code"] = code, ["provider"] = "github" }));

    // ── passkeys ──────────────────────────────────────────────────────────────────

    [When("a browser chooses to join with a passkey and an invite")]
    public async Task WhenChoosesPasskey()
    {
        await using var scope = scenario.Factory.Services.CreateAsyncScope();
        var (_, code) = await scope.ServiceProvider.GetRequiredService<Api.Identity.InviteService>().MakeForOperatorAsync(false, CancellationToken.None);
        await ShowAsync(Browser().PostAsync("/join", new FormUrlEncodedContent(new Dictionary<string, string> { ["code"] = code.Value, ["provider"] = "passkey" })));
    }

    [When("a browser chooses to make the first account with a passkey")]
    public Task WhenChoosesTheFirstAccount() =>
        ShowAsync(Browser().PostAsync("/join", new FormUrlEncodedContent(new Dictionary<string, string> { ["code"] = "", ["provider"] = "passkey" })));

    [When("it calls itself {string}")]
    public Task WhenItCallsItself(string name)
    {
        var form = Fields();
        form["name"] = name;
        return ShowAsync(Browser().PostAsync("/join/name", new FormUrlEncodedContent(form)));
    }

    [When("its device answers with something that is not a passkey")]
    public async Task WhenItAnswersWithJunk()
    {
        var form = Fields();
        (await Browser().PostAsync("/join/passkey/options", new FormUrlEncodedContent(form))).EnsureSuccessStatusCode();
        form["credential"] = "{\"id\":\"AAAA\",\"type\":\"public-key\"}";
        _form = form;
        await ShowAsync(Browser().PostAsync("/join/passkey", new FormUrlEncodedContent(form)));
    }

    [When("it answers again without asking for the options")]
    public Task WhenItAnswersAgain() => ShowAsync(Browser().PostAsync("/join/passkey", new FormUrlEncodedContent(_form)));

    [When("a browser signs in with a passkey this registry does not know")]
    public async Task WhenSignsInWithUnknown()
    {
        _cookies = new CookieContainer();
        (await Browser().PostAsync("/login/passkey/options", new FormUrlEncodedContent([]))).EnsureSuccessStatusCode();
        _form = new Dictionary<string, string>
        {
            ["credential"] = new JsonObject
            {
                ["id"] = "AAAA",
                ["type"] = "public-key",
                ["response"] = new JsonObject { ["userHandle"] = Base64Url.EncodeToString(Guid.NewGuid().ToByteArray(bigEndian: true)) },
            }.ToJsonString(),
            ["returnUrl"] = "/\"><script>alert(1)</script>",
        };
        await ShowAsync(Browser().PostAsync("/login/passkey", new FormUrlEncodedContent(_form)));
    }

    [When("it signs in again without asking for the options")]
    public Task WhenSignsInAgain() => ShowAsync(Browser().PostAsync("/login/passkey", new FormUrlEncodedContent(_form)));

    private Dictionary<string, string> _form = [];

    // ── a password ────────────────────────────────────────────────────────────────

    [Given("a registry that offers a password and needs an invite, whose GitHub is served here")]
    public Task GivenARegistryWithAPassword() => StartAsync(new Dictionary<string, string> { ["SignIn:Providers"] = "password" });

    [When("it gives the sign-in page {string} as a password")]
    public Task WhenItGivesAPassword(string password)
    {
        var form = Fields();
        form["password"] = password;
        return ShowAsync(Browser().PostAsync("/login/password", new FormUrlEncodedContent(form)));
    }

    [When("a browser chooses to join with a password and an invite")]
    public async Task WhenChoosesPassword()
    {
        await using var scope = scenario.Factory.Services.CreateAsyncScope();
        var (_, code) = await scope.ServiceProvider.GetRequiredService<Api.Identity.InviteService>().MakeForOperatorAsync(false, CancellationToken.None);
        await ShowAsync(Browser().PostAsync("/join", new FormUrlEncodedContent(new Dictionary<string, string> { ["code"] = code.Value, ["provider"] = "password" })));
    }

    [When("it calls itself {string}, to join with a password")]
    public Task WhenItCallsItselfForAPassword(string name)
    {
        var form = Fields();
        form["name"] = name;
        return ShowAsync(Browser().PostAsync("/join/password", new FormUrlEncodedContent(form)));
    }

    // As a person who saved the password presses the page's button: the form as the page filled it in, followed to where it goes.
    [When("it signs in with the form on that page")]
    public async Task WhenItSignsInFromThePage()
    {
        var form = Fields();
        form["password"] = WebUtility.HtmlDecode(Regex.Match(_page, "id=\"password-shown\" class=\"secret\" value=\"([^\"]*)\"").Groups[1].Value);
        var signedIn = await Browser().PostAsync("/login/password", new FormUrlEncodedContent(form));
        Assert.Equal(HttpStatusCode.Redirect, signedIn.StatusCode);
        await ShowAsync(Browser().GetAsync(signedIn.Headers.Location));
    }

    [When("she makes a new password")]
    public async Task WhenSheMakesAPassword()
    {
        var token = Fields()["__RequestVerificationToken"];
        await ShowAsync(Browser().PostAsync("/account/password", new FormUrlEncodedContent(new Dictionary<string, string> { ["__RequestVerificationToken"] = token })));
    }

    // ── getting back in ───────────────────────────────────────────────────────────

    // The page offers new codes to an account that has passkeys; this one signed in with GitHub, so the form is posted as the page's would be.
    [When("she makes new recovery codes")]
    public async Task WhenSheMakesCodes()
    {
        var token = Fields()["__RequestVerificationToken"];
        await ShowAsync(Browser().PostAsync("/account/recovery-codes", new FormUrlEncodedContent(new Dictionary<string, string> { ["__RequestVerificationToken"] = token })));
    }

    [When("she changes her account with a form that is not from this sign-in")]
    public Task WhenSheChangesWithAnotherForm() => ShowAsync(Browser().PostAsync("/account/recovery-codes", new FormUrlEncodedContent([])));

    [When("it gives the page {string} as a code")]
    public Task WhenItGivesACode(string code)
    {
        var form = Fields();
        form["code"] = code;
        return ShowAsync(Browser().PostAsync("/recover", new FormUrlEncodedContent(form)));
    }

    [When("it gives a code with a form from another browser")]
    public Task WhenItGivesACodeFromAnotherBrowser()
    {
        var form = Fields();
        form["code"] = "AAAA-AAAA-AAAA-AAAA-AAAA";
        _cookies = new CookieContainer();
        return ShowAsync(Browser().PostAsync("/recover", new FormUrlEncodedContent(form)));
    }

    private Dictionary<string, string> Fields() => HiddenInput().Matches(_page).DistinctBy(field => field.Groups[1].Value)
        .ToDictionary(field => WebUtility.HtmlDecode(field.Groups[1].Value), field => WebUtility.HtmlDecode(field.Groups[2].Value));

    // Every form of a page has the same token.
    private string AnyToken() => HiddenInput().Matches(_page).Select(field => WebUtility.HtmlDecode(field.Groups[2].Value)).Distinct().Single();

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
    public Task WhenGitHubAnswersWithAnError() => ComeBackAsync(new() { ["error"] = Made, ["error_description"] = Made, ["error_uri"] = Made });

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
            Content = new StringContent($$"""{"error":"incorrect_client_credentials","error_description":"The client_id and/or client_secret passed are incorrect."}""", Encoding.UTF8, "application/json"),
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

    [Then("^the registry has warned about GitHub with the error code \"(.*)\" and (no exception|an exception|an HttpRequestException)$")]
    public void ThenTheRegistryHasWarned(string code, string exception)
    {
        var warning = Assert.Single(scenario.Factory.Logs.Entries, entry => entry.EventId.Name == "GitHubSignInFailed");
        Assert.Equal($"GitHub did not finish a sign-in. Its error code: {code}.", warning.Message);
        Assert.Equal(exception != "no exception", warning.Exception is not null);
        if (exception == "an HttpRequestException")
            Assert.IsType<HttpRequestException>(warning.Exception!.InnerException ?? warning.Exception);
    }

    [Then("no log record, console line or exported telemetry holds the callback's text, the code, the token or the client secret")]
    public async Task ThenNothingIsTold()
    {
        // The span ends after the answer has gone out, so a request made since then is waited for.
        var marker = "marker" + Guid.NewGuid().ToString("N");
        await Browser().GetAsync("/" + marker);
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (_telemetry!.CountHolding(Encoding.UTF8.GetBytes(marker)) == 0 && DateTime.UtcNow < deadline)
        {
            CollectedTelemetry.Flush(scenario.Factory.Services);
            await Task.Delay(50);
        }

        Assert.True(_telemetry.CountHolding("/signin-github"u8) > 0, "The callback's span was not exported.");
        Assert.True(_telemetry.CountHolding("GitHub did not finish a sign-in"u8) > 0, "The warning was not exported.");
        Assert.Contains(CapturedConsole.Lines, line => line.Contains("GitHub did not finish a sign-in"));
        // In this suite the code GitHub gives is also the token it exchanges it for.
        foreach (var kept in new[] { Made, "acceptance-secret" })
        {
            Assert.DoesNotContain(scenario.Factory.Logs.Entries, entry => entry.Message.Contains(kept) || entry.Exception?.ToString().Contains(kept) == true);
            Assert.DoesNotContain(CapturedConsole.Lines, line => line.Contains(kept));
            Assert.Equal(0, _telemetry.CountHolding(Encoding.UTF8.GetBytes(kept)));
        }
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
