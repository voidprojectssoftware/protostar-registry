using System.Buffers.Text;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Protostar.Registry.Acceptance.Support;
using Protostar.Registry.Api.Identity;
using Reqnroll;
using Xunit;

namespace Protostar.Registry.Acceptance.Steps;

/// <summary>Steps for two registries over one database, and one browser whose requests go to either.</summary>
/// <remarks>
/// The browser is two clients over one cookie container (<see cref="RegistryScenario.CreateBrowserOn"/>), so whatever one
/// instance sets, the other is sent. Neither host shares anything with the other but the database and the object store:
/// each builds its own Data Protection services, and can read the other's cookies only through the keys in the database.
/// </remarks>
[Binding]
public sealed partial class SeveralInstancesSteps
{
    private const string CliRedirect = "http://127.0.0.1/callback";

    private readonly RegistryScenario _scenario;
    private readonly CookieContainer _cookies = new();
    private HttpClient? _first;
    private HttpClient? _second;
    private HttpResponseMessage? _last;
    private string? _consentPage;

    public SeveralInstancesSteps(RegistryScenario scenario) => _scenario = scenario;

    [Given("two registries share one database")]
    public Task GivenTwo() => StartBothAsync(services: null);

    [Given("two registries that serve claude.ai's metadata document share one database")]
    public Task GivenTwoServingClaudeAi() =>
        // Each host gets its own handler, as each instance fetches the document for itself.
        StartBothAsync(services => services.AddSingleton<ClientMetadataDocumentHandler>(new ServedClientMetadataDocuments()));

    [Given("{string} has signed in with her browser on the first registry")]
    public async Task GivenSignedInOnFirst(string login) =>
        (await _first!.GetAsync($"{AcceptanceSignIn.Path}?login={Uri.EscapeDataString(login)}")).EnsureSuccessStatusCode();

    [When("her browser starts the CLI's sign-in on the second registry")]
    public async Task WhenCliSignInOnSecond() =>
        _last = await _second!.GetAsync(Authorize("protostar-cli", CliRedirect, "openid registry", resource: null));

    [Then("the second registry sends the CLI a code, without asking her to sign in again")]
    public void ThenCliGetsCode() => AssertCodeSentTo(CliRedirect);

    [Given("the first registry has shown her the consent page for claude.ai")]
    public async Task GivenConsentPageOnFirst()
    {
        var response = await _first!.GetAsync(Authorize(
            ServedClientMetadataDocuments.ClaudeAi, ServedClientMetadataDocuments.ClaudeAiCallback, "registry:read offline_access",
            resource: "https://localhost/mcp"));
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"Expected the consent page, got {(int)response.StatusCode} {response.Headers.Location}");
        _consentPage = await response.Content.ReadAsStringAsync();
        Assert.Contains("__RequestVerificationToken", _consentPage);
    }

    [When("she approves on the second registry")]
    public async Task WhenApprovesOnSecond()
    {
        var form = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Match field in HiddenInput().Matches(_consentPage!))
            form[WebUtility.HtmlDecode(field.Groups[1].Value)] = WebUtility.HtmlDecode(field.Groups[2].Value);
        form["consent"] = "approve";
        _last = await _second!.PostAsync("/connect/authorize", new FormUrlEncodedContent(form));
    }

    [Then("the second registry sends claude.ai a code")]
    public void ThenClaudeAiGetsCode() => AssertCodeSentTo(ServedClientMetadataDocuments.ClaudeAiCallback);

    [Then("the database holds one Data Protection key")]
    public async Task ThenOneKey() => Assert.Single(await KeysAsync());

    [Then("it is encrypted to the token encryption certificate, with no key material in the clear")]
    public async Task ThenEncrypted()
    {
        var certificates = RegistryInfrastructure.Certificates;
        using var encryption = X509CertificateLoader.LoadPkcs12FromFile(
            certificates.EncryptionPath, certificates.Password, X509KeyStorageFlags.EphemeralKeySet);
        foreach (var xml in await KeysAsync())
        {
            // An unencrypted key keeps its secret in <masterKey><value>; an encrypted one replaces that element with
            // <encryptedSecret>, an XML Encryption document whose KeyInfo names the certificate it was encrypted to.
            Assert.DoesNotContain("<masterKey", xml);
            Assert.Contains("<encryptedSecret", xml);
            Assert.Contains("EncryptedXmlDecryptor", xml);
            Assert.Contains("<EncryptedData", xml);
            Assert.Contains(Convert.ToBase64String(encryption.RawData), xml);
        }
    }

    private async Task StartBothAsync(Action<IServiceCollection>? services)
    {
        await _scenario.StartAsync(services);
        _scenario.StartSecondInstance(services);
        _first = RegistryScenario.CreateBrowserOn(_scenario.Factory, _cookies);
        _second = RegistryScenario.CreateBrowserOn(_scenario.SecondFactory, _cookies);
    }

    private async Task<IReadOnlyList<string>> KeysAsync() =>
        (await _scenario.QueryAsync("""SELECT "Xml" FROM "DataProtectionKeys" ORDER BY "Id" """)).Select(row => row[0]!).ToList();

    private void AssertCodeSentTo(string redirect)
    {
        Assert.True(_last!.StatusCode == HttpStatusCode.Redirect, $"Expected a redirect with a code, got {(int)_last.StatusCode}");
        var location = _last.Headers.Location!;
        Assert.StartsWith(redirect, location.ToString());
        Assert.False(string.IsNullOrEmpty(QueryHelpers.ParseQuery(location.Query)["code"].ToString()), $"No code: {location.Query}");
    }

    private static string Authorize(string clientId, string redirect, string scope, string? resource)
    {
        var verifier = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        var parameters = new Dictionary<string, string?>
        {
            ["response_type"] = "code",
            ["client_id"] = clientId,
            ["redirect_uri"] = redirect,
            ["scope"] = scope,
            ["state"] = "several-instances",
            ["code_challenge"] = Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))),
            ["code_challenge_method"] = "S256",
        };
        if (resource is not null)
            parameters["resource"] = resource;
        return QueryHelpers.AddQueryString("/connect/authorize", parameters);
    }

    [GeneratedRegex("<input type=\"hidden\" name=\"([^\"]*)\" value=\"([^\"]*)\">")]
    private static partial Regex HiddenInput();
}
