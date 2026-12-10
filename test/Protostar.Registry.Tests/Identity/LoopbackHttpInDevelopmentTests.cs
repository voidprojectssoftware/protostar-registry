using Microsoft.AspNetCore.Http;
using Protostar.Registry.Api.Identity;

namespace Protostar.Registry.Tests.Identity;

/// <summary>Contract tests for <see cref="LoopbackHttpInDevelopment.IsLoopbackHost"/>: which hosts a Development registry serves over plain HTTP.</summary>
public sealed class LoopbackHttpInDevelopmentTests
{
    [Theory]
    [InlineData("localhost")]
    [InlineData("localhost:7745")]
    [InlineData("LOCALHOST:7443")]
    [InlineData("127.0.0.1")]
    [InlineData("127.0.0.1:7745")]
    [InlineData("127.10.20.30:80")]
    [InlineData("[::1]:7745")]
    public void A_host_naming_this_computer_is_loopback(string host) =>
        Assert.True(LoopbackHttpInDevelopment.IsLoopbackHost(new HostString(host)));

    [Theory]
    [InlineData("192.168.0.60:7745")]
    [InlineData("10.0.0.5")]
    [InlineData("registry.example.com")]
    [InlineData("localhost.example.com")]
    [InlineData("[fe80::1]:7745")]
    [InlineData("0.0.0.0:7745")]
    [InlineData("")]
    public void Any_other_host_is_not_loopback(string host) =>
        Assert.False(LoopbackHttpInDevelopment.IsLoopbackHost(new HostString(host)));
}
