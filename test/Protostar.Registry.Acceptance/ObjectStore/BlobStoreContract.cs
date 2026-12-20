using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Protostar.Registry.Api.Infrastructure;
using Xunit;

namespace Protostar.Registry.Acceptance.ObjectStore;

/// <summary>What every object store adapter guarantees the registry (ADR 0013), run against each adapter through <see cref="TracedBlobStore"/>.</summary>
/// <remarks>
/// <para>
/// Each adapter gets a subclass that supplies a fresh, empty store per test (<see cref="S3BlobStoreContract"/>,
/// <see cref="FileSystemBlobStoreContract"/>). The store is built the way the host builds it, with
/// <see cref="ObjectStoreRegistration.AddObjectStore"/> over <c>ObjectStore:*</c> settings, so the suite also covers the wiring.
/// </para>
/// <para>
/// Plain xUnit tests rather than Gherkin: the claims are about a port the user never sees, and the scenarios in
/// <c>Features/</c> already push and read sessions through whichever adapter the host runs.
/// </para>
/// </remarks>
public abstract class BlobStoreContract : IDisposable
{
    private readonly ServiceProvider _services;

    protected BlobStoreContract(IReadOnlyDictionary<string, string?> settings)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddOptions<ObjectStoreOptions>().Bind(configuration.GetSection(ObjectStoreOptions.Section));
        services.AddObjectStore();
        _services = services.BuildServiceProvider();
        Store = _services.GetRequiredService<IBlobStore>();
    }

    /// <summary>A store nothing else has written to.</summary>
    protected IBlobStore Store { get; }

    public virtual void Dispose()
    {
        _services.Dispose();
        GC.SuppressFinalize(this);
    }

    [Fact]
    public void The_store_is_traced()
    {
        Assert.IsType<TracedBlobStore>(Store);
    }

    [Fact]
    public async Task A_put_blob_reads_back_and_a_second_put_replaces_it()
    {
        const string key = "transcripts/owner/transcript/r1/0000000000000000-a.jsonl.gz";

        await Store.PutAsync(key, Bytes("first"), CancellationToken.None);
        Assert.Equal("first", await ReadAsync(key));

        await Store.PutAsync(key, Bytes("second, longer than the first"), CancellationToken.None);
        Assert.Equal("second, longer than the first", await ReadAsync(key));

        var listed = await ListAllAsync("transcripts/");
        Assert.Equal([key], listed.Select(b => b.Key));
    }

    [Fact]
    public async Task An_empty_blob_is_a_blob()
    {
        await Store.PutAsync("empty/blob", ReadOnlyMemory<byte>.Empty, CancellationToken.None);

        Assert.Equal("", await ReadAsync("empty/blob"));
        Assert.Single(await ListAllAsync("empty/"));
    }

    [Fact]
    public async Task Keys_with_slashes_keep_their_whole_key_in_a_listing()
    {
        string[] keys = ["deep/a/b/c/d/e.bin", "deep/a/f.bin", "deep/g.bin"];
        foreach (var key in keys)
            await Store.PutAsync(key, Bytes(key), CancellationToken.None);

        foreach (var key in keys)
            Assert.Equal(key, await ReadAsync(key));
        Assert.Equal(keys.Order(StringComparer.Ordinal), (await ListAllAsync("deep/")).Select(b => b.Key));
        Assert.Equal(["deep/a/b/c/d/e.bin", "deep/a/f.bin"], (await ListAllAsync("deep/a/")).Select(b => b.Key));
    }

    [Fact]
    public async Task A_listing_is_in_key_order_across_pages_and_only_under_its_prefix()
    {
        // More than one 1,000-key page, spread over folders, plus keys whose order differs from a folder walk's
        // ("p/a-b" < "p/a.c" < "p/a/b" < "p/a0", since '-' < '.' < '/' < '0').
        var keys = Enumerable.Range(0, 1_005).Select(i => $"p/{i % 7}/{i:D5}.x")
            .Concat(["p/a-b", "p/a/b", "p/a.c", "p/a0", "p/z"])
            .ToList();
        await PutAllAsync(keys);
        await PutAllAsync(["o/before", "p0/after", "q"]);

        var pages = await ListPagesAsync("p/");

        Assert.True(pages.Count > 1, $"Expected more than one page, got {pages.Count}.");
        var listed = pages.SelectMany(p => p).Select(b => b.Key).ToList();
        Assert.Equal(keys.Order(StringComparer.Ordinal), listed);
    }

    [Fact]
    public async Task Puts_during_a_listing_neither_skip_nor_repeat_a_key_that_was_already_there()
    {
        var keys = Enumerable.Range(0, 1_200).Select(i => $"race/{i:D5}").ToList();
        await PutAllAsync(keys);

        var listed = new List<string>();
        string? continuation = null;
        do
        {
            var page = await Store.ListPageAsync("race/", continuation, CancellationToken.None);
            listed.AddRange(page.Blobs.Select(b => b.Key));
            continuation = page.ContinuationToken;
            if (continuation is not null)
            {
                // One key behind the listing's position and one ahead of it, as appends do while the sweep runs.
                await Store.PutAsync("race/00000-late", Bytes("behind"), CancellationToken.None);
                await Store.PutAsync("race/99999-late", Bytes("ahead"), CancellationToken.None);
            }
        }
        while (continuation is not null);

        Assert.Equal(listed.Distinct(StringComparer.Ordinal).Count(), listed.Count);
        Assert.Equal(listed.Order(StringComparer.Ordinal), listed);
        Assert.All(keys, key => Assert.Contains(key, listed));
    }

    [Fact]
    public async Task A_listing_of_an_empty_prefix_is_empty()
    {
        await Store.PutAsync("elsewhere/x", Bytes("x"), CancellationToken.None);

        var page = await Store.ListPageAsync("transcripts/", null, CancellationToken.None);

        Assert.Empty(page.Blobs);
        Assert.Null(page.ContinuationToken);
    }

    [Fact]
    public async Task A_listed_blob_says_when_it_was_written()
    {
        var before = DateTimeOffset.UtcNow;
        await Store.PutAsync("time/x", Bytes("x"), CancellationToken.None);

        var blob = Assert.Single(await ListAllAsync("time/"));

        // The store's clock, which the orphan sweep's grace allows to drift from the API's; a minute is plenty here.
        Assert.InRange(blob.LastModified, before.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(1));
    }

    [Fact]
    public async Task A_deleted_blob_is_gone_and_deleting_a_missing_key_succeeds()
    {
        await PutAllAsync(["gone/a/x", "gone/b"]);

        await Store.DeleteAsync("gone/a/x", CancellationToken.None);
        await Store.DeleteAsync("gone/a/x", CancellationToken.None);
        await Store.DeleteAsync("gone/never/written", CancellationToken.None);

        Assert.Equal(["gone/b"], (await ListAllAsync("gone/")).Select(b => b.Key));
        await Assert.ThrowsAnyAsync<Exception>(() => ReadAsync("gone/a/x"));
    }

    [Fact]
    public async Task A_blob_can_be_written_again_where_one_was_deleted()
    {
        await Store.PutAsync("again/a/x", Bytes("one"), CancellationToken.None);
        await Store.DeleteAsync("again/a/x", CancellationToken.None);
        await Store.PutAsync("again/a/x", Bytes("two"), CancellationToken.None);

        Assert.Equal("two", await ReadAsync("again/a/x"));
    }

    [Fact]
    public async Task Reading_a_missing_key_fails()
    {
        await Assert.ThrowsAnyAsync<Exception>(() => ReadAsync("missing/key"));
    }

    [Fact]
    public async Task The_marker_reads_back_and_is_no_blob()
    {
        Assert.Null(await Store.ReadMarkerAsync(CancellationToken.None));

        await Store.WriteMarkerAsync("first", CancellationToken.None);
        await Store.WriteMarkerAsync("second", CancellationToken.None);
        await Store.PutAsync("a/blob", Bytes("x"), CancellationToken.None);

        Assert.Equal("second", await Store.ReadMarkerAsync(CancellationToken.None));
        Assert.Equal(["a/blob"], (await ListAllAsync("")).Select(b => b.Key));
        Assert.Empty(await ListAllAsync(BlobStoreMarker.Name));
        await Assert.ThrowsAsync<ArgumentException>(() => Store.PutAsync(BlobStoreMarker.Name, Bytes("x"), CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => ReadAsync(BlobStoreMarker.Name));
        await Assert.ThrowsAsync<ArgumentException>(() => Store.DeleteAsync(BlobStoreMarker.Name, CancellationToken.None));
        Assert.Equal("second", await Store.ReadMarkerAsync(CancellationToken.None));
    }

    protected static ReadOnlyMemory<byte> Bytes(string text) => Encoding.UTF8.GetBytes(text);

    protected async Task<string> ReadAsync(string key)
    {
        using var destination = new MemoryStream();
        await Store.CopyToAsync(key, destination, CancellationToken.None);
        return Encoding.UTF8.GetString(destination.ToArray());
    }

    protected async Task<List<StoredBlob>> ListAllAsync(string prefix) => (await ListPagesAsync(prefix)).SelectMany(p => p).ToList();

    private async Task<List<IReadOnlyList<StoredBlob>>> ListPagesAsync(string prefix)
    {
        var pages = new List<IReadOnlyList<StoredBlob>>();
        await foreach (var page in Store.ListAsync(prefix, CancellationToken.None))
            pages.Add(page);
        return pages;
    }

    private Task PutAllAsync(IEnumerable<string> keys) =>
        Parallel.ForEachAsync(keys, new ParallelOptions { MaxDegreeOfParallelism = 16 },
            async (key, cancellationToken) => await Store.PutAsync(key, Bytes(key), cancellationToken));
}
