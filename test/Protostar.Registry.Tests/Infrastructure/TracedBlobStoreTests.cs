using System.Diagnostics;
using Microsoft.Extensions.Options;
using Protostar.Registry.Api.Infrastructure;

namespace Protostar.Registry.Tests.Infrastructure;

/// <summary>Every object store call is a Client span with the S3 conventions, and a failed call is an Error span (ADR 0011, registry#171).</summary>
[Collection(nameof(ProcessWideTelemetry))]
public sealed class TracedBlobStoreTests : IDisposable
{
    private const string Key = "transcripts/0b6f/r1/0000000000000000-1.jsonl.gz";
    private readonly ActivityListener _listener;
    private readonly List<Activity> _stopped = [];
    private readonly FakeStore _inner = new();
    private readonly TracedBlobStore _store;

    public TracedBlobStoreTests()
    {
        _listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == ProtostarTelemetry.SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity => { lock (_stopped) _stopped.Add(activity); },
        };
        ActivitySource.AddActivityListener(_listener);
        _store = new TracedBlobStore(_inner, Options.Create(new ObjectStoreOptions { Bucket = "the-bucket" }));
    }

    public void Dispose() => _listener.Dispose();

    [Fact]
    public async Task A_put_is_a_client_span_with_the_bucket_key_and_size()
    {
        using var parent = ProtostarTelemetry.StartService<TranscriptServiceStandIn>("AppendAsync");

        await _store.PutAsync(Key, new byte[42], CancellationToken.None);

        var span = Single("S3.PutObject");
        Assert.Equal(ActivityKind.Client, span.Kind);
        Assert.Equal(parent!.SpanId, span.ParentSpanId);
        Assert.Equal("aws-api", span.GetTagItem(ProtostarAttributes.RpcSystemName));
        Assert.Equal("PutObject", span.GetTagItem(ProtostarAttributes.RpcMethod));
        Assert.Equal("the-bucket", span.GetTagItem(ProtostarAttributes.AwsS3Bucket));
        Assert.Equal(Key, span.GetTagItem(ProtostarAttributes.AwsS3Key));
        Assert.Equal(42L, span.GetTagItem(ProtostarAttributes.Bytes));
        Assert.Equal(ActivityStatusCode.Unset, span.Status);
    }

    [Fact]
    public async Task A_read_records_the_bytes_it_copied()
    {
        using var destination = new MemoryStream();

        await _store.CopyToAsync(Key, destination, CancellationToken.None);

        var span = Single("S3.GetObject");
        Assert.Equal("GetObject", span.GetTagItem(ProtostarAttributes.RpcMethod));
        Assert.Equal((long)FakeStore.Content.Length, span.GetTagItem(ProtostarAttributes.Bytes));
    }

    [Fact]
    public async Task A_listing_is_one_span_per_page_request()
    {
        var pages = 0;
        await foreach (var page in _store.ListAsync("transcripts/", CancellationToken.None))
            pages++;

        Assert.Equal(2, pages);
        var spans = _stopped.Where(a => a.DisplayName == "S3.ListObjectsV2").ToList();
        Assert.Equal(3, spans.Count);
        Assert.Equal([2, 0, 1], spans.Select(s => (int)s.GetTagItem(ProtostarAttributes.ItemCount)!));
        Assert.All(spans, s => Assert.Null(s.GetTagItem(ProtostarAttributes.AwsS3Key)));
    }

    [Fact]
    public async Task A_failed_call_is_an_Error_span_without_the_library_message()
    {
        _inner.Fail = true;

        await Assert.ThrowsAsync<IOException>(() => _store.DeleteAsync(Key, CancellationToken.None));

        var span = Single("S3.DeleteObject");
        Assert.Equal(ActivityStatusCode.Error, span.Status);
        Assert.Equal(typeof(IOException).FullName, span.GetTagItem(ProtostarAttributes.ErrorType));
        var exception = Assert.Single(span.Events, e => e.Name == "exception");
        Assert.DoesNotContain(exception.Tags, t => t.Value is string text && text.Contains("canary-store-message", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_filesystem_provider_makes_internal_spans_with_the_key_and_no_S3_conventions()
    {
        var store = new TracedBlobStore(_inner, Options.Create(new ObjectStoreOptions { Provider = "FileSystem", Root = "/srv/blobs" }));

        await store.PutAsync(Key, new byte[42], CancellationToken.None);
        await store.CopyToAsync(Key, new MemoryStream(), CancellationToken.None);
        await store.ListPageAsync("transcripts/", null, CancellationToken.None);
        await store.DeleteAsync(Key, CancellationToken.None);

        var put = Single("FileSystem.Put");
        Assert.Equal(ActivityKind.Internal, put.Kind);
        Assert.Equal(Key, put.GetTagItem(ProtostarAttributes.BlobKey));
        Assert.Equal(42L, put.GetTagItem(ProtostarAttributes.Bytes));
        Assert.Equal((long)FakeStore.Content.Length, Single("FileSystem.CopyTo").GetTagItem(ProtostarAttributes.Bytes));
        Assert.Equal(2, Single("FileSystem.ListPage").GetTagItem(ProtostarAttributes.ItemCount));
        Assert.Equal(Key, Single("FileSystem.Delete").GetTagItem(ProtostarAttributes.BlobKey));
        lock (_stopped)
        {
            Assert.DoesNotContain(_stopped, a => a.DisplayName.StartsWith("S3.", StringComparison.Ordinal));
            Assert.All(_stopped, a => Assert.DoesNotContain(a.Tags, t => t.Key.StartsWith("aws.", StringComparison.Ordinal) ||
                t.Key.StartsWith("rpc.", StringComparison.Ordinal) || t.Value?.Contains("/srv/blobs", StringComparison.Ordinal) == true));
        }
    }

    private Activity Single(string name)
    {
        lock (_stopped)
            return Assert.Single(_stopped, a => a.DisplayName == name);
    }

    private sealed class TranscriptServiceStandIn;

    private sealed class FakeStore : IBlobStore
    {
        public static readonly byte[] Content = [1, 2, 3, 4, 5];

        public bool Fail { get; set; }

        public Task PutAsync(string key, ReadOnlyMemory<byte> content, CancellationToken cancellationToken) => Done();

        public async Task CopyToAsync(string key, Stream destination, CancellationToken cancellationToken)
        {
            await Done();
            await destination.WriteAsync(Content, cancellationToken);
        }

        // Three requests: two keys, an empty truncated page, then one key.
        public async Task<BlobPage> ListPageAsync(string prefix, string? continuationToken, CancellationToken cancellationToken)
        {
            await Done();
            var now = DateTimeOffset.UtcNow;
            return continuationToken switch
            {
                null => new BlobPage([new StoredBlob("a", now), new StoredBlob("b", now)], "1"),
                "1" => new BlobPage([], "2"),
                _ => new BlobPage([new StoredBlob("c", now)], null),
            };
        }

        public Task DeleteAsync(string key, CancellationToken cancellationToken) => Done();

        public async Task<string?> ReadMarkerAsync(CancellationToken cancellationToken)
        {
            await Done();
            return null;
        }

        public Task WriteMarkerAsync(string content, CancellationToken cancellationToken) => Done();

        private Task Done() => Fail ? Task.FromException(new IOException("canary-store-message")) : Task.CompletedTask;
    }
}
