using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Protostar.Registry.Api.Infrastructure;

namespace Protostar.Registry.Api.Sessions;

/// <summary>One pass of the sweep that deletes transcript chunk blobs no chunk row references.</summary>
/// <remarks>
/// <para>
/// Walks the store's listing under <see cref="TranscriptChunk.BlobKeyPrefix"/> a page at a time, asks the
/// database in one query which of that page's keys are referenced, and deletes what
/// <see cref="OrphanChunkBlobPolicy"/> calls orphans. Memory stays bounded by one page, whatever the number
/// of chunk rows or blobs.
/// </para>
/// <para>
/// Safe to run on several API instances at once without coordination. A key is generated fresh for each
/// append and never reused, and a referenced key only stops being referenced when its rows are deleted, so
/// every instance reaches the same verdict about a key, and deleting a key another instance already deleted
/// succeeds. What protects a blob whose row has not committed yet is the grace period, not locking.
/// </para>
/// <para>
/// To a database that references no chunk blob at all, every blob is an orphan, and the likely reason is that the
/// registry was pointed at the wrong database or the wrong store. So the pass then deletes nothing and stops at the first
/// blob it would have deleted (registry#271). The same statement that finds a page's referenced keys answers whether there
/// are any, so both come from one snapshot, and one page that saw none stops the pass for good: a session pushed while it
/// runs does not turn the rest of a foreign store into orphans. The guard knows nothing more than that. Once a wrongly
/// paired database has a session of its own, the next pass sweeps.
/// </para>
/// <para>
/// A deploy can migrate the database while this build still runs, and the newer release may reference blobs where this build
/// does not look. So each page, after its references are read and before anything is deleted, asks
/// <see cref="BlobDeletionGuard"/>, and the pass stops at the first page that finds a migration this build does not know
/// (registry#273), or a store whose marker is no longer this database's (registry#274). What is
/// left is a migration that commits while one page's orphans are being deleted; the rule on moving blob references in
/// <c>AGENTS.md</c> covers it.
/// </para>
/// </remarks>
public sealed class OrphanChunkBlobSweep
{
    private readonly RegistryDbContext _db;
    private readonly IBlobStore _blobs;
    private readonly BlobDeletionGuard _guard;
    private readonly ObjectStoreOptions _options;
    private readonly ILogger<OrphanChunkBlobSweep> _logger;

    public OrphanChunkBlobSweep(
        RegistryDbContext db, IBlobStore blobs, BlobDeletionGuard guard, IOptions<ObjectStoreOptions> options, ILogger<OrphanChunkBlobSweep> logger)
    {
        _db = db;
        _blobs = blobs;
        _guard = guard;
        _options = options.Value;
        _logger = logger;
    }

    /// <summary>Runs one pass over the whole store and returns what it saw and deleted.</summary>
    public async Task<OrphanChunkBlobSweepResult> RunAsync(CancellationToken cancellationToken)
    {
        var listed = 0;
        var deleted = 0;
        var sawNoReferences = false;
        await foreach (var page in _blobs.ListAsync(TranscriptChunk.BlobKeyPrefix, cancellationToken))
        {
            listed += page.Count;
            var keys = page.Select(b => b.Key).ToList();
            // Plus any one key of the whole table, in the same statement: an empty answer means the database references nothing.
            var referenced = await _db.TranscriptChunks.AsNoTracking()
                .Where(c => keys.Contains(c.BlobKey))
                .Select(c => c.BlobKey)
                .Concat(_db.TranscriptChunks.Select(c => c.BlobKey).OrderBy(key => key).Take(1))
                .ToListAsync(cancellationToken);
            sawNoReferences |= referenced.Count == 0;

            // After the references, not before: see BlobDeletionGuard.
            if (!await _guard.MayDeleteAsync("The orphaned chunk blob sweep", cancellationToken))
                return new OrphanChunkBlobSweepResult(listed, deleted, Stopped: true);

            var orphans = OrphanChunkBlobPolicy.SelectOrphans(
                page.Select(b => (b.Key, b.LastModified)), referenced.ToHashSet(StringComparer.Ordinal),
                DateTimeOffset.UtcNow, _options.OrphanSweepGrace);
            if (sawNoReferences && orphans.Count > 0)
            {
                _logger.OrphanSweepStopped(deleted);
                return new OrphanChunkBlobSweepResult(listed, deleted, Stopped: true);
            }

            foreach (var key in orphans)
            {
                await _blobs.DeleteAsync(key, cancellationToken);
                _logger.DeletedOrphanChunkBlob(key);
                deleted++;
            }
        }

        _logger.OrphanSweepFinished(listed, deleted);
        return new OrphanChunkBlobSweepResult(listed, deleted, Stopped: false);
    }
}

/// <summary>What one sweep pass did.</summary>
/// <param name="Listed">Chunk blobs the store listed.</param>
/// <param name="Deleted">Orphans among them that the pass deleted; another instance sweeping at the same time may have deleted some of them first.</param>
/// <param name="Stopped">Whether the pass stopped early because the database referenced no chunk blob while the store held old ones, because a newer registry migrated the database, or because the store is no longer this database's.</param>
public sealed record OrphanChunkBlobSweepResult(int Listed, int Deleted, bool Stopped);

/// <summary>Runs <see cref="OrphanChunkBlobSweep"/> at startup and then every <see cref="ObjectStoreOptions.OrphanSweepInterval"/>.</summary>
/// <remarks>A failed pass is logged and the next one runs on schedule; one bad pass should not stop sweeping for the life of the process.</remarks>
public sealed class OrphanChunkBlobSweepService : BackgroundService
{
    private readonly IServiceScopeFactory _scopes;
    private readonly TimeSpan _interval;
    private readonly ILogger<OrphanChunkBlobSweepService> _logger;

    public OrphanChunkBlobSweepService(IServiceScopeFactory scopes, IOptions<ObjectStoreOptions> options, ILogger<OrphanChunkBlobSweepService> logger)
    {
        _scopes = scopes;
        _interval = options.Value.OrphanSweepInterval;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(_interval);
        do
        {
            using var activity = ProtostarTelemetry.StartPass<OrphanChunkBlobSweepService>();
            try
            {
                await using var scope = _scopes.CreateAsyncScope();
                var result = await scope.ServiceProvider.GetRequiredService<OrphanChunkBlobSweep>().RunAsync(stoppingToken);
                activity.Items(result.Deleted).Outcome(result.Stopped ? ProtostarOutcome.Skipped : ProtostarOutcome.Ok);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                ProtostarTelemetry.RecordFailure(activity, ex);
                _logger.OrphanSweepFailed(ex, _interval);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
