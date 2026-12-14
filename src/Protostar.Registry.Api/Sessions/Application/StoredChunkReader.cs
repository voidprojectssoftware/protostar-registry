using Microsoft.EntityFrameworkCore;
using Protostar.Registry.Api.Infrastructure;

namespace Protostar.Registry.Api.Sessions;

/// <summary>Reads chunks' uncompressed bytes back from the object store, whatever encoding and blob they are stored in.</summary>
/// <remarks>
/// <para>
/// What every reader of stored chunks goes through: downloads, session history, reprocessing and search indexing, and
/// compaction itself. It decodes by the chunk's <see cref="TranscriptChunk.Encoding"/> (<see cref="ChunkCodec"/>) and takes
/// the chunk's range of its blob, so a chunk reads the same alone or compacted with others.
/// </para>
/// <para>
/// A reader holds chunk rows it loaded before it reads their blobs, and compaction may move a chunk to a new blob and delete
/// the old one in between. So when a blob cannot be read, the reader reads the chunk's row again: if the chunk has moved, it
/// reads it from where it is now, once; otherwise the failure stands.
/// </para>
/// <para>
/// It keeps the last blob it decoded, so chunks read in offset order fetch and decode a compacted blob once, not once per
/// chunk. Memory is one decoded blob, at most <see cref="Transcript.MaxChunkBytes"/>, as it was when every chunk had a blob
/// of its own. Use one reader per pass over a transcript; it is not thread-safe.
/// </para>
/// </remarks>
internal sealed class StoredChunkReader
{
    private readonly IBlobStore _blobs;
    private readonly RegistryDbContext _db;
    private readonly MemoryStream _blob = new();
    private string? _blobKey;

    public StoredChunkReader(IBlobStore blobs, RegistryDbContext db)
    {
        _blobs = blobs;
        _db = db;
    }

    /// <summary>The uncompressed bytes of <paramref name="chunk"/>.</summary>
    /// <remarks>The memory is the reader's own and is valid until the next call; copy it to keep it.</remarks>
    /// <exception cref="InvalidDataException">The blob does not decode, or is too short to hold the chunk.</exception>
    public async Task<ReadOnlyMemory<byte>> ReadAsync(TranscriptChunk chunk, CancellationToken cancellationToken)
    {
        try
        {
            return await ReadFromAsync(chunk, cancellationToken);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // Compaction may have moved the chunk since its row was read, and deleted the blob it was in.
            var current = await _db.TranscriptChunks.AsNoTracking().FirstOrDefaultAsync(c => c.Id == chunk.Id, cancellationToken);
            if (current is null || current.BlobKey == chunk.BlobKey)
                throw;
            return await ReadFromAsync(current, cancellationToken);
        }
    }

    private async Task<ReadOnlyMemory<byte>> ReadFromAsync(TranscriptChunk chunk, CancellationToken cancellationToken)
    {
        if (_blobKey != chunk.BlobKey)
        {
            _blobKey = null;
            using var stored = new MemoryStream();
            await _blobs.CopyToAsync(chunk.BlobKey, stored, cancellationToken);
            stored.Position = 0;
            _blob.SetLength(0);
            await ChunkCodec.DecompressAsync(stored, chunk.Encoding, _blob, Transcript.MaxChunkBytes, cancellationToken);
            _blobKey = chunk.BlobKey;
        }

        if ((long)chunk.BlobOffset + chunk.Length > _blob.Length)
            throw new InvalidDataException($"Blob {chunk.BlobKey} holds {_blob.Length} bytes, too few for chunk {chunk.Id}.");
        return _blob.GetBuffer().AsMemory(chunk.BlobOffset, chunk.Length);
    }
}
