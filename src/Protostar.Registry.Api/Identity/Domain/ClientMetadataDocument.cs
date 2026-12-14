using System.Net;
using System.Text.Json;

namespace Protostar.Registry.Api.Identity;

/// <summary>An OAuth client that names itself by the <c>https</c> URL of its metadata document (a Client ID Metadata Document).</summary>
/// <remarks>
/// <para>
/// The MCP authorization specification (2026-07-28) prefers this to Dynamic Client Registration: the client's
/// <c>client_id</c> is a URL, and the registry reads who the client is and where it may be sent from the document at that URL
/// (draft-ietf-oauth-client-id-metadata-document-00). claude.ai uses one: its <c>client_id</c> is
/// <c>https://claude.ai/oauth/mcp-oauth-client-metadata</c>.
/// </para>
/// <para>
/// What the document says is the client's own claim. Two things in it can be trusted: the host of the URL it was fetched from,
/// and its redirect URIs, which must be on that host (or on this computer, for a native client). So the consent page names the
/// host as the client and shows the client's own name beside it as a claim, and a code can only go to the host the user approved.
/// </para>
/// </remarks>
public sealed class ClientMetadataDocument
{
    /// <summary>The longest <c>client_name</c> kept; a longer one is cut, so a page cannot be filled by one.</summary>
    public const int MaxNameLength = 80;

    private ClientMetadataDocument(Uri clientId, string name, IReadOnlyList<Uri> redirectUris, bool refreshTokens)
    {
        ClientId = clientId;
        Name = name;
        RedirectUris = redirectUris;
        RefreshTokens = refreshTokens;
    }

    /// <summary>The URL the document was fetched from, which is also the client's <c>client_id</c>.</summary>
    public Uri ClientId { get; }

    /// <summary>The host of <see cref="ClientId"/>: who the client is, as far as anyone can check.</summary>
    public string Host => ClientId.IdnHost;

    /// <summary>The name the client gives itself (<c>client_name</c>), without control characters. Self-asserted.</summary>
    public string Name { get; }

    /// <summary>Where a code may be sent: <c>https</c> on <see cref="Host"/>, or a loopback address for a client on the user's computer.</summary>
    public IReadOnlyList<Uri> RedirectUris { get; }

    /// <summary>Whether every redirect URI is on the user's computer, so any local program could claim to be this client.</summary>
    public bool LoopbackOnly => RedirectUris.All(IsLoopback);

    /// <summary>Whether the client asked for refresh tokens (<c>refresh_token</c> in <c>grant_types</c>).</summary>
    public bool RefreshTokens { get; }

    /// <summary>Whether <paramref name="clientId"/> is meant as a metadata document URL rather than a registered client's id.</summary>
    /// <remarks>Only a URL in the <c>https</c> scheme is: a seeded client's id (<c>protostar-cli</c>) is never one.</remarks>
    public static bool IsUrl(string? clientId) =>
        clientId is not null && clientId.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

    /// <summary>Checks that <paramref name="clientId"/> is a URL the registry may fetch a document from.</summary>
    /// <param name="clientId">The <c>client_id</c> of an authorization request.</param>
    /// <param name="allowPrivateAddresses">Whether an IP literal outside the public internet is allowed, for an operator who configured it.</param>
    /// <param name="url">The parsed URL, when it may be fetched.</param>
    /// <param name="problem">Why it may not, in a sentence for the user.</param>
    /// <remarks>
    /// The draft's rules: <c>https</c>, a path, no fragment, no user name or password, no dot segments. The registry adds that the
    /// host is a name or a public address, so a client id cannot point the registry at itself or at its own network. A name that
    /// resolves to such an address is refused when it is resolved, by the fetcher.
    /// </remarks>
    public static bool TryParseUrl(string clientId, bool allowPrivateAddresses, out Uri url, out string problem)
    {
        url = null!;
        problem = "";
        if (!Uri.TryCreate(clientId, UriKind.Absolute, out var parsed) || parsed.Scheme != Uri.UriSchemeHttps)
            return Fail("The client_id is not an https URL.", out problem);
        if (!string.Equals(parsed.OriginalString, clientId, StringComparison.Ordinal) || clientId.Contains('#'))
            return Fail("The client_id must not have a fragment.", out problem);
        if (parsed.UserInfo.Length > 0)
            return Fail("The client_id must not carry a user name or password.", out problem);
        if (parsed.AbsolutePath is "/" or "")
            return Fail("The client_id must have a path, such as https://example.com/client.json.", out problem);
        if (HasDotSegment(clientId))
            return Fail("The client_id must not have . or .. path segments.", out problem);
        if (!string.Equals(parsed.AbsoluteUri, clientId, StringComparison.Ordinal))
            return Fail("The client_id must be written in its plain form (lowercase scheme and host, no default port, no escaped characters that need none).", out problem);
        if (!allowPrivateAddresses)
        {
            if (parsed.IsLoopback || string.Equals(parsed.IdnHost, "localhost", StringComparison.OrdinalIgnoreCase) ||
                parsed.IdnHost.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase))
                return Fail("The client_id points at this computer, which the registry does not fetch from.", out problem);
            if (IPAddress.TryParse(parsed.IdnHost.Trim('[', ']'), out var address) && !PublicAddress.Is(address))
                return Fail("The client_id points at a private or reserved address, which the registry does not fetch from.", out problem);
        }

        url = parsed;
        return true;
    }

    /// <summary>Reads the document fetched from <paramref name="clientId"/>.</summary>
    /// <param name="clientId">The URL it was fetched from, already checked by <see cref="TryParseUrl"/>.</param>
    /// <param name="json">The response body.</param>
    /// <param name="document">The document, when it is valid.</param>
    /// <param name="problem">What is wrong with it, in a sentence for the user.</param>
    /// <remarks>
    /// Required by the MCP specification: <c>client_id</c> equal to the URL exactly, <c>client_name</c>, and <c>redirect_uris</c>.
    /// The registry signs in public clients only, so <c>token_endpoint_auth_method</c> must be <c>none</c> or absent, and the
    /// client must use the code flow. Each redirect URI is absolute with no fragment, and is either <c>https</c> on the
    /// document's own host or <c>http</c> on a loopback address (the MCP specification: localhost or HTTPS).
    /// </remarks>
    public static bool TryParse(Uri clientId, ReadOnlySpan<byte> json, out ClientMetadataDocument? document, out string problem)
    {
        document = null;
        JsonElement root;
        try
        {
            using var parsed = JsonDocument.Parse(json.ToArray(), new JsonDocumentOptions { MaxDepth = 8 });
            root = parsed.RootElement.Clone();
        }
        catch (JsonException)
        {
            return Fail("The client's metadata document is not JSON.", out problem);
        }

        if (root.ValueKind != JsonValueKind.Object)
            return Fail("The client's metadata document is not a JSON object.", out problem);
        if (!root.TryGetProperty("client_id", out var id) || id.ValueKind != JsonValueKind.String ||
            !string.Equals(id.GetString(), clientId.OriginalString, StringComparison.Ordinal))
            return Fail("The client's metadata document does not name the URL it was fetched from as its client_id.", out problem);

        if (!root.TryGetProperty("client_name", out var nameElement) || nameElement.ValueKind != JsonValueKind.String ||
            Printable(nameElement.GetString()!) is not { Length: > 0 } name)
            return Fail("The client's metadata document has no client_name.", out problem);

        if (root.TryGetProperty("token_endpoint_auth_method", out var method) &&
            !(method.ValueKind == JsonValueKind.String && method.GetString() == "none"))
            return Fail("The client's metadata document asks for client authentication; this registry signs in public clients only (token_endpoint_auth_method \"none\").", out problem);

        if (!Strings(root, "response_types", ["code"]).Contains("code"))
            return Fail("The client's metadata document does not use the code flow (response_types).", out problem);
        var grants = Strings(root, "grant_types", ["authorization_code"]);
        if (!grants.Contains("authorization_code"))
            return Fail("The client's metadata document does not use the code flow (grant_types).", out problem);

        if (!root.TryGetProperty("redirect_uris", out var redirects) || redirects.ValueKind != JsonValueKind.Array || redirects.GetArrayLength() == 0)
            return Fail("The client's metadata document has no redirect_uris.", out problem);
        var uris = new List<Uri>();
        foreach (var element in redirects.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.String || !Uri.TryCreate(element.GetString(), UriKind.Absolute, out var uri) ||
                element.GetString()!.Contains('#'))
                return Fail("A redirect URI in the client's metadata document is not an absolute URI without a fragment.", out problem);
            if (!(IsLoopback(uri) || uri.Scheme == Uri.UriSchemeHttps && string.Equals(uri.IdnHost, clientId.IdnHost, StringComparison.OrdinalIgnoreCase)))
                return Fail($"The redirect URI {uri} is neither https on {clientId.IdnHost}, the client's own host, nor an http address on the user's computer.", out problem);
            uris.Add(uri);
        }

        document = new ClientMetadataDocument(clientId, Truncate(name), uris, grants.Contains("refresh_token"));
        problem = "";
        return true;
    }

    /// <summary>Whether <paramref name="uri"/> is an <c>http</c> address on the user's computer (RFC 8252 section 7.3, and <c>localhost</c>).</summary>
    public static bool IsLoopback(Uri uri) =>
        uri.Scheme == Uri.UriSchemeHttp &&
        (string.Equals(uri.IdnHost, "localhost", StringComparison.OrdinalIgnoreCase) ||
         IPAddress.TryParse(uri.IdnHost.Trim('[', ']'), out var address) && IPAddress.IsLoopback(address));

    private static bool HasDotSegment(string url)
    {
        var path = url[(url.IndexOf("://", StringComparison.Ordinal) + 3)..];
        var end = path.IndexOfAny(['?', '#']);
        if (end >= 0)
            path = path[..end];
        return path.Split('/').Skip(1).Any(segment => segment is "." or ".." ||
            segment.Equals("%2e", StringComparison.OrdinalIgnoreCase) || segment.Equals("%2e%2e", StringComparison.OrdinalIgnoreCase));
    }

    private static HashSet<string> Strings(JsonElement root, string property, string[] fallback)
    {
        if (!root.TryGetProperty(property, out var value) || value.ValueKind != JsonValueKind.Array)
            return [.. fallback];
        return [.. value.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!)];
    }

    // Control and format characters (bidirectional overrides among them) become spaces, so a name cannot reorder or hide the
    // text around it on the consent page; runs of white space become one.
    private static string Printable(string text) =>
        string.Join(' ', new string(text.Select(c =>
                char.IsControl(c) || System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format ? ' ' : c).ToArray())
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static string Truncate(string name) => name.Length <= MaxNameLength ? name : name[..MaxNameLength] + "...";

    private static bool Fail(string reason, out string problem)
    {
        problem = reason;
        return false;
    }
}
