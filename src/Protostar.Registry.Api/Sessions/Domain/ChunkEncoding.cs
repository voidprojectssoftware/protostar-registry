namespace Protostar.Registry.Api.Sessions;

/// <summary>How a transcript chunk's bytes are compressed in the object store.</summary>
/// <remarks>
/// Stored per chunk, so a reader picks the decoder from the row and never from the blob's name or bytes. Every chunk
/// stored before registry#201 is <see cref="Gzip"/>; every chunk stored since is <see cref="Zstd"/> (ADR 0014).
/// </remarks>
public enum ChunkEncoding
{
    /// <summary>A gzip stream: what the registry wrote before registry#201.</summary>
    Gzip,

    /// <summary>A zstd frame.</summary>
    Zstd,
}
