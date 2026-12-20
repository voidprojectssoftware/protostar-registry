using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Protostar.Registry.Acceptance.Support;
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
    private ObjectOnlyS3Proxy? _proxy;
    private AmazonS3Client? _admin;

    /// <summary>The proxy's base URL, which the store under test is pointed at.</summary>
    public string ProxyUrl => _proxy!.Url;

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
    public IReadOnlyList<string> RefusedFor(string bucket) => _proxy!.RefusedFor(bucket);

    /// <summary>The calls on <paramref name="bucket"/> the proxy forwarded.</summary>
    public IReadOnlyList<string> ForwardedFor(string bucket) => _proxy!.ForwardedFor(bucket);

    public async Task InitializeAsync()
    {
        await _rustFs.InitializeAsync();
        _admin = new AmazonS3Client(
            new BasicAWSCredentials(RustFsContainer.AccessKey, RustFsContainer.SecretKey),
            new AmazonS3Config { ServiceURL = _rustFs.Url, ForcePathStyle = true, AuthenticationRegion = "us-east-1" });

        // The default credential chain reads these first; no other test in the run relies on the chain.
        Environment.SetEnvironmentVariable("AWS_ACCESS_KEY_ID", RustFsContainer.AccessKey);
        Environment.SetEnvironmentVariable("AWS_SECRET_ACCESS_KEY", RustFsContainer.SecretKey);

        _proxy = await ObjectOnlyS3Proxy.StartAsync(_rustFs.Url);
    }

    public async Task DisposeAsync()
    {
        Environment.SetEnvironmentVariable("AWS_ACCESS_KEY_ID", null);
        Environment.SetEnvironmentVariable("AWS_SECRET_ACCESS_KEY", null);
        if (_proxy is not null)
            await _proxy.DisposeAsync();
        _admin?.Dispose();
        await _rustFs.DisposeAsync();
    }
}
