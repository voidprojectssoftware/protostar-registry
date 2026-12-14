using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Protostar.Registry.Api.Identity;

namespace Protostar.Registry.Acceptance.Support;

/// <summary>Serves clients' metadata documents to the registry in place of the internet, and counts what it was asked for.</summary>
/// <remarks>
/// Replaces only the network under <see cref="ClientMetadataDocumentFetcher"/>: the registry's own URL checks, size and status
/// handling, caching and document rules all run. What it cannot show is the connect step's address check for a name that
/// resolves to a private address, which needs real DNS; the registry's own <see cref="ClientMetadataDocumentHandler"/> does that.
/// </remarks>
public sealed class ServedClientMetadataDocuments : ClientMetadataDocumentHandler
{
    /// <summary>claude.ai's client id, as it sends it.</summary>
    public const string ClaudeAi = "https://claude.ai/oauth/mcp-oauth-client-metadata";

    /// <summary>claude.ai's redirect URI, the only one its document lists.</summary>
    public const string ClaudeAiCallback = "https://claude.ai/api/mcp/auth_callback";

    private readonly ConcurrentDictionary<string, (HttpStatusCode Status, byte[] Body, TimeSpan? MaxAge)> _documents = new();
    private readonly ConcurrentDictionary<string, int> _fetches = new();

    public ServedClientMetadataDocuments()
    {
        // The document claude.ai serves, as fetched on 2026-12-14.
        Serve(ClaudeAi, new JsonObject
        {
            ["client_id"] = ClaudeAi,
            ["client_name"] = "Claude",
            ["client_uri"] = "https://claude.ai",
            ["redirect_uris"] = new JsonArray(ClaudeAiCallback),
            ["grant_types"] = new JsonArray("authorization_code", "refresh_token", "urn:ietf:params:oauth:grant-type:jwt-bearer"),
            ["response_types"] = new JsonArray("code"),
            ["token_endpoint_auth_method"] = "none",
        }, TimeSpan.FromMinutes(5));
    }

    /// <summary>Serves <paramref name="document"/> at <paramref name="url"/>.</summary>
    public void Serve(string url, JsonObject document, TimeSpan? maxAge = null) =>
        Serve(url, HttpStatusCode.OK, Encoding.UTF8.GetBytes(document.ToJsonString()), maxAge);

    /// <summary>Answers <paramref name="url"/> with <paramref name="status"/> and <paramref name="body"/>.</summary>
    public void Serve(string url, HttpStatusCode status, byte[] body, TimeSpan? maxAge = null) => _documents[url] = (status, body, maxAge);

    /// <summary>How many times the registry fetched <paramref name="url"/>.</summary>
    public int Fetches(string url) => _fetches.GetValueOrDefault(url);

    /// <summary>How many fetches the registry made in all.</summary>
    public int AllFetches => _fetches.Values.Sum();

    public override HttpMessageHandler Create(ClientMetadataDocumentOptions options) => new Handler(this);

    private sealed class Handler(ServedClientMetadataDocuments served) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.AbsoluteUri;
            served._fetches.AddOrUpdate(url, 1, (_, n) => n + 1);
            if (!served._documents.TryGetValue(url, out var document))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));

            var response = new HttpResponseMessage(document.Status) { Content = new ByteArrayContent(document.Body) };
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            if (document.MaxAge is { } maxAge)
                response.Headers.CacheControl = new CacheControlHeaderValue { Public = true, MaxAge = maxAge };
            return Task.FromResult(response);
        }
    }
}
