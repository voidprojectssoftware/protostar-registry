namespace Protostar.Registry.Api.Search;

/// <summary>The Search feature's log lines, source-generated (ADR 0011).</summary>
/// <remarks>Properties are ids and counts; never indexed text or a query.</remarks>
internal static partial class SearchLog
{
    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not index chunk {ChunkId} of transcript {TranscriptId}; reprocessing will retry it")]
    public static partial void ChunkNotIndexed(this ILogger logger, Exception exception, Guid chunkId, Guid transcriptId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not index memory file {MemoryFileId}; the search backfill will retry it")]
    public static partial void MemoryFileNotIndexed(this ILogger logger, Exception exception, Guid memoryFileId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not index agent {AgentId}; the search backfill will retry it")]
    public static partial void AgentNotIndexed(this ILogger logger, Exception exception, Guid agentId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Search backfill indexed {Files} memory files and {Agents} agents and removed {Superseded} entries of earlier revisions")]
    public static partial void BackfillFinished(this ILogger logger, int files, int agents, int superseded);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Search backfill could not index agent {AgentId}; it will be retried on the next pass")]
    public static partial void BackfillAgentNotIndexed(this ILogger logger, Exception exception, Guid agentId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Search backfill could not index memory file {MemoryFileId}; it will be retried on the next pass")]
    public static partial void BackfillMemoryFileNotIndexed(this ILogger logger, Exception exception, Guid memoryFileId);
}
