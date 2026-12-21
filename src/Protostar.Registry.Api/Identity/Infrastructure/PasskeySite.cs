using Protostar.Registry.Api.Infrastructure;

namespace Protostar.Registry.Api.Identity;

/// <summary>Where the registry's passkeys belong: the host name they are made for (the RP ID) and the one origin a ceremony is accepted from.</summary>
/// <remarks>
/// <para>
/// Taken from <c>PublicOrigin</c>, else from <c>OpenIddict__Issuer</c>, and never from a request, whose host anyone can set (Microsoft's
/// warning about the host header). A passkey works only on the host name it was made for, so changing the name later disables every passkey.
/// </para>
/// <para>
/// It has to be a host name: a browser refuses to make a passkey for an IP address. And <c>https</c>, except for <c>localhost</c>, which
/// browsers treat as secure over plain HTTP too, for development and tests.
/// </para>
/// </remarks>
/// <param name="RpId">The host name, in its ASCII form.</param>
/// <param name="Origin">The origin a browser reports from the registry's pages, such as <c>https://registry.example.com</c>.</param>
public sealed record PasskeySite(string RpId, string Origin)
{
    private const string Example = "such as https://registry.example.com";

    /// <summary>The site the configuration names.</summary>
    /// <exception cref="InvalidOperationException">It names none, or one a passkey cannot belong to. The message names the setting.</exception>
    public static PasskeySite From(IConfiguration configuration)
    {
        var (origin, setting) = PublicOrigin.From(configuration) is { } configured
            ? (configured, PublicOrigin.Key)
            : Uri.TryCreate(configuration["OpenIddict:Issuer"], UriKind.Absolute, out var issuer)
                ? (issuer, "OpenIddict__Issuer")
                : (null, null);

        if (origin is null)
            throw new InvalidOperationException(
                $"SignIn__Providers lists passkey, which needs the registry's fixed address: set {PublicOrigin.Key} to https and the registry's host name, {Example}. " +
                "Passkeys belong to that host name.");
        if (origin.HostNameType != UriHostNameType.Dns)
            throw new InvalidOperationException(
                $"SignIn__Providers lists passkey, but {setting} has an IP address, and a passkey cannot belong to one. Give the registry a host name, {Example}.");
        var local = origin.IdnHost == "localhost" || origin.IdnHost.EndsWith(".localhost", StringComparison.Ordinal);
        if (origin.Scheme != Uri.UriSchemeHttps && !local)
            throw new InvalidOperationException($"SignIn__Providers lists passkey, which needs https, but {setting} is {origin.Scheme}. Use https, {Example}.");

        var host = origin.IdnHost.ToLowerInvariant();
        return new PasskeySite(host, $"{origin.Scheme}://{host}{(origin.IsDefaultPort ? "" : $":{origin.Port}")}");
    }
}
