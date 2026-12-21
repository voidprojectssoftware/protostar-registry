using System.Diagnostics.CodeAnalysis;

namespace Protostar.Registry.Api.Infrastructure;

/// <summary>The one origin (<c>scheme://host[:port]</c>) the registry names itself by, when the <c>PublicOrigin</c> setting gives it.</summary>
/// <remarks>
/// <para>
/// Without it the registry takes its origin from each request: the scheme and host the connection carried, or the ones a
/// known proxy forwarded (<see cref="ForwardedHeadersRegistration"/>). Behind a proxy that connects from loopback and passes
/// client headers through, such as the Lambda Web Adapter behind CloudFront, a client could then set
/// <c>X-Forwarded-Host</c> and have the registry name another host. With it, every request's scheme and host are set to
/// this origin before anything else runs, <c>X-Forwarded-Proto</c> and <c>X-Forwarded-Host</c> are not read, and the
/// OpenIddict issuer is pinned to it, so the GitHub callback, the issuer and its endpoints, the MCP resource and its
/// metadata, the MCP origin check and the OpenAPI security scheme all name it whatever the request says.
/// </para>
/// <para>
/// A value that is not an absolute <c>http</c> or <c>https</c> URI with only a scheme, host and optional port stops startup.
/// </para>
/// </remarks>
public static class PublicOrigin
{
    /// <summary>The configuration key (<c>PublicOrigin</c>, environment variable <c>PublicOrigin</c>).</summary>
    public const string Key = "PublicOrigin";

    /// <summary>The configured origin, or <c>null</c> when the setting is unset or empty.</summary>
    /// <exception cref="InvalidOperationException">The setting has a value that is not a bare <c>http</c> or <c>https</c> origin.</exception>
    public static Uri? From(IConfiguration configuration)
    {
        var text = configuration[Key]?.Trim();
        if (string.IsNullOrEmpty(text))
            return null;

        return TryParse(text, out var origin)
            ? origin
            : throw new InvalidOperationException(
                $"{Key} has '{text}', which is not an origin. Give the scheme, host and optional port only, such as https://registry.example.com.");
    }

    /// <summary>Reads a bare <c>http</c> or <c>https</c> origin: a scheme, a host and an optional port.</summary>
    public static bool TryParse(string text, [NotNullWhen(true)] out Uri? origin)
    {
        origin = null;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("https" or "http") ||
            uri.UserInfo.Length > 0 ||
            uri.AbsolutePath != "/" ||
            uri.Query.Length > 0 ||
            uri.Fragment.Length > 0 ||
            text.EndsWith('?') || text.EndsWith('#'))
        {
            return false;
        }

        origin = new Uri(uri.GetLeftPart(UriPartial.Authority), UriKind.Absolute);
        return true;
    }

    /// <summary>The host the origin's requests carry: the host, and the port only when it is not the scheme's default.</summary>
    public static HostString Host(Uri origin) =>
        origin.IsDefaultPort ? new HostString(origin.Host) : new HostString(origin.Host, origin.Port);

    /// <summary>The issuer OpenIddict and the MCP metadata name for <paramref name="origin"/>: the origin with a trailing slash.</summary>
    public static Uri Issuer(Uri origin) => new(origin, "/");
}
