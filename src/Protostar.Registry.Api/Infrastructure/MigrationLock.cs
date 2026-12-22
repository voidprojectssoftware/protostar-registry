using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Protostar.Registry.Api.Infrastructure;

/// <summary>The database-wide lock a registry holds while it checks and migrates the schema, so that copies starting together migrate one at a time.</summary>
/// <remarks>
/// <para>
/// A Postgres transaction-level advisory lock (<c>pg_advisory_xact_lock</c>), taken in a transaction of its own on a connection of its own,
/// and held from before the newer-schema check until <c>MigrateAsync</c> has returned. A second copy waits for it, then reads the history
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

    private readonly NpgsqlConnection _connection;
    private readonly NpgsqlTransaction _transaction;

    private MigrationLock(NpgsqlConnection connection, NpgsqlTransaction transaction)
    {
        _connection = connection;
        _transaction = transaction;
    }

    /// <summary>Waits for the lock and returns it held. Creates the database first if it does not exist, as <c>MigrateAsync</c> would.</summary>
    /// <remarks>Through the context's retry strategy, so a database that turns the first connections away is asked again, as every query is.</remarks>
    public static async Task<MigrationLock> AcquireAsync(DatabaseFacade database, ILogger logger, CancellationToken cancellationToken)
    {
        var strategy = database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(token => CreateDatabaseIfMissingAsync(database, token), cancellationToken);
        return await strategy.ExecuteAsync(token => TakeAsync(database, logger, token), cancellationToken);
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

    private static async Task<MigrationLock> TakeAsync(DatabaseFacade database, ILogger logger, CancellationToken cancellationToken)
    {
        // A copy of the context's connection, with its credentials, opened apart from it: EF opens and closes its own as it migrates.
        var connection = (NpgsqlConnection)((ICloneable)database.GetDbConnection()).Clone();
        NpgsqlTransaction? transaction = null;
        try
        {
            await connection.OpenAsync(cancellationToken);
            transaction = await connection.BeginTransactionAsync(cancellationToken);
            if (!await LockAsync(connection, transaction, "pg_try_advisory_xact_lock", cancellationToken))
            {
                logger.WaitingForMigrationLock();
                await LockAsync(connection, transaction, "pg_advisory_xact_lock", cancellationToken);
            }

            return new MigrationLock(connection, transaction);
        }
        catch
        {
            if (transaction is not null)
                await transaction.DisposeAsync();
            await connection.DisposeAsync();
            throw;
        }
    }

    // pg_advisory_xact_lock returns void, which Npgsql reads as DBNull: that is the lock taken.
    private static async Task<bool> LockAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string function, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"SELECT {function}(@key)", connection, transaction)
        {
            // Waiting has no time limit: another copy's migration takes as long as it takes, and the lock ends when that copy does.
            CommandTimeout = 0,
            Parameters = { new NpgsqlParameter<long>("key", Key) },
        };
        return await command.ExecuteScalarAsync(cancellationToken) is not false;
    }

    /// <summary>Releases the lock: rolls back its transaction, which wrote nothing, and closes its connection.</summary>
    public async ValueTask DisposeAsync()
    {
        await _transaction.DisposeAsync();
        await _connection.DisposeAsync();
    }
}
