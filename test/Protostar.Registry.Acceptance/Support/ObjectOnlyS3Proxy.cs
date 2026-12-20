using System.Collections.Concurrent;
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Protostar.Registry.Acceptance.Support;

/// <summary>A proxy in front of an S3 store that allows only what a role limited to objects may do, and counts the calls.</summary>
/// <remarks>It forwards get, put, delete and head of an object and <c>ListObjectsV2</c> of a bucket, and answers anything else with <c>AccessDenied</c>.</remarks>
public sealed class ObjectOnlyS3Proxy : IAsyncDisposable
{
    private readonly ConcurrentQueue<(string Bucket, string Call, bool Refused)> _calls = new();
    private readonly HttpClient _upstream = new(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false });
    private readonly string _storeUrl;
    private readonly WebApplication _proxy;
    private int _turnedAway;

    private ObjectOnlyS3Proxy(string storeUrl)
    {
        _storeUrl = storeUrl;
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        _proxy = builder.Build();
        _proxy.Run(ForwardAsync);
    }

    /// <summary>Whether the store answers 503 to everything, as one that is still starting does.</summary>
    public bool Starting { get; set; }

    /// <summary>How many calls were answered 503.</summary>
    public int TurnedAway => _turnedAway;

    /// <summary>The proxy's base URL, which a registry's <c>ObjectStore:ServiceUrl</c> is pointed at.</summary>
    public string Url => _proxy.Urls.Single();

    /// <summary>Starts a proxy on a free loopback port in front of the store at <paramref name="storeUrl"/>.</summary>
    public static async Task<ObjectOnlyS3Proxy> StartAsync(string storeUrl)
    {
        var proxy = new ObjectOnlyS3Proxy(storeUrl);
        await proxy._proxy.StartAsync();
        return proxy;
    }

    /// <summary>The calls on <paramref name="bucket"/> the proxy refused, as <c>METHOD /path?query</c>.</summary>
    public IReadOnlyList<string> RefusedFor(string bucket) => _calls.Where(c => c.Bucket == bucket && c.Refused).Select(c => c.Call).ToList();

    /// <summary>The calls on <paramref name="bucket"/> the proxy forwarded.</summary>
    public IReadOnlyList<string> ForwardedFor(string bucket) => _calls.Where(c => c.Bucket == bucket && !c.Refused).Select(c => c.Call).ToList();

    public async ValueTask DisposeAsync()
    {
        await _proxy.DisposeAsync();
        _upstream.Dispose();
    }

    /// <summary>
    /// Whether a path-style request is one a role limited to objects may make: any request on a key, or a plain
    /// <c>ListObjectsV2</c> on the bucket (<c>s3:ListBucket</c>). Everything else on the bucket itself is refused.
    /// </summary>
    private static bool IsObjectLevel(HttpRequest request, string key)
    {
        if (key.Length > 0)
            return request.Method is "GET" or "PUT" or "DELETE" or "HEAD";
        return request.Method == "GET" && request.Query["list-type"] == "2";
    }

    private async Task ForwardAsync(HttpContext context)
    {
        if (Starting)
        {
            Interlocked.Increment(ref _turnedAway);
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }

        var request = context.Request;
        var path = (request.Path.Value ?? "/").TrimStart('/');
        var slash = path.IndexOf('/');
        var bucket = slash < 0 ? path : path[..slash];
        var key = slash < 0 ? "" : path[(slash + 1)..];
        var call = $"{request.Method} {request.Path}{request.QueryString}";

        if (!IsObjectLevel(request, key))
        {
            _calls.Enqueue((bucket, call, true));
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            context.Response.ContentType = "application/xml";
            await context.Response.WriteAsync(
                "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Error><Code>AccessDenied</Code><Message>Access Denied</Message></Error>");
            return;
        }

        _calls.Enqueue((bucket, call, false));

        // Forwarded byte for byte, Host included, so RustFS checks the client's own signature.
        using var forward = new HttpRequestMessage(new HttpMethod(request.Method), _storeUrl + request.Path + request.QueryString);
        if (request.ContentLength is not null || request.Headers.ContainsKey("Transfer-Encoding") || request.Method is "PUT" or "POST")
            forward.Content = new StreamContent(request.Body);
        foreach (var (name, values) in request.Headers)
        {
            if (name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase))
                continue;
            if (!forward.Headers.TryAddWithoutValidation(name, values.ToArray()))
                forward.Content?.Headers.TryAddWithoutValidation(name, values.ToArray());
        }
        forward.Headers.Host = request.Host.Value;

        using var response = await _upstream.SendAsync(forward, HttpCompletionOption.ResponseHeadersRead, context.RequestAborted);
        context.Response.StatusCode = (int)response.StatusCode;
        foreach (var (name, values) in response.Headers.Concat(response.Content.Headers))
        {
            if (name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase))
                continue;
            context.Response.Headers[name] = values.ToArray();
        }
        if (request.Method != "HEAD" && response.StatusCode != HttpStatusCode.NoContent)
            await response.Content.CopyToAsync(context.Response.Body, context.RequestAborted);
    }
}
