using Protostar.Registry.Api.Sessions;
using Xunit;

namespace Protostar.Registry.Tests.Sessions.Domain.Policies;

/// <summary>Contract tests for <see cref="ChunkCompactionPolicy"/>: which chunks compaction stores together, and how a blob's size is shared.</summary>
public sealed class ChunkCompactionPolicyTests
{
    private const int MiB = 1024 * 1024;
    private static readonly DateTimeOffset Now = new(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid Machine = Guid.NewGuid();

    // A session whose chunks are appended with the given lengths, each in a blob of its own, with the given encoding.
    private static List<TranscriptChunk> Chunks(ChunkEncoding encoding, params int[] lengths) => Revision(NewSession(), 1, encoding, lengths);

    private static List<TranscriptChunk> Revision(Transcript t, int revision, ChunkEncoding encoding, params int[] lengths)
    {
        var chunks = new List<TranscriptChunk>();
        long offset = 0;
        foreach (var length in lengths)
        {
            var content = new byte[length];
            content[^1] = (byte)'\n';
            var chunk = t.Append(revision, offset, content, $"blob-{Guid.NewGuid():N}", encoding, length / 4, Machine, LineCountingParser.Instance, Now).Chunk!;
            chunks.Add(chunk);
            offset += length;
        }

        return chunks;
    }

    private static Transcript NewSession()
    {
        HarnessId.TryCreate("claude-code", out var harness);
        TranscriptKey.TryCreate(Guid.NewGuid().ToString(), out var key);
        return Transcript.Register(Guid.NewGuid(), harness, key, TranscriptKind.Session, null, Machine, "/home/me/.claude/projects/p/s.jsonl", null, Now);
    }

    private static IReadOnlyList<IReadOnlyList<TranscriptChunk>> Plan(IEnumerable<TranscriptChunk> chunks, bool recompressGzip = false) =>
        ChunkCompactionPolicy.Plan(chunks, recompressGzip);

    [Fact]
    public void A_run_of_small_chunks_becomes_one_group_in_offset_order()
    {
        var chunks = Chunks(ChunkEncoding.Zstd, 100, 200, 300);

        var group = Assert.Single(Plan(Enumerable.Reverse(chunks)));

        Assert.Equal(chunks, group);
    }

    [Fact]
    public void A_group_holds_at_most_the_chunk_bound_uncompressed()
    {
        var chunks = Chunks(ChunkEncoding.Zstd, 8 * MiB, 8 * MiB, 8 * MiB, 1000);

        var groups = Plan(chunks);

        Assert.Equal([2, 2], groups.Select(g => g.Count));
        Assert.All(groups, g => Assert.InRange(g.Sum(c => (long)c.Length), 1, ChunkCompactionPolicy.MaxBlobBytes));
    }

    [Fact]
    public void A_chunk_alone_in_its_group_is_left_as_it_is()
    {
        Assert.Empty(Plan(Chunks(ChunkEncoding.Zstd, 100)));
        Assert.Empty(Plan(Chunks(ChunkEncoding.Zstd, 12 * MiB, 12 * MiB)));
    }

    [Fact]
    public void Gzip_chunks_are_left_alone_unless_recompressing_and_split_the_runs_around_them()
    {
        var t = NewSession();
        var zstdBefore = Revision(t, 1, ChunkEncoding.Zstd, 100, 100);
        var gzip = Revision(t, 2, ChunkEncoding.Gzip, 100);
        var mixed = zstdBefore.Concat(gzip).ToList();

        Assert.Equal([zstdBefore], Plan(mixed).Select(g => g.ToList()));
        Assert.Equal([zstdBefore, gzip], Plan(mixed, recompressGzip: true).Select(g => g.ToList()));
    }

    [Fact]
    public void A_gzip_chunk_between_zstd_chunks_ends_the_run_before_it()
    {
        var t = NewSession();
        var chunks = new List<TranscriptChunk>();
        long offset = 0;
        foreach (var encoding in new[] { ChunkEncoding.Zstd, ChunkEncoding.Zstd, ChunkEncoding.Gzip, ChunkEncoding.Zstd })
        {
            var content = new byte[] { (byte)'{', (byte)'}', (byte)'\n' };
            chunks.Add(t.Append(1, offset, content, $"blob-{Guid.NewGuid():N}", encoding, 3, Machine, LineCountingParser.Instance, Now).Chunk!);
            offset += content.Length;
        }

        Assert.Equal([chunks[..2]], Plan(chunks).Select(g => g.ToList()));
        Assert.Equal([chunks], Plan(chunks, recompressGzip: true).Select(g => g.ToList()));
    }

    [Fact]
    public void Chunks_already_sharing_a_blob_stay_together()
    {
        var chunks = Chunks(ChunkEncoding.Zstd, 6 * MiB, 6 * MiB, 6 * MiB);
        chunks[1].StoreIn("shared", ChunkEncoding.Zstd, 0, 10);
        chunks[2].StoreIn("shared", ChunkEncoding.Zstd, 6 * MiB, 10);

        // The first chunk and the shared blob do not fit together, and the shared blob is never split.
        Assert.Empty(Plan(chunks));
    }

    [Fact]
    public void Revisions_are_planned_apart()
    {
        var t = NewSession();
        var first = Revision(t, 1, ChunkEncoding.Zstd, 100, 100);
        var second = Revision(t, 2, ChunkEncoding.Zstd, 100, 100);

        var groups = Plan(first.Concat(second)).Select(g => g.ToList()).ToList();

        Assert.Equal([first, second], groups);
    }

    [Fact]
    public void Planning_again_after_compacting_finds_nothing()
    {
        var chunks = Chunks(ChunkEncoding.Zstd, Enumerable.Repeat(3 * MiB, 7).Append(100).ToArray());
        foreach (var group in Plan(chunks))
        {
            var key = $"compacted-{Guid.NewGuid():N}";
            var at = 0;
            foreach (var chunk in group)
            {
                chunk.StoreIn(key, ChunkEncoding.Zstd, at, 1);
                at += chunk.Length;
            }
        }

        Assert.Empty(Plan(chunks));
    }

    [Theory]
    [InlineData(new[] { 100, 300 }, 40)]
    [InlineData(new[] { 1, 1, 1 }, 10)]
    [InlineData(new[] { 7 }, 3)]
    public void Shares_add_up_to_the_blob_in_proportion(int[] lengths, int stored)
    {
        var shares = ChunkCompactionPolicy.Shares(lengths, stored);

        Assert.Equal(stored, shares.Sum());
        Assert.All(shares, s => Assert.True(s >= 0));
        Assert.Equal(lengths.Length, shares.Length);
    }

    [Fact]
    public void Storing_a_chunk_elsewhere_keeps_what_it_holds()
    {
        var chunk = Chunks(ChunkEncoding.Gzip, 100)[0];
        var (id, offset, length, sha) = (chunk.Id, chunk.Offset, chunk.Length, chunk.Sha256);

        chunk.StoreIn("compacted", ChunkEncoding.Zstd, 4096, 17);

        Assert.Equal(("compacted", ChunkEncoding.Zstd, 4096, 17), (chunk.BlobKey, chunk.Encoding, chunk.BlobOffset, chunk.StoredBytes));
        Assert.Equal((id, offset, length, sha), (chunk.Id, chunk.Offset, chunk.Length, chunk.Sha256));
    }

    [Theory]
    [InlineData(32, 1024L, true)]
    [InlineData(31, 1024L, false)]
    [InlineData(2, 8L * 1024 * 1024, true)]
    [InlineData(2, 8L * 1024 * 1024 - 1, false)]
    [InlineData(1, 16L * 1024 * 1024, false)]
    [InlineData(0, 0L, false)]
    public void A_revision_is_due_at_32_loose_chunks_or_8_MiB_of_them_and_never_with_one(int chunks, long bytes, bool due) =>
        Assert.Equal(due, ChunkCompactionPolicy.IsDue(chunks, bytes));
}
