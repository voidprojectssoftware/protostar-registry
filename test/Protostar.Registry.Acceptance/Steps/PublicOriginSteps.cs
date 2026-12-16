using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.WebUtilities;
using Protostar.Registry.Acceptance.Support;
using Protostar.Registry.Api.Mcp;
using Reqnroll;
using Xunit;

namespace Protostar.Registry.Acceptance.Steps;

/// <summary>Steps for PublicOrigin.feature: the configured origin wins over forwarded headers from loopback.</summary>
[Binding]
public sealed class PublicOriginSteps
{
    private readonly RegistryScenario _scenario;
    private string? _claimedHost;

    public PublicOriginSteps(RegistryScenario scenario) => _scenario = scenario;

    [Given("a running registry on Kestrel whose public origin is {string}")]
    public Task GivenAPublicOrigin(string origin) =>
        _scenario.StartAsync(kestrel: true, settings: new Dictionary<string, string> { ["PublicOrigin"] = origin });

    [Given("a running registry on Kestrel with no public origin")]
    public Task GivenNoPublicOrigin() => _scenario.StartAsync(kestrel: true);

    [When("requests from loopback claim the host {string} in X-Forwarded-Host")]
    public void WhenRequestsClaimTheHost(string host) => _claimedHost = host;

    [Then("the OpenID configuration names the issuer {string} and its endpoints under it")]
    public async Task ThenTheIssuerIs(string issuer)
    {
        var metadata = await GetJsonAsync("/.well-known/openid-configuration");

        Assert.Equal(issuer, metadata["issuer"]!.GetValue<string>());
        foreach (var endpoint in new[] { "authorization_endpoint", "token_endpoint", "jwks_uri" })
            Assert.StartsWith(issuer, metadata[endpoint]!.GetValue<string>());
    }

    [Then("the MCP protected resource metadata names the resource {string} and the issuer {string}")]
    public async Task ThenTheMcpMetadataIs(string resource, string issuer)
    {
        var metadata = await GetJsonAsync(McpResource.MetadataPath);

        Assert.Equal(resource, metadata["resource"]!.GetValue<string>());
        Assert.Equal([issuer], metadata["authorization_servers"]!.AsArray().Select(s => s!.GetValue<string>()));
    }

    [Then("a browser starting sign-in is sent to GitHub with the callback {string}")]
    public async Task ThenTheGitHubCallbackIs(string callback)
    {
        using var browser = Client(allowAutoRedirect: false);
        var response = await browser.GetAsync(QueryHelpers.AddQueryString("/connect/authorize", new Dictionary<string, string?>
        {
            ["response_type"] = "code",
            ["client_id"] = "protostar-cli",
            ["redirect_uri"] = "http://127.0.0.1/callback",
            ["scope"] = "openid profile registry",
            ["state"] = "acceptance",
            ["code_challenge"] = "E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM",
            ["code_challenge_method"] = "S256",
        }));

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var location = response.Headers.Location!;
        Assert.Equal("https://github.com/login/oauth/authorize", location.GetLeftPart(UriPartial.Path));
        Assert.Equal(callback, QueryHelpers.ParseQuery(location.Query)["redirect_uri"].ToString());
    }

    [Then("the MCP endpoint refuses a request from the origin {string} as from another origin")]
    public async Task ThenTheMcpEndpointRefuses(string origin)
    {
        var response = await PostMcpFromAsync(origin);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Contains(McpProblemTypes.ForeignOrigin, await response.Content.ReadAsStringAsync());
    }

    [Then("the MCP endpoint lets a request from the origin {string} through to sign-in")]
    public async Task ThenTheMcpEndpointLetsItThrough(string origin)
    {
        var response = await PostMcpFromAsync(origin);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    private async Task<HttpResponseMessage> PostMcpFromAsync(string origin)
    {
        using var http = Client();
        using var request = new HttpRequestMessage(HttpMethod.Post, McpEndpoint.Path)
        {
            Content = new StringContent("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""", Encoding.UTF8, "application/json"),
        };
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        request.Headers.Add("Origin", origin);
        return await http.SendAsync(request);
    }

    private async Task<JsonObject> GetJsonAsync(string path)
    {
        using var http = Client();
        var response = await http.GetAsync(path);
        Assert.True(response.IsSuccessStatusCode, $"{path}: {(int)response.StatusCode}");
        return (await response.Content.ReadFromJsonAsync<JsonObject>())!;
    }

    // A client of the registry whose every request claims the forged host, as a client behind the adapter could send it.
    private HttpClient Client(bool allowAutoRedirect = true)
    {
        var http = _scenario.CreateAnonymousClient(allowAutoRedirect);
        http.DefaultRequestHeaders.Add("X-Forwarded-Host", _claimedHost!);
        http.DefaultRequestHeaders.Add("X-Forwarded-Proto", "https");
        return http;
    }
}
