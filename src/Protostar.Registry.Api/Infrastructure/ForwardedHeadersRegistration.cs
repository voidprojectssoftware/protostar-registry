using System.Net;
using Microsoft.AspNetCore.HttpOverrides;

namespace Protostar.Registry.Api.Infrastructure;

/// <summary>Configures which reverse proxies the registry believes about the original scheme, host and client address.</summary>
/// <remarks>
/// <para>
/// Behind a TLS-terminating proxy the API sees plain HTTP from the proxy's address. OpenIddict builds its issuer,
/// discovery document and redirects from the request, and refuses plain-HTTP requests, so the request must carry
/// the public <c>https://host</c> the proxy received. <c>UseForwardedHeaders</c> rewrites it from
/// <c>X-Forwarded-Proto</c>, <c>X-Forwarded-Host</c> and <c>X-Forwarded-For</c>, but only for requests whose
/// immediate peer is a known proxy; anyone else could otherwise claim any host.
/// </para>
/// <para>
/// Configuration: <c>ForwardedHeaders:KnownProxies</c> (IP addresses) and <c>ForwardedHeaders:KnownNetworks</c>
/// (CIDR ranges), each a comma-separated list, added to ASP.NET Core's loopback defaults. An entry that does not
/// parse stops startup rather than being ignored.
/// </para>
/// <para>
/// With <see cref="PublicOrigin"/> set, only <c>X-Forwarded-For</c> is read: the scheme and host are the configured origin,
/// applied by <see cref="UseRegistryForwardedHeaders"/> before anything else, so no header can change them.
/// </para>
/// </remarks>
public static class ForwardedHeadersRegistration
{
    public const string Section = "ForwardedHeaders";

    /// <summary>Binds <see cref="ForwardedHeadersOptions"/> from the <c>ForwardedHeaders</c> section.</summary>
    /// <exception cref="InvalidOperationException">An entry is not an IP address or CIDR range.</exception>
    public static IServiceCollection AddRegistryForwardedHeaders(this IServiceCollection services, IConfiguration configuration)
    {
        var proxies = Entries(configuration, "KnownProxies")
            .Select(text => IPAddress.TryParse(text, out var address) ? address : throw Invalid("KnownProxies", text))
            .ToList();
        var publicOrigin = PublicOrigin.From(configuration);
        var networks = Entries(configuration, "KnownNetworks")
            .Select(text => System.Net.IPNetwork.TryParse(text, out var network) ? network : throw Invalid("KnownNetworks", text))
            .ToList();

        services.Configure<ForwardedHeadersOptions>(options =>
        {
            options.ForwardedHeaders = publicOrigin is null
                ? ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto | ForwardedHeaders.XForwardedHost
                : ForwardedHeaders.XForwardedFor;
            foreach (var proxy in proxies)
                options.KnownProxies.Add(proxy);
            foreach (var network in networks)
                options.KnownIPNetworks.Add(network);
        });

        return services;
    }

    /// <summary>Puts the configured <see cref="PublicOrigin"/>, if any, on every request, then applies forwarded headers.</summary>
    /// <remarks>
    /// Call it first in the pipeline, so everything after it (OpenIddict's HTTPS check, issuer, redirects, the GitHub
    /// callback, the MCP metadata and origin check) sees the public scheme and host. Without <see cref="PublicOrigin"/> it is
    /// <c>UseForwardedHeaders</c> alone.
    /// </remarks>
    public static IApplicationBuilder UseRegistryForwardedHeaders(this IApplicationBuilder app, IConfiguration configuration)
    {
        if (PublicOrigin.From(configuration) is { } origin)
        {
            var scheme = origin.Scheme;
            var host = PublicOrigin.Host(origin);
            app.Use((context, next) =>
            {
                context.Request.Scheme = scheme;
                context.Request.Host = host;
                return next(context);
            });
        }

        return app.UseForwardedHeaders();
    }

    private static string[] Entries(IConfiguration configuration, string key) =>
        (configuration[$"{Section}:{key}"] ?? string.Empty)
            .Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static InvalidOperationException Invalid(string key, string text) =>
        new($"{Section}__{key} has '{text}', which is not a valid {(key == "KnownProxies" ? "IP address" : "CIDR range")}.");
}
