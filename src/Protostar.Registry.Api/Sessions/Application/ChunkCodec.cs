using System.IO.Compression;
using ZstdSharp;
using ZstdSharp.Unsafe;

namespace Protostar.Registry.Api.Sessions;

/// <summary>Compresses transcript chunks for the object store and reads them back, by <see cref="ChunkEncoding"/>.</summary>
/// <remarks>
/// <para>
/// The one place that knows the codecs: the append path, every read (downloads, session history, search indexing and
/// reprocessing) and compaction all go through it, so a chunk's encoding column is honoured the same way everywhere.
/// </para>
/// <para>
/// zstd runs at level 3 with a 16 MiB window (ADR 0014). The window is what matters for transcripts: tool results and
/// attachments repeat whole, often megabytes apart, and the default level-3 window of 2 MiB misses them. On a 16 MiB slice
/// of a real transcript the larger window took the ratio from 2.9x to 4.3x for the same speed. Decoding needs a buffer of
/// that size, which fits the bound every reader already has (<see cref="Transcript.MaxChunkBytes"/>).
/// </para>
/// </remarks>
internal static class ChunkCodec
{
    /// <summary>The zstd level new chunks are written at.</summary>
    public const int ZstdLevel = 3;

    /// <summary>The zstd window, as a power of two: 16 MiB, the largest chunk or compacted blob.</summary>
    public const int ZstdWindowLog = 24;

    /// <summary>The encoding new content is written with.</summary>
    public const ChunkEncoding WriteEncoding = ChunkEncoding.Zstd;

    /// <summary>Compresses <paramref name="raw"/> as <see cref="WriteEncoding"/>.</summary>
    public static byte[] Compress(ReadOnlySpan<byte> raw)
    {
        using var compressor = new Compressor(ZstdLevel);
        compressor.SetParameter(ZSTD_cParameter.ZSTD_c_windowLog, ZstdWindowLog);
        return compressor.Wrap(raw).ToArray();
    }

    /// <summary>Decompresses <paramref name="stored"/>, which is <paramref name="encoding"/>, into <paramref name="destination"/>.</summary>
    /// <remarks>
    /// Stops with <see cref="ChunkTooLargeException"/> once more than <paramref name="limit"/> bytes come out, so a small
    /// upload cannot expand without bound. Malformed input of either codec is an <see cref="InvalidDataException"/>.
    /// </remarks>
    public static async Task DecompressAsync(
        Stream stored, ChunkEncoding encoding, Stream destination, int limit, CancellationToken cancellationToken)
    {
        await using var decoder = OpenDecoder(stored, encoding);
        try
        {
            await CopyLimitedAsync(decoder, destination, limit, cancellationToken);
        }
        catch (Exception ex) when (ex is ZstdException or EndOfStreamException)
        {
            throw new InvalidDataException("The content is not valid zstd.", ex);
        }
    }

    /// <summary>Copies <paramref name="source"/> to <paramref name="destination"/>, failing once more than <paramref name="limit"/> bytes have come.</summary>
    public static async Task CopyLimitedAsync(Stream source, Stream destination, int limit, CancellationToken cancellationToken)
    {
        var buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = await source.ReadAsync(buffer, cancellationToken)) > 0)
        {
            total += read;
            if (total > limit)
                throw new ChunkTooLargeException();
            await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }
    }

    private static Stream OpenDecoder(Stream stored, ChunkEncoding encoding)
    {
        if (encoding == ChunkEncoding.Gzip)
            return new GZipStream(stored, CompressionMode.Decompress, leaveOpen: true);

        var zstd = new DecompressionStream(stored, leaveOpen: true);
        zstd.SetParameter(ZSTD_dParameter.ZSTD_d_windowLogMax, ZstdWindowLog);
        return zstd;
    }
}

/// <summary>Content decompressed to more than the bound its reader set.</summary>
internal sealed class ChunkTooLargeException : Exception;
