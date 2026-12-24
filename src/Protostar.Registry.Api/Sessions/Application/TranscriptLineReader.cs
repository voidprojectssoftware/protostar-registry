using System.Buffers;

namespace Protostar.Registry.Api.Sessions;

/// <summary>Reads stored chunks as the whole lines each one ends, joining a line across the chunks it was cut into (ADR 0024).</summary>
/// <remarks>
/// <para>
/// What every reader that parses, indexes or redacts stored chunks goes through: session history and MCP <c>get_session</c>,
/// the redacted download, reprocessing and search indexing. The raw download and compaction read bytes, not lines, and use
/// <see cref="StoredChunkReader"/> alone.
/// </para>
/// <para>
/// Read in offset order, it carries the unfinished line from one chunk to the next as it goes. Asked for a chunk that does not
/// follow the last one it read, it first reads the stored bytes the chunk's <see cref="TranscriptChunk.CarriedBytes"/> name from
/// the chunks before it, so it starts anywhere and gives the same lines. Memory is the <see cref="StoredChunkReader"/>'s one
/// decoded blob, plus a carried line held whole up to <see cref="LineAssembler.MaxWholeLineBytes"/> and slimmed past it, plus
/// the joined lines of one chunk: bounded by the chunk size, not by the longest line. One reader per pass; not thread-safe.
/// </para>
/// </remarks>
internal sealed class TranscriptLineReader
{
    private readonly StoredChunkReader _reader;
    private readonly LineAssembler _carried = new();
    private readonly ArrayBufferWriter<byte> _scratch = new();
    private (Guid TranscriptId, int Revision, long End)? _last;

    public TranscriptLineReader(StoredChunkReader reader) => _reader = reader;

    /// <summary>How many bytes of an unfinished line the last chunk read left over.</summary>
    public long UnfinishedBytes => _carried.Bytes;

    /// <summary>The whole lines that end in <paramref name="chunk"/>, one of <paramref name="revision"/>'s chunks in offset order.</summary>
    /// <remarks>The lines are the reader's own memory, valid until the next call; copy them to keep them.</remarks>
    public async Task<ChunkLines> ReadAsync(TranscriptChunk chunk, IReadOnlyList<TranscriptChunk> revision, CancellationToken cancellationToken)
    {
        if (_last != (chunk.TranscriptId, chunk.Revision, chunk.Offset))
        {
            _carried.Reset();
            await CarryAsync(_reader, revision, chunk.Offset - chunk.CarriedBytes, chunk.Offset, _carried, cancellationToken);
        }

        var content = await _reader.ReadAsync(chunk, cancellationToken);
        var lines = TranscriptLines.Advance(_carried, content, _scratch);
        _last = (chunk.TranscriptId, chunk.Revision, chunk.Offset + chunk.Length);
        return lines;
    }

    /// <summary>Writes the unfinished line the last chunk left over, as read, without a newline.</summary>
    public void WriteUnfinished(IBufferWriter<byte> destination) => _carried.WriteTo(destination);

    /// <summary>Reads the stored bytes from <paramref name="start"/> to <paramref name="end"/> of a revision into <paramref name="carried"/>.</summary>
    /// <param name="reader">Reads the chunks' bytes.</param>
    /// <param name="revision">The revision's chunks, in offset order; at least those that hold the range.</param>
    /// <param name="start">Where the unfinished line starts.</param>
    /// <param name="end">Where the chunk that continues it starts.</param>
    /// <param name="carried">Takes the line.</param>
    /// <param name="cancellationToken">Stops the reads.</param>
    /// <exception cref="InvalidDataException">The chunks do not hold the whole range.</exception>
    public static async Task CarryAsync(
        StoredChunkReader reader, IReadOnlyList<TranscriptChunk> revision, long start, long end, LineAssembler carried, CancellationToken cancellationToken)
    {
        var position = start;
        foreach (var chunk in revision)
        {
            if (position >= end)
                break;
            if (chunk.Offset + chunk.Length <= position)
                continue;
            if (chunk.Offset > position)
                break;

            var bytes = await reader.ReadAsync(chunk, cancellationToken);
            var from = (int)(position - chunk.Offset);
            var to = (int)(Math.Min(end, chunk.Offset + chunk.Length) - chunk.Offset);
            TranscriptLines.Carry(carried, bytes.Span[from..to]);
            position = chunk.Offset + to;
        }

        if (position < end)
            throw new InvalidDataException($"The stored chunks do not hold bytes {position} to {end} of the line they continue.");
    }
}
