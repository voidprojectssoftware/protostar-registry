namespace Protostar.Registry.Api.Sessions;

/// <summary>The Sessions feature's log lines, source-generated (ADR 0011).</summary>
/// <remarks>Properties are ids, keys made of ids, counts and intervals; never transcript text.</remarks>
internal static partial class SessionsLog
{
    [LoggerMessage(Level = LogLevel.Information, Message = "Deleted orphaned chunk blob {BlobKey}")]
    public static partial void DeletedOrphanChunkBlob(this ILogger logger, string blobKey);

    [LoggerMessage(Level = LogLevel.Information, Message = "Orphaned chunk blob sweep listed {Listed} blobs and deleted {Deleted}")]
    public static partial void OrphanSweepFinished(this ILogger logger, int listed, int deleted);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Orphaned chunk blob sweep stopped, having deleted {Deleted} blobs: this database references no chunk blob " +
        "at all, but the object store holds chunk blobs older than the grace period. Most likely this database and this store do not belong " +
        "together: check the connection string and the ObjectStore settings. If they do (the last session was deleted), the blobs are swept once a session is stored again")]
    public static partial void OrphanSweepStopped(this ILogger logger, int deleted);

    [LoggerMessage(Level = LogLevel.Error, Message = "Orphaned chunk blob sweep failed; retrying in {Interval}")]
    public static partial void OrphanSweepFailed(this ILogger logger, Exception exception, TimeSpan interval);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not delete chunk blob {BlobKey} of a deleted session; the orphan sweep will")]
    public static partial void DeletedSessionBlobNotDeleted(this ILogger logger, Exception exception, string blobKey);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Reprocessing could not finish transcript {TranscriptId}; it will be retried on the next pass")]
    public static partial void TranscriptNotReprocessed(this ILogger logger, Exception exception, Guid transcriptId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Reprocessing rebuilt {Summaries} transcript summaries and indexed {Chunks} chunks; {Failed} transcripts failed")]
    public static partial void ReprocessingFinished(this ILogger logger, int summaries, int chunks, int failed);

    [LoggerMessage(Level = LogLevel.Error, Message = "Reprocessing failed; retrying in {Interval}")]
    public static partial void ReprocessingFailed(this ILogger logger, Exception exception, TimeSpan interval);

    [LoggerMessage(Level = LogLevel.Information, Message = "Compacted {Chunks} chunks of transcript {TranscriptId} from {StoredBefore} to {StoredAfter} stored bytes")]
    public static partial void TranscriptCompacted(this ILogger logger, Guid transcriptId, int chunks, long storedBefore, long storedAfter);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Compaction could not finish transcript {TranscriptId}; it is tried again on its next event or the next start")]
    public static partial void TranscriptNotCompacted(this ILogger logger, Exception exception, Guid transcriptId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Compaction rewrote {Chunks} chunks of {Transcripts} transcripts from {StoredBefore} to {StoredAfter} stored bytes; {Failed} transcripts failed")]
    public static partial void CompactionFinished(this ILogger logger, int transcripts, int chunks, long storedBefore, long storedAfter, int failed);

    [LoggerMessage(Level = LogLevel.Information, Message = "Compaction recovery queued {Transcripts} transcripts with loose chunks")]
    public static partial void CompactionRecovered(this ILogger logger, int transcripts);

    [LoggerMessage(Level = LogLevel.Error, Message = "Compaction recovery failed; transcripts are queued again by their next append or the next start")]
    public static partial void CompactionRecoveryFailed(this ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not delete chunk blob {BlobKey} that compaction replaced; the orphan sweep will")]
    public static partial void ReplacedBlobNotDeleted(this ILogger logger, Exception exception, string blobKey);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not check whether transcript {TranscriptId} is due for compaction; its next append or the next start will")]
    public static partial void CompactionNotQueued(this ILogger logger, Exception exception, Guid transcriptId);
}
