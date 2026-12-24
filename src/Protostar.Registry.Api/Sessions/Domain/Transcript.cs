using Protostar.Registry.Api.Common;
using Protostar.Registry.Api.Projects;

namespace Protostar.Registry.Api.Sessions;

/// <summary>Whether a transcript is a whole session or one subagent's run inside a session.</summary>
public enum TranscriptKind
{
    Session,
    Subagent,
}

/// <summary>
/// One harness transcript file, backed up as an append-only sequence of chunks.
/// </summary>
/// <remarks>
/// <para>
/// Harnesses write transcripts by appending lines, so the registry stores a transcript as chunks that each
/// start where the previous one ended. <see cref="Append"/> enforces that: a chunk must name the current
/// <see cref="Revision"/> and start at <see cref="Length"/>. A chunk may end in the middle of a line (ADR 0024): the
/// unfinished line is carried, as <see cref="PendingLineBytes"/>, and parsed with the chunk that ends it, so parsing only
/// ever sees whole lines (<see cref="TranscriptLines"/>). A client that finds its local file was rewritten rather than appended (it shrank, or
/// the bytes it already sent changed) starts a new revision at offset 0; earlier revisions' chunks are kept.
/// </para>
/// <para>
/// The chunks' bytes live in blob storage; this aggregate holds the bookkeeping and a
/// <see cref="TranscriptSummary"/> built from the parsed lines, which is what listings read.
/// </para>
/// </remarks>
public sealed class Transcript : AggregateRoot
{
    /// <summary>The largest chunk accepted, uncompressed.</summary>
    public const int MaxChunkBytes = 16 * 1024 * 1024;

    private Transcript()
    {
    }

    public Guid Id { get; private set; }

    public Guid OwnerId { get; private set; }

    public HarnessId Harness { get; private set; } = default!;

    public TranscriptKey Key { get; private set; } = default!;

    public TranscriptKind Kind { get; private set; }

    /// <summary>For a subagent, the key of the session it ran in; <c>null</c> for a session.</summary>
    public TranscriptKey? ParentKey { get; private set; }

    /// <summary>The machine that registered the transcript.</summary>
    public Guid MachineId { get; private set; }

    /// <summary>Where the file lives on that machine, for display and troubleshooting.</summary>
    public string SourcePath { get; private set; } = default!;

    /// <summary>Harness-specific metadata stored beside the transcript (for a Claude Code subagent, its <c>.meta.json</c>), as JSON.</summary>
    public string? MetadataJson { get; private set; }

    /// <summary>Starts at 1, and increases each time the client starts over because its file was rewritten.</summary>
    public int Revision { get; private set; }

    /// <summary>Bytes stored for the current revision; the offset the next chunk must start at.</summary>
    public long Length { get; private set; }

    public int ChunkCount { get; private set; }

    /// <summary>How many bytes at the end of the current revision belong to a line no chunk has ended yet; 0 when the last chunk ended at a newline.</summary>
    /// <remarks>Those bytes are stored like any others and download as they are; they are parsed once the chunk that ends their line arrives.</remarks>
    public long PendingLineBytes { get; private set; }

    public TranscriptSummary Summary { get; private set; } = TranscriptSummary.Empty;

    /// <summary>The project the session's working directory belongs to; <c>null</c> until that directory is known.</summary>
    public Guid? ProjectId { get; private set; }

    /// <summary>The folder the transcript was filed by on its machine: the main worktree for git, else the working directory.</summary>
    /// <remarks>Links and recomputation find a folder's transcripts by this and <see cref="MachineId"/>.</remarks>
    public string? ProjectFolder { get; private set; }

    /// <summary>The working directory's path within its repo, or <c>null</c> at the top or outside git.</summary>
    public string? ProjectSubpath { get; private set; }

    /// <summary>The client's project facts for the working directory, as JSON; <c>null</c> when it sent none.</summary>
    /// <remarks>Kept as sent so the project can be recomputed from them without the client.</remarks>
    public string? ProjectFactsJson { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>Where the transcript was last registered from (ADR 0012); <c>null</c> for one registered before that.</summary>
    /// <remarks>Never carries a source: <see cref="SourcePath"/> is the transcript's own.</remarks>
    public Common.Provenance? Provenance { get; private set; }

    /// <summary>Registers a transcript the registry has not seen.</summary>
    public static Transcript Register(
        Guid ownerId, HarnessId harness, TranscriptKey key, TranscriptKind kind, TranscriptKey? parentKey,
        Guid machineId, string sourcePath, string? metadataJson, DateTimeOffset now, Common.Provenance? provenance = null)
    {
        if (kind == TranscriptKind.Subagent && parentKey is null)
            throw new ArgumentException("A subagent transcript must name its session.", nameof(parentKey));

        return new Transcript
        {
            Id = Guid.NewGuid(),
            OwnerId = ownerId,
            Harness = harness,
            Key = key,
            Kind = kind,
            ParentKey = kind == TranscriptKind.Subagent ? parentKey : null,
            MachineId = machineId,
            SourcePath = sourcePath,
            MetadataJson = metadataJson,
            Provenance = provenance,
            Revision = 1,
            CreatedAt = now,
            UpdatedAt = now,
        };
    }

    /// <summary>Deletes this session for good, returning the marker that keeps it from being backed up again.</summary>
    /// <remarks>
    /// Only a session can be deleted: its subagents go with it. The caller removes this transcript, its subagents and
    /// their content, and saves the marker in the same transaction.
    /// </remarks>
    /// <exception cref="SubagentDeleteException">This transcript is a subagent.</exception>
    public DeletedTranscript Delete(DateTimeOffset now) =>
        Kind == TranscriptKind.Session ? DeletedTranscript.Of(this, now) : throw new SubagentDeleteException(ParentKey!.Value);

    /// <summary>Refreshes where the transcript lives and its metadata, for example when it is registered again.</summary>
    /// <remarks>The provenance is the latest registration's, as the machine and path are: a transcript is one file, not a line of versions.</remarks>
    public void Describe(Guid machineId, string sourcePath, string? metadataJson, DateTimeOffset now, Common.Provenance? provenance = null)
    {
        MachineId = machineId;
        Provenance = provenance;
        SourcePath = sourcePath;
        MetadataJson = metadataJson ?? MetadataJson;
        UpdatedAt = now;
    }

    /// <summary>Files the transcript under <paramref name="projectId"/>, resolved from <paramref name="identity"/>.</summary>
    /// <param name="projectId">The resolved project.</param>
    /// <param name="identity">The working directory's identity.</param>
    /// <param name="factsJson">The facts the identity came from, or <c>null</c> to keep the ones stored (none, for a path-only identity).</param>
    /// <param name="now">The time of the change.</param>
    public void FileUnder(Guid projectId, ProjectIdentity identity, string? factsJson, DateTimeOffset now)
    {
        ProjectId = projectId;
        ProjectFolder = identity.Folder;
        ProjectSubpath = identity.Subpath;
        ProjectFactsJson = factsJson ?? ProjectFactsJson;
        UpdatedAt = now;
    }

    /// <summary>Whether a chunk at <paramref name="revision"/> and <paramref name="offset"/> would be in position.</summary>
    /// <remarks>
    /// True for the current revision at <see cref="Length"/>, or the next revision at offset 0. Lets a caller
    /// refuse a stale chunk before doing any costly work for it, such as storing its bytes.
    /// </remarks>
    public bool AcceptsChunkAt(int revision, long offset) =>
        (revision == Revision && offset == Length) || (revision == Revision + 1 && offset == 0);

    /// <summary>The stored range a chunk of <paramref name="content"/> at <paramref name="revision"/> completes a line from, or <c>null</c> when it needs none.</summary>
    /// <remarks>
    /// A chunk that holds a newline ends the line the transcript's last chunk left unfinished, so its first line starts in
    /// stored bytes: <see cref="Length"/> - <see cref="PendingLineBytes"/> up to <see cref="Length"/>. The caller reads that range
    /// into a <see cref="LineAssembler"/> and reads the chunk with it (<see cref="TranscriptLines.Advance"/>) before
    /// <see cref="Append"/>. A chunk that starts a new revision, or holds no newline, needs nothing.
    /// </remarks>
    public (long Start, long End)? CarriedLineFor(int revision, ReadOnlySpan<byte> content) =>
        revision == Revision && PendingLineBytes > 0 && content.Contains((byte)'\n') ? (Length - PendingLineBytes, Length) : null;

    /// <summary>
    /// Appends a chunk of <paramref name="content"/>, already stored at <paramref name="blobKey"/>, and folds
    /// its parsed lines into the summary.
    /// </summary>
    /// <remarks>
    /// Revision <see cref="Revision"/> + 1 at offset 0 starts a new revision: the length and summary reset and
    /// the chunk becomes its first. Raises <see cref="TranscriptChunkAppended"/> with the chunk's readable text.
    /// Any other revision, or an offset other than <see cref="Length"/>, is
    /// rejected with the current position so the client can resume from it.
    /// <para>
    /// The chunk may end in the middle of a line. <paramref name="lines"/> are its whole lines as
    /// <see cref="TranscriptLines.Advance"/> read them, completing the line <see cref="CarriedLineFor"/> named; they may be left
    /// out only when that is <c>null</c>, and are then read from <paramref name="content"/> alone. Only they are parsed: a chunk
    /// that completes no line adds nothing to the summary, and its bytes are parsed with the chunk that ends their line.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentException"><paramref name="lines"/> were not read from this chunk and the line it continues.</exception>
    public TranscriptAppendOutcome Append(
        int revision, long offset, ReadOnlyMemory<byte> content, string blobKey, ChunkEncoding encoding, int storedBytes,
        Guid machineId, ITranscriptParser parser, DateTimeOffset now, ChunkLines? lines = null)
    {
        if (!AcceptsChunkAt(revision, offset))
            return TranscriptAppendOutcome.Mismatch(Revision, Length);

        var startsNewRevision = revision == Revision + 1;

        if (content.Length == 0)
            return TranscriptAppendOutcome.Rejected("A chunk must not be empty.");
        if (content.Length > MaxChunkBytes)
            return TranscriptAppendOutcome.Rejected($"A chunk may hold at most {MaxChunkBytes} bytes; this one has {content.Length}.");

        var carried = startsNewRevision ? 0 : PendingLineBytes;
        lines ??= ReadAlone(carried, content);
        if (lines.ContentLength != content.Length || (lines.Completes && lines.CarriedBytes != carried))
            throw new ArgumentException("The lines were not read from this chunk and the line it continues.", nameof(lines));

        if (startsNewRevision)
        {
            Revision = revision;
            Length = 0;
            Summary = TranscriptSummary.Empty;
        }

        var chunk = TranscriptChunk.Create(Id, Revision, Length, carried, content.Span, blobKey, encoding, storedBytes, machineId, now);
        Length += content.Length;
        PendingLineBytes = TailOf(carried, content.Span);
        ChunkCount++;
        var facts = lines.Whole.IsEmpty ? new TranscriptFacts() : parser.Parse(lines.Whole.Span);
        Summary = Summary.Add(facts);
        UpdatedAt = now;
        RaiseDomainEvent(new TranscriptChunkAppended(OwnerId, Id, chunk.Id, chunk.Offset == 0, machineId, facts.Text));

        return TranscriptAppendOutcome.Appended(chunk);
    }

    // A chunk's lines when it continues no line, or completes none: read from its own bytes.
    private static ChunkLines ReadAlone(long carried, ReadOnlyMemory<byte> content)
    {
        var last = content.Span.LastIndexOf((byte)'\n');
        if (last >= 0 && carried > 0)
            throw new ArgumentException("A chunk that ends a carried line needs that line read with it.", "lines");
        return new ChunkLines(content[..(last + 1)], carried, content.Length, Completes: last >= 0, TailBytes: TailOf(carried, content.Span));
    }

    // The unfinished line after a chunk: what follows its last newline, or, with none, everything carried and the chunk.
    private static long TailOf(long carried, ReadOnlySpan<byte> content)
    {
        var last = content.LastIndexOf((byte)'\n');
        return last < 0 ? carried + content.Length : content.Length - last - 1;
    }

    /// <summary>Replaces the summary with <paramref name="rebuilt"/>, built from the first <paramref name="length"/> bytes of <paramref name="revision"/>.</summary>
    /// <remarks>
    /// Returns false and changes nothing unless that is exactly what the transcript holds now, so a summary built
    /// before an append (or before a new revision began) can never replace one that covers more. Raises no event and
    /// leaves <see cref="UpdatedAt"/> alone: the transcript's content did not change, only how it was read.
    /// </remarks>
    public bool ReplaceSummary(TranscriptSummary rebuilt, int revision, long length)
    {
        if (revision != Revision || length != Length)
            return false;

        Summary = rebuilt;
        return true;
    }
}

/// <summary>The result of <see cref="Transcript.Append"/>.</summary>
public sealed record TranscriptAppendOutcome
{
    public TranscriptChunk? Chunk { get; private init; }

    /// <summary>Set when the chunk did not start at the current position; carries that position.</summary>
    public (int Revision, long Length)? Expected { get; private init; }

    /// <summary>Why a well-positioned chunk was rejected.</summary>
    public string? Error { get; private init; }

    public static TranscriptAppendOutcome Appended(TranscriptChunk chunk) => new() { Chunk = chunk };

    public static TranscriptAppendOutcome Mismatch(int revision, long length) => new() { Expected = (revision, length) };

    public static TranscriptAppendOutcome Rejected(string error) => new() { Error = error };
}

/// <summary>One stored piece of a transcript: a byte range of one revision, whose bytes are in blob storage.</summary>
/// <remarks>
/// An append stores each chunk in a blob of its own. Compaction (ADR 0014) later stores runs of a transcript's chunks
/// together, one blob holding their bytes back to back: the chunk keeps its id, offset, length and hash, and only where its
/// bytes live changes (<see cref="StoreIn"/>).
/// </remarks>
public sealed class TranscriptChunk
{
    /// <summary>Every chunk blob's key starts with this; nothing else in the store does.</summary>
    public const string BlobKeyPrefix = "transcripts/";

    private TranscriptChunk()
    {
    }

    public Guid Id { get; private set; }

    public Guid TranscriptId { get; private set; }

    public int Revision { get; private set; }

    /// <summary>Where the chunk starts within its revision.</summary>
    public long Offset { get; private set; }

    /// <summary>Uncompressed length.</summary>
    public int Length { get; private set; }

    /// <summary>How many bytes before <see cref="Offset"/> belong to the line the chunk continues; 0 when the chunk before ended at a newline.</summary>
    /// <remarks>
    /// Fixed when the chunk is appended (ADR 0024). A reader that starts at this chunk reads that many stored bytes before it to
    /// have the chunk's first line whole. Every chunk stored before chunks could end mid-line has 0.
    /// </remarks>
    public long CarriedBytes { get; private set; }

    /// <summary>Lowercase hex SHA-256 of the uncompressed bytes.</summary>
    public string Sha256 { get; private set; } = default!;

    /// <summary>The blob holding the bytes, compressed as <see cref="Encoding"/> says; after compaction, shared with the chunks around it.</summary>
    public string BlobKey { get; private set; } = default!;

    /// <summary>Where this chunk's bytes start in its blob, uncompressed: 0 for a blob of its own.</summary>
    public int BlobOffset { get; private set; }

    /// <summary>How the blob is compressed: <see cref="ChunkEncoding.Gzip"/> for every chunk stored before registry#201.</summary>
    public ChunkEncoding Encoding { get; private set; }

    /// <summary>Compressed length, as stored: for a blob shared by several chunks, this chunk's share of it.</summary>
    /// <remarks>The shares of every chunk in one blob add up to the blob's length, so summing chunks sums what the store holds.</remarks>
    public int StoredBytes { get; private set; }

    /// <summary>The machine that sent the chunk.</summary>
    public Guid MachineId { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    /// <summary>A fresh key for a blob holding chunks of <paramref name="transcriptId"/>'s <paramref name="revision"/> from <paramref name="offset"/>.</summary>
    /// <remarks>Every key carries a new GUID, so a key is never reused and an orphan can be told from a referenced blob by its key alone.</remarks>
    public static string NewBlobKey(Guid ownerId, Guid transcriptId, int revision, long offset, ChunkEncoding encoding) =>
        $"{BlobKeyPrefix}{ownerId:N}/{transcriptId:N}/r{revision}/{offset:D16}-{Guid.NewGuid():N}{(encoding == ChunkEncoding.Zstd ? ".jsonl.zst" : ".jsonl.gz")}";

    /// <summary>Records that the chunk's bytes now live at <paramref name="blobOffset"/> in <paramref name="blobKey"/>, taking <paramref name="storedBytes"/> of it.</summary>
    /// <remarks>
    /// Changes how the chunk is stored, never what it holds: its offset, length and hash stay. The blob must already hold the
    /// bytes when this is saved, so a reader never finds a row pointing at a blob that is not there.
    /// </remarks>
    public void StoreIn(string blobKey, ChunkEncoding encoding, int blobOffset, int storedBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(blobOffset);
        ArgumentOutOfRangeException.ThrowIfNegative(storedBytes);
        BlobKey = blobKey;
        Encoding = encoding;
        BlobOffset = blobOffset;
        StoredBytes = storedBytes;
    }

    internal static TranscriptChunk Create(
        Guid transcriptId, int revision, long offset, long carriedBytes, ReadOnlySpan<byte> content, string blobKey, ChunkEncoding encoding, int storedBytes,
        Guid machineId, DateTimeOffset now) => new()
        {
            Id = Guid.NewGuid(),
            TranscriptId = transcriptId,
            Revision = revision,
            Offset = offset,
            Length = content.Length,
            CarriedBytes = carriedBytes,
            Sha256 = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(content)),
            BlobKey = blobKey,
            Encoding = encoding,
            StoredBytes = storedBytes,
            MachineId = machineId,
            CreatedAt = now,
        };
}
