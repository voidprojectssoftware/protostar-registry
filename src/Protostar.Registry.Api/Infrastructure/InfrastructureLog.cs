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

    /// <remarks>The error is the registry's own sentence naming the setting and the values it takes.</remarks>
    [LoggerMessage(Level = LogLevel.Critical, Message = "{Error}")]
    public static partial void InvalidMigrationMode(this ILogger logger, string error);

    [LoggerMessage(Level = LogLevel.Critical, Message = "The folder ObjectStore:Root names has no store marker, but {Holder}: the volume looks unmounted, or this is " +
        "not the folder this registry wrote to. Refusing to start, and nothing was changed. Mount the registry's folder there. If this is " +
        "the right folder on purpose (blobs copied in from a bucket or a backup), run this image once with the argument {Command}, then start it.")]
    public static partial void ObjectStoreFolderUnmarked(this ILogger logger, string holder, string command);

    [LoggerMessage(Level = LogLevel.Critical, Message = "The folder ObjectStore:Root names belongs to another registry database: its store marker holds {MarkerId}, " +
        "and this database recorded {RecordedId}. Refusing to start, and nothing was changed. Mount this registry's own folder there. If this " +
        "is the right folder on purpose, run this image once with the argument {Command}, then start it.")]
    public static partial void ObjectStoreFolderForeign(this ILogger logger, Guid markerId, string recordedId, string command);

    [LoggerMessage(Level = LogLevel.Information, Message = "A new install: the folder ObjectStore:Root names is this database's object store, store id {StoreId}.")]
    public static partial void ObjectStoreFolderTaken(this ILogger logger, Guid storeId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The operator adopted the folder ObjectStore:Root names as this database's object store, store id {StoreId}.")]
    public static partial void ObjectStoreFolderAdopted(this ILogger logger, Guid storeId);
}
