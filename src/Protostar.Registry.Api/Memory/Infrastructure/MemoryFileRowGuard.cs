using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Protostar.Registry.Api.Memory;

/// <summary>Makes every save that changes a memory file's versions or copies update the file's row, so the save checks its row version (ADR 0023).</summary>
/// <remarks>
/// <para>
/// A memory file's row version (<see cref="MemoryFileQueries.RowVersion"/>) is checked only when the file's row is written: EF puts it in
/// the <c>WHERE</c> of the row's <c>UPDATE</c> or <c>DELETE</c>, and refuses the save when no row matches. Most changes to a file write
/// its row anyway (<see cref="MemoryFile.UpdatedAt"/>), but not every one: refiling a stand-in's copy changes only the copy. A save that
/// added, changed or removed a version or a copy while the file's row is unchanged would then go through over a file another request
/// changed meanwhile, and a read of the file could not tell it changed (<see cref="MemoryFileQueries.LoadWholeAsync"/>).
/// </para>
/// <para>
/// So before every save this marks such a file's <see cref="MemoryFile.UpdatedAt"/> as written, with the value it has: the row is
/// updated, its row version checked and moved on, and nothing the file says changes. It is a rule of the unit of work, not of the
/// aggregate, so a behavior added to <see cref="MemoryFile"/> later is covered without remembering it.
/// </para>
/// </remarks>
public sealed class MemoryFileRowGuard : SaveChangesInterceptor
{
    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        Touch(eventData.Context);
        return result;
    }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        Touch(eventData.Context);
        return ValueTask.FromResult(result);
    }

    /// <summary>Marks the row of every unchanged memory file whose versions or copies changed as written.</summary>
    public static void Touch(DbContext? context)
    {
        if (context is null)
            return;

        // Entries() detects changes first, so a copy changed through the aggregate is seen as Modified here.
        var changed = context.ChangeTracker.Entries()
            .Where(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
            .Select(e => e.Entity switch
            {
                MemoryFileVersion version => version.MemoryFileId,
                MemoryFileCopy copy => copy.MemoryFileId,
                _ => (Guid?)null,
            })
            .OfType<Guid>()
            .ToHashSet();
        if (changed.Count == 0)
            return;

        foreach (var file in context.ChangeTracker.Entries<MemoryFile>().Where(e => e.State == EntityState.Unchanged && changed.Contains(e.Entity.Id)))
            file.Property(f => f.UpdatedAt).IsModified = true;
    }
}
