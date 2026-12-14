using Microsoft.EntityFrameworkCore;

namespace Protostar.Registry.Api.Infrastructure;

/// <summary>Brings the database up to this build's schema at startup, or refuses a database a newer build migrated.</summary>
/// <remarks>
/// <para>
/// EF Core applies the migrations it knows and ignores any others in the history table, so without this check an older
/// build starts silently against a schema it does not understand: the operator rolled the image back but not the
/// database. The check compares the history table with the migrations compiled into this build. A database that is
/// behind (fewer migrations, all known) is the normal upgrade and is migrated forward; a database with a migration this
/// build does not know is refused before anything is written, so the data stays as the newer build left it.
/// </para>
/// <para>
/// It costs one read of the history table, which <c>MigrateAsync</c> makes anyway.
/// </para>
/// </remarks>
public static class SchemaMigration
{
    /// <summary>Applies this build's pending migrations, or logs why it will not and returns <see langword="false"/>.</summary>
    /// <returns><see langword="false"/> when the database holds migrations this build does not know; nothing was changed.</returns>
    public static async Task<bool> MigrateOrRefuseAsync(IServiceProvider services, CancellationToken cancellationToken = default)
    {
        await using var scope = services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<RegistryDbContext>().Database;

        var unknown = UnknownMigrations(database.GetMigrations(), await database.GetAppliedMigrationsAsync(cancellationToken));
        if (unknown.Count > 0)
        {
            scope.ServiceProvider.GetRequiredService<ILoggerFactory>()
                .CreateLogger(typeof(SchemaMigration).FullName!)
                .LogCritical(
                    "This database was migrated by a newer registry than this one ({Version}). It has {Count} migration(s) this " +
                    "build does not know: {Migrations}. Refusing to start, and nothing was changed. Run the newer release " +
                    "again, or restore the backup taken before updating to it (on a home server: ./registry.sh rollback).",
                    ApiInfo.Version, unknown.Count, string.Join(", ", unknown));
            return false;
        }

        await database.MigrateAsync(cancellationToken);
        return true;
    }

    /// <summary>The applied migrations, in history order, that are not among this build's.</summary>
    /// <remarks>Empty when the database is current or behind; only a newer build's migrations are returned.</remarks>
    public static IReadOnlyList<string> UnknownMigrations(IEnumerable<string> thisBuild, IEnumerable<string> applied)
    {
        var known = thisBuild.ToHashSet(StringComparer.Ordinal);
        return applied.Where(migration => !known.Contains(migration)).ToList();
    }
}
