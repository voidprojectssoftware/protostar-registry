namespace Protostar.Registry.Api.Infrastructure;

/// <summary>The cross-cutting log lines (domain events, schema migration, startup), source-generated (ADR 0011).</summary>
internal static partial class InfrastructureLog
{
    /// <remarks>The event's type name and its Guid properties only, never the record: its <c>ToString()</c> would print every field, a git remote URL among them.</remarks>
    [LoggerMessage(Level = LogLevel.Information, Message = "Domain event raised: {EventType} {EventIds}")]
    public static partial void DomainEventRaised(this ILogger logger, string eventType, string eventIds);

    [LoggerMessage(Level = LogLevel.Critical, Message = "{Setting} is validate and the database is missing {Count} migration(s) this build needs: {Migrations}. " +
        "Refusing to start, and nothing was changed. Apply them first (run this image with the argument migrate), or set it to apply.")]
    public static partial void MigrationsMissing(this ILogger logger, string setting, int count, string migrations);

    [LoggerMessage(Level = LogLevel.Critical, Message = "The database is missing {Count} migration(s) this build needs: {Migrations}. Refusing to sweep: " +
        "the command deletes what the database does not reference, so it never migrates one, and nothing was listed, deleted or changed. " +
        "If the database should not be empty or behind, check that the connection string names this registry's database. Otherwise migrate it first " +
        "(start the registry, or run this image with the argument migrate).")]
    public static partial void SweepNeedsCurrentSchema(this ILogger logger, int count, string migrations);

    [LoggerMessage(Level = LogLevel.Information, Message = "The database is up to date; nothing to apply.")]
    public static partial void NothingToMigrate(this ILogger logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "Another copy of the registry is checking or migrating the schema; waiting for it to finish.")]
    public static partial void WaitingForMigrationLock(this ILogger logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "Applied {Count} migration(s): {Migrations}.")]
    public static partial void MigrationsApplied(this ILogger logger, int count, string migrations);

    [LoggerMessage(Level = LogLevel.Critical, Message = "This database was migrated by a newer registry than this one ({Version}). It has {Count} migration(s) this " +
        "build does not know: {Migrations}. Refusing to start, and nothing was changed. Run the newer release " +
        "again, or restore the backup taken before updating to it (on a home server: ./registry.sh rollback).")]
    public static partial void NewerSchema(this ILogger logger, string version, int count, string migrations);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Work} stopped and deletes nothing more: a newer registry than this one ({Version}) migrated this database while " +
        "this one was running. It has {Count} migration(s) this build does not know: {Migrations}. Blobs this build sees no reference to may be in use. " +
        "Stop this instance once the newer release serves.")]
    public static partial void StoppedByNewerSchema(this ILogger logger, string work, string version, int count, string migrations);

    /// <remarks>Only for a command that exports its telemetry: the runtime writes the exception to stderr either way.</remarks>
    [LoggerMessage(Level = LogLevel.Error, Message = "The {Command} command failed.")]
    public static partial void CommandFailed(this ILogger logger, Exception exception, string command);

    /// <remarks>The error is the registry's own sentence naming the setting and the values it takes.</remarks>
    [LoggerMessage(Level = LogLevel.Critical, Message = "{Error}")]
    public static partial void InvalidMigrationMode(this ILogger logger, string error);

    [LoggerMessage(Level = LogLevel.Critical, Message = "The folder ObjectStore:Root names has no store marker, and {Reason}: the volume looks unmounted, or this is " +
        "not the folder this registry wrote to. Refusing to start, and nothing was changed. Mount the registry's folder there. If this is " +
        "the right folder on purpose (blobs copied in from a bucket or a backup), run this image once with the argument {Command}, then start it.")]
    public static partial void ObjectStoreFolderUnmarked(this ILogger logger, string reason, string command);

    [LoggerMessage(Level = LogLevel.Critical, Message = "The bucket ObjectStore:Bucket names has no store marker, and {Reason}: it does not look like this database's " +
        "bucket. Refusing to start, and nothing was changed. Check that ObjectStore:Bucket, ObjectStore:ServiceUrl and the connection string name " +
        "the same registry's bucket and database. If this is the right bucket on purpose (restored from a backup, or its content was copied in), " +
        "run this image once with the argument {Command}, then start it.")]
    public static partial void ObjectStoreBucketUnmarked(this ILogger logger, string reason, string command);

    [LoggerMessage(Level = LogLevel.Critical, Message = "The {Store} names belongs to another registry database: its store marker holds {MarkerId}, " +
        "and this database recorded {RecordedId}. Refusing to start, and nothing in it was changed. Give this registry its own, or, if this " +
        "is the right one on purpose (this database was restored from a backup), run this image once with the argument {Command}, then start it.")]
    public static partial void ObjectStoreForeign(this ILogger logger, string store, string markerId, string recordedId, string command);

    [LoggerMessage(Level = LogLevel.Critical, Message = "The store marker of the {Store} names could not be read, so the registry cannot tell whether it is this " +
        "database's. Refusing to start, and nothing was changed. Check that the object store is running and reachable, that it exists, and that the " +
        "credentials may read and list it.")]
    public static partial void ObjectStoreUnreadable(this ILogger logger, Exception exception, string store);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The {Store} names does not answer yet. Waiting up to {Seconds} seconds for it before starting.")]
    public static partial void WaitingForObjectStore(this ILogger logger, string store, int seconds);

    [LoggerMessage(Level = LogLevel.Critical, Message = "The {Store} names has no store marker yet. A command that deletes does not decide whose it is: start the " +
        "registry on it once, then run this again. Nothing was listed for deletion or changed.")]
    public static partial void ObjectStoreNotTakenYet(this ILogger logger, string store);

    /// <remarks>The check's own Critical line, just before it, says what was wrong.</remarks>
    [LoggerMessage(Level = LogLevel.Error, Message = "The startup checks refused this registry's database or object store. This instance answers 503 to every " +
        "request that needs either, and reads and writes nothing. After {Seconds} seconds the next such request checks again.")]
    public static partial void StartupChecksRefused(this ILogger logger, int seconds);

    [LoggerMessage(Level = LogLevel.Error, Message = "The startup checks could not be completed: the database or the object store did not answer as expected. Requests that need " +
        "either are answered 503 and nothing is read or written until a later request completes the checks.")]
    public static partial void StartupChecksNotCompleted(this ILogger logger, Exception? exception);

    [LoggerMessage(Level = LogLevel.Information, Message = "A new install: the {Store} names is this database's object store, store id {StoreId}.")]
    public static partial void ObjectStoreTaken(this ILogger logger, string store, Guid storeId);

    [LoggerMessage(Level = LogLevel.Information, Message = "The {Store} names had no store marker and holds {Found} of {Sampled} blobs checked of those this database " +
        "references, so it is this database's object store. It now has a marker, store id {StoreId}.")]
    public static partial void ObjectStoreRecognisedByContent(this ILogger logger, string store, int found, int sampled, Guid storeId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The operator adopted the {Store} names as this database's object store, store id {StoreId}.")]
    public static partial void ObjectStoreAdopted(this ILogger logger, string store, Guid storeId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Work} stopped and deletes nothing more: the object store's marker no longer holds the id this database recorded. " +
        "Another registry was given the store, or it was emptied or unmounted. Stop this instance; its next start says what is wrong.")]
    public static partial void StoppedByForeignStore(this ILogger logger, string work);

    /// <remarks>The route's pattern, as it is mapped: never the request's path, which holds what the caller typed.</remarks>
    [LoggerMessage(Level = LogLevel.Warning, Message = "A request to {Route} would have opened a database connection without proof, and was answered 401. A route that " +
        "queries must first check a cookie, token or code the registry made (ADR 0017 section 8).")]
    public static partial void ProofRequired(this ILogger logger, string route);
}
