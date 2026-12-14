using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Protostar.Registry.Api.Infrastructure;

/// <summary>What <see cref="ObjectStoreFolderCheck"/> concludes about the folder <c>ObjectStore:Root</c> names.</summary>
public enum ObjectStoreFolderVerdict
{
    /// <summary>The folder's marker holds the id this database recorded: start.</summary>
    Recognised,

    /// <summary>The database recorded no folder, and neither it nor the folder holds content: a new install, which takes the folder as its own.</summary>
    NewInstall,

    /// <summary>The folder has no marker, but it holds blobs, or the database holds chunk rows or recorded a folder: it looks unmounted or wrong. Refuse.</summary>
    MarkerMissing,

    /// <summary>The folder's marker holds an id this database did not record: another database's folder. Refuse.</summary>
    MarkerForeign,
}

/// <summary>Refuses to start the <c>filesystem</c> object store on a folder that is not the one this database's blobs are in (ADR 0013).</summary>
/// <remarks>
/// <para>
/// A volume that is not mounted leaves <see cref="ObjectStoreOptions.Root"/> an empty folder on the container's own disk. A
/// registry that started there would write new session chunks that vanish with the container, and fail every read of an
/// older one; one started on another database's folder would have its orphan sweep delete that database's blobs. So the
/// folder carries a hidden marker file holding a random id, the database records the same id
/// (<see cref="ObjectStoreFolder"/>), and the registry starts only when they agree.
/// </para>
/// <para>
/// A database that has recorded no folder, beside a folder with no blobs, with no chunk rows, is a new install: it gets a
/// marker (the folder's own id, if it already had one) and the database records it. Once a database has recorded a folder,
/// it starts only on the folder whose marker holds that id, even with no sessions yet, because an empty folder without the
/// marker is what an unmounted volume looks like. Anything else is refused, and only the operator can take a folder on
/// deliberately, with the <c>adopt-object-store-folder</c> command (<see cref="AdoptAsync"/>):
/// after copying blobs in from a bucket or a backup, or restoring a database without the folder's marker.
/// </para>
/// <para>
/// The marker is written at start, not by <see cref="FileSystemBlobStore"/>'s first put, so the store stays a plain
/// <see cref="IBlobStore"/> with no database behind it. Its name starts with <c>.</c>, so listings skip it and no key can
/// name it. Nothing here runs for the <c>s3</c> provider.
/// </para>
/// </remarks>
public static class ObjectStoreFolderCheck
{
    /// <summary>The marker's file name, at the root of <see cref="ObjectStoreOptions.Root"/>.</summary>
    public const string MarkerName = ".protostar-store-id";

    /// <summary>The operator command that takes the configured folder as this database's own.</summary>
    public const string AdoptCommand = "adopt-object-store-folder";

    /// <summary>Decides what to do about the folder from what it and the database hold.</summary>
    /// <param name="recorded">The id this database recorded, or <c>null</c> for none.</param>
    /// <param name="marker">The id the folder's marker holds, or <c>null</c> when it has none.</param>
    /// <param name="folderHasBlobs">Whether the folder holds any blob.</param>
    /// <param name="databaseHasChunks">Whether the database holds any transcript chunk row.</param>
    public static ObjectStoreFolderVerdict Judge(Guid? recorded, Guid? marker, bool folderHasBlobs, bool databaseHasChunks)
    {
        if (recorded is not null && recorded == marker)
            return ObjectStoreFolderVerdict.Recognised;

        // A database that recorded a folder has had one: an empty folder without the marker is that folder unmounted,
        // even before any session was stored. Only the operator can move it to another folder (AdoptAsync).
        if (recorded is null && !folderHasBlobs && !databaseHasChunks)
            return ObjectStoreFolderVerdict.NewInstall;
        return marker is null ? ObjectStoreFolderVerdict.MarkerMissing : ObjectStoreFolderVerdict.MarkerForeign;
    }

    /// <summary>Checks the folder before the registry serves or runs a command that reads blobs, taking it on for a new install.</summary>
    /// <returns><see langword="false"/> when the registry must not start; the refusal is logged and nothing was changed.</returns>
    public static async Task<bool> CheckForStartAsync(IServiceProvider services, CancellationToken cancellationToken = default)
    {
        var options = services.GetRequiredService<IOptions<ObjectStoreOptions>>().Value;
        if (ObjectStoreProviders.Normalize(options.Provider) != ObjectStoreProviders.FileSystem)
            return true;

        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<RegistryDbContext>();
        var logger = Logger(scope.ServiceProvider);
        var root = options.Root!;

        var recorded = await db.ObjectStoreFolders.SingleOrDefaultAsync(cancellationToken);
        var marker = ReadMarker(root);
        var firstPage = await scope.ServiceProvider.GetRequiredService<IBlobStore>().ListPageAsync("", null, cancellationToken);
        var folderHasBlobs = firstPage.Blobs.Count > 0;
        var databaseHasChunks = await db.TranscriptChunks.AnyAsync(cancellationToken);

        switch (Judge(recorded?.StoreId, marker, folderHasBlobs, databaseHasChunks))
        {
            case ObjectStoreFolderVerdict.Recognised:
                return true;

            case ObjectStoreFolderVerdict.MarkerMissing:
                logger.ObjectStoreFolderUnmarked(
                    folderHasBlobs ? "the folder holds blobs" : databaseHasChunks ? "the database holds session content" : "this database has used a folder before",
                    AdoptCommand);
                return false;

            case ObjectStoreFolderVerdict.MarkerForeign:
                logger.ObjectStoreFolderForeign(marker!.Value, recorded?.StoreId.ToString() ?? "none", AdoptCommand);
                return false;

            default:
                var storeId = await RecordAsync(db, marker ?? Guid.NewGuid(), cancellationToken);
                if (marker != storeId)
                    WriteMarker(root, storeId);
                logger.ObjectStoreFolderTaken(storeId);
                return true;
        }
    }

    /// <summary>The <c>adopt-object-store-folder</c> operator command: takes the configured folder as this database's own, whatever it holds.</summary>
    /// <remarks>
    /// A fresh id goes in a new marker and in the database, so any other database that had the folder no longer
    /// recognises it. The schema must be current; run it with the same configuration as the registry, then start it.
    /// </remarks>
    public static async Task<int> AdoptAsync(IServiceProvider services, TextWriter output, CancellationToken cancellationToken = default)
    {
        var options = services.GetRequiredService<IOptions<ObjectStoreOptions>>().Value;
        if (ObjectStoreProviders.Normalize(options.Provider) != ObjectStoreProviders.FileSystem)
        {
            await output.WriteLineAsync($"{AdoptCommand} is for ObjectStore:Provider=filesystem; this registry uses '{options.Provider}'. Nothing was changed.");
            return 1;
        }

        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<RegistryDbContext>();
        var storeId = Guid.NewGuid();
        var recorded = await db.ObjectStoreFolders.SingleOrDefaultAsync(cancellationToken);
        if (recorded is null)
            db.Add(ObjectStoreFolder.Record(storeId, DateTimeOffset.UtcNow));
        else
            recorded.Adopt(storeId, DateTimeOffset.UtcNow);

        // Marker first: if the save then fails, the registry still refuses, which is the state the operator started from.
        WriteMarker(options.Root!, storeId);
        await db.SaveChangesAsync(cancellationToken);
        Logger(scope.ServiceProvider).ObjectStoreFolderAdopted(storeId);
        await output.WriteLineAsync($"Adopted the folder ObjectStore:Root names as this database's object store (store id {storeId}). Start the registry as usual.");
        return 0;
    }

    // Records the id for a new install and returns the id the database holds after: another instance starting at the same
    // moment may have recorded its own first, and then that one is the folder's.
    private static async Task<Guid> RecordAsync(RegistryDbContext db, Guid storeId, CancellationToken cancellationToken)
    {
        db.Add(ObjectStoreFolder.Record(storeId, DateTimeOffset.UtcNow));
        try
        {
            await db.SaveChangesRacingAsync(cancellationToken);
            return storeId;
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            db.ChangeTracker.Clear();
            return (await db.ObjectStoreFolders.SingleAsync(cancellationToken)).StoreId;
        }
    }

    /// <summary>The id the marker holds, <c>null</c> when there is no marker, or <see cref="Guid.Empty"/> for one that holds no id, which matches nothing recorded.</summary>
    private static Guid? ReadMarker(string root)
    {
        var path = Path.Combine(root, MarkerName);
        if (!File.Exists(path))
            return null;
        return Guid.TryParse(File.ReadAllText(path).Trim(), out var id) ? id : Guid.Empty;
    }

    // Written beside and renamed over, as a blob is, so a crash never leaves half a marker.
    private static void WriteMarker(string root, Guid storeId)
    {
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, MarkerName);
        var temp = Path.Combine(root, $"{MarkerName}.{Guid.NewGuid():N}.tmp");
        using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write))
        {
            file.Write(System.Text.Encoding.ASCII.GetBytes(storeId.ToString("D") + "\n"));
            file.Flush(flushToDisk: true);
        }

        File.Move(temp, path, overwrite: true);
    }

    private static ILogger Logger(IServiceProvider services) =>
        services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(ObjectStoreFolderCheck).FullName!);
}
