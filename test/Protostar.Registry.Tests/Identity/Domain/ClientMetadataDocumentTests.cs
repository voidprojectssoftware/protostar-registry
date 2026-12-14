using System.Net;
using System.Text;
using Protostar.Registry.Api.Identity;

namespace Protostar.Registry.Tests.Identity.Domain;

public sealed class ClientMetadataDocumentTests
{
    private const string ClaudeAi = "https://claude.ai/oauth/mcp-oauth-client-metadata";

    // The document claude.ai served on 2026-12-14.
    private const string ClaudeAiDocument =
        """{"client_id":"https://claude.ai/oauth/mcp-oauth-client-metadata","client_name":"Claude","client_uri":"https://claude.ai","redirect_uris":["https://claude.ai/api/mcp/auth_callback"],"grant_types":["authorization_code","refresh_token","urn:ietf:params:oauth:grant-type:jwt-bearer"],"response_types":["code"],"token_endpoint_auth_method":"none"}""";

    private static (ClientMetadataDocument? Document, string Problem) Parse(string url, string json)
    {
        var parsed = ClientMetadataDocument.TryParse(new Uri(url), Encoding.UTF8.GetBytes(json), out var document, out var problem);
        Assert.Equal(parsed, document is not null);
        return (document, problem);
    }

    private static string Doc(string clientId, string redirects, string extra = "") =>
        $$"""{"client_id":"{{clientId}}","client_name":"Example","redirect_uris":[{{redirects}}]{{extra}}}""";

    [Fact]
    public void Claude_ai_s_document_is_read_as_a_web_client_on_its_own_host_that_wants_refresh_tokens()
    {
        var (document, _) = Parse(ClaudeAi, ClaudeAiDocument);

        Assert.Equal("Claude", document!.Name);
        Assert.Equal("claude.ai", document.Host);
        Assert.Equal([new Uri("https://claude.ai/api/mcp/auth_callback")], document.RedirectUris);
        Assert.True(document.RefreshTokens);
        Assert.False(document.LoopbackOnly);
    }

    [Fact]
    public void A_document_with_only_loopback_redirects_is_marked_so()
    {
        const string url = "https://claude.ai/oauth/claude-code-client-metadata";
        var (document, _) = Parse(url, Doc(url, "\"http://localhost/callback\",\"http://127.0.0.1/callback\",\"http://[::1]/cb\""));

        Assert.True(document!.LoopbackOnly);
        Assert.False(document.RefreshTokens);
    }

    [Theory]
    [InlineData("""{"client_id":"https://other.example/c","client_name":"X","redirect_uris":["https://app.example/cb"]}""", "client_id")]
    [InlineData("""{"client_id":"https://app.example/c.json/","client_name":"X","redirect_uris":["https://app.example/cb"]}""", "client_id")]
    [InlineData("""{"client_id":"https://app.example/c.json","redirect_uris":["https://app.example/cb"]}""", "client_name")]
    [InlineData("""{"client_id":"https://app.example/c.json","client_name":"  ","redirect_uris":["https://app.example/cb"]}""", "client_name")]
    [InlineData("""{"client_id":"https://app.example/c.json","client_name":"X"}""", "redirect_uris")]
    [InlineData("""{"client_id":"https://app.example/c.json","client_name":"X","redirect_uris":[]}""", "redirect_uris")]
    [InlineData("""{"client_id":"https://app.example/c.json","client_name":"X","redirect_uris":["https://evil.example/cb"]}""", "own host")]
    [InlineData("""{"client_id":"https://app.example/c.json","client_name":"X","redirect_uris":["https://app.example.evil/cb"]}""", "own host")]
    [InlineData("""{"client_id":"https://app.example/c.json","client_name":"X","redirect_uris":["http://app.example/cb"]}""", "own host")]
    [InlineData("""{"client_id":"https://app.example/c.json","client_name":"X","redirect_uris":["myapp://cb"]}""", "own host")]
    [InlineData("""{"client_id":"https://app.example/c.json","client_name":"X","redirect_uris":["https://app.example/cb#x"]}""", "fragment")]
    [InlineData("""{"client_id":"https://app.example/c.json","client_name":"X","redirect_uris":["/cb"]}""", "own host")]
    [InlineData("""{"client_id":"https://app.example/c.json","client_name":"X","redirect_uris":["https://app.example/cb"],"token_endpoint_auth_method":"client_secret_basic"}""", "public clients")]
    [InlineData("""{"client_id":"https://app.example/c.json","client_name":"X","redirect_uris":["https://app.example/cb"],"response_types":["token"]}""", "code flow")]
    [InlineData("""{"client_id":"https://app.example/c.json","client_name":"X","redirect_uris":["https://app.example/cb"],"grant_types":["client_credentials"]}""", "code flow")]
    [InlineData("""["https://app.example/c.json"]""", "JSON object")]
    [InlineData("""<html>""", "not JSON")]
    public void A_document_that_cannot_hold_its_client_is_refused_saying_why(string json, string reason)
    {
        var (document, problem) = Parse("https://app.example/c.json", json);

        Assert.Null(document);
        Assert.Contains(reason, problem);
    }

    [Fact]
    public void A_name_cannot_reorder_or_flood_the_consent_page()
    {
        var name = "Cl‮aude\n\tApp " + new string('x', 200);
        var (document, _) = Parse("https://app.example/c.json",
            Doc("https://app.example/c.json", "\"https://app.example/cb\"").Replace("\"Example\"", System.Text.Json.JsonSerializer.Serialize(name)));

        Assert.StartsWith("Cl aude App xxx", document!.Name);
        Assert.Equal(ClientMetadataDocument.MaxNameLength + 3, document.Name.Length);
    }

    [Theory]
    [InlineData(ClaudeAi)]
    [InlineData("https://app.example/client.json?v=2")]
    [InlineData("https://app.example:8443/client.json")]
    [InlineData("https://8.8.8.8/client.json")]
    public void A_public_https_url_with_a_path_may_be_fetched(string clientId) =>
        Assert.True(ClientMetadataDocument.TryParseUrl(clientId, allowPrivateAddresses: false, out _, out _));

    [Theory]
    [InlineData("http://app.example/client.json", "https")]
    [InlineData("https://app.example", "path")]
    [InlineData("https://app.example/", "path")]
    [InlineData("https://app.example/client.json#x", "fragment")]
    [InlineData("https://user:pw@app.example/client.json", "user name")]
    [InlineData("https://app.example/a/../client.json", "segments")]
    [InlineData("https://app.example/./client.json", "segments")]
    [InlineData("https://APP.example/client.json", "plain form")]
    [InlineData("https://app.example:443/client.json", "plain form")]
    [InlineData("https://localhost/client.json", "this computer")]
    [InlineData("https://registry.localhost/client.json", "this computer")]
    [InlineData("https://127.0.0.1/client.json", "this computer")]
    [InlineData("https://[::1]/client.json", "this computer")]
    [InlineData("https://10.0.0.1/client.json", "private")]
    [InlineData("https://192.168.0.60/client.json", "private")]
    [InlineData("https://169.254.169.254/latest/meta-data", "private")]
    [InlineData("https://[fd00::1]/client.json", "private")]
    [InlineData("https://[::ffff:10.0.0.1]/client.json", "private")]
    public void A_url_the_registry_must_not_fetch_is_refused_saying_why(string clientId, string reason)
    {
        Assert.False(ClientMetadataDocument.TryParseUrl(clientId, allowPrivateAddresses: false, out _, out var problem));
        Assert.Contains(reason, problem);
    }

    [Fact]
    public void An_operator_may_allow_private_addresses()
    {
        Assert.True(ClientMetadataDocument.TryParseUrl("https://10.0.0.1/client.json", allowPrivateAddresses: true, out _, out _));
        Assert.True(ClientMetadataDocument.TryParseUrl("https://localhost/client.json", allowPrivateAddresses: true, out _, out _));
    }

    [Theory]
    [InlineData("https://claude.ai/oauth/x", true)]
    [InlineData("HTTPS://claude.ai/oauth/x", true)]
    [InlineData("protostar-cli", false)]
    [InlineData("protostar-mcp", false)]
    [InlineData("http://claude.ai/oauth/x", false)]
    [InlineData(null, false)]
    public void Only_an_https_client_id_names_a_metadata_document(string? clientId, bool isUrl) =>
        Assert.Equal(isUrl, ClientMetadataDocument.IsUrl(clientId));

    [Theory]
    [InlineData("http://127.0.0.1:51234/callback", true)]
    [InlineData("http://localhost/callback", true)]
    [InlineData("http://[::1]:8080/cb", true)]
    [InlineData("https://127.0.0.1/callback", false)]
    [InlineData("http://192.168.0.60/callback", false)]
    [InlineData("http://localhost.evil.example/callback", false)]
    public void Loopback_means_plain_http_to_this_computer(string uri, bool loopback) =>
        Assert.Equal(loopback, ClientMetadataDocument.IsLoopback(new Uri(uri)));
}

public sealed class PublicAddressTests
{
    [Theory]
    [InlineData("8.8.8.8")]
    [InlineData("1.1.1.1")]
    [InlineData("160.79.104.10")]
    [InlineData("172.32.0.1")]
    [InlineData("100.128.0.1")]
    [InlineData("2606:4700:4700::1111")]
    [InlineData("::ffff:8.8.8.8")]
    [InlineData("64:ff9b::808:808")]
    public void A_public_address_is_public(string address) => Assert.True(PublicAddress.Is(IPAddress.Parse(address)));

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("127.255.255.254")]
    [InlineData("0.0.0.0")]
    [InlineData("10.20.30.40")]
    [InlineData("172.16.0.1")]
    [InlineData("172.31.255.255")]
    [InlineData("192.168.0.60")]
    [InlineData("169.254.169.254")]
    [InlineData("100.64.0.1")]
    [InlineData("192.0.2.1")]
    [InlineData("198.18.0.1")]
    [InlineData("224.0.0.1")]
    [InlineData("255.255.255.255")]
    [InlineData("::")]
    [InlineData("::1")]
    [InlineData("fc00::1")]
    [InlineData("fd12:3456::1")]
    [InlineData("fe80::1")]
    [InlineData("ff02::1")]
    [InlineData("2001:db8::1")]
    [InlineData("::ffff:127.0.0.1")]
    [InlineData("::ffff:192.168.1.1")]
    [InlineData("64:ff9b::a00:1")]
    [InlineData("2002:a00:1::1")]
    [InlineData("2001:0:4136:e378:8000:63bf:f5ff:fffe")]
    public void A_loopback_private_or_reserved_address_is_not(string address) => Assert.False(PublicAddress.Is(IPAddress.Parse(address)));
}

public sealed class ClientConsentTests
{
    private static readonly string[] Read = ["registry:read", "offline_access"];

    [Fact]
    public void A_client_never_approved_needs_the_page() =>
        Assert.True(ClientConsent.Required([], Read, promptConsent: false));

    [Fact]
    public void An_approval_covering_every_scope_asked_for_lets_the_client_through() =>
        Assert.False(ClientConsent.Required([["offline_access", "registry:read", "openid"]], Read, promptConsent: false));

    [Fact]
    public void Asking_for_a_scope_no_one_approval_covers_needs_the_page_again()
    {
        Assert.True(ClientConsent.Required([Read], ["registry", "offline_access"], promptConsent: false));
        Assert.True(ClientConsent.Required([["registry:read"], ["offline_access"]], Read, promptConsent: false));
    }

    [Fact]
    public void Prompt_consent_always_shows_the_page() =>
        Assert.True(ClientConsent.Required([Read], Read, promptConsent: true));

    [Fact]
    public void A_new_approval_keeps_what_was_approved_before() =>
        Assert.Equal(["offline_access", "registry", "registry:read"], ClientConsent.Approve([Read], ["registry", "offline_access"]));

    [Fact]
    public void Each_registry_scope_is_described_in_words()
    {
        Assert.Contains("Read", ClientConsent.Describe("registry:read"));
        Assert.Contains("deleting", ClientConsent.Describe("registry"));
        Assert.Contains("Stay signed in", ClientConsent.Describe("offline_access"));
        Assert.Equal("custom:scope", ClientConsent.Describe("custom:scope"));
    }
}
