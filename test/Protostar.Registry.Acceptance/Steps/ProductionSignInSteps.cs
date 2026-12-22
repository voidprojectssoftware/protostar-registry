using System.Net;
using AspNet.Security.OAuth.GitHub;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Protostar.Registry.Acceptance.Support;
using Protostar.Registry.Api.Identity;
using Reqnroll;
using Xunit;

namespace Protostar.Registry.Acceptance.Steps;

/// <summary>Steps for ProductionSignIn.feature: no chooser when GitHub is the only provider, and no plain HTTP.</summary>
[Binding]
public sealed class ProductionSignInSteps
{
    private const string CodeChallenge = "E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM";

    private readonly RegistryScenario _scenario;
    private HttpResponseMessage? _response;
    private Exception? _startFailure;

    public ProductionSignInSteps(RegistryScenario scenario) => _scenario = scenario;

    [Given("a registry started with the settings")]
    public Task GivenARegistryWithSettings(DataTable settings) =>
        _scenario.StartAsync(settings: settings.Rows.ToDictionary(row => row["setting"], row => row["value"]));

    [When("a registry is started with {string} set to {string}")]
    public async Task WhenARegistryIsStartedWith(string setting, string value) =>
        _startFailure = await Record.ExceptionAsync(() => _scenario.StartAsync(settings: new Dictionary<string, string> { [setting] = value }));

    [Then("it does not start, and says {string}")]
    public void ThenItDoesNotStart(string message) => Assert.Contains(message, Assert.IsType<InvalidOperationException>(_startFailure).Message);

    [Then("the registry has warned that nobody can sign in, naming {string}")]
    public void ThenItHasWarned(string settings) => Assert.Contains(
        _scenario.Factory.Logs.Entries, entry => entry.Level == LogLevel.Warning && entry.Message.Contains("Nobody can sign in") && entry.Message.Contains(settings));

    [Then("^it is sent to the registry's sign-in page, which offers (password|passkey) and not (passkeys|password)$")]
    public async Task ThenItIsSentToTheSignInPage(string offered, string other)
    {
        Assert.True(HttpStatusCode.Redirect == _response!.StatusCode, await _response.Content.ReadAsStringAsync());
        var location = _response.Headers.Location!.OriginalString;
        Assert.StartsWith("/login?returnUrl=", location);
        await BrowseAsync(location);
        var page = await _response.Content.ReadAsStringAsync();
        var (password, passkey) = ($"action=\"{PasswordEndpoints.SignInPath}\"", "data-passkey=\"get\"");
        Assert.Contains(offered == "password" ? password : passkey, page);
        Assert.DoesNotContain(offered == "password" ? passkey : password, page);
        Assert.DoesNotContain("provider=github", page);

        // The way not offered is not there at all.
        using var browser = _scenario.Factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
        var notOffered = offered == "password" ? PasskeyEndpoints.SignInOptionsPath : PasswordEndpoints.SignInPath;
        Assert.Equal(HttpStatusCode.NotFound, (await browser.PostAsync(notOffered, new FormUrlEncodedContent(new Dictionary<string, string>()))).StatusCode);
    }

    [Then("the registry's log says it offers {word}, and that a new account needs an invite")]
    public void ThenTheLogSaysWhatItOffers(string offered) => Assert.Contains(_scenario.Factory.Logs.Entries, entry =>
        entry.Message.StartsWith($"Sign-in offers {offered}. Registration is invite", StringComparison.Ordinal));

    [When("a browser with no session starts the CLI's sign-in at the authorize endpoint")]
    public async Task WhenABrowserWithNoSessionStartsSignIn()
    {
        using var browser = _scenario.Factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false,
        });
        _response = await browser.GetAsync(QueryHelpers.AddQueryString("/connect/authorize", new Dictionary<string, string?>
        {
            ["response_type"] = "code",
            ["client_id"] = "protostar-cli",
            ["redirect_uri"] = "http://127.0.0.1/callback",
            ["scope"] = "openid profile registry",
            ["state"] = "acceptance",
            ["code_challenge"] = CodeChallenge,
            ["code_challenge_method"] = "S256",
        }));
    }

    [Then("it is redirected to GitHub's authorize page, not the registry's chooser")]
    public void ThenItIsRedirectedToGitHub()
    {
        Assert.Equal(HttpStatusCode.Redirect, _response!.StatusCode);
        var location = _response.Headers.Location!;
        Assert.Equal("https://github.com/login/oauth/authorize", location.GetLeftPart(UriPartial.Path));
        Assert.Equal("https://localhost/signin-github", QueryHelpers.ParseQuery(location.Query)["redirect_uri"].ToString());
    }

    [Then("the redirect carries the original authorize request, with its PKCE challenge, to come back to")]
    public void ThenTheRedirectCarriesTheAuthorizeRequest()
    {
        // GitHub hands the state back unchanged; the registry reads where to return from it, as the handler does here.
        var state = QueryHelpers.ParseQuery(_response!.Headers.Location!.Query)["state"].ToString();
        var gitHub = _scenario.Factory.Services.GetRequiredService<IOptionsMonitor<GitHubAuthenticationOptions>>().Get(AuthEndpoints.GitHubScheme);
        var returnUrl = gitHub.StateDataFormat.Unprotect(state)!.RedirectUri!;

        Assert.StartsWith("/connect/authorize?", returnUrl);
        var query = QueryHelpers.ParseQuery(new Uri(new Uri("https://localhost"), returnUrl).Query);
        Assert.Equal("protostar-cli", query["client_id"].ToString());
        Assert.Equal(CodeChallenge, query["code_challenge"].ToString());
        Assert.Equal("S256", query["code_challenge_method"].ToString());
        Assert.Equal("acceptance", query["state"].ToString());
    }

    [When("a browser asks to sign in with the provider {string}")]
    public Task WhenABrowserAsksToSignInWith(string provider) => BrowseAsync($"/login/challenge?provider={provider}&returnUrl=/");

    [When("a browser asks to sign in with the provider {string} as the dev user {string}")]
    public Task WhenABrowserAsksToSignInAsDevUser(string provider, string user) =>
        BrowseAsync($"/login/challenge?provider={provider}&user={user}&returnUrl=/");

    [Then("the registry answers 400 that it does not offer that way to sign in")]
    public async Task ThenTheRegistryDoesNotOfferIt()
    {
        Assert.Equal(HttpStatusCode.BadRequest, _response!.StatusCode);
        Assert.Contains("This registry does not offer the way to sign in that this address asks for.", await _response.Content.ReadAsStringAsync());
    }

    [Then("the sign-in chooser offers no dev sign-in")]
    public async Task ThenTheChooserOffersNoDevSignIn()
    {
        await BrowseAsync("/login");
        var page = await _response!.Content.ReadAsStringAsync();
        Assert.Contains("provider=github", page);
        Assert.DoesNotContain("provider=dev", page);
        Assert.DoesNotContain("user=NAME", page);
    }

    private async Task BrowseAsync(string path)
    {
        using var browser = _scenario.Factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false,
        });
        _response = await browser.GetAsync(path);
    }

    [When("a client asks for the OpenID configuration over plain HTTP at {string}")]
    public async Task WhenAClientAsksOverPlainHttp(string host)
    {
        using var client = _scenario.Factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri($"http://{host}") });
        _response = await client.GetAsync("/.well-known/openid-configuration");
    }

    [Then("the registry refuses it as HTTPS-only")]
    public async Task ThenTheRegistryRefusesItAsHttpsOnly()
    {
        Assert.Equal(HttpStatusCode.BadRequest, _response!.StatusCode);
        Assert.Contains("ID2083", await _response.Content.ReadAsStringAsync());
    }
}
