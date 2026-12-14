using System.Diagnostics;
using Microsoft.Extensions.Options;

namespace Protostar.Registry.Api.Infrastructure;

/// <summary>The object store with a Client span around every call: <c>S3.PutObject</c>, <c>S3.GetObject</c>, <c>S3.ListObjectsV2</c>, <c>S3.DeleteObject</c> (ADR 0011).</summary>
/// <remarks>
/// <para>
/// The AWS SDK's own telemetry provider is a no-op, so without this a store call shows only as the SDK's bare HttpClient
/// spans, if at all. Each span carries the S3 conventions (<c>rpc.system.name=aws-api</c>, <c>rpc.method</c>,
/// <c>aws.s3.bucket</c>, <c>aws.s3.key</c>) and <c>protostar.bytes</c> or <c>protostar.item.count</c>; a failure goes through
/// <see cref="ProtostarTelemetry.RecordFailure"/>, so the span is Error and the AWS SDK's message is not recorded. The SDK's
/// HTTP requests, retries included, show as HttpClient spans under it.
/// </para>
/// <para>
/// <b>Keys are recorded because they are made of ids</b> (<c>transcripts/{owner}/{transcript}/r{revision}/{offset}-{guid}.jsonl.gz</c>).
/// If a key ever includes a name a user supplied (a file name, a project name), it stops being safe to record: drop
/// <c>aws.s3.key</c> here, or record only the key's id-only prefix.
/// </para>
/// <para>
/// Registered by <see cref="ObjectStoreRegistration.AddObjectStore"/> around <see cref="S3BlobStore"/>, which is never an
/// <see cref="IBlobStore"/> service itself; <c>TelemetryArchitectureTests</c> refuses any other code that reaches
/// <see cref="S3BlobStore"/> or the AWS SDK.
/// </para>
/// </remarks>
public sealed class TracedBlobStore : IBlobStore
{
    private readonly IBlobStore _inner;
    private readonly string _bucket;

    public TracedBlobStore(IBlobStore inner, IOptions<ObjectStoreOptions> options)
    {
        ArgumentNullException.ThrowIfNull(inner);
        _inner = inner;
        _bucket = options.Value.Bucket;
    }

    /// <inheritdoc />
    public async Task PutAsync(string key, ReadOnlyMemory<byte> content, CancellationToken cancellationToken)
    {
        using var activity = Start("S3.PutObject", "PutObject", key);
        activity.Bytes(content.Length);
        try
        {
            await _inner.PutAsync(key, content, cancellationToken);
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    /// <inheritdoc />
    public async Task CopyToAsync(string key, Stream destination, CancellationToken cancellationToken)
    {
        using var activity = Start("S3.GetObject", "GetObject", key);
        var start = destination.CanSeek ? destination.Position : -1;
        try
        {
            await _inner.CopyToAsync(key, destination, cancellationToken);
            if (start >= 0)
                activity.Bytes(destination.Position - start);
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    /// <inheritdoc />
    public async Task<BlobPage> ListPageAsync(string prefix, string? continuationToken, CancellationToken cancellationToken)
    {
        using var activity = Start("S3.ListObjectsV2", "ListObjectsV2", key: null);
        try
        {
            var page = await _inner.ListPageAsync(prefix, continuationToken, cancellationToken);
            activity.Items(page.Blobs.Count);
            return page;
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    /// <inheritdoc />
    public async Task DeleteAsync(string key, CancellationToken cancellationToken)
    {
        using var activity = Start("S3.DeleteObject", "DeleteObject", key);
        try
        {
            await _inner.DeleteAsync(key, cancellationToken);
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    // The span name is a constant per operation, never built from the key.
    private Activity? Start(string name, string operation, string? key)
    {
        var activity = ProtostarTelemetry.Source.StartActivity(name, ActivityKind.Client);
        if (activity is null)
            return null;
        activity.SetTag(ProtostarAttributes.RpcSystemName, "aws-api");
        activity.SetTag(ProtostarAttributes.RpcMethod, operation);
        activity.SetTag(ProtostarAttributes.AwsS3Bucket, _bucket);
        if (key is not null)
            activity.SetTag(ProtostarAttributes.AwsS3Key, key);
        return activity;
    }
}
