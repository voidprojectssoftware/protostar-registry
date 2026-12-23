using Microsoft.EntityFrameworkCore;
using Protostar.Registry.Api.Infrastructure;
using Protostar.Registry.Api.Projects;

namespace Protostar.Registry.Api.Memory;

/// <summary>Files memory files under the project their folder now belongs to, merging any whose path the project already has (ADR 0008).</summary>
/// <remarks>
/// The one way memory files follow a folder: a stand-in replaced by the real project (<see cref="MemoryFollowsReplacedProject"/>)
/// and a folder linked to another project (<see cref="MemoryFollowsLinkedFolder"/>). A path the destination has no file at is moved
/// as it is (<see cref="MemoryFile.MoveTo"/>), keeping its id, versions and copies. A path it already has, typically
/// <c>MEMORY.md</c>, cannot be a second file (the unique owner, project and path index), so the destination's file takes the
/// moving one in (<see cref="MemoryFile.Absorb"/>), keeping every version of both, and the moving one is deleted with its search
/// entries. The caller saves, so everything lands in one transaction. Both sides are loaded as they were at one moment, and the save
/// checks each file's row version (ADR 0023), so a push stored to either side meanwhile refuses the save instead of being deleted with
/// the moved file; the caller treats that as a lost race (<see cref="MemoryRace.Lost"/>).
/// </remarks>
internal static class MemoryFilesMove
{
    /// <summary>Moves <paramref name="moving"/> (loaded with versions and copies) into <paramref name="to"/>.</summary>
    public static async Task<FolderMemoryMoved> IntoAsync(
        RegistryDbContext db, Guid ownerId, IReadOnlyList<MemoryFile> moving, Guid to, CancellationToken cancellationToken)
    {
        if (moving.Count == 0)
            return FolderMemoryMoved.None;

        var paths = moving.Select(f => f.Path).ToList();
        var there = (await db.MemoryFiles
                .Where(f => f.OwnerId == ownerId && f.ProjectId == to && paths.Contains(f.Path))
                .LoadWholeAsync(db, cancellationToken))
            .ToDictionary(f => f.Path.Value, StringComparer.Ordinal);

        var now = DateTimeOffset.UtcNow;
        var moved = new List<MovedMemoryFile>();
        var merged = new List<MovedMemoryFile>();
        foreach (var file in moving.OrderBy(f => f.Path.Value, StringComparer.Ordinal))
        {
            if (there.TryGetValue(file.Path.Value, out var existing))
            {
                existing.Absorb(file, now);
                db.MemoryFiles.Remove(file);
                merged.Add(new MovedMemoryFile(existing.Id, existing.Path.Value));
            }
            else
            {
                file.MoveTo(to, now);
                moved.Add(new MovedMemoryFile(file.Id, file.Path.Value));
            }
        }

        return new FolderMemoryMoved(moved, merged);
    }
}

/// <summary>Moves a folder's memory files with it when it is linked to another project (registry#160).</summary>
/// <remarks>
/// Which files go is decided as for skills and agents (<see cref="FolderMove"/>): every file of a project that was the folder's
/// alone; from a project other folders share (a git repo, or one other folders were linked into), only the files no other
/// checkout ever held (<see cref="MemoryFile.HeldOnlyBy"/>), since the rest are those folders' notes too. Unlinking moves
/// nothing back: once merged, two files cannot be told apart again, so the folder's next push files what it holds wherever it
/// resolves then.
/// </remarks>
public sealed class MemoryFollowsLinkedFolder : IFolderMemory
{
    private readonly RegistryDbContext _db;

    public MemoryFollowsLinkedFolder(RegistryDbContext db) => _db = db;

    /// <inheritdoc />
    public async Task<FolderMemoryMoved> MoveAsync(Guid ownerId, Guid from, bool all, string folderKey, Guid toProjectId, CancellationToken cancellationToken)
    {
        if (from == toProjectId || !ProjectIdentity.TryParseFolderKey(folderKey, out var machineId, out var folder))
            return FolderMemoryMoved.None;

        var files = await _db.MemoryFiles
            .Where(f => f.OwnerId == ownerId && f.ProjectId == from)
            .LoadWholeAsync(_db, cancellationToken);
        var moving = all ? files : files.Where(f => f.HeldOnlyBy(machineId, folder)).ToList();
        return await MemoryFilesMove.IntoAsync(_db, ownerId, moving, toProjectId, cancellationToken);
    }
}
