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

    [LoggerMessage(Level = LogLevel.Information, Message = "The database is up to date; nothing to apply.")]
    public static partial void NothingToMigrate(this ILogger logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "Applied {Count} migration(s): {Migrations}.")]
    public static partial void MigrationsApplied(this ILogger logger, int count, string migrations);

    [LoggerMessage(Level = LogLevel.Critical, Message = "This database was migrated by a newer registry than this one ({Version}). It has {Count} migration(s) this " +
        "build does not know: {Migrations}. Refusing to start, and nothing was changed. Run the newer release " +
        "again, or restore the backup taken before updating to it (on a home server: ./registry.sh rollback).")]
    public static partial void NewerSchema(this ILogger logger, string version, int count, string migrations);

    /// <remarks>The error is the registry's own sentence naming the setting and the values it takes.</remarks>
    [LoggerMessage(Level = LogLevel.Critical, Message = "{Error}")]
    public static partial void InvalidMigrationMode(this ILogger logger, string error);
}
