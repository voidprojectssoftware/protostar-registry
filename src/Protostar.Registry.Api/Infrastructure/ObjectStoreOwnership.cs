using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Protostar.Registry.Api.Infrastructure;

/// <summary>What <see cref="ObjectStoreOwnership"/> concludes about the configured folder or bucket.</summary>
public enum ObjectStoreVerdict
{
    /// <summary>The store's marker holds the id this database recorded: start.</summary>
    Recognised,

    /// <summary>Neither the store nor the database holds content or a claim: a new install, which takes the store as its own.</summary>
    NewInstall,

    /// <summary>The store has no marker yet, but it holds the blobs this database references: an install from before markers, which takes the store as its own.</summary>
    BelongsTogether,

    /// <summary>The store has no marker, and nothing shows that it is this database's: it looks unmounted, emptied or wrong. Refuse.</summary>
    MarkerMissing,

    /// <summary>The store's marker holds an id this database did not record: another database's store. Refuse.</summary>
    MarkerForeign,
}

/// <summary>How a check of the store ended (<see cref="ObjectStoreOwnership.CheckScopeAsync"/>).</summary>
internal enum ObjectStoreCheck
{
    /// <summary>The store is this database's.</summary>
    Passed,

    /// <summary>It is not, or nothing shows that it is.</summary>
    Refused,

    /// <summary>The marker could not be read, so nothing is known about the store.</summary>
    Unreadable,
}

/// <summary>What an unmarked store and the database hold, for <see cref="ObjectStoreOwnership.Judge"/>.</summary>
/// <param name="StoreHasBlobs">Whether the store holds any blob. Only looked up when <paramref name="Sampled"/> is 0.</param>
/// <param name="Sampled">How many of the blobs the database references were looked for; 0 when it references none.</param>
/// <param name="Found">How many of those the store holds.</param>
public readonly record struct ObjectStoreEvidence(bool StoreHasBlobs, int Sampled, int Found)
{
    /// <summary>Whether the store holds more than half of the sampled blobs.</summary>
    /// <remarks>
    /// Every blob key ends in a random id, so one match already shows the store held this database's content. More than half
    /// also shows that it still does: a few lost blobs do not stop a healthy registry, and a store that lost most of them, or a
    /// database restored from long before it, is the operator's decision.
    /// </remarks>
    public bool HoldsWhatTheDatabaseReferences => Found * 2 > Sampled;
}

/// <summary>Refuses to run on an object store, a folder or a bucket, that is not the one this database's blobs are in (ADR 0013, ADR 0016).</summary>
/// <remarks>
/// <para>
/// To a database, every blob it does not reference is an orphan that the sweep deletes, so a registry on another database's
/// store would empty it; and one on an unmounted volume or an empty bucket would fail every read. So the store carries a
/// marker holding a random id (<see cref="IBlobStore.ReadMarkerAsync"/>), the database records the same id
/// (<see cref="ObjectStoreRecord"/>), and the registry starts only when they agree. That is one small read of the store.
/// </para>
/// <para>
/// A store with no marker, beside a database that has not had one of its kind, is taken as the database's own in two cases:
/// neither holds content (a new install), or the store holds the blobs the database references (an install from before
/// buckets had markers). Anything else is refused, and only the operator can take the store on, with the
/// <c>adopt-object-store</c> command (<see cref="AdoptAsync"/>).
/// </para>
/// <para>
/// Taking a store is three steps, each safe to repeat: record the id, write the marker, note that the marker is there
/// (<see cref="ObjectStoreRecord.MarkedAt"/>). A start that dies in between is finished by the next one. Instances of one
/// registry starting together agree on the id through the database's one row, and so write the same marker. Two registries
/// taking one bucket at the same moment read the marker back, so one of them is refused, at once or at its next start;
/// meanwhile <see cref="BlobDeletionGuard"/> keeps that one from deleting.
/// </para>
/// </remarks>
public static class ObjectStoreOwnership
{
    /// <summary>The operator command that takes the configured store as this database's own.</summary>
    public const string AdoptCommand = "adopt-object-store";

    /// <summary>The command's name from when only folders had markers; it still refuses any other provider.</summary>
    public const string AdoptFolderCommand = "adopt-object-store-folder";

    /// <summary>How many of the database's blobs are looked for in a store without a marker, one small request each.</summary>
    private const int SampleSize = 10;

    /// <summary>How long a start waits for a store that does not answer.</summary>
    /// <remarks>An object store started beside the registry (<c>registry.sh update</c>, a rebooted server) takes a few seconds before it serves.</remarks>
    private static readonly TimeSpan StoreWait = TimeSpan.FromSeconds(30);

    /// <summary>Decides what to do about the store from what it and the database hold.</summary>
    /// <param name="recorded">The id this database recorded, or <c>null</c> for none.</param>
    /// <param name="marker">The id the store's marker holds, or <c>null</c> when it has none.</param>
    /// <param name="hadMarker">Whether this database has seen its id in a store of this kind before.</param>
    /// <param name="evidence">What the store and the database hold.</param>
    /// <param name="folder">Whether the store is a folder. A new install takes an empty folder that kept a marker, whose database was deleted; an empty bucket with a marker may be another new registry's.</param>
    public static ObjectStoreVerdict Judge(Guid? recorded, Guid? marker, bool hadMarker, ObjectStoreEvidence evidence, bool folder)
    {
        if (recorded is not null && recorded == marker)
            return ObjectStoreVerdict.Recognised;

        var bothEmpty = evidence is { StoreHasBlobs: false, Sampled: 0 };
        if (marker is not null)
            return folder && recorded is null && bothEmpty ? ObjectStoreVerdict.NewInstall : ObjectStoreVerdict.MarkerForeign;

        // A database that has had a marked store: one without the marker is that store unmounted or emptied, or another one,
        // even before any session was stored.
        if (hadMarker)
            return ObjectStoreVerdict.MarkerMissing;
        if (bothEmpty)
            return ObjectStoreVerdict.NewInstall;
        return evidence.HoldsWhatTheDatabaseReferences ? ObjectStoreVerdict.BelongsTogether : ObjectStoreVerdict.MarkerMissing;
    }

    /// <summary>Checks the store before the registry serves or runs a command that uses it.</summary>
    /// <param name="services">The host's services.</param>
    /// <param name="mayTake">Whether to take a store that is plainly this database's but not marked yet. A command that only deletes passes <see langword="false"/> and is refused instead.</param>
    /// <param name="cancellationToken">Cancels the check.</param>
    /// <returns><see langword="false"/> when the registry must not run; the refusal is logged and the store was not changed.</returns>
    public static async Task<bool> CheckAsync(IServiceProvider services, bool mayTake = true, CancellationToken cancellationToken = default)
    {
        await using var scope = services.CreateAsyncScope();
        return await CheckScopeAsync(scope.ServiceProvider, mayTake, StoreWait, cancellationToken) == ObjectStoreCheck.Passed;
    }

    /// <summary><see cref="CheckAsync"/> in the caller's scope, waiting up to <paramref name="storeWait"/> for a store that does not answer.</summary>
    internal static async Task<ObjectStoreCheck> CheckScopeAsync(IServiceProvider scope, bool mayTake, TimeSpan storeWait, CancellationToken cancellationToken)
    {
        var db = scope.GetRequiredService<RegistryDbContext>();
        var store = scope.GetRequiredService<IBlobStore>();
        var logger = Logger(scope);
        var provider = Provider(scope);

        for (var attempt = 1; ; attempt++)
        {
            Guid? marker;
            try
            {
                marker = await ReadMarkerOnceAvailableAsync(store, provider, storeWait, logger, cancellationToken);
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                logger.ObjectStoreUnreadable(exception, Setting(provider));
                return ObjectStoreCheck.Unreadable;
            }

            var record = await db.ObjectStoreRecords.AsNoTracking().SingleOrDefaultAsync(cancellationToken);
            var hadMarker = record is { MarkedAt: not null } && record.Provider == provider;
            var folder = provider == ObjectStoreProviders.FileSystem;

            // Only where it can change the verdict, so a start on a recognised store reads the marker and nothing else.
            var undecided = marker is null ? !hadMarker : folder && record is null;
            var found = undecided ? await GatherAsync(db, store, cancellationToken) : default;

            var verdict = Judge(record?.StoreId, marker, hadMarker, found, folder);
            if (verdict == ObjectStoreVerdict.Recognised)
            {
                if (!hadMarker)
                    await ConfirmAsync(db, marker!.Value, provider, cancellationToken);
                return ObjectStoreCheck.Passed;
            }

            if (verdict is ObjectStoreVerdict.NewInstall or ObjectStoreVerdict.BelongsTogether)
            {
                if (!mayTake)
                {
                    logger.ObjectStoreNotTakenYet(Setting(provider));
                    return ObjectStoreCheck.Refused;
                }

                var storeId = await ClaimAsync(db, record, marker, provider, cancellationToken);
                if (marker != storeId)
                    await WriteMarkerAsync(store, storeId, cancellationToken);
                marker = await ReadMarkerAsync(store, cancellationToken);
                if (marker == storeId)
                {
                    await ConfirmAsync(db, storeId, provider, cancellationToken);
                    if (verdict == ObjectStoreVerdict.NewInstall)
                        logger.ObjectStoreTaken(Setting(provider), storeId);
                    else
                        logger.ObjectStoreRecognisedByContent(Setting(provider), found.Found, found.Sampled, storeId);
                    return ObjectStoreCheck.Passed;
                }

                // Another registry wrote its own marker in the same moment.
                verdict = ObjectStoreVerdict.MarkerForeign;
            }

            // Once more before refusing: another instance of this registry may have been taking the store between the reads.
            if (attempt == 1)
                continue;

            if (verdict == ObjectStoreVerdict.MarkerForeign)
                logger.ObjectStoreForeign(Setting(provider), marker?.ToString() ?? "none", record?.StoreId.ToString() ?? "none", AdoptCommand);
            else if (folder)
                logger.ObjectStoreFolderUnmarked(Why(hadMarker, found), AdoptCommand);
            else
                logger.ObjectStoreBucketUnmarked(Why(hadMarker, found), AdoptCommand);
            return ObjectStoreCheck.Refused;
        }
    }

    /// <summary>The <c>adopt-object-store</c> operator command: takes the configured store as this database's own, whatever it holds.</summary>
    /// <remarks>
    /// A fresh id goes in the database and in a new marker, so any other database that had the store no longer recognises it.
    /// It says what the store held, so an operator who named the wrong one can see it. The schema must be current; run it with
    /// the same configuration as the registry, then start it.
    /// </remarks>
    /// <param name="services">The host's services.</param>
    /// <param name="command">The name it was called by: <see cref="AdoptCommand"/> or <see cref="AdoptFolderCommand"/>.</param>
    /// <param name="output">Where to write what was done.</param>
    /// <param name="cancellationToken">Cancels the command; running it again finishes it.</param>
    public static async Task<int> AdoptAsync(IServiceProvider services, string command, TextWriter output, CancellationToken cancellationToken = default)
    {
        await using var scope = services.CreateAsyncScope();
        var provider = Provider(scope.ServiceProvider);
        if (command == AdoptFolderCommand && provider != ObjectStoreProviders.FileSystem)
        {
            await output.WriteLineAsync($"{AdoptFolderCommand} is for ObjectStore:Provider=filesystem; this registry uses '{provider}'. Use {AdoptCommand}. Nothing was changed.");
            return 1;
        }

        var db = scope.ServiceProvider.GetRequiredService<RegistryDbContext>();
        var store = scope.ServiceProvider.GetRequiredService<IBlobStore>();
        var before = await ReadMarkerAsync(store, cancellationToken);
        var found = await GatherAsync(db, store, cancellationToken);

        var storeId = Guid.NewGuid();
        await db.ObjectStoreRecords.ExecuteDeleteAsync(cancellationToken);
        db.Add(ObjectStoreRecord.Claim(storeId, provider, DateTimeOffset.UtcNow));
        await db.SaveChangesAsync(cancellationToken);
        await WriteMarkerAsync(store, storeId, cancellationToken);
        await ConfirmAsync(db, storeId, provider, cancellationToken);

        Logger(scope.ServiceProvider).ObjectStoreAdopted(Setting(provider), storeId);
        await output.WriteLineAsync($"Adopted the {Setting(provider)} names as this database's object store (store id {storeId}). Start the registry as usual.");
        await output.WriteLineAsync(found.Sampled > 0
            ? $"It holds {found.Found} of {found.Sampled} blobs checked of those this database references."
            : $"This database references no session content, and the store holds {(found.StoreHasBlobs ? "blobs, which the orphan sweep deletes once the database has a session" : "none")}.");
        if (before is not null)
            await output.WriteLineAsync($"It had the store id {before}: a registry whose database recorded that id now refuses to start on it.");
        return 0;
    }

    /// <summary>Whether the store holds the id this database recorded, now: one small read of each.</summary>
    internal static async Task<bool> IsRecognisedAsync(RegistryDbContext db, IBlobStore store, CancellationToken cancellationToken)
    {
        var marker = await ReadMarkerAsync(store, cancellationToken);
        return marker is not null && await db.ObjectStoreRecords.AnyAsync(r => r.StoreId == marker, cancellationToken);
    }

    private static async Task<ObjectStoreEvidence> GatherAsync(RegistryDbContext db, IBlobStore store, CancellationToken cancellationToken)
    {
        // Spread over the whole history by hash, and the same blobs every time, so a refusal does not come and go.
        var sample = await db.Database.SqlQuery<string>(
            $"""SELECT "BlobKey" AS "Value" FROM "TranscriptChunks" GROUP BY "BlobKey" ORDER BY md5("BlobKey") LIMIT {SampleSize}""")
            .ToListAsync(cancellationToken);
        if (sample.Count == 0)
            return new ObjectStoreEvidence((await store.ListPageAsync("", null, cancellationToken)).Blobs.Count > 0, 0, 0);

        var found = 0;
        foreach (var key in sample)
        {
            // A listing of the whole key is the cheapest way to ask whether it exists: no content is read.
            if ((await store.ListPageAsync(key, null, cancellationToken)).Blobs.Any(b => b.Key == key))
                found++;
        }

        return new ObjectStoreEvidence(found > 0, sample.Count, found);
    }

    // Records the id this database is about to mark the store with, and returns the id the database holds after: another
    // instance starting at the same moment may have recorded its own first, and then that one is the store's.
    private static async Task<Guid> ClaimAsync(
        RegistryDbContext db, ObjectStoreRecord? record, Guid? marker, string provider, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        if (record is null)
        {
            db.Add(ObjectStoreRecord.Claim(marker ?? Guid.NewGuid(), provider, now));
            try
            {
                await db.SaveChangesRacingAsync(cancellationToken);
            }
            catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
            {
            }

            db.ChangeTracker.Clear();
        }
        else if (record.Provider != provider)
        {
            // A row about another kind of store. Only the first instance to get here still finds it.
            var storeId = Guid.NewGuid();
            await db.ObjectStoreRecords.Where(r => r.StoreId == record.StoreId && r.Provider == record.Provider).ExecuteUpdateAsync(
                set => set.SetProperty(r => r.StoreId, storeId).SetProperty(r => r.Provider, provider)
                    .SetProperty(r => r.RecordedAt, now).SetProperty(r => r.MarkedAt, (DateTimeOffset?)null),
                cancellationToken);
        }

        return (await db.ObjectStoreRecords.AsNoTracking().SingleAsync(cancellationToken)).StoreId;
    }

    private static Task<int> ConfirmAsync(RegistryDbContext db, Guid storeId, string provider, CancellationToken cancellationToken)
    {
        DateTimeOffset? now = DateTimeOffset.UtcNow;
        return db.ObjectStoreRecords.Where(r => r.StoreId == storeId).ExecuteUpdateAsync(
            set => set.SetProperty(r => r.Provider, provider).SetProperty(r => r.MarkedAt, now), cancellationToken);
    }

    private static async Task<Guid?> ReadMarkerOnceAvailableAsync(IBlobStore store, string provider, TimeSpan storeWait, ILogger logger, CancellationToken cancellationToken)
    {
        var waiting = System.Diagnostics.Stopwatch.StartNew();
        for (var waited = false; ; waited = true)
        {
            try
            {
                return await ReadMarkerAsync(store, cancellationToken);
            }
            catch (BlobStoreUnavailableException) when (waiting.Elapsed < storeWait)
            {
                if (!waited)
                    logger.WaitingForObjectStore(Setting(provider), (int)storeWait.TotalSeconds);
                await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
            }
        }
    }

    /// <summary>The id the marker holds, <c>null</c> when there is no marker, or <see cref="Guid.Empty"/> for one that holds no id, which matches nothing recorded.</summary>
    private static async Task<Guid?> ReadMarkerAsync(IBlobStore store, CancellationToken cancellationToken)
    {
        var marker = await store.ReadMarkerAsync(cancellationToken);
        if (marker is null)
            return null;
        return Guid.TryParse(marker.Trim(), out var id) ? id : Guid.Empty;
    }

    private static Task WriteMarkerAsync(IBlobStore store, Guid storeId, CancellationToken cancellationToken) =>
        store.WriteMarkerAsync(storeId.ToString("D") + "\n", cancellationToken);

    private static string Why(bool hadMarker, ObjectStoreEvidence found) =>
        hadMarker ? "this database has used a marked one before"
        : found.Sampled == 0 ? "it holds blobs while this database references no session content"
        : $"it holds only {found.Found} of {found.Sampled} blobs checked of those this database references";

    private static string Provider(IServiceProvider services) =>
        ObjectStoreProviders.Normalize(services.GetRequiredService<IOptions<ObjectStoreOptions>>().Value.Provider);

    private static string Setting(string provider) =>
        provider == ObjectStoreProviders.FileSystem ? "folder ObjectStore:Root" : "bucket ObjectStore:Bucket";

    private static ILogger Logger(IServiceProvider services) =>
        services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(ObjectStoreOwnership).FullName!);
}
