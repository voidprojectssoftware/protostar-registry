using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Protostar.Registry.Api.Infrastructure;

namespace Protostar.Registry.Tests.Infrastructure;

/// <summary>Contract tests for <see cref="PublicOrigin"/>.</summary>
public sealed class PublicOriginTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void Unset_or_empty_means_no_public_origin(string? value) => Assert.Null(PublicOrigin.From(Configuration(value)));

    [Theory]
    [InlineData("https://registry.example.com", "https://registry.example.com/", "registry.example.com")]
    [InlineData("https://Registry.Example.com/", "https://registry.example.com/", "registry.example.com")]
    [InlineData("https://registry.example.com:443", "https://registry.example.com/", "registry.example.com")]
    [InlineData("https://localhost:7443", "https://localhost:7443/", "localhost:7443")]
    [InlineData("http://127.0.0.1:8080", "http://127.0.0.1:8080/", "127.0.0.1:8080")]
    public void An_origin_gives_its_issuer_and_host(string value, string issuer, string host)
    {
        var origin = PublicOrigin.From(Configuration(value))!;

        Assert.Equal(issuer, PublicOrigin.Issuer(origin).AbsoluteUri);
        Assert.Equal(new HostString(host), PublicOrigin.Host(origin));
    }

    [Theory]
    [InlineData("registry.example.com")]
    [InlineData("ftp://registry.example.com")]
    [InlineData("https://registry.example.com/registry")]
    [InlineData("https://registry.example.com/?a=b")]
    [InlineData("https://registry.example.com/#top")]
    [InlineData("https://user@registry.example.com")]
    [InlineData("/var/registry")]
    public void A_value_that_is_not_an_origin_stops_startup(string value)
    {
        var error = Assert.Throws<InvalidOperationException>(() => PublicOrigin.From(Configuration(value)));

        Assert.Contains(value, error.Message);
    }

    private static IConfiguration Configuration(string? value) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection([new KeyValuePair<string, string?>(PublicOrigin.Key, value)])
            .Build();
}
