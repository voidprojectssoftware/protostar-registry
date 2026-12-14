namespace Protostar.Registry.Api.Sessions;

/// <summary>The Sessions feature's log lines, source-generated (ADR 0011).</summary>
/// <remarks>Properties are ids, keys made of ids, counts and intervals; never transcript text.</remarks>
internal static partial class SessionsLog
{
    [LoggerMessage(Level = LogLevel.Information, Message = "Deleted orphaned chunk blob {BlobKey}")]
    public static partial void DeletedOrphanChunkBlob(this ILogger logger, string blobKey);

    [LoggerMessage(Level = LogLevel.Information, Message = "Orphaned chunk blob sweep listed {Listed} blobs and deleted {Deleted}")]
    public static partial void OrphanSweepFinished(this ILogger logger, int listed, int deleted);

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
}
