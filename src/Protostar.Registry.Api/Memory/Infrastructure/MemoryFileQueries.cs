using Microsoft.EntityFrameworkCore;

namespace Protostar.Registry.Api.Memory;

/// <summary>How a memory file is loaded whole, for the code that changes it.</summary>
public static class MemoryFileQueries
{
    /// <summary>Includes every version and every copy of each file, in split queries (registry#335).</summary>
    /// <remarks>
    /// Split, not single: a version holds its content in the row, and one query over two collections returns each version once per copy,
    /// content included, so a file synced from several folders would send its whole history several times. Split costs a round trip per
    /// collection, and the versions and the copies are read a moment apart. A change another request makes in that moment is no different
    /// from one made just after a single query: every caller changes what it loaded and saves, and a version or copy added meanwhile
    /// meets the unique indexes on (file, number) and (file, machine, folder), which the push and pull paths treat as a lost race.
    /// </remarks>
    public static IQueryable<MemoryFile> WithVersionsAndCopies(this IQueryable<MemoryFile> files) =>
        files.Include(f => f.Versions).Include(f => f.Copies).AsSplitQuery();
}
