using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace Protostar.Registry.Api.Identity;

/// <summary>Settings for client metadata documents, under <c>ClientMetadataDocuments</c>.</summary>
public sealed class ClientMetadataDocumentOptions
{
    public const string Section = "ClientMetadataDocuments";

    /// <summary>Whether clients the registry did not seed may sign in by metadata document URL (claude.ai does). On by default.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Whether a document may be fetched from a loopback, private or reserved address. Off by default; for a registry and
    /// its clients that share a private network only.</summary>
    public bool AllowPrivateAddresses { get; set; }

    /// <summary>How long one fetch may take, connecting included.</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>The largest document read, in bytes; a longer one is refused. The draft suggests 5 kilobytes.</summary>
    public int MaxBytes { get; set; } = 5 * 1024;
}

/// <summary>Fetches a client's metadata document from its <c>client_id</c> URL, safely, and keeps it as long as the client's server says.</summary>
/// <remarks>
/// <para>
/// The URL is chosen by whoever starts a sign-in, so the fetch is the guarded part: <c>https</c> only (the URL was checked by
/// <see cref="ClientMetadataDocument.TryParseUrl"/>), no redirects, no proxy, at most <see cref="ClientMetadataDocumentOptions.MaxBytes"/>
/// in <see cref="ClientMetadataDocumentOptions.Timeout"/>, and a connection only to an address <see cref="PublicAddress"/> accepts.
/// The address is checked in the connect step, on the address actually connected to, so a name that resolves to a public
/// address when checked and a private one when used (DNS rebinding) cannot get through.
/// </para>
/// <para>
/// A document is cached for its <c>Cache-Control: max-age</c>, at most a day, and not at all for <c>no-store</c> or no
/// <c>max-age</c>. A failure is not cached, and gives the user one plain reason without the network details behind it.
/// </para>
/// </remarks>
public sealed class ClientMetadataDocumentFetcher
{
    /// <summary>The longest a fetched document is kept, whatever its server says.</summary>
    public static readonly TimeSpan MaxCacheLifetime = TimeSpan.FromDays(1);

    private readonly HttpClient _http;
    private readonly IMemoryCache _cache;
    private readonly ClientMetadataDocumentOptions _options;
    private readonly ILogger<ClientMetadataDocumentFetcher> _logger;

    public ClientMetadataDocumentFetcher(
        ClientMetadataDocumentHandler handler, IMemoryCache cache, IOptions<ClientMetadataDocumentOptions> options, ILogger<ClientMetadataDocumentFetcher> logger)
    {
        _options = options.Value;
        _http = new HttpClient(handler.Create(_options), disposeHandler: true) { Timeout = _options.Timeout };
        _http.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("protostar-registry");
        _cache = cache;
        _logger = logger;
    }

    /// <summary>The document at <paramref name="clientId"/>, or why there is none.</summary>
    public async Task<(ClientMetadataDocument? Document, string Problem)> FetchAsync(Uri clientId, CancellationToken cancellationToken)
    {
        var key = (nameof(ClientMetadataDocumentFetcher), clientId.AbsoluteUri);
        if (_cache.TryGetValue(key, out ClientMetadataDocument? cached))
            return (cached, "");

        byte[] body;
        CacheControlHeaderValue? cacheControl;
        try
        {
            using var response = await _http.GetAsync(clientId, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (response.StatusCode != HttpStatusCode.OK)
                return (null, $"The client's metadata document could not be fetched: its server answered {(int)response.StatusCode}.");
            if (response.Content.Headers.ContentLength > _options.MaxBytes)
                return (null, TooLarge);
            body = await ReadAtMostAsync(response.Content, _options.MaxBytes, cancellationToken) ?? [];
            if (body.Length == 0)
                return (null, TooLarge);
            cacheControl = response.Headers.CacheControl;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException && !cancellationToken.IsCancellationRequested)
        {
            _logger.LogInformation(ex, "Fetching the client metadata document {ClientId} failed.", clientId);
            return (null, ex.InnerException is RefusedAddressException
                ? "The client's metadata document is on a private or reserved address, which the registry does not fetch from."
                : "The client's metadata document could not be fetched in time.");
        }

        if (!ClientMetadataDocument.TryParse(clientId, body, out var document, out var problem))
            return (null, problem);

        if (cacheControl is { NoStore: false, MaxAge: { } maxAge } && maxAge > TimeSpan.Zero)
            _cache.Set(key, document, maxAge < MaxCacheLifetime ? maxAge : MaxCacheLifetime);
        return (document, "");
    }

    private string TooLarge => $"The client's metadata document is empty or larger than {_options.MaxBytes} bytes.";

    // Null when the body is longer than max: a missing or false Content-Length cannot make the registry read more.
    private static async Task<byte[]?> ReadAtMostAsync(HttpContent content, int max, CancellationToken cancellationToken)
    {
        await using var stream = await content.ReadAsStreamAsync(cancellationToken);
        var buffer = new byte[max + 1];
        var read = 0;
        while (read < buffer.Length && await stream.ReadAsync(buffer.AsMemory(read), cancellationToken) is var n and > 0)
            read += n;
        return read > max ? null : buffer[..read];
    }
}

/// <summary>Makes the HTTP handler client metadata documents are fetched with.</summary>
/// <remarks>A class of its own so the acceptance suite can serve documents without a network; the registry itself uses this one.</remarks>
public class ClientMetadataDocumentHandler
{
    /// <summary>A handler that follows no redirects, uses no proxy, and connects only to public addresses unless the options allow more.</summary>
    public virtual HttpMessageHandler Create(ClientMetadataDocumentOptions options) => new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.None,
        ConnectTimeout = options.Timeout,
        PooledConnectionLifetime = TimeSpan.FromMinutes(1),
        ConnectCallback = (context, cancellationToken) => ConnectAsync(context, options.AllowPrivateAddresses, cancellationToken),
    };

    private static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, bool allowPrivate, CancellationToken cancellationToken)
    {
        var host = context.DnsEndPoint.Host;
        var addresses = IPAddress.TryParse(host, out var literal)
            ? [literal]
            : await Dns.GetHostAddressesAsync(host, cancellationToken);

        // Every address the name has must be public, not only the one tried first: a name with one public and one private
        // address is refused rather than raced.
        if (addresses.Length == 0 || !allowPrivate && !addresses.All(PublicAddress.Is))
            throw new RefusedAddressException();

        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(addresses, context.DnsEndPoint.Port, cancellationToken);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}

/// <summary>A metadata document's host resolved to an address the registry does not fetch from.</summary>
public sealed class RefusedAddressException() : IOException("The host resolves to a private or reserved address.");
