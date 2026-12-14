namespace Protostar.Registry.Api.Sessions;

/// <summary>The rule for which of a transcript's chunks compaction stores together, and how a shared blob's size is split among them.</summary>
/// <remarks>
/// <para>
/// A hook push sends each turn's new lines as a chunk of its own, often a few KiB, and a bulk push sends up to 8 MiB at a
/// time. zstd finds a transcript's repetition only within one blob, so the saving comes from storing runs of chunks
/// together (ADR 0014).
/// </para>
/// <para>
/// The unit is a blob, not a chunk: the chunks that already share a blob stay together, so a rewrite never leaves part of an
/// old blob referenced. Within one revision, in offset order, blobs are packed greedily into groups of at most
/// <see cref="MaxBlobBytes"/> uncompressed. A group of two or more blobs is rewritten as one. A group of one is left alone,
/// unless it is gzip and gzip is being recompressed; otherwise gzip blobs are never touched, and one between two runs ends
/// the run before it, since a group's chunks must be contiguous.
/// </para>
/// <para>
/// Every rewrite reduces the number of blobs or the number of gzip blobs, so planning again after compacting finds nothing
/// more to do, and a transcript that keeps growing is compacted again only for what arrived since.
/// </para>
/// </remarks>
public static class ChunkCompactionPolicy
{
    /// <summary>The most uncompressed bytes one compacted blob holds: the chunk bound, which every reader already allows for.</summary>
    public const int MaxBlobBytes = Transcript.MaxChunkBytes;

    /// <summary>Loose bytes in one revision that make a transcript due for compaction: half a compacted blob.</summary>
    public const long DueLooseBytes = 8 * 1024 * 1024;

    /// <summary>Loose chunks in one revision that make a transcript due for compaction.</summary>
    /// <remarks>A hook push per turn reaches this in a working session long before the bytes do.</remarks>
    public const int DueLooseChunks = 32;

    /// <summary>Whether a revision with <paramref name="looseChunks"/> loose zstd chunks of <paramref name="looseBytes"/> raw is worth compacting now.</summary>
    /// <remarks>
    /// A loose chunk is alone in its blob, as an append stores it. Checked after each append commits, so a long session is
    /// kept compact before it ends, and a client that never says a session ended is compacted all the same.
    /// </remarks>
    public static bool IsDue(int looseChunks, long looseBytes) =>
        looseChunks >= 2 && (looseChunks >= DueLooseChunks || looseBytes >= DueLooseBytes);

    /// <summary>The groups of <paramref name="chunks"/> to rewrite, each as one blob; each group's chunks in offset order.</summary>
    /// <param name="chunks">One transcript's chunks, of any revisions, in any order.</param>
    /// <param name="recompressGzip">Whether gzip blobs are rewritten too, alone or with their neighbours; false leaves them as they are.</param>
    public static IReadOnlyList<IReadOnlyList<TranscriptChunk>> Plan(IEnumerable<TranscriptChunk> chunks, bool recompressGzip)
    {
        var groups = new List<IReadOnlyList<TranscriptChunk>>();
        foreach (var revision in chunks.GroupBy(c => c.Revision))
        {
            var group = new List<List<TranscriptChunk>>();
            foreach (var blob in Blobs(revision.OrderBy(c => c.Offset)))
            {
                var movable = recompressGzip || blob[0].Encoding != ChunkEncoding.Gzip;
                if (!movable || group.Sum(Bytes) + Bytes(blob) > MaxBlobBytes)
                {
                    Close(group, groups, recompressGzip);
                    group = [];
                }

                if (movable)
                    group.Add(blob);
            }

            Close(group, groups, recompressGzip);
        }

        return groups;
    }

    /// <summary>Splits <paramref name="storedBytes"/>, one blob's compressed length, among chunks of <paramref name="lengths"/>, in proportion.</summary>
    /// <remarks>The shares add up to <paramref name="storedBytes"/> exactly: what rounding leaves over goes to the last chunk.</remarks>
    public static int[] Shares(IReadOnlyList<int> lengths, int storedBytes)
    {
        var total = lengths.Sum(l => (long)l);
        var shares = lengths.Select(l => total == 0 ? 0 : (int)(storedBytes * (long)l / total)).ToArray();
        if (shares.Length > 0)
            shares[^1] += storedBytes - shares.Sum();
        return shares;
    }

    // Consecutive chunks that share a blob.
    private static IEnumerable<List<TranscriptChunk>> Blobs(IEnumerable<TranscriptChunk> ordered)
    {
        List<TranscriptChunk>? blob = null;
        foreach (var chunk in ordered)
        {
            if (blob is not null && blob[0].BlobKey == chunk.BlobKey)
            {
                blob.Add(chunk);
                continue;
            }

            if (blob is not null)
                yield return blob;
            blob = [chunk];
        }

        if (blob is not null)
            yield return blob;
    }

    private static long Bytes(List<TranscriptChunk> blob) => blob.Sum(c => (long)c.Length);

    private static void Close(List<List<TranscriptChunk>> group, List<IReadOnlyList<TranscriptChunk>> groups, bool recompressGzip)
    {
        if (group.Count > 1 || (recompressGzip && group.Count == 1 && group[0][0].Encoding == ChunkEncoding.Gzip))
            groups.Add(group.SelectMany(b => b).ToList());
    }
}
