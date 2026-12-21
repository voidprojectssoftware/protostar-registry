using Microsoft.Extensions.Configuration;
using Protostar.Registry.Api.Identity;

namespace Protostar.Registry.Tests.Identity;

/// <summary>Contract tests for <see cref="PasskeySite"/>: passkeys belong to the registry's fixed host name, never to a request's.</summary>
public sealed class PasskeySiteTests
{
    [Theory]
    [InlineData("https://registry.example.com", null, "registry.example.com", "https://registry.example.com")]
    [InlineData("https://Registry.Example.com:8443/", null, "registry.example.com", "https://registry.example.com:8443")]
    [InlineData(null, "https://registry.example.com/", "registry.example.com", "https://registry.example.com")]
    [InlineData("https://registry.example.com", "https://other.example.com", "registry.example.com", "https://registry.example.com")]
    [InlineData("https://localhost", null, "localhost", "https://localhost")]
    [InlineData("http://localhost:5000", null, "localhost", "http://localhost:5000")]
    public void The_host_name_is_the_RP_ID(string? publicOrigin, string? issuer, string rpId, string origin) =>
        Assert.Equal(new PasskeySite(rpId, origin), Read(publicOrigin, issuer));

    [Theory]
    [InlineData(null, null, "set PublicOrigin")]
    [InlineData("https://192.168.0.60", null, "PublicOrigin has an IP address")]
    [InlineData(null, "https://[::1]:5001", "OpenIddict__Issuer has an IP address")]
    [InlineData(null, "http://registry.example.com", "needs https, but OpenIddict__Issuer is http")]
    public void Without_a_fixed_https_host_name_it_is_refused_by_the_setting(string? publicOrigin, string? issuer, string message) =>
        Assert.Contains(message, Assert.Throws<InvalidOperationException>(() => Read(publicOrigin, issuer)).Message);

    private static PasskeySite Read(string? publicOrigin, string? issuer) =>
        PasskeySite.From(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["PublicOrigin"] = publicOrigin,
            ["OpenIddict:Issuer"] = issuer,
        }).Build());
}
