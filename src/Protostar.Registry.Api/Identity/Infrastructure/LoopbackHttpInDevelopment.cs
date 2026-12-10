using System.Net;
using Microsoft.AspNetCore;
using Microsoft.AspNetCore.Http;
using OpenIddict.Server;
using OpenIddict.Server.AspNetCore;
using static OpenIddict.Abstractions.OpenIddictConstants;
using static OpenIddict.Server.OpenIddictServerEvents;

namespace Protostar.Registry.Api.Identity;

/// <summary>Lets a Development registry answer OAuth requests over plain HTTP when they address a loopback host.</summary>
/// <remarks>
/// <para>
/// OpenIddict refuses plain HTTP (ID2083), which made trying the registry on one computer mean making and trusting a
/// certificate first. In Development only, this swaps OpenIddict's check for one that also accepts plain HTTP when the
/// request's host is <c>localhost</c> or a loopback address. Every other environment keeps OpenIddict's own check,
/// untouched.
/// </para>
/// <para>
/// The test is the host the client addressed, not the connection's remote address, because the trial runs the registry
/// in a container: Docker's port publishing delivers a connection to <c>127.0.0.1:port</c> on the host from the bridge
/// gateway, never from loopback. A client elsewhere on the network has to address the machine by a network name or
/// address, so it is refused and cannot send a token in the clear by mistake. A client that forges the
/// <c>Host</c> header only exposes its own traffic, and a Development registry already signs anyone in as the dev
/// user. <c>X-Forwarded-Host</c> changes the host only for configured proxies (<c>ForwardedHeadersRegistration</c>).
/// </para>
/// </remarks>
public static class LoopbackHttpInDevelopment
{
    /// <summary>In Development, replaces OpenIddict's HTTPS requirement with one that exempts loopback hosts; elsewhere does nothing.</summary>
    public static OpenIddictServerBuilder AllowPlainHttpOnLoopbackInDevelopment(
        this OpenIddictServerBuilder server, IHostEnvironment environment)
    {
        if (!environment.IsDevelopment())
            return server;

        server.UseAspNetCore().DisableTransportSecurityRequirement();
        server.AddEventHandler<ProcessRequestContext>(handler => handler
            .UseInlineHandler(context =>
            {
                if (context.Transaction.GetHttpRequest() is { } request && !request.IsHttps && !IsLoopbackHost(request.Host))
                {
                    context.Reject(
                        error: Errors.InvalidRequest,
                        description: "This server only accepts HTTPS requests, or plain HTTP addressed to localhost in Development.",
                        uri: "https://documentation.openiddict.com/errors/ID2083");
                }

                return default;
            })
            .SetOrder(OpenIddictServerAspNetCoreHandlers.ValidateTransportSecurityRequirement.Descriptor.Order)
            .SetType(OpenIddictServerHandlerType.Custom));

        return server;
    }

    /// <summary>Whether <paramref name="host"/> names this computer: <c>localhost</c> or a loopback IP address, with any port.</summary>
    internal static bool IsLoopbackHost(HostString host) =>
        string.Equals(host.Host, "localhost", StringComparison.OrdinalIgnoreCase)
        || (IPAddress.TryParse(host.Host, out var address) && IPAddress.IsLoopback(address));
}
