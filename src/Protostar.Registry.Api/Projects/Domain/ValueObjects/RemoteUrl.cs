using System.Text.RegularExpressions;

namespace Protostar.Registry.Api.Projects;

/// <summary>Normalises git remote URLs so the HTTPS and SSH forms of one repository compare equal.</summary>
/// <remarks>
/// <para>
/// ADR 0002: the scheme, user, port and a trailing <c>.git</c> are dropped, <c>git@host:owner/repo</c> becomes
/// <c>host/owner/repo</c>, and the host is lowercased. So <c>https://github.com/Owner/Repo.git</c>,
/// <c>git@github.com:Owner/Repo.git</c> and <c>ssh://git@GitHub.com:22/Owner/Repo</c> all become
/// <c>github.com/Owner/Repo</c>. A local path stays a path, minus <c>.git</c>.
/// </para>
/// <para>
/// <see cref="WithoutUserInfo"/> drops the user part (a user name, and any password or token after it) from the same parse, so
/// what is stored never holds it and normalises exactly as before (registry#312).
/// </para>
/// </remarks>
public static partial class RemoteUrl
{
    // The user part is captured, not matched past, so WithoutUserInfo can cut exactly what Normalise ignores. The migration
    // StripRemoteUserInfo copies these two patterns into SQL; change one and the other must change too.
    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9+.-]*://(?<user>[^@/]*@)?(?<host>[^/:]*)(?::\d*)?(?<path>/.*)?$")]
    private static partial Regex WithScheme();

    // scp-like syntax: [user@]host:path, where host is not a single letter (that is a Windows drive).
    [GeneratedRegex(@"^(?<user>[^@/\\]+@)?(?<host>[^/\\:]{2,}):(?<path>[^/\\].*)$")]
    private static partial Regex ScpLike();

    /// <summary><paramref name="url"/> without its user part, or <paramref name="url"/> itself when it has none.</summary>
    /// <remarks>
    /// <para>
    /// <c>https://user:token@host/owner/repo</c> becomes <c>https://host/owner/repo</c>, <c>ssh://git@host/owner/repo</c>
    /// becomes <c>ssh://host/owner/repo</c>, and <c>git@host:owner/repo</c> becomes <c>host:owner/repo</c>. The user of an
    /// scp-like address is rarely a secret, but it is dropped too: one rule is easier to trust than a list of safe names.
    /// </para>
    /// <para>
    /// The user part is the one <see cref="Normalise"/> ignores, so the result normalises to the same text and files under
    /// the same project. The one exception is a host that itself holds an <c>@</c>, which no real host does. A local path,
    /// or anything else neither pattern reads, comes back unchanged.
    /// </para>
    /// </remarks>
    public static string WithoutUserInfo(string url)
    {
        var trimmed = url.Trim();
        var user = WithScheme().Match(trimmed) is { Success: true } scheme ? scheme.Groups["user"]
            : ScpLike().Match(trimmed) is { Success: true } scp ? scp.Groups["user"]
            : null;
        return user is { Success: true } ? trimmed.Remove(user.Index, user.Length) : url;
    }

    /// <summary>The normalised form of <paramref name="url"/>.</summary>
    public static string Normalise(string url)
    {
        var trimmed = url.Trim();
        string host;
        string path;

        if (WithScheme().Match(trimmed) is { Success: true } scheme)
        {
            host = scheme.Groups["host"].Value.ToLowerInvariant();
            path = scheme.Groups["path"].Value;
        }
        else if (ScpLike().Match(trimmed) is { Success: true } scp)
        {
            host = scp.Groups["host"].Value.ToLowerInvariant();
            path = scp.Groups["path"].Value;
        }
        else
        {
            return StripGit(trimmed.TrimEnd('/', '\\'));
        }

        path = StripGit(path.Trim('/'));
        return host.Length == 0 ? "/" + path : path.Length == 0 ? host : $"{host}/{path}";
    }

    private static string StripGit(string path) =>
        path.EndsWith(".git", StringComparison.OrdinalIgnoreCase) ? path[..^4].TrimEnd('/', '\\') : path;
}
