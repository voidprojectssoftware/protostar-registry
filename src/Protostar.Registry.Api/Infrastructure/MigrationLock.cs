using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Protostar.Registry.Api.Infrastructure;

/// <summary>The database-wide lock a registry holds while it checks and migrates the schema, so that copies starting together migrate one at a time.</summary>
/// <remarks>
/// <para>
/// A Postgres transaction-level advisory lock (<c>pg_advisory_xact_lock</c>), taken in a transaction of its own on a connection of its own
/// (a <see cref="RegistryDbContext"/> of its own scope, so it passes <see cref="StartupGate"/> as every connection does), and held from before the newer-schema check until <c>MigrateAsync</c> has returned. A second copy waits for it, then reads the history
/// table, finds nothing pending and starts (registry#317).
/// </para>
/// <para>
/// EF Core's own migration lock is not enough on Postgres. Npgsql takes it as <c>LOCK TABLE "__EFMigrationsHistory"</c> inside the
/// migration transaction, and since EF Core 9 each migration commits on its own, which releases that lock. EF reads the list of pending
/// migrations once, under the first lock, and takes the lock again only before the next migration. Between the two, a copy that was
/// waiting reads the history, finds the rest pending and applies the next one; the first copy then applies it too and fails on "already
/// exists".
/// </para>
/// <para>
/// A transaction rather than a session lock, so that it ends with the transaction whatever happens to the connection: a copy that dies
/// closes its connection, Postgres rolls the transaction back, and the next waiting copy goes on. Nothing is written in that transaction.
/// </para>
/// </remarks>
internal sealed class MigrationLock : IAsyncDisposable
{
    /// <summary>The advisory lock's key, the same in every release, chosen once: the bytes of "pstarmig" as a number.</summary>
    /// <remarks>Advisory locks are per database, so it only has to differ from other locks taken on the registry's own database.</remarks>
    internal const long Key = 0x7073746172_6d6967;

    private readonly AsyncServiceScope _scope;
    private readonly RegistryDbContext _db;

    private MigrationLock(AsyncServiceScope scope, RegistryDbContext db)
    {
        _scope = scope;
        _db = db;
    }

    /// <summary>Waits for the lock and returns it held. Creates the database first if it does not exist, as <c>MigrateAsync</c> would.</summary>
    /// <param name="services">The caller's services; the lock takes a scope, and so a context and a connection, of its own from them.</param>
    /// <param name="logger">Where to say that this copy is waiting for another.</param>
    /// <param name="cancellationToken">Stops the wait.</param>
    /// <remarks>Through the context's retry strategy, so a database that turns the first connections away is asked again, as every query is.</remarks>
    public static async Task<MigrationLock> AcquireAsync(IServiceProvider services, ILogger logger, CancellationToken cancellationToken)
    {
        var scope = services.GetRequiredService<IServiceScopeFactory>().CreateAsyncScope();
        try
        {
            var db = scope.ServiceProvider.GetRequiredService<RegistryDbContext>();
            var strategy = db.Database.CreateExecutionStrategy();
            await strategy.ExecuteAsync(token => CreateDatabaseIfMissingAsync(db.Database, token), cancellationToken);
            await strategy.ExecuteAsync(token => TakeAsync(db.Database, logger, token), cancellationToken);
            return new MigrationLock(scope, db);
        }
        catch
        {
            await scope.DisposeAsync();
            throw;
        }
    }

    // Two copies may both find it missing; the one that loses the race to create it carries on with the one the other made.
    private static async Task CreateDatabaseIfMissingAsync(DatabaseFacade database, CancellationToken cancellationToken)
    {
        var creator = database.GetService<IRelationalDatabaseCreator>();
        if (await creator.ExistsAsync(cancellationToken))
            return;
        try
        {
            await creator.CreateAsync(cancellationToken);
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.DuplicateDatabase)
        {
        }
    }

    // Returns with the connection open, the transaction begun and the lock held; on a failure, with neither.
    private static async Task<bool> TakeAsync(DatabaseFacade database, ILogger logger, CancellationToken cancellationToken)
    {
        try
        {
            await database.OpenConnectionAsync(cancellationToken);
            await database.BeginTransactionAsync(cancellationToken);
            var taken = await database.SqlQuery<bool>($"SELECT pg_try_advisory_xact_lock({Key}) AS \"Value\"").SingleAsync(cancellationToken);
            if (!taken)
            {
                logger.WaitingForMigrationLock();
                // No time limit: another copy's migration takes as long as it takes, and the lock ends when that copy does.
                database.SetCommandTimeout(0);
                await database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock({Key})", cancellationToken);
            }

            return true;
        }
        catch
        {
            await ReleaseAsync(database);
            throw;
        }
    }

    // Rolling back ends the lock; nothing was written in the transaction.
    private static async Task ReleaseAsync(DatabaseFacade database)
    {
        if (database.CurrentTransaction is { } transaction)
            await transaction.DisposeAsync();
        await database.CloseConnectionAsync();
    }

    /// <summary>Releases the lock: rolls back its transaction, closes its connection and ends its scope.</summary>
    public async ValueTask DisposeAsync()
    {
        try
        {
            await ReleaseAsync(_db.Database);
        }
        finally
        {
            await _scope.DisposeAsync();
        }
    }
}
