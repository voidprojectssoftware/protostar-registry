using System.Diagnostics.CodeAnalysis;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Protostar.Registry.Api.Infrastructure;

/// <summary>What the registry does about its database schema when it starts: the <c>Database:Migrate</c> setting.</summary>
public enum MigrationMode
{
    /// <summary>Apply pending migrations, then serve. The default.</summary>
    Apply,

    /// <summary>Serve only when no migration is pending; otherwise exit naming them. For a deployment that migrates as its own step.</summary>
    Validate,

    /// <summary>Do not look at the schema at all. For a deployment that manages it entirely elsewhere.</summary>
    Off,
}

/// <summary>Brings the database up to this build's schema, checks it, or prints the SQL that would; and refuses a database a newer build migrated.</summary>
/// <remarks>
/// <para>
/// EF Core applies the migrations it knows and ignores any others in the history table, so without the newer-schema
/// check an older build starts silently against a schema it does not understand: the operator rolled the image back
/// but not the database. Every mode but <see cref="MigrationMode.Off"/> compares the history table with the migrations
/// compiled into this build first. A database that is behind (fewer migrations, all known) is the normal upgrade; a
/// database with a migration this build does not know is refused before anything is written.
/// </para>
/// <para>
/// The check costs one read of the history table, which <c>MigrateAsync</c> makes anyway. The script and the
/// migration run in-process, so neither needs the .NET SDK or <c>dotnet ef</c> in the image.
/// </para>
/// <para>
/// Applying (<see cref="MigrationMode.Apply"/> and the <c>migrate</c> command) holds <see cref="MigrationLock"/> from before the check
/// until the migration has committed, so copies that start together migrate one at a time and the later ones find nothing left to
/// apply. EF Core's own lock does not cover that on Postgres (registry#317). Validating and the script only read, and take no lock.
/// </para>
/// </remarks>
public static class SchemaMigration
{
    /// <summary>The configuration key that selects the <see cref="MigrationMode"/>.</summary>
    public const string ModeSetting = "Database:Migrate";

    /// <summary>Reads <see cref="ModeSetting"/>: <c>apply</c> (or unset), <c>validate</c> or <c>off</c>, in any case.</summary>
    /// <returns><see langword="false"/> for any other value, with <paramref name="error"/> naming the three it takes.</returns>
    /// <remarks>
    /// It reports rather than throws, so Program can log the one line and exit 1 once logging exists, in the serve path
    /// and the operator commands alike.
    /// </remarks>
    public static bool TryReadMode(IConfiguration configuration, out MigrationMode mode, [NotNullWhen(false)] out string? error)
    {
        var value = configuration[ModeSetting];
        (mode, error) = value?.Trim().ToLowerInvariant() switch
        {
            null or "" or "apply" => (MigrationMode.Apply, null),
            "validate" => (MigrationMode.Validate, null),
            "off" => (MigrationMode.Off, (string?)null),
            _ => (MigrationMode.Apply, $"{ModeSetting} is '{value}'; it takes apply, validate or off. Refusing to start."),
        };
        return error is null;
    }

    /// <summary>Prepares the schema before the registry serves, as <paramref name="mode"/> says, or logs why it will not.</summary>
    /// <returns><see langword="false"/> when the registry must not start; nothing was changed.</returns>
    public static async Task<bool> PrepareForStartAsync(IServiceProvider services, MigrationMode mode, CancellationToken cancellationToken = default)
    {
        await using var scope = services.CreateAsyncScope();
        return await PrepareScopeAsync(scope.ServiceProvider, mode, cancellationToken);
    }

    /// <summary><see cref="PrepareForStartAsync"/> in the caller's scope, on its <see cref="RegistryDbContext"/> and so on the connection it holds open.</summary>
    internal static async Task<bool> PrepareScopeAsync(IServiceProvider scope, MigrationMode mode, CancellationToken cancellationToken)
    {
        if (mode == MigrationMode.Off)
            return true;

        var database = scope.GetRequiredService<RegistryDbContext>().Database;
        var logger = Logger(scope);
        if (mode == MigrationMode.Apply)
        {
            // The check and the migration under one lock, so a copy that waited sees what the one before it did (MigrationLock).
            await using var migrationLock = await MigrationLock.AcquireAsync(scope, logger, cancellationToken);
            if (!await RefuseNewerSchemaAsync(database, logger, cancellationToken))
                return false;
            await database.MigrateAsync(cancellationToken);
            return true;
        }

        if (!await RefuseNewerSchemaAsync(database, logger, cancellationToken))
            return false;

        var pending = (await database.GetPendingMigrationsAsync(cancellationToken)).ToList();
        if (pending.Count == 0)
            return true;
        logger.MigrationsMissing(ModeSetting, pending.Count, string.Join(", ", pending));
        return false;
    }

    /// <summary>Checks the schema before the <c>sweep-orphan-blobs</c> command, or logs why the command will not run. Never migrates.</summary>
    /// <remarks>
    /// <see cref="MigrationMode.Apply"/> only checks here, as <see cref="MigrationMode.Validate"/> does. The sweep deletes
    /// what the database does not reference, and a schema the command had just created references nothing, so pointed at an
    /// empty database by mistake it would empty the store (registry#271).
    /// </remarks>
    /// <returns><see langword="false"/> when the database is empty, behind or newer; nothing was changed.</returns>
    public static async Task<bool> CheckForSweepAsync(IServiceProvider services, MigrationMode mode, CancellationToken cancellationToken = default)
    {
        if (mode == MigrationMode.Off)
            return true;

        await using var scope = services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<RegistryDbContext>().Database;
        var logger = Logger(scope.ServiceProvider);
        if (!await RefuseNewerSchemaAsync(database, logger, cancellationToken))
            return false;

        var pending = (await database.GetPendingMigrationsAsync(cancellationToken)).ToList();
        if (pending.Count == 0)
            return true;
        logger.SweepNeedsCurrentSchema(pending.Count, string.Join(", ", pending));
        return false;
    }

    /// <summary>The <c>migrate</c> operator command: applies pending migrations and returns the exit code.</summary>
    /// <remarks>It applies whatever <see cref="ModeSetting"/> says, because running it is the operator asking for exactly this.</remarks>
    public static async Task<int> MigrateCommandAsync(IServiceProvider services, CancellationToken cancellationToken = default)
    {
        await using var scope = services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<RegistryDbContext>().Database;
        var logger = Logger(scope.ServiceProvider);
        await using var migrationLock = await MigrationLock.AcquireAsync(scope.ServiceProvider, logger, cancellationToken);
        if (!await RefuseNewerSchemaAsync(database, logger, cancellationToken))
            return 1;

        var pending = (await database.GetPendingMigrationsAsync(cancellationToken)).ToList();
        await database.MigrateAsync(cancellationToken);
        if (pending.Count == 0)
            logger.NothingToMigrate();
        else
            logger.MigrationsApplied(pending.Count, string.Join(", ", pending));
        return 0;
    }

    /// <summary>The <c>migrate --script</c> operator command: writes the SQL that would bring the database up to date, changing nothing.</summary>
    /// <remarks>
    /// The script is idempotent (each migration guarded by a check of the history table), so it is safe to run on the
    /// database it was made from or one that moved on since. It starts from the last migration the database has, so a
    /// reviewer reads only what would change; on an empty database it is the whole schema, and on an up-to-date one a
    /// single SQL comment saying so.
    /// </remarks>
    public static async Task<int> ScriptCommandAsync(IServiceProvider services, TextWriter output, CancellationToken cancellationToken = default)
    {
        await using var scope = services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<RegistryDbContext>().Database;
        if (!await RefuseNewerSchemaAsync(database, Logger(scope.ServiceProvider), cancellationToken))
            return 1;

        var applied = (await database.GetAppliedMigrationsAsync(cancellationToken)).ToList();
        var script = database.GetService<IMigrator>().GenerateScript(
            fromMigration: applied.Count == 0 ? null : applied[^1],
            options: MigrationsSqlGenerationOptions.Idempotent);
        // An up-to-date database gives an empty script; say so, so an empty file is not mistaken for a failure.
        await output.WriteAsync(script.Length > 0 ? script : "-- The database is up to date; there is nothing to apply.\n");
        await output.FlushAsync(cancellationToken);
        return 0;
    }

    /// <summary>The applied migrations, in history order, that are not among this build's.</summary>
    /// <remarks>Empty when the database is current or behind; only a newer build's migrations are returned.</remarks>
    public static IReadOnlyList<string> UnknownMigrations(IEnumerable<string> thisBuild, IEnumerable<string> applied)
    {
        var known = thisBuild.ToHashSet(StringComparer.Ordinal);
        return applied.Where(migration => !known.Contains(migration)).ToList();
    }

    // Logs the refusal and returns false when the database holds migrations this build does not know.
    private static async Task<bool> RefuseNewerSchemaAsync(DatabaseFacade database, ILogger logger, CancellationToken cancellationToken)
    {
        var unknown = UnknownMigrations(database.GetMigrations(), await database.GetAppliedMigrationsAsync(cancellationToken));
        if (unknown.Count == 0)
            return true;
        logger.NewerSchema(ApiInfo.Version, unknown.Count, string.Join(", ", unknown));
        return false;
    }

    private static ILogger Logger(IServiceProvider services) =>
        services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(SchemaMigration).FullName!);
}
