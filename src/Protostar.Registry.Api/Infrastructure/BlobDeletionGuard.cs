using Microsoft.EntityFrameworkCore;

namespace Protostar.Registry.Api.Infrastructure;

/// <summary>Asked by background work just before it deletes blobs: does this build still know the database that says which blobs are in use, and is the store still that database's?</summary>
/// <remarks>
/// <para>
/// The schema is checked when the registry starts (<see cref="SchemaMigration"/>), but a deploy can migrate the database while
/// an older instance still serves (a rolling deploy, a scheduled command already running). A newer release may keep
/// references to blobs where this build does not look, and this build would then delete live content (registry#273).
/// <see cref="Sessions.OrphanChunkBlobSweep"/> and <see cref="Sessions.TranscriptCompactor"/> ask here.
/// </para>
/// <para>
/// <b>Ask after reading the references, never before.</b> A migration and its history row commit together, so a history read
/// after the references that shows nothing unknown proves the references were read from a schema this build knows. Asked
/// first, a migration could commit between the answer and the read.
/// </para>
/// <para>
/// Ownership is checked when the registry starts too (<see cref="ObjectStoreOwnership"/>), and can also change while it serves:
/// an operator adopts the bucket for another database, or a volume is unmounted. What this database does not reference is then
/// another's content, so the marker is read again before deleting (registry#274).
/// </para>
/// <para><c>Database:Migrate=off</c> skips the schema check, as it does everywhere, and never the ownership check.</para>
/// </remarks>
public sealed class BlobDeletionGuard
{
    private readonly RegistryDbContext _db;
    private readonly IBlobStore _blobs;
    private readonly MigrationMode _mode;
    private readonly ILogger<BlobDeletionGuard> _logger;

    public BlobDeletionGuard(RegistryDbContext db, IBlobStore blobs, IConfiguration configuration, ILogger<BlobDeletionGuard> logger)
    {
        _db = db;
        _blobs = blobs;
        // Program has already refused a value that does not parse.
        SchemaMigration.TryReadMode(configuration, out _mode, out _);
        _logger = logger;
    }

    /// <summary>Whether this build knows the schema (<see cref="KnowsSchemaAsync"/>) and the store's marker holds the id this database recorded; logs one warning when not.</summary>
    /// <param name="work">What stops when the answer is no, for the warning: "The orphan sweep".</param>
    /// <param name="cancellationToken">Cancels the check.</param>
    public async Task<bool> MayDeleteAsync(string work, CancellationToken cancellationToken)
    {
        if (!await KnowsSchemaAsync(work, cancellationToken))
            return false;
        if (await ObjectStoreOwnership.IsRecognisedAsync(_db, _blobs, cancellationToken))
            return true;
        _logger.StoppedByForeignStore(work);
        return false;
    }

    /// <summary>Whether this build knows every migration the database has; logs one warning when it does not.</summary>
    /// <param name="work">What stops when the answer is no, for the warning: "The orphan sweep".</param>
    /// <param name="cancellationToken">Cancels the check.</param>
    public async Task<bool> KnowsSchemaAsync(string work, CancellationToken cancellationToken)
    {
        if (_mode == MigrationMode.Off)
            return true;

        var unknown = SchemaMigration.UnknownMigrations(
            _db.Database.GetMigrations(), await _db.Database.GetAppliedMigrationsAsync(cancellationToken));
        if (unknown.Count == 0)
            return true;
        _logger.StoppedByNewerSchema(work, ApiInfo.Version, unknown.Count, string.Join(", ", unknown));
        return false;
    }
}
