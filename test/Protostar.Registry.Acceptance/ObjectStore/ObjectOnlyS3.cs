using System.Collections.Concurrent;
using System.Net;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Protostar.Registry.Api.Infrastructure;
using Xunit;

namespace Protostar.Registry.Acceptance.ObjectStore;

/// <summary>
/// The contract against the <c>s3</c> provider as the hosted registry runs it (ADR 0015): no keys, so the AWS SDK's default
/// credential chain; <c>CreateBucket=false</c> on a bucket that already exists; and a store that refuses every bucket-level call.
/// </summary>
/// <remarks>
/// <see cref="ObjectOnlyS3Fixture"/> puts a proxy in front of RustFS that forwards only what a least-privilege role allows
/// (get, put and delete objects, and listing the bucket's keys) and answers anything else, <c>CreateBucket</c> included,
/// with <c>AccessDenied</c>. Every contract test passing through it is the proof that the store needs nothing more.
/// The credentials reach the SDK as <c>AWS_ACCESS_KEY_ID</c> and <c>AWS_SECRET_ACCESS_KEY</c>, the first link of the chain.
/// </remarks>
public sealed class ObjectOnlyS3BlobStoreContract : BlobStoreContract, IClassFixture<ObjectOnlyS3Fixture>
{
    private readonly ObjectOnlyS3Fixture _fixture;
    private readonly string _bucket;

    public ObjectOnlyS3BlobStoreContract(ObjectOnlyS3Fixture fixture)
        : this(fixture, fixture.CreateBucket())
    {
    }

    private ObjectOnlyS3BlobStoreContract(ObjectOnlyS3Fixture fixture, string bucket)
        : base(ObjectOnlyS3Fixture.Settings(fixture.ProxyUrl, bucket, createBucket: false))
    {
        _fixture = fixture;
        _bucket = bucket;
    }

    [Fact]
    public async Task The_store_makes_no_bucket_level_call()
    {
        await Store.PutAsync("transcripts/a", Bytes("a"), CancellationToken.None);
        Assert.Equal("a", await ReadAsync("transcripts/a"));
        Assert.Single(await ListAllAsync("transcripts/"));
        await Store.DeleteAsync("transcripts/a", CancellationToken.None);

        Assert.Empty(_fixture.RefusedFor(_bucket));
        Assert.NotEmpty(_fixture.ForwardedFor(_bucket));
    }

    [Fact]
    public async Task The_proxy_refuses_bucket_creation_so_a_store_that_creates_its_bucket_fails_behind_it()
    {
        var bucket = $"contract-{Guid.NewGuid():N}";
        await using var services = new ServiceCollection()
            .AddOptions<ObjectStoreOptions>()
            .Bind(new ConfigurationBuilder().AddInMemoryCollection(ObjectOnlyS3Fixture.Settings(_fixture.ProxyUrl, bucket, createBucket: true)).Build()
                .GetSection(ObjectStoreOptions.Section))
            .Services
            .AddObjectStore()
            .BuildServiceProvider();
        var store = services.GetRequiredService<IBlobStore>();

        var refused = await Assert.ThrowsAsync<AmazonS3Exception>(() => store.PutAsync("transcripts/a", Bytes("a"), CancellationToken.None));

        Assert.Equal("AccessDenied", refused.ErrorCode);
        Assert.Contains($"PUT /{bucket}", _fixture.RefusedFor(bucket).Select(c => c.TrimEnd('/')));
    }
}

/// <summary>RustFS behind a proxy that allows only object operations, with the store's credentials in the environment for the default chain.</summary>
public sealed class ObjectOnlyS3Fixture : IAsyncLifetime
{
    private readonly RustFsContainer _rustFs = new();
    private readonly ConcurrentQueue<(string Bucket, string Call, bool Refused)> _calls = new();
    private readonly HttpClient _upstream = new(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false });
    private WebApplication? _proxy;
    private AmazonS3Client? _admin;

    /// <summary>The proxy's base URL, which the store under test is pointed at.</summary>
    public string ProxyUrl { get; private set; } = "";

    /// <summary>The settings for a store with no keys on <paramref name="bucket"/> through the proxy.</summary>
    public static Dictionary<string, string?> Settings(string proxyUrl, string bucket, bool createBucket) => new()
    {
        ["ObjectStore:Provider"] = "s3",
        ["ObjectStore:ServiceUrl"] = proxyUrl,
        ["ObjectStore:Bucket"] = bucket,
        ["ObjectStore:CreateBucket"] = createBucket ? "true" : "false",
    };

    /// <summary>Creates a fresh bucket directly on RustFS, as Terraform would before the registry starts, and returns its name.</summary>
    public string CreateBucket()
    {
        var bucket = $"contract-{Guid.NewGuid():N}";
        _admin!.PutBucketAsync(new PutBucketRequest { BucketName = bucket }).GetAwaiter().GetResult();
        return bucket;
    }

    /// <summary>The calls on <paramref name="bucket"/> the proxy refused, as <c>METHOD /path?query</c>.</summary>
    public IReadOnlyList<string> RefusedFor(string bucket) => _calls.Where(c => c.Bucket == bucket && c.Refused).Select(c => c.Call).ToList();

    /// <summary>The calls on <paramref name="bucket"/> the proxy forwarded.</summary>
    public IReadOnlyList<string> ForwardedFor(string bucket) => _calls.Where(c => c.Bucket == bucket && !c.Refused).Select(c => c.Call).ToList();

    public async Task InitializeAsync()
    {
        await _rustFs.InitializeAsync();
        _admin = new AmazonS3Client(
            new BasicAWSCredentials(RustFsContainer.AccessKey, RustFsContainer.SecretKey),
            new AmazonS3Config { ServiceURL = _rustFs.Url, ForcePathStyle = true, AuthenticationRegion = "us-east-1" });

        // The default credential chain reads these first; no other test in the run relies on the chain.
        Environment.SetEnvironmentVariable("AWS_ACCESS_KEY_ID", RustFsContainer.AccessKey);
        Environment.SetEnvironmentVariable("AWS_SECRET_ACCESS_KEY", RustFsContainer.SecretKey);

        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        _proxy = builder.Build();
        _proxy.Run(ForwardAsync);
        await _proxy.StartAsync();
        ProxyUrl = _proxy.Urls.Single();
    }

    public async Task DisposeAsync()
    {
        Environment.SetEnvironmentVariable("AWS_ACCESS_KEY_ID", null);
        Environment.SetEnvironmentVariable("AWS_SECRET_ACCESS_KEY", null);
        if (_proxy is not null)
            await _proxy.DisposeAsync();
        _admin?.Dispose();
        _upstream.Dispose();
        await _rustFs.DisposeAsync();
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
        using var forward = new HttpRequestMessage(new HttpMethod(request.Method), _rustFs.Url + request.Path + request.QueryString);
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
