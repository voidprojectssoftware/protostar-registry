using Microsoft.EntityFrameworkCore;
using Npgsql;
using Protostar.Registry.Api.Infrastructure;

namespace Protostar.Registry.Api.Memory;

/// <summary>How a memory file is loaded whole, for the code that changes it (ADR 0023).</summary>
public static class MemoryFileQueries
{
    /// <summary>The shadow property that maps a memory file's row version, Postgres's <c>xmin</c> (<see cref="MemoryFileConfiguration"/>).</summary>
    public const string RowVersion = "RowVersion";

    /// <summary>Loads the files <paramref name="files"/> selects with every version and every copy, as they were at one moment.</summary>
    /// <exception cref="MemoryFileReadRaceException">Another request changed one of the files while it was read; read again.</exception>
    /// <remarks>
    /// <para>
    /// The versions and copies are read in split queries (registry#335): one query over two collections returns each version once
    /// per copy, content included, so a file synced from several folders would send its whole history several times. Split queries
    /// read the file rows, the versions and the copies in three statements, each at its own moment, so a change another request
    /// commits between them would give a file whose row is from before it and whose versions are from after (registry#341). An edit
    /// decided on that file passed the stale check that the whole file at either moment would have failed.
    /// </para>
    /// <para>
    /// So after the three statements, each file's row version is read again. Every change to a file, its versions or its copies
    /// updates its row (<see cref="MemoryFileRowGuard"/>), so a row version that is still the one read means nothing changed the
    /// file in between, and what was read is the file at one moment. A changed or missing row throws
    /// <see cref="MemoryFileReadRaceException"/>, which every caller treats as a lost race (<see cref="MemoryRace.Lost"/>). A change
    /// committed after this check is refused at the save instead, by the row version the save checks.
    /// </para>
    /// </remarks>
    public static async Task<List<MemoryFile>> LoadWholeAsync(this IQueryable<MemoryFile> files, RegistryDbContext db, CancellationToken cancellationToken)
    {
        var loaded = await files.Include(f => f.Versions).Include(f => f.Copies).AsSplitQuery().ToListAsync(cancellationToken);
        if (loaded.Count == 0)
            return loaded;

        var ids = loaded.Select(f => f.Id).ToList();
        var now = await db.MemoryFiles.AsNoTracking()
            .Where(f => ids.Contains(f.Id))
            .Select(f => new { f.Id, Version = EF.Property<uint>(f, RowVersion) })
            .ToDictionaryAsync(f => f.Id, f => f.Version, cancellationToken);
        foreach (var file in loaded)
        {
            var read = db.Entry(file).Property<uint>(RowVersion).OriginalValue;
            if (!now.TryGetValue(file.Id, out var current) || current != read)
                throw new MemoryFileReadRaceException(file.Id);
        }

        return loaded;
    }

    /// <summary>Stops tracking every memory file, version and copy, so a change that lost a race can be made again over what won.</summary>
    /// <remarks>For a caller whose unit of work holds other changes that must still be saved; one that holds none clears the change tracker.</remarks>
    public static void Forget(RegistryDbContext db)
    {
        foreach (var entry in db.ChangeTracker.Entries().Where(e => e.Entity is MemoryFile or MemoryFileVersion or MemoryFileCopy).ToList())
            entry.State = EntityState.Detached;
    }
}

/// <summary>Another request changed a memory file while it was being read (<see cref="MemoryFileQueries.LoadWholeAsync"/>).</summary>
public sealed class MemoryFileReadRaceException(Guid fileId)
    : Exception($"Memory file {fileId} changed while it was read; read it again.")
{
    public Guid FileId { get; } = fileId;
}

/// <summary>Which failures say that a change to memory lost a race to another, and is made again over what the other stored.</summary>
public static class MemoryRace
{
    /// <summary>
    /// Whether <paramref name="exception"/> says another request changed a memory file first: it changed while it was read
    /// (<see cref="MemoryFileReadRaceException"/>), its row changed after it was read (a <see cref="DbUpdateConcurrencyException"/> on
    /// its row version), or another request stored the same file, version number or copy first (a unique violation).
    /// </summary>
    public static bool Lost(Exception exception) =>
        exception is MemoryFileReadRaceException or DbUpdateConcurrencyException
        || exception is DbUpdateException { InnerException: PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } };
}
