using System.Net;
using AspNet.Security.OAuth.GitHub;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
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

    public ProductionSignInSteps(RegistryScenario scenario) => _scenario = scenario;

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
