using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Protostar.Registry.Api.Infrastructure;

namespace Protostar.Registry.Api.Sessions;

/// <summary>Stores a transcript's small chunks together as larger zstd blobs (ADR 0014).</summary>
/// <remarks>
/// <para>
/// <see cref="ChunkCompactionPolicy"/> decides which chunks go together. Each group's bytes are read back through
/// <see cref="StoredChunkReader"/>, checked against every chunk's SHA-256, compressed as one zstd blob and written under a new
/// key; then the group's rows are pointed at it in one save, and the blobs they were in are deleted. Chunk ids, offsets,
/// lengths and hashes never change, so search entries, positions and every hash a client checks stay as they were.
/// </para>
/// <para>
/// A crash leaves one truth or the other, never neither: before the save the rows still name the old blobs, which are
/// untouched, and the new blob is an orphan; after it the rows name the new blob, which is whole. The old blobs are deleted
/// right after the save; if that fails or the process dies first, <see cref="OrphanChunkBlobSweep"/> removes them later. A
/// reader that loaded the rows before the save and then finds an old blob gone reads the row again and follows the chunk to
/// its new blob (<see cref="StoredChunkReader"/>).
/// </para>
/// <para>
/// An append only adds rows, which a running compaction does not touch; it is compacted by the next event, which
/// <see cref="CompactionQueue"/> accepts even while this transcript is being compacted. A save that fails (the session was
/// deleted, or another compaction moved the rows first) saves nothing, deletes the new blob and queues the transcript again, where a
/// deleted session finds nothing to do.
/// </para>
/// <para>
/// A deploy can migrate the database while this build still runs, and the newer release may keep a chunk's blob key somewhere
/// this build does not write; moving the chunk and deleting its old blob would then lose it, with no grace period
/// (registry#273). So <see cref="BlobDeletionGuard"/> is asked before a transcript is read, and again inside each save after its rows
/// are updated: a migration this build does not know rolls the save back and stops the work. Updating the rows holds a lock on
/// the table, so a migration that locks it before it copies blob keys (the rule in <c>AGENTS.md</c>) is either seen here or
/// copies the moved key.
/// </para>
/// </remarks>
public sealed class TranscriptCompactor
{
    private const string Work = "Compaction";

    private readonly RegistryDbContext _db;
    private readonly IBlobStore _blobs;
    private readonly BlobDeletionGuard _guard;
    private readonly CompactionQueue _queue;
    private readonly CompactionOptions _options;
    private readonly ILogger<TranscriptCompactor> _logger;

    public TranscriptCompactor(
        RegistryDbContext db, IBlobStore blobs, BlobDeletionGuard guard, CompactionQueue queue, IOptions<CompactionOptions> options,
        ILogger<TranscriptCompactor> logger)
    {
        _db = db;
        _blobs = blobs;
        _guard = guard;
        _queue = queue;
        _options = options.Value;
        _logger = logger;
    }

    /// <summary>Compacts every transcript with anything to compact, once: the <c>compact-sessions</c> command.</summary>
    /// <param name="recompressGzip">Whether gzip chunks an earlier registry stored are rewritten as zstd too.</param>
    /// <param name="cancellationToken">Stops the pass between groups.</param>
    public async Task<TranscriptCompactionResult> RunAsync(bool recompressGzip, CancellationToken cancellationToken)
    {
        var result = new TranscriptCompactionResult(0, 0, 0, 0, 0);
        await foreach (var id in CandidatesAsync(recompressGzip, cancellationToken))
        {
            try
            {
                result += await CompactAsync(id, recompressGzip, cancellationToken);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                result += new TranscriptCompactionResult(0, 0, 0, 0, 1);
                _logger.TranscriptNotCompacted(ex, id);
            }

            if (result.Stopped)
                break;
        }

        _logger.CompactionFinished(result.Transcripts, result.Chunks, result.StoredBefore, result.StoredAfter, result.Failed);
        return result;
    }

    /// <summary>Every transcript with two or more loose zstd chunks in a revision, or, with <paramref name="recompressGzip"/>, any gzip chunk; in id order.</summary>
    /// <remarks>A loose chunk is one alone in its blob. Read a batch at a time, so a large history is never held in memory.</remarks>
    public async IAsyncEnumerable<Guid> CandidatesAsync(bool recompressGzip, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var after = Guid.Empty;
        while (true)
        {
            var batch = await _db.Database.SqlQuery<Guid>(
                $"""
                SELECT t."Id" AS "Value"
                FROM "Transcripts" t
                WHERE t."Id" > {after}
                  AND (
                    ({recompressGzip} AND EXISTS (SELECT 1 FROM "TranscriptChunks" c WHERE c."TranscriptId" = t."Id" AND c."Encoding" = 'gzip'))
                    OR EXISTS (
                      SELECT 1 FROM "TranscriptChunks" c
                      WHERE c."TranscriptId" = t."Id" AND c."Encoding" = 'zstd'
                        AND NOT EXISTS (SELECT 1 FROM "TranscriptChunks" o WHERE o."BlobKey" = c."BlobKey" AND o."Id" <> c."Id")
                      GROUP BY c."Revision"
                      HAVING count(*) >= 2))
                ORDER BY t."Id"
                LIMIT {_options.BatchSize}
                """).ToListAsync(cancellationToken);

            foreach (var id in batch)
                yield return id;
            if (batch.Count < _options.BatchSize)
                yield break;
            after = batch[^1];
        }
    }

    /// <summary>Compacts one transcript: every group <see cref="ChunkCompactionPolicy.Plan"/> finds, each as one new blob.</summary>
    /// <param name="transcriptId">The transcript; one deleted meanwhile has no chunks and nothing is done.</param>
    /// <param name="recompressGzip">Whether gzip chunks are rewritten too.</param>
    /// <param name="cancellationToken">Stops between groups.</param>
    public async Task<TranscriptCompactionResult> CompactAsync(Guid transcriptId, bool recompressGzip, CancellationToken cancellationToken)
    {
        _db.ChangeTracker.Clear();
        if (!await _guard.MayDeleteAsync(Work, cancellationToken))
            return new TranscriptCompactionResult(0, 0, 0, 0, 0, Stopped: true);

        var ownerId = await _db.Transcripts.Where(t => t.Id == transcriptId).Select(t => t.OwnerId).SingleOrDefaultAsync(cancellationToken);
        var chunks = await _db.TranscriptChunks.AsNoTracking().Where(c => c.TranscriptId == transcriptId).ToListAsync(cancellationToken);

        var result = new TranscriptCompactionResult(0, 0, 0, 0, 0);
        var reader = new StoredChunkReader(_blobs, _db);
        foreach (var group in ChunkCompactionPolicy.Plan(chunks, recompressGzip))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var blob = await CompressAsync(reader, group, cancellationToken);
            var blobKey = TranscriptChunk.NewBlobKey(ownerId, transcriptId, group[0].Revision, group[0].Offset, ChunkCodec.WriteEncoding);
            await _blobs.PutAsync(blobKey, blob, cancellationToken);

            var move = await MoveAsync(group, blobKey, blob.Length, cancellationToken);
            if (move != Move.Saved)
            {
                // Nothing was saved, so no row names the new blob.
                await DeleteQuietlyAsync(blobKey);
                if (move == Move.NewerSchema)
                    result += new TranscriptCompactionResult(0, 0, 0, 0, 0, Stopped: true);
                else
                    _queue.Enqueue(transcriptId);
                break;
            }

            result += new TranscriptCompactionResult(0, group.Count, group.Sum(c => (long)c.StoredBytes), blob.Length, 0);
            await DeleteReplacedAsync(group.Select(c => c.BlobKey).Distinct().ToList(), cancellationToken);
        }

        if (result.Chunks > 0)
        {
            result += new TranscriptCompactionResult(1, 0, 0, 0, 0);
            _logger.TranscriptCompacted(transcriptId, result.Chunks, result.StoredBefore, result.StoredAfter);
        }

        return result;
    }

    // The group's bytes back to back, each chunk checked against its hash first, so a blob never stores what was not uploaded.
    private static async Task<byte[]> CompressAsync(StoredChunkReader reader, IReadOnlyList<TranscriptChunk> group, CancellationToken cancellationToken)
    {
        using var raw = new MemoryStream(group.Sum(c => c.Length));
        foreach (var chunk in group)
        {
            var bytes = await reader.ReadAsync(chunk, cancellationToken);
            if (!string.Equals(Convert.ToHexStringLower(SHA256.HashData(bytes.Span)), chunk.Sha256, StringComparison.Ordinal))
                throw new InvalidDataException($"Chunk {chunk.Id} does not match its SHA-256 as stored; it is left as it is.");
            raw.Write(bytes.Span);
        }

        return ChunkCodec.Compress(raw.GetBuffer().AsSpan(0, (int)raw.Length));
    }

    private enum Move { Saved, RowsChanged, NewerSchema }

    // Points the group's rows at the new blob in one transaction, holding them while it checks them. RowsChanged when any of
    // them is gone (its session was deleted) or has moved since it was read (another compaction moved it first), NewerSchema
    // when a newer registry migrated the database; both save nothing. Holding the rows is what makes the check true at the save: an unchecked save could point a chunk away from
    // the blob another compaction just moved it into, and orphan that blob.
    private async Task<Move> MoveAsync(IReadOnlyList<TranscriptChunk> group, string blobKey, int storedBytes, CancellationToken cancellationToken)
    {
        var planned = group.ToDictionary(c => c.Id, c => c.BlobKey);
        var ids = planned.Keys.ToArray();
        try
        {
            return await _db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                _db.ChangeTracker.Clear();
                await using var transaction = await _db.Database.BeginTransactionAsync(cancellationToken);
                var rows = (await _db.TranscriptChunks
                        .FromSql($"""SELECT * FROM "TranscriptChunks" WHERE "Id" = ANY({ids}) FOR UPDATE""")
                        .ToListAsync(cancellationToken))
                    .OrderBy(c => c.Offset).ToList();
                if (rows.Count != group.Count || rows.Any(r => r.BlobKey != planned[r.Id]))
                    return Move.RowsChanged;

                var shares = ChunkCompactionPolicy.Shares(rows.Select(c => c.Length).ToList(), storedBytes);
                var blobOffset = 0;
                for (var i = 0; i < rows.Count; i++)
                {
                    rows[i].StoreIn(blobKey, ChunkCodec.WriteEncoding, blobOffset, shares[i]);
                    blobOffset += rows[i].Length;
                }

                await _db.SaveChangesAsync(cancellationToken);

                // After the update, whose table lock keeps a migration from copying the old keys between this and the commit.
                if (!await _guard.KnowsSchemaAsync(Work, cancellationToken))
                    return Move.NewerSchema;
                await transaction.CommitAsync(cancellationToken);
                return Move.Saved;
            });
        }
        finally
        {
            _db.ChangeTracker.Clear();
        }
    }

    // Deletes the blobs a group was in, now that no row names them. Checked first all the same, in case another process
    // moved a chunk into one of them; a delete that fails is left to the orphan sweep.
    private async Task DeleteReplacedAsync(IReadOnlyList<string> replaced, CancellationToken cancellationToken)
    {
        var stillUsed = await _db.TranscriptChunks.AsNoTracking()
            .Where(c => replaced.Contains(c.BlobKey)).Select(c => c.BlobKey).Distinct().ToListAsync(cancellationToken);
        foreach (var key in replaced.Except(stillUsed))
            await DeleteQuietlyAsync(key);
    }

    private async Task DeleteQuietlyAsync(string blobKey)
    {
        try
        {
            await _blobs.DeleteAsync(blobKey, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.ReplacedBlobNotDeleted(ex, blobKey);
        }
    }
}

/// <summary>What compaction did.</summary>
/// <param name="Transcripts">Transcripts with at least one group rewritten.</param>
/// <param name="Chunks">Chunks moved into a new blob.</param>
/// <param name="StoredBefore">What those chunks took in the store before, compressed.</param>
/// <param name="StoredAfter">What they take now.</param>
/// <param name="Failed">Transcripts that failed and were left as they were.</param>
/// <param name="Stopped">Whether it stopped early because a newer registry migrated the database or the store is no longer this database's.</param>
public sealed record TranscriptCompactionResult(int Transcripts, int Chunks, long StoredBefore, long StoredAfter, int Failed, bool Stopped = false)
{
    public static TranscriptCompactionResult operator +(TranscriptCompactionResult a, TranscriptCompactionResult b) => new(
        a.Transcripts + b.Transcripts, a.Chunks + b.Chunks, a.StoredBefore + b.StoredBefore, a.StoredAfter + b.StoredAfter, a.Failed + b.Failed,
        a.Stopped || b.Stopped);
}

/// <summary>How compaction runs (configuration section <c>Compaction</c>).</summary>
public sealed class CompactionOptions
{
    public const string Section = "Compaction";

    /// <summary>Whether this instance compacts as events arrive. Default true.</summary>
    /// <remarks>Off, nothing is queued and nothing compacts by itself; the <c>compact-sessions</c> command still works.</remarks>
    public bool Enabled { get; set; } = true;

    /// <summary>Transcripts read per query when looking for work (startup recovery, <c>compact-sessions</c>). Default 100.</summary>
    public int BatchSize { get; set; } = 100;
}

/// <summary>The transcripts waiting to be compacted, each at most once, for <see cref="CompactionWorker"/>.</summary>
/// <remarks>
/// <para>
/// Fed by events (ADR 0014): an append that says its session ended, an append that leaves enough loose chunks
/// (<see cref="ChunkCompactionPolicy.IsDue"/>), and startup recovery. A transcript already waiting is not added twice; one
/// that the worker has taken can be added again at once, so an append during its compaction is compacted next.
/// </para>
/// <para>
/// In memory and bounded (<see cref="Capacity"/>): an event that finds it full is dropped, and the transcript is queued by
/// its next append that is due, or at the next start, whose recovery finds every transcript with loose chunks.
/// </para>
/// </remarks>
public sealed class CompactionQueue
{
    /// <summary>The most transcripts waiting at once.</summary>
    public const int Capacity = 1024;

    private readonly Channel<Guid> _channel = Channel.CreateBounded<Guid>(new BoundedChannelOptions(Capacity) { SingleReader = true });
    private readonly ConcurrentDictionary<Guid, byte> _waiting = new();
    private readonly bool _enabled;

    public CompactionQueue(IOptions<CompactionOptions> options) => _enabled = options.Value.Enabled;

    /// <summary>Queues <paramref name="transcriptId"/> without waiting; false when it is already waiting, compaction is off, or the queue is full.</summary>
    public bool Enqueue(Guid transcriptId)
    {
        if (!_enabled || !_waiting.TryAdd(transcriptId, 0))
            return false;
        if (_channel.Writer.TryWrite(transcriptId))
            return true;
        _waiting.TryRemove(transcriptId, out _);
        return false;
    }

    /// <summary>Queues <paramref name="transcriptId"/>, waiting for room: for startup recovery, which runs beside the worker.</summary>
    public async ValueTask EnqueueAsync(Guid transcriptId, CancellationToken cancellationToken)
    {
        if (!_enabled || !_waiting.TryAdd(transcriptId, 0))
            return;
        await _channel.Writer.WriteAsync(transcriptId, cancellationToken);
    }

    /// <summary>The queued transcripts as the worker takes them; each stops counting as waiting when it is taken.</summary>
    internal async IAsyncEnumerable<Guid> TakeAllAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var id in _channel.Reader.ReadAllAsync(cancellationToken))
        {
            _waiting.TryRemove(id, out _);
            yield return id;
        }
    }
}

/// <summary>Compacts queued transcripts one at a time, and at startup queues every transcript that still has loose chunks.</summary>
/// <remarks>
/// One worker, so compaction never competes with itself and never runs on a request. A transcript that fails is logged and
/// left as it is until its next event or the next start.
/// </remarks>
public sealed class CompactionWorker : BackgroundService
{
    private readonly IServiceScopeFactory _scopes;
    private readonly CompactionQueue _queue;
    private readonly ILogger<CompactionWorker> _logger;

    public CompactionWorker(IServiceScopeFactory scopes, CompactionQueue queue, ILogger<CompactionWorker> logger)
    {
        _scopes = scopes;
        _queue = queue;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Beside the loop below, which makes the room recovery waits for.
        var recovery = Task.Run(() => RecoverAsync(stoppingToken), stoppingToken);

        await foreach (var transcriptId in _queue.TakeAllAsync(stoppingToken))
        {
            using var activity = ProtostarTelemetry.StartPass<CompactionWorker>();
            activity.Resource(ProtostarAttributes.ResourceKinds.Session, transcriptId);
            try
            {
                await using var scope = _scopes.CreateAsyncScope();
                var result = await scope.ServiceProvider.GetRequiredService<TranscriptCompactor>()
                    .CompactAsync(transcriptId, recompressGzip: false, stoppingToken);
                activity.Items(result.Chunks).Bytes(result.StoredBefore - result.StoredAfter)
                    .Outcome(result.Stopped ? ProtostarOutcome.Skipped : ProtostarOutcome.Ok);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                ProtostarTelemetry.RecordFailure(activity, ex);
                _logger.TranscriptNotCompacted(ex, transcriptId);
            }
        }

        await recovery;
    }

    // What an in-memory queue lost in a restart: every transcript with two or more loose chunks in a revision.
    private async Task RecoverAsync(CancellationToken stoppingToken)
    {
        using var activity = ProtostarTelemetry.StartPass<CompactionWorker>();
        try
        {
            await using var scope = _scopes.CreateAsyncScope();
            var queued = 0;
            await foreach (var id in scope.ServiceProvider.GetRequiredService<TranscriptCompactor>().CandidatesAsync(recompressGzip: false, stoppingToken))
            {
                await _queue.EnqueueAsync(id, stoppingToken);
                queued++;
            }

            activity.Items(queued).Outcome(ProtostarOutcome.Ok);
            _logger.CompactionRecovered(queued);
        }
        catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
        {
            ProtostarTelemetry.RecordFailure(activity, ex);
            _logger.CompactionRecoveryFailed(ex);
        }
    }
}
