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
    // Names no public authority certifies: reserved for private use, or what home routers and offices use without that.
    private static readonly string[] PrivateSuffixes = [".local", ".internal", ".home.arpa", ".lan", ".home", ".localdomain", ".intranet", ".corp", ".private"];

    private const string Example = "such as https://registry.example.com";

    /// <summary>Whether the name belongs to a private network, such as <c>registry.lan</c> or <c>homeserver</c>, so that no public authority certifies it. Not <c>localhost</c>.</summary>
    public bool IsPrivateName =>
        !IsLocalhost(RpId) && (!RpId.Contains('.') || PrivateSuffixes.Any(suffix => RpId.EndsWith(suffix, StringComparison.Ordinal)));

    /// <summary>The site the configuration names.</summary>
    /// <exception cref="InvalidOperationException">It names none, or one a passkey cannot belong to. The message names the setting.</exception>
    public static PasskeySite From(IConfiguration configuration)
    {
        var (site, problem) = Read(configuration);
        return site ?? throw new InvalidOperationException(problem);
    }

    /// <summary>The site the configuration names, or <c>null</c> when it names none a passkey can belong to: no fixed address, an IP address, or plain HTTP.</summary>
    /// <remarks>How a registry that lists no providers and has no GitHub app chooses between passkeys and a password (ADR 0017 section 1).</remarks>
    public static PasskeySite? Where(IConfiguration configuration) => Read(configuration).Site;

    private static (PasskeySite? Site, string? Problem) Read(IConfiguration configuration)
    {
        var (origin, setting) = PublicOrigin.From(configuration) is { } configured
            ? (configured, PublicOrigin.Key)
            : Uri.TryCreate(configuration["OpenIddict:Issuer"], UriKind.Absolute, out var issuer)
                ? (issuer, "OpenIddict__Issuer")
                : (null, null);

        if (origin is null)
            return (null,
                $"SignIn__Providers lists passkey, which needs the registry's fixed address: set {PublicOrigin.Key} to https and the registry's host name, {Example}. " +
                "Passkeys belong to that host name.");
        if (origin.HostNameType != UriHostNameType.Dns)
            return (null, $"SignIn__Providers lists passkey, but {setting} has an IP address, and a passkey cannot belong to one. Give the registry a host name, {Example}.");
        if (origin.Scheme != Uri.UriSchemeHttps && !IsLocalhost(origin.IdnHost))
            return (null, $"SignIn__Providers lists passkey, which needs https, but {setting} is {origin.Scheme}. Use https, {Example}.");

        var host = origin.IdnHost.ToLowerInvariant();
        return (new PasskeySite(host, $"{origin.Scheme}://{host}{(origin.IsDefaultPort ? "" : $":{origin.Port}")}"), null);
    }

    private static bool IsLocalhost(string host) => host == "localhost" || host.EndsWith(".localhost", StringComparison.Ordinal);
}
