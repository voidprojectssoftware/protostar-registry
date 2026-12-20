using System.Runtime.CompilerServices;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Protostar.Registry.Api.Infrastructure;

/// <summary>Stores opaque byte blobs by key, outside the database.</summary>
/// <remarks>
/// Transcript content is far too large for database rows (a developer's history easily runs to tens of
/// gigabytes), so it lives in an object store and the database keeps only keys and bookkeeping.
/// </remarks>
public interface IBlobStore
{
    /// <summary>Stores <paramref name="content"/> at <paramref name="key"/>, replacing anything already there.</summary>
    Task PutAsync(string key, ReadOnlyMemory<byte> content, CancellationToken cancellationToken);

    /// <summary>Copies the blob at <paramref name="key"/> into <paramref name="destination"/>.</summary>
    Task CopyToAsync(string key, Stream destination, CancellationToken cancellationToken);

    /// <summary>Lists one page of the blobs whose keys start with <paramref name="prefix"/>, in key order: one request to the store.</summary>
    /// <remarks>
    /// Pages are bounded by the store (at most 1,000 keys for S3). Callers use <see cref="BlobStoreListing.ListAsync"/>, which
    /// asks for page after page; each page is its own call, so <see cref="TracedBlobStore"/> makes it its own span.
    /// </remarks>
    /// <param name="prefix">The key prefix.</param>
    /// <param name="continuationToken">The previous page's <see cref="BlobPage.ContinuationToken"/>, or <c>null</c> for the first page.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    Task<BlobPage> ListPageAsync(string prefix, string? continuationToken, CancellationToken cancellationToken);

    /// <summary>Deletes the blob at <paramref name="key"/>. Deleting a blob that is already gone succeeds.</summary>
    Task DeleteAsync(string key, CancellationToken cancellationToken);

    /// <summary>The content of the store's marker, which says which database the store belongs to, or <c>null</c> when it has none.</summary>
    /// <remarks>
    /// The marker is not a blob: no listing returns it, and no key names it, so nothing that sweeps, compacts or serves blobs can
    /// reach it. Only <see cref="ObjectStoreOwnership"/> uses it. One small read.
    /// </remarks>
    /// <exception cref="BlobStoreUnavailableException">The store did not answer, or said it cannot serve now; it may in a moment.</exception>
    Task<string?> ReadMarkerAsync(CancellationToken cancellationToken);

    /// <summary>Writes the store's marker, replacing any it had.</summary>
    Task WriteMarkerAsync(string content, CancellationToken cancellationToken);
}

/// <summary>The object store did not answer, or said it cannot serve now, as one that is still starting does.</summary>
public sealed class BlobStoreUnavailableException(Exception innerException) : Exception("The object store is not available.", innerException);

/// <summary>The store's marker (<see cref="IBlobStore.ReadMarkerAsync"/>).</summary>
public static class BlobStoreMarker
{
    /// <summary>The marker's name at the root of the folder or bucket. It starts with <c>.</c>, which no blob key's segment does.</summary>
    public const string Name = ".protostar-store-id";
}

/// <summary>A blob as the store lists it.</summary>
/// <param name="Key">The blob's key.</param>
/// <param name="LastModified">When the store says the blob was written, by the store's clock.</param>
public sealed record StoredBlob(string Key, DateTimeOffset LastModified);

/// <summary>One page of a listing.</summary>
/// <param name="Blobs">The page's blobs, in key order; may be empty.</param>
/// <param name="ContinuationToken">What to pass for the next page, or <c>null</c> when this was the last.</param>
public sealed record BlobPage(IReadOnlyList<StoredBlob> Blobs, string? ContinuationToken);

/// <summary>Lists a whole prefix through <see cref="IBlobStore.ListPageAsync"/>.</summary>
public static class BlobStoreListing
{
    /// <summary>Lists the blobs whose keys start with <paramref name="prefix"/>, one page at a time, in key order.</summary>
    /// <remarks>Each page is one <see cref="IBlobStore.ListPageAsync"/> call, so a caller never holds the whole listing. Empty pages are skipped.</remarks>
    public static async IAsyncEnumerable<IReadOnlyList<StoredBlob>> ListAsync(
        this IBlobStore store, string prefix, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        string? continuation = null;
        do
        {
            var page = await store.ListPageAsync(prefix, continuation, cancellationToken);
            if (page.Blobs.Count > 0)
                yield return page.Blobs;
            continuation = page.ContinuationToken;
        }
        while (continuation is not null);
    }
}

/// <summary>Registers the object store: the adapter <see cref="ObjectStoreOptions.Provider"/> names, behind <see cref="TracedBlobStore"/>.</summary>
public static class ObjectStoreRegistration
{
    /// <summary>Registers <see cref="IBlobStore"/> as <see cref="TracedBlobStore"/> over <see cref="S3BlobStore"/> or <see cref="FileSystemBlobStore"/> (ADR 0013).</summary>
    /// <remarks>
    /// Neither adapter is an <see cref="IBlobStore"/> service of its own, so nothing can resolve the store without its spans;
    /// <c>TelemetryArchitectureTests</c> refuses any other code that reaches an adapter or the AWS SDK. Only the configured
    /// adapter is ever built, so a filesystem registry needs no S3 credentials.
    /// </remarks>
    public static IServiceCollection AddObjectStore(this IServiceCollection services)
    {
        services.AddSingleton<S3BlobStore>();
        services.AddSingleton<FileSystemBlobStore>();
        services.AddSingleton<IBlobStore>(provider =>
        {
            var options = provider.GetRequiredService<IOptions<ObjectStoreOptions>>();
            IBlobStore adapter = ObjectStoreProviders.Normalize(options.Value.Provider) switch
            {
                ObjectStoreProviders.S3 => provider.GetRequiredService<S3BlobStore>(),
                ObjectStoreProviders.FileSystem => provider.GetRequiredService<FileSystemBlobStore>(),
                _ => throw new InvalidOperationException(ObjectStoreProviders.UnknownMessage),
            };
            return new TracedBlobStore(adapter, options);
        });
        return services;
    }
}

/// <summary>The values of <see cref="ObjectStoreOptions.Provider"/>.</summary>
public static class ObjectStoreProviders
{
    /// <summary>Any S3-compatible store, through <see cref="S3BlobStore"/>. The default.</summary>
    public const string S3 = "s3";

    /// <summary>A folder on the API host, through <see cref="FileSystemBlobStore"/>.</summary>
    public const string FileSystem = "filesystem";

    /// <summary>The refusal for a provider that is neither.</summary>
    public const string UnknownMessage = "ObjectStore:Provider must be 's3' or 'filesystem'.";

    /// <summary>The provider in lower case, with empty meaning <see cref="S3"/>; any other value comes back as given.</summary>
    public static string Normalize(string? provider) =>
        string.IsNullOrWhiteSpace(provider) ? S3 : provider.Trim().ToLowerInvariant();
}

/// <summary>Which object store holds blobs, and where it is (configuration section <c>ObjectStore</c>).</summary>
/// <remarks>
/// <see cref="Provider"/> picks the adapter. <see cref="ServiceUrl"/>, <see cref="Region"/>, <see cref="AccessKey"/>,
/// <see cref="SecretKey"/>, <see cref="Bucket"/>, <see cref="ForcePathStyle"/> and <see cref="CreateBucket"/> are for <c>s3</c>; <see cref="Root"/> is for <c>filesystem</c>. The orphan
/// sweep settings apply to both.
/// </remarks>
public sealed class ObjectStoreOptions
{
    public const string Section = "ObjectStore";

    /// <summary>The adapter: <c>s3</c> (default) for any S3-compatible store, or <c>filesystem</c> for a folder. Case does not matter.</summary>
    public string Provider { get; set; } = ObjectStoreProviders.S3;

    /// <summary>The folder blobs are stored in, for the <c>filesystem</c> provider. Created at the first start if missing.</summary>
    /// <remarks>It holds a hidden marker naming the database it belongs to; the registry refuses to start on a folder whose marker is missing or another database's (<see cref="ObjectStoreOwnership"/>).</remarks>
    public string? Root { get; set; }

    /// <summary>The store's base URL, for example <c>http://localhost:9000</c>. Empty means AWS itself, chosen by <see cref="Region"/>.</summary>
    public string? ServiceUrl { get; set; }

    public string Region { get; set; } = "us-east-1";

    /// <summary>The access key id for the <c>s3</c> provider. Empty means the AWS SDK's default credential chain.</summary>
    /// <remarks>
    /// Set it with <see cref="SecretKey"/> for a store with static keys (RustFS and friends). Leave both empty to take
    /// credentials from the environment the way any AWS SDK does: an execution or instance role, <c>AWS_*</c> variables,
    /// or a profile. Setting one without the other is refused at startup (<see cref="S3CredentialsAreWhole"/>).
    /// </remarks>
    public string? AccessKey { get; set; }

    /// <summary>The secret access key that goes with <see cref="AccessKey"/>. Empty means the AWS SDK's default credential chain.</summary>
    public string? SecretKey { get; set; }

    /// <summary>The bucket transcript content is stored in, for the <c>s3</c> provider. Created on first use if missing and <see cref="CreateBucket"/> is true.</summary>
    /// <remarks>It holds a marker naming the database it belongs to; the registry refuses to start on a bucket that is not its database's (<see cref="ObjectStoreOwnership"/>).</remarks>
    public string Bucket { get; set; } = "protostar-registry";

    /// <summary>Whether the <c>s3</c> provider addresses the bucket in the path (<c>host/bucket/key</c>) rather than the host name. Default true.</summary>
    /// <remarks>
    /// Path style is what RustFS, MinIO, Garage and other self-hosted stores expect. On AWS S3 set it to false:
    /// virtual-hosted style is AWS's default and the one it keeps supporting.
    /// </remarks>
    public bool ForcePathStyle { get; set; } = true;

    /// <summary>Whether the <c>s3</c> provider creates <see cref="Bucket"/> on first use. Default true.</summary>
    /// <remarks>
    /// When false the store calls only object operations (put, get, list and delete objects) and never a bucket-level
    /// one, so it runs under a least-privilege role on a bucket something else owns, such as Terraform. The bucket
    /// must then exist before the registry starts.
    /// </remarks>
    public bool CreateBucket { get; set; } = true;

    /// <summary>The refusal for an <c>s3</c> provider with only one of <see cref="AccessKey"/> and <see cref="SecretKey"/>.</summary>
    public const string HalfCredentialsMessage =
        "ObjectStore:AccessKey and ObjectStore:SecretKey go together: set both for static keys, or neither for the AWS SDK's default credential chain.";

    /// <summary>Whether the <c>s3</c> credentials are both set or both empty, which is all the startup check asks of them.</summary>
    public static bool S3CredentialsAreWhole(ObjectStoreOptions options) =>
        string.IsNullOrWhiteSpace(options.AccessKey) == string.IsNullOrWhiteSpace(options.SecretKey);

    /// <summary>Whether static keys are configured, as opposed to the AWS SDK's default credential chain.</summary>
    public bool HasStaticKeys => !string.IsNullOrWhiteSpace(AccessKey) && !string.IsNullOrWhiteSpace(SecretKey);

    /// <summary>Whether this instance sweeps orphaned transcript chunk blobs in the background. Default true.</summary>
    /// <remarks>
    /// The sweep treats every blob that this instance's database does not reference as unreferenced, so it is
    /// only correct when the store belongs to that one database. The registry refuses any other store whether this is on
    /// or not (<see cref="ObjectStoreOwnership"/>).
    /// </remarks>
    public bool OrphanSweepEnabled { get; set; } = true;

    /// <summary>How often each API instance sweeps orphaned transcript chunk blobs. Default six hours.</summary>
    /// <remarks>
    /// A pass lists the whole <c>transcripts/</c> prefix (one store request and one database query per
    /// 1,000 blobs), while orphans only come from genuine append races and cost a few MiB each, so sweeping
    /// rarely loses nothing. With the 24-hour grace an orphan lives at most about 30 hours.
    /// </remarks>
    public TimeSpan OrphanSweepInterval { get; set; } = TimeSpan.FromHours(6);

    /// <summary>How old an unreferenced chunk blob must be, by the store's clock, before the sweep deletes it. Default 24 hours.</summary>
    /// <remarks>
    /// A chunk's blob is written before its database row commits, so a young unreferenced blob may belong to
    /// an append still in progress. This period must exceed the longest such append plus the worst clock skew
    /// between the API hosts and the store. See <c>OrphanChunkBlobPolicy</c>.
    /// <para>
    /// An append stores its blob only after it has received the whole request body, so a slow client link does
    /// not stretch this window: it spans the API's upload of at most 16 MiB to the store and one database
    /// commit. Even over a 64 kbit/s link that upload takes about 35 minutes. A day covers that many times
    /// over, plus hours of clock skew, and keeping a rare orphan for a day costs nothing that matters.
    /// </para>
    /// </remarks>
    public TimeSpan OrphanSweepGrace { get; set; } = TimeSpan.FromHours(24);
}

/// <summary><see cref="IBlobStore"/> over any S3-compatible object store (AWS S3, Cloudflare R2, RustFS, Garage, SeaweedFS).</summary>
/// <remarks>
/// Sends checksums only when the operation requires them, which is what S3-compatible servers other than AWS expect.
/// Path-style addressing, static keys and creating the bucket on first use are the defaults, for self-hosted stores;
/// with <see cref="ObjectStoreOptions.ForcePathStyle"/> and <see cref="ObjectStoreOptions.CreateBucket"/> off and no keys
/// it runs on AWS under a role that may only read and write objects (ADR 0015).
/// The <c>s3</c> provider and the default (ADR 0013). Only <see cref="TracedBlobStore"/> calls it (<see cref="ObjectStoreRegistration.AddObjectStore"/>), so every call is a span.
/// </remarks>
public sealed class S3BlobStore : IBlobStore, IDisposable
{
    private readonly AmazonS3Client _s3;
    private readonly string _bucket;
    private readonly SemaphoreSlim _bucketGate = new(1, 1);
    private bool _bucketReady;
    private readonly bool _createsBucket;

    public S3BlobStore(IOptions<ObjectStoreOptions> options)
    {
        var o = options.Value;
        var config = new AmazonS3Config
        {
            ForcePathStyle = o.ForcePathStyle,
            AuthenticationRegion = o.Region,
            RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED,
            ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED,
        };
        if (!string.IsNullOrWhiteSpace(o.ServiceUrl))
            config.ServiceURL = o.ServiceUrl;
        else
            config.RegionEndpoint = Amazon.RegionEndpoint.GetBySystemName(o.Region);

        // No keys: the SDK's default credential chain (a Lambda or instance role, AWS_* variables, a profile).
        _s3 = o.HasStaticKeys
            ? new AmazonS3Client(new BasicAWSCredentials(o.AccessKey, o.SecretKey), config)
            : new AmazonS3Client(config);
        _bucket = o.Bucket;
        _createsBucket = o.CreateBucket;
        _bucketReady = !o.CreateBucket;
    }

    /// <inheritdoc />
    public Task PutAsync(string key, ReadOnlyMemory<byte> content, CancellationToken cancellationToken) =>
        PutObjectAsync(BlobKey(key), content, "application/gzip", cancellationToken);

    private async Task PutObjectAsync(string key, ReadOnlyMemory<byte> content, string contentType, CancellationToken cancellationToken)
    {
        await EnsureBucketAsync(cancellationToken);
        using var stream = new MemoryStream(content.ToArray(), writable: false);
        await _s3.PutObjectAsync(new PutObjectRequest
        {
            BucketName = _bucket,
            Key = key,
            InputStream = stream,
            ContentType = contentType,
            AutoCloseStream = false,
        }, cancellationToken);
    }

    /// <inheritdoc />
    public async Task CopyToAsync(string key, Stream destination, CancellationToken cancellationToken)
    {
        using var response = await _s3.GetObjectAsync(_bucket, BlobKey(key), cancellationToken);
        await response.ResponseStream.CopyToAsync(destination, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<BlobPage> ListPageAsync(string prefix, string? continuationToken, CancellationToken cancellationToken)
    {
        await EnsureBucketAsync(cancellationToken);
        var response = await _s3.ListObjectsV2Async(
            new ListObjectsV2Request { BucketName = _bucket, Prefix = prefix, ContinuationToken = continuationToken }, cancellationToken);

        // The SDK leaves S3Objects null, not empty, when a page has no keys.
        var blobs = (response.S3Objects ?? [])
            .Where(o => o.Key != BlobStoreMarker.Name)
            .Select(o => new StoredBlob(o.Key, new DateTimeOffset(o.LastModified!.Value.ToUniversalTime(), TimeSpan.Zero)))
            .ToList();
        return new BlobPage(blobs, response.IsTruncated == true ? response.NextContinuationToken : null);
    }

    /// <inheritdoc />
    public async Task DeleteAsync(string key, CancellationToken cancellationToken)
    {
        // S3 answers a delete of a missing key with success, which is what makes concurrent sweeps safe to repeat.
        await _s3.DeleteObjectAsync(_bucket, BlobKey(key), cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>It makes no bucket: one that is missing and may be created later has no marker. A missing bucket that must exist fails.</remarks>
    public async Task<string?> ReadMarkerAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var response = await _s3.GetObjectAsync(_bucket, BlobStoreMarker.Name, cancellationToken);
            using var reader = new StreamReader(response.ResponseStream);
            return await reader.ReadToEndAsync(cancellationToken);
        }
        catch (AmazonS3Exception ex) when (ex.ErrorCode == "NoSuchKey" || (ex.ErrorCode == "NoSuchBucket" && _createsBucket))
        {
            return null;
        }
        catch (Exception ex) when (ex is HttpRequestException or AmazonServiceException { StatusCode: 0 or >= System.Net.HttpStatusCode.InternalServerError })
        {
            throw new BlobStoreUnavailableException(ex);
        }
    }

    /// <inheritdoc />
    public Task WriteMarkerAsync(string content, CancellationToken cancellationToken) =>
        PutObjectAsync(BlobStoreMarker.Name, System.Text.Encoding.ASCII.GetBytes(content), "text/plain", cancellationToken);

    /// <summary>The key, after refusing the one the marker has.</summary>
    private static string BlobKey(string key) =>
        key == BlobStoreMarker.Name ? throw new ArgumentException("A blob key cannot be the store marker's.", nameof(key)) : key;

    public void Dispose()
    {
        _s3.Dispose();
        _bucketGate.Dispose();
    }

    /// <summary>Creates the bucket once per instance if it is missing; does nothing when <see cref="ObjectStoreOptions.CreateBucket"/> is false.</summary>
    private async Task EnsureBucketAsync(CancellationToken cancellationToken)
    {
        if (_bucketReady)
            return;

        await _bucketGate.WaitAsync(cancellationToken);
        try
        {
            if (!_bucketReady)
            {
                try
                {
                    await _s3.PutBucketAsync(new PutBucketRequest { BucketName = _bucket }, cancellationToken);
                }
                catch (AmazonS3Exception ex) when (ex.ErrorCode is "BucketAlreadyOwnedByYou" or "BucketAlreadyExists")
                {
                    // Already there.
                }

                _bucketReady = true;
            }
        }
        finally
        {
            _bucketGate.Release();
        }
    }
}
