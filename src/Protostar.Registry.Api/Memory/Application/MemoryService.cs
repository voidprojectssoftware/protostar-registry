using System.Diagnostics;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Protostar.Registry.Api.Common;
using Protostar.Registry.Api.Identity;
using Protostar.Registry.Api.Infrastructure;
using Protostar.Registry.Api.Projects;
using Protostar.Registry.Api.Search;
using Protostar.Registry.Api.Skills;

namespace Protostar.Registry.Api.Memory;

/// <summary>The bounds a memory push is checked against.</summary>
public static class MemoryLimits
{
    /// <summary>The most files, sent and deleted together, one push may carry.</summary>
    public const int MaxFilesPerPush = 100;

    /// <summary>The default largest push request, in bytes: <see cref="MaxFilesPerPush"/> files at the size limit, base64-encoded, plus room for the rest.</summary>
    /// <remarks>The limit in force is the setting <c>UploadLimits:MemoryRequestBytes</c> (<see cref="Infrastructure.UploadLimitOptions"/>), this by default.</remarks>
    public const long MaxRequestBytes = (MaxFilesPerPush * (long)MemoryFileSizePolicy.MaxBytes * 4 / 3) + (1024 * 1024);

    /// <summary>The longest path within a memory folder.</summary>
    public const int MaxPathLength = 500;

    /// <summary>The longest folder a copy is filed by, as for project facts.</summary>
    public const int MaxFolderLength = 2000;
}

/// <summary>Application service for memory backups: records pushed memory files and lists what is kept.</summary>
/// <remarks>
/// Every operation is scoped to <c>ownerId</c>. A push names its project by facts, which resolve through the same
/// <see cref="ProjectService"/> matching that files sessions, so a folder's memory and its sessions always share a
/// project (ADR 0002). A folder nobody can place names its harness folder instead, and is filed under that folder's
/// stand-in project until a push names both, which moves it to the real one (ADR 0008).
/// </remarks>
public sealed class MemoryService
{
    private readonly RegistryDbContext _db;
    private readonly ProjectService _projects;
    private readonly IDomainEventDispatcher _events;

    public MemoryService(RegistryDbContext db, ProjectService projects, IDomainEventDispatcher events)
    {
        _db = db;
        _projects = projects;
        _events = events;
    }

    /// <summary>Records the changed and deleted memory files of one project folder on one machine.</summary>
    /// <remarks>
    /// All files are saved in one transaction. Two pushes creating the same file or version at once collide on a
    /// unique index; the loser forgets its changes and applies them again over the winner's.
    /// </remarks>
    public async Task<MemoryResult<MemoryPushResult>> PushAsync(RegistryCaller caller, MemoryPushRequest request, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<MemoryService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Memory).Caller(caller).Machine(request.MachineId).Items((request.Files?.Count ?? 0) + (request.Deleted?.Count ?? 0));
        try
        {
            var result = Record(activity, await PushCoreAsync(caller, request, cancellationToken));
            if (result.Value is { } pushed)
                activity.Project(pushed.ProjectId).Outcome(pushed.Files.Any(f => f.Change is MemoryFileChange.Created or MemoryFileChange.Versioned) ? ProtostarOutcome.Created : ProtostarOutcome.Unchanged);
            return result;
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    private async Task<MemoryResult<MemoryPushResult>> PushCoreAsync(RegistryCaller caller, MemoryPushRequest request, CancellationToken cancellationToken)
    {
        var ownerId = caller.UserId;
        HarnessFolder? harnessFolder = null;
        if (request.HarnessFolder is { } named && !HarnessFolder.TryCreate(named.Harness, named.Name, out harnessFolder))
            return MemoryResult<MemoryPushResult>.Invalid(
                $"harnessFolder needs a harness id of lowercase letters, digits and dashes, and one folder name of at most {HarnessFolder.MaxNameLength} characters.");
        if (request.Project is null && harnessFolder is null)
            return MemoryResult<MemoryPushResult>.Invalid("project is required: the facts of the folder the memory belongs to, or harnessFolder when nobody can place it.");
        if (request.Project?.Problem() is { } badFacts)
            return MemoryResult<MemoryPushResult>.Invalid(badFacts);

        var files = request.Files ?? [];
        var deleted = request.Deleted ?? [];
        if (files.Count + deleted.Count > MemoryLimits.MaxFilesPerPush)
            return MemoryResult<MemoryPushResult>.Invalid($"A push may carry at most {MemoryLimits.MaxFilesPerPush} files, sent and deleted together.");

        var paths = new List<RelativePath>();
        foreach (var raw in files.Select(f => f.Path).Concat(deleted))
        {
            if (raw is null || raw.Length > MemoryLimits.MaxPathLength || !RelativePath.TryCreate(raw, out var path))
                return MemoryResult<MemoryPushResult>.Invalid($"'{raw}' is not a valid relative path of at most {MemoryLimits.MaxPathLength} characters.");
            paths.Add(path);
        }

        if (paths.Select(p => p.Value).Distinct(StringComparer.Ordinal).Count() != paths.Count)
            return MemoryResult<MemoryPushResult>.Invalid("Each path may appear once per push, as a file or as deleted.");
        if (files.FirstOrDefault(f => f.Content is null) is { } empty)
            return MemoryResult<MemoryPushResult>.Invalid($"{empty.Path} has no content.");
        if (files.FirstOrDefault(f => f.Content!.LongLength > MemoryFileSizePolicy.MaxBytes) is { } large)
            return MemoryResult<MemoryPushResult>.TooLarge($"{large.Path} is {large.Content!.LongLength} bytes; a memory file may be at most {MemoryFileSizePolicy.MaxBytes / 1024} KiB.");

        if (!await _db.Machines.AnyAsync(m => m.OwnerId == ownerId && m.Id == request.MachineId, cancellationToken))
            return MemoryResult<MemoryPushResult>.UnknownMachine($"Machine {request.MachineId} is not registered. Register it with PUT /v1/machines/{{machineId}} first.");

        var provenance = await PushProvenance.CaptureAsync(_db, caller, request.MachineId, cancellationToken, harnessFolder?.Harness);

        // Resolve first: resolution saves any new project and may reset the change tracker on a race. Facts win over a harness
        // folder: with both, the folder is placed now, and its stand-in, if it has one, is replaced (ADR 0008).
        var standIn = harnessFolder is null ? null : ProjectIdentity.ForHarnessFolder(request.MachineId, harnessFolder);
        var identity = request.Project is null ? standIn! : ProjectIdentity.From(request.MachineId, request.Project);
        var project = await _projects.ResolveAsync(ownerId, identity, cancellationToken);
        var placed = request.Project is not null && standIn is not null;
        if (placed)
            await _projects.ReplaceStandInAsync(ownerId, standIn!, project.ProjectId, cancellationToken);
        var sent = files.Zip(paths).Select(p => (Path: p.Second, Content: p.First.Content!, p.First.BaseVersion, SyncedId: p.First.Id, p.First.WrittenAt)).ToList();
        var gone = paths.Skip(files.Count).ToList();

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                // Every time, not only when a stand-in was replaced just now: a push that failed after the replace is sent again.
                if (placed)
                    await RefileStandInCopiesAsync(ownerId, project.ProjectId, request.MachineId, standIn!.Folder, identity.Folder, cancellationToken);
                var outcomes = await ApplyAsync(ownerId, project.ProjectId, request.MachineId, identity.Folder, sent, gone, provenance, cancellationToken);
                if (attempt < 3)
                    await _db.SaveChangesRacingAndDispatchAsync(_events, cancellationToken);
                else
                    await _db.SaveChangesAndDispatchAsync(_events, cancellationToken);
                return MemoryResult<MemoryPushResult>.Ok(new MemoryPushResult(project.ProjectId, project.Name, identity.Folder, outcomes));
            }
            catch (Exception ex) when (attempt < 3 && MemoryRace.Lost(ex))
            {
                // A concurrent request changed one of these files, or stored one of them or a version first: an erase, for one, that
                // the push must not undo. Apply again over what it stored.
                _db.ChangeTracker.Clear();
            }
        }
    }

    /// <summary>Creates or edits one memory file of one of the owner's projects, from no machine's folder.</summary>
    /// <remarks>
    /// <see cref="MemoryFile.Write"/> holds the rules. Two writes from the same base at once can never both be stored, whatever
    /// moment each reads and saves at (ADR 0023, registry#341): the file is read as it was at one moment
    /// (<see cref="MemoryFileQueries.LoadWholeAsync"/>), and the save is refused when the file's row changed since, as it does for
    /// every stored change, or when the other stored the same next version number first. The loser is applied again over the
    /// winner and is then refused as stale, so one wins and the other is told to pull.
    /// </remarks>
    public async Task<MemoryResult<MemoryWriteResult>> WriteAsync(RegistryCaller caller, Guid projectId, MemoryWriteRequest request, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<MemoryService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Memory).Caller(caller).Project(projectId).ResourceName(request.Path);
        try
        {
            return Record(activity, await WriteCoreAsync(caller, projectId, request, cancellationToken));
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    private async Task<MemoryResult<MemoryWriteResult>> WriteCoreAsync(RegistryCaller caller, Guid projectId, MemoryWriteRequest request, CancellationToken cancellationToken)
    {
        var ownerId = caller.UserId;
        if (request.Path is null || request.Path.Length > MemoryLimits.MaxPathLength || !RelativePath.TryCreate(request.Path, out var path))
            return MemoryResult<MemoryWriteResult>.Invalid($"'{request.Path}' is not a valid relative path of at most {MemoryLimits.MaxPathLength} characters.");
        if (request.Content is null)
            return MemoryResult<MemoryWriteResult>.Invalid($"{path.Value} has no content.");
        if (request.Content.LongLength > MemoryFileSizePolicy.MaxBytes)
            return MemoryResult<MemoryWriteResult>.TooLarge($"{path.Value} is {request.Content.LongLength} bytes; a memory file may be at most {MemoryFileSizePolicy.MaxBytes / 1024} KiB.");
        if (request.BaseVersion is < 1)
            return MemoryResult<MemoryWriteResult>.Invalid("baseVersion must be 1 or more, or absent to create the file.");

        var name = await _db.Projects.AsNoTracking()
            .Where(p => p.OwnerId == ownerId && p.Id == projectId)
            .Select(p => p.Name)
            .SingleOrDefaultAsync(cancellationToken);
        if (name is null)
            return MemoryResult<MemoryWriteResult>.UnknownProject($"No project {projectId}.");
        // The machine an access token reports as is the registry's own record of that client (ADR 0006), so a write through it
        // (an agent's, over MCP) needs no registration of its own.
        if (request.MachineId != caller.MachineId && !await _db.Machines.AnyAsync(m => m.OwnerId == ownerId && m.Id == request.MachineId, cancellationToken))
            return MemoryResult<MemoryWriteResult>.UnknownMachine($"Machine {request.MachineId} is not registered. Register it with PUT /v1/machines/{{machineId}} first.");

        var provenance = await PushProvenance.CaptureAsync(_db, caller, request.MachineId, cancellationToken);
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                var file = (await _db.MemoryFiles
                    .Where(f => f.OwnerId == ownerId && f.ProjectId == projectId && f.Path == path)
                    .LoadWholeAsync(_db, cancellationToken)).SingleOrDefault();
                if (file is null && request.BaseVersion is not null)
                    return MemoryResult<MemoryWriteResult>.UnknownFile($"Project {name} has no memory file {path.Value} to edit. Create it instead.");
                file ??= _db.MemoryFiles.Add(MemoryFile.Create(ownerId, projectId, path, DateTimeOffset.UtcNow)).Entity;

                MemoryFileRecorded recorded;
                try
                {
                    recorded = file.Write(request.MachineId, request.Content, request.BaseVersion, DateTimeOffset.UtcNow, provenance);
                }
                catch (MemoryWriteRefusedException ex)
                {
                    return ex.Exists
                        ? MemoryResult<MemoryWriteResult>.Exists(ex.Message, ex.CurrentVersion)
                        : MemoryResult<MemoryWriteResult>.Stale(ex.Message, ex.CurrentVersion);
                }
                catch (MemoryFileErasedException ex)
                {
                    return MemoryResult<MemoryWriteResult>.UnknownFile(ex.Message);
                }

                if (attempt < 3)
                    await _db.SaveChangesRacingAndDispatchAsync(_events, cancellationToken);
                else
                    await _db.SaveChangesAndDispatchAsync(_events, cancellationToken);
                return MemoryResult<MemoryWriteResult>.Ok(new MemoryWriteResult(projectId, name, path.Value, recorded.Change, recorded.Version!.Value, file.Id));
            }
            catch (Exception ex) when (attempt < 3 && MemoryRace.Lost(ex))
            {
                // A concurrent write or push changed this file, or stored it or its next version first. Apply again over what it
                // stored: an edit from a version that is no longer current is then refused as stale.
                _db.ChangeTracker.Clear();
            }
        }
    }

    /// <summary>Deletes one memory file of one of the owner's projects from the registry, for every machine: keeping its versions, or erasing them.</summary>
    /// <remarks>
    /// <see cref="MemoryFile.Delete"/> and <see cref="MemoryFile.Erase"/> hold the rules. An erase removes the file's search
    /// entries in the same save as its versions, so nothing of the erased content is left in the database once it
    /// answers. Deleting a file that already is changes nothing and answers <c>unchanged</c>.
    /// </remarks>
    public async Task<MemoryResult<MemoryDeleteResult>> DeleteAsync(RegistryCaller caller, Guid projectId, string? path, bool allVersions, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<MemoryService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Memory).Caller(caller).Project(projectId).ResourceName(path);
        try
        {
            return Record(activity, await DeleteCoreAsync(caller, projectId, path, allVersions, cancellationToken));
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    private async Task<MemoryResult<MemoryDeleteResult>> DeleteCoreAsync(RegistryCaller caller, Guid projectId, string? path, bool allVersions, CancellationToken cancellationToken)
    {
        var ownerId = caller.UserId;
        if (path is null || path.Length > MemoryLimits.MaxPathLength || !RelativePath.TryCreate(path, out var valid))
            return MemoryResult<MemoryDeleteResult>.Invalid($"'{path}' is not a valid relative path of at most {MemoryLimits.MaxPathLength} characters.");

        var name = await _db.Projects.AsNoTracking()
            .Where(p => p.OwnerId == ownerId && p.Id == projectId)
            .Select(p => p.Name)
            .SingleOrDefaultAsync(cancellationToken);
        if (name is null)
            return MemoryResult<MemoryDeleteResult>.UnknownProject($"No project {projectId}.");

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                var file = (await _db.MemoryFiles
                    .Where(f => f.OwnerId == ownerId && f.ProjectId == projectId && f.Path == valid)
                    .LoadWholeAsync(_db, cancellationToken)).SingleOrDefault();
                if (file is null)
                    return MemoryResult<MemoryDeleteResult>.UnknownFile($"Project {name} has no memory file {valid.Value}.");

                var now = DateTimeOffset.UtcNow;
                MemoryFileChange change;
                var versions = file.Versions.Count;
                if (allVersions)
                {
                    var erased = file.Erase(now);
                    change = erased > 0 ? MemoryFileChange.Erased : MemoryFileChange.Unchanged;
                    versions = erased;
                    _db.SearchEntries.RemoveRange(await _db.SearchEntries.Where(e => e.MemoryFileId == file.Id).ToListAsync(cancellationToken));
                }
                else
                {
                    change = file.Delete(now);
                }

                if (attempt < 3)
                    await _db.SaveChangesRacingAndDispatchAsync(_events, cancellationToken);
                else
                    await _db.SaveChangesAndDispatchAsync(_events, cancellationToken);
                return MemoryResult<MemoryDeleteResult>.Ok(new MemoryDeleteResult(projectId, name, valid.Value, change, versions, file.Id));
            }
            catch (Exception ex) when (attempt < 3 && MemoryRace.Lost(ex))
            {
                // A concurrent write or push changed the file after it was read: an erase that saved now would leave the version it
                // stored, and the search entries it indexed. Delete again over what it stored.
                _db.ChangeTracker.Clear();
            }
        }
    }

    /// <summary>Where the owner's memory file <paramref name="id"/> is filed now; <c>null</c> when the owner has none by that id.</summary>
    /// <remarks>
    /// <paramref name="id"/> is the file's own id or one it absorbed when a stand-in was replaced (ADR 0009), so an id a client
    /// recorded keeps finding the file after a move or a merge. The answer carries the file's own id, which differs from
    /// <paramref name="id"/> when it was absorbed.
    /// </remarks>
    public async Task<MemoryFileLocation?> LocateAsync(RegistryCaller caller, Guid id, CancellationToken cancellationToken)
    {
        var ownerId = caller.UserId;
        // By the key first; an absorbed id is rare, so only then are the owner's files searched for it.
        var file = await _db.MemoryFiles.AsNoTracking()
                .Where(f => f.OwnerId == ownerId && f.Id == id)
                .Select(f => new { f.Id, f.ProjectId, f.Path })
                .SingleOrDefaultAsync(cancellationToken)
            ?? await _db.MemoryFiles.AsNoTracking()
                .Where(f => f.OwnerId == ownerId && f.AbsorbedIds.Contains(id))
                .Select(f => new { f.Id, f.ProjectId, f.Path })
                .SingleOrDefaultAsync(cancellationToken);
        if (file is null)
            return null;
        var name = await _db.Projects.AsNoTracking().Where(p => p.Id == file.ProjectId).Select(p => p.Name).SingleAsync(cancellationToken);
        return new MemoryFileLocation(file.Id, file.ProjectId, name, file.Path.Value);
    }

    /// <summary>Where the owner's memory file <paramref name="id"/> names is filed now, for an id given as text; <c>null</c> when it is no id of the owner's files.</summary>
    public async Task<MemoryFileLocation?> LocateAsync(RegistryCaller caller, string id, CancellationToken cancellationToken) =>
        Guid.TryParse(id.Trim(), out var parsed) ? await LocateAsync(caller, parsed, cancellationToken) : null;

    /// <summary>One of the owner's memory files by id, with its versions and copies, and the content of a version when asked.</summary>
    /// <param name="caller">Who asks; only their own files are found.</param>
    /// <param name="id">The file's id, or one it absorbed (<see cref="LocateAsync(RegistryCaller, Guid, CancellationToken)"/>).</param>
    /// <param name="content">Whether to include the content of the current version, or of <paramref name="version"/>.</param>
    /// <param name="version">That version's content instead of the current one's; implies <paramref name="content"/>.</param>
    /// <param name="redacted">Whether the content is redacted, as <see cref="GetContentAsync"/> redacts it.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <remarks>An erased file is answered with no content: nothing of it is kept. Asking for a version of it is refused as an unknown file.</remarks>
    public async Task<MemoryResult<MemoryFileDetail>> GetFileAsync(
        RegistryCaller caller, Guid id, bool content, int? version, bool redacted, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<MemoryService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Memory).Caller(caller).ResourceId(id).ResourceVersion(version);
        try
        {
            var result = Record(activity, await GetFileCoreAsync(caller, id, content, version, redacted, cancellationToken));
            if (result.Value is { } detail)
                activity.ResourceId(detail.File.Id).ResourceName(detail.File.Path).Project(detail.ProjectId);
            return result;
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    private async Task<MemoryResult<MemoryFileDetail>> GetFileCoreAsync(
        RegistryCaller caller, Guid id, bool content, int? version, bool redacted, CancellationToken cancellationToken)
    {
        if (version is < 1)
            return MemoryResult<MemoryFileDetail>.Invalid("version must be 1 or more.");
        if (await LocateAsync(caller, id, cancellationToken) is not { } found)
            return MemoryResult<MemoryFileDetail>.UnknownFile($"No memory file {id}.");

        var listed = await ListFilesAsync(caller.UserId, found.ProjectId, found.Id, cancellationToken);
        var file = listed!.Files.Single();
        MemoryFileContent? read = null;
        if ((content || version is not null) && (!file.Erased || version is not null))
        {
            var got = await GetContentCoreAsync(caller, found.ProjectId, found.Path, version, redacted, cancellationToken);
            if (got.Failure != MemoryFailure.None)
                return new MemoryResult<MemoryFileDetail>(null, got.Failure, got.Message);
            read = got.Value!.Files.Single();
        }

        return MemoryResult<MemoryFileDetail>.Ok(new MemoryFileDetail(found.ProjectId, found.ProjectName, file, read));
    }

    /// <summary>Creates or edits the owner's memory file <paramref name="id"/> names, as <see cref="WriteAsync"/> does at its project and path.</summary>
    public async Task<MemoryResult<MemoryWriteResult>> WriteByIdAsync(RegistryCaller caller, Guid id, MemoryFileWriteRequest request, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<MemoryService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Memory, id: id).Caller(caller).Machine(request.MachineId);
        try
        {
            return Record(activity, await LocateAsync(caller, id, cancellationToken) is { } found
                ? await WriteCoreAsync(caller, found.ProjectId, new MemoryWriteRequest(request.MachineId, found.Path, request.Content, request.BaseVersion), cancellationToken)
                : MemoryResult<MemoryWriteResult>.UnknownFile($"No memory file {id}."));
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    /// <summary>Deletes the owner's memory file <paramref name="id"/> names, as <see cref="DeleteAsync"/> does at its project and path.</summary>
    public async Task<MemoryResult<MemoryDeleteResult>> DeleteByIdAsync(RegistryCaller caller, Guid id, bool allVersions, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<MemoryService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Memory, id: id).Caller(caller);
        try
        {
            return Record(activity, await LocateAsync(caller, id, cancellationToken) is { } found
                ? await DeleteCoreAsync(caller, found.ProjectId, found.Path, allVersions, cancellationToken)
                : MemoryResult<MemoryDeleteResult>.UnknownFile($"No memory file {id}."));
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    /// <summary>Moves the owner's memory file <paramref name="id"/> names to another project, or another path, keeping its id (registry#161).</summary>
    /// <param name="caller">Who asks; only their own files and projects are found.</param>
    /// <param name="id">The file's id, or one it absorbed.</param>
    /// <param name="request">Where to: the project by id or full name, optionally a new path, and whether to merge into a file already there.</param>
    /// <param name="cancellationToken">Cancels the lookups and the save.</param>
    /// <remarks>
    /// <see cref="MemoryFile.MoveByHand"/> and <see cref="MemoryFile.TakeInMoved"/> hold the rules. A path the destination already
    /// has is refused (<see cref="MemoryFailure.PathTaken"/>, naming that file) unless <see cref="MemoryMoveRequest.Merge"/> is
    /// set; then that file takes this one in and keeps its own id, and this id reads it. Everything is one save, so a crash leaves
    /// the file in one project, never both or neither. A push that creates the path in the destination meanwhile collides on the
    /// unique index; the move is then decided again over it.
    /// </remarks>
    public async Task<MemoryResult<MemoryMoveResult>> MoveAsync(RegistryCaller caller, Guid id, MemoryMoveRequest request, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<MemoryService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Memory, id: id).Caller(caller);
        try
        {
            return Record(activity, await MoveCoreAsync(caller, id, request, cancellationToken));
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    private async Task<MemoryResult<MemoryMoveResult>> MoveCoreAsync(RegistryCaller caller, Guid id, MemoryMoveRequest request, CancellationToken cancellationToken)
    {
        var ownerId = caller.UserId;
        if (string.IsNullOrWhiteSpace(request.Project))
            return MemoryResult<MemoryMoveResult>.Invalid("project is required: the id or full name of the project to move the file to.");
        RelativePath? newPath = null;
        if (request.Path is not null && (request.Path.Length > MemoryLimits.MaxPathLength || !RelativePath.TryCreate(request.Path, out newPath)))
            return MemoryResult<MemoryMoveResult>.Invalid($"'{request.Path}' is not a valid relative path of at most {MemoryLimits.MaxPathLength} characters.");

        var target = request.Project.Trim();
        var candidates = await ProjectsNamedExactly.FindAsync(_db.Projects.AsNoTracking().Where(p => p.OwnerId == ownerId), target, cancellationToken);
        if (candidates.Count == 0)
            return MemoryResult<MemoryMoveResult>.UnknownProject($"No project '{target}'. Use its name or id, as `protostar projects list` or list_projects shows them.");
        if (candidates.Count > 1)
            return MemoryResult<MemoryMoveResult>.AmbiguousProject(
                $"More than one project has the origin '{target}'. Use its name: {string.Join(", ", candidates.Select(p => p.Name).Order(StringComparer.Ordinal))}.");
        var to = (candidates[0].Id, candidates[0].Name);

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                if (await LocateAsync(caller, id, cancellationToken) is not { } found)
                    return MemoryResult<MemoryMoveResult>.UnknownFile($"No memory file {id}.");
                if ((await _db.MemoryFiles.Where(f => f.Id == found.Id).LoadWholeAsync(_db, cancellationToken)).SingleOrDefault() is not { } file)
                    throw new MemoryFileReadRaceException(found.Id);
                var path = newPath ?? file.Path;
                if (file.ProjectId == to.Id && file.Path == path)
                    return MemoryResult<MemoryMoveResult>.Invalid($"{path.Value} is already in {to.Name}. Name another project, or another path with path.");
                if (file.IsErased)
                    return MemoryResult<MemoryMoveResult>.UnknownFile($"{file.Path.Value} in {found.ProjectName} was erased with every version: there is nothing of it to move.");

                var there = (await _db.MemoryFiles
                    .Where(f => f.OwnerId == ownerId && f.ProjectId == to.Id && f.Path == path)
                    .LoadWholeAsync(_db, cancellationToken)).SingleOrDefault();
                if (there is not null && !request.Merge)
                    return MemoryResult<MemoryMoveResult>.PathTaken(
                        $"{to.Name} already has a memory file {path.Value} ({there.Id}). Nothing moved. Merge the two with merge, or give this one another path.", there.Id);
                if (there is { IsErased: true })
                    return MemoryResult<MemoryMoveResult>.PathTaken(
                        $"{to.Name}'s {path.Value} ({there.Id}) was erased with every version, so it takes nothing in. Nothing moved. Give this one another path.", there.Id);

                var now = DateTimeOffset.UtcNow;
                if (there is null)
                {
                    file.MoveByHand(to.Id, path, now);
                }
                else
                {
                    there.TakeInMoved(file, now);
                    _db.MemoryFiles.Remove(file);
                }

                if (attempt < 3)
                    await _db.SaveChangesRacingAndDispatchAsync(_events, cancellationToken);
                else
                    await _db.SaveChangesAndDispatchAsync(_events, cancellationToken);
                return MemoryResult<MemoryMoveResult>.Ok(new MemoryMoveResult(
                    there?.Id ?? file.Id, found.ProjectId, found.ProjectName, found.Path, to.Id, to.Name, path.Value, Merged: there is not null));
            }
            catch (Exception ex) when (attempt < 3 && MemoryRace.Lost(ex))
            {
                // A push created the path in the destination first, or changed either file after it was read: a merge that saved now
                // would delete the moved file with what the push stored. Decide again over what it stored.
                _db.ChangeTracker.Clear();
            }
        }
    }

    /// <summary>Records which versions one checkout took in a pull, so the listing names the machines that hold a file without having sent it.</summary>
    /// <remarks>
    /// <see cref="MemoryFile.RecordPulled"/> holds the rules. The checkout is named by its facts, from which the folder is
    /// taken exactly as a push takes it, so a pull and a later push from the same checkout keep one copy. The facts are not
    /// resolved: the pull already resolved them to <paramref name="projectId"/>, and resolving again could file a project.
    /// A concurrent push or pull that adds the same copy first collides on the copy's unique index; the loser applies
    /// again over it.
    /// </remarks>
    public async Task<MemoryResult<MemoryPulledResult>> RecordPulledAsync(RegistryCaller caller, Guid projectId, MemoryPulledRequest request, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<MemoryService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Memory).Caller(caller).Project(projectId).Machine(request.MachineId).Items(request.Files?.Count ?? 0);
        try
        {
            return Record(activity, await RecordPulledCoreAsync(caller, projectId, request, cancellationToken));
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    private async Task<MemoryResult<MemoryPulledResult>> RecordPulledCoreAsync(RegistryCaller caller, Guid projectId, MemoryPulledRequest request, CancellationToken cancellationToken)
    {
        var ownerId = caller.UserId;
        if (request.Project is null)
            return MemoryResult<MemoryPulledResult>.Invalid("project is required: the facts of the checkout the files were written to.");
        if (request.Project.Problem() is { } badFacts)
            return MemoryResult<MemoryPulledResult>.Invalid(badFacts);

        var files = request.Files ?? [];
        if (files.Count > MemoryLimits.MaxFilesPerPush)
            return MemoryResult<MemoryPulledResult>.Invalid($"A pull may report at most {MemoryLimits.MaxFilesPerPush} files at once.");
        var taken = new List<(RelativePath Path, int Version)>(files.Count);
        foreach (var file in files)
        {
            if (file.Path is null || file.Path.Length > MemoryLimits.MaxPathLength || !RelativePath.TryCreate(file.Path, out var path))
                return MemoryResult<MemoryPulledResult>.Invalid($"'{file.Path}' is not a valid relative path of at most {MemoryLimits.MaxPathLength} characters.");
            if (file.Version < 1)
                return MemoryResult<MemoryPulledResult>.Invalid($"{path.Value}: version must be 1 or more.");
            taken.Add((path, file.Version));
        }

        if (taken.Select(t => t.Path.Value).Distinct(StringComparer.Ordinal).Count() != taken.Count)
            return MemoryResult<MemoryPulledResult>.Invalid("Each path may appear once per report.");

        var name = await _db.Projects.AsNoTracking()
            .Where(p => p.OwnerId == ownerId && p.Id == projectId)
            .Select(p => p.Name)
            .SingleOrDefaultAsync(cancellationToken);
        if (name is null)
            return MemoryResult<MemoryPulledResult>.UnknownProject($"No project {projectId}.");
        if (!await _db.Machines.AnyAsync(m => m.OwnerId == ownerId && m.Id == request.MachineId, cancellationToken))
            return MemoryResult<MemoryPulledResult>.UnknownMachine($"Machine {request.MachineId} is not registered. Register it with PUT /v1/machines/{{machineId}} first.");

        var folder = ProjectIdentity.From(request.MachineId, request.Project).Folder;
        var wanted = taken.Select(t => t.Path).ToList();
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                var existing = (await _db.MemoryFiles
                        .Where(f => f.OwnerId == ownerId && f.ProjectId == projectId && wanted.Contains(f.Path))
                        .LoadWholeAsync(_db, cancellationToken))
                    .ToDictionary(f => f.Path.Value, StringComparer.Ordinal);

                var now = DateTimeOffset.UtcNow;
                var outcomes = taken
                    .Select(t => existing.TryGetValue(t.Path.Value, out var file)
                        ? new MemoryPulledOutcome(t.Path.Value, file.RecordPulled(request.MachineId, folder, t.Version, now), t.Version, file.Id)
                        : new MemoryPulledOutcome(t.Path.Value, MemoryPulledChange.Unknown, t.Version, null))
                    .ToList();
                if (attempt < 3)
                    await _db.SaveChangesRacingAndDispatchAsync(_events, cancellationToken);
                else
                    await _db.SaveChangesAndDispatchAsync(_events, cancellationToken);
                return MemoryResult<MemoryPulledResult>.Ok(new MemoryPulledResult(projectId, name, folder, outcomes));
            }
            catch (Exception ex) when (attempt < 3 && MemoryRace.Lost(ex))
            {
                // A concurrent push or pull added this checkout's copy first, or a write or push changed the file after it was read: a
                // copy recorded now at the version pulled would take the file back from the newer one. Apply again over it.
                _db.ChangeTracker.Clear();
            }
        }
    }

    // The copies a stand-in's files brought along are filed by the harness folder's name; they belong to the checkout now.
    private async Task RefileStandInCopiesAsync(Guid ownerId, Guid projectId, Guid machineId, string harnessFolder, string folder, CancellationToken cancellationToken)
    {
        var files = await _db.MemoryFiles
            .Where(f => f.OwnerId == ownerId && f.ProjectId == projectId && f.Copies.Any(c => c.MachineId == machineId && c.Folder == harnessFolder))
            .LoadWholeAsync(_db, cancellationToken);
        foreach (var file in files)
            file.RefileCopy(machineId, harnessFolder, folder);
    }

    private async Task<List<MemoryFileOutcome>> ApplyAsync(
        Guid ownerId, Guid projectId, Guid machineId, string folder,
        IReadOnlyList<(RelativePath Path, byte[] Content, int? BaseVersion, Guid? SyncedId, DateTimeOffset? WrittenAt)> sent, IReadOnlyList<RelativePath> gone,
        Provenance? provenance, CancellationToken cancellationToken)
    {
        var wanted = sent.Select(s => s.Path).Concat(gone).ToList();
        var existing = (await _db.MemoryFiles
                .Where(f => f.OwnerId == ownerId && f.ProjectId == projectId && wanted.Contains(f.Path))
                .LoadWholeAsync(_db, cancellationToken))
            .ToDictionary(f => f.Path.Value, StringComparer.Ordinal);

        var now = DateTimeOffset.UtcNow;
        var outcomes = new List<MemoryFileOutcome>(wanted.Count);
        foreach (var (path, content, baseVersion, syncedId, writtenAt) in sent)
        {
            if (!existing.TryGetValue(path.Value, out var file))
                file = _db.MemoryFiles.Add(MemoryFile.Create(ownerId, projectId, path, now)).Entity;
            // A base numbered by another file (one merged into this since, or this path's file in the project the folder was in
            // before a link) names nothing here: its numbers were renumbered or never this file's.
            var recorded = file.Record(machineId, folder, content, now, syncedId is { } id && id != file.Id ? null : baseVersion, provenance, writtenAt);
            outcomes.Add(new MemoryFileOutcome(path.Value, recorded.Change, recorded.Version, file.Id));
        }

        foreach (var path in gone)
        {
            var recorded = existing.TryGetValue(path.Value, out var file)
                ? file.MarkDeleted(machineId, folder, now)
                : new MemoryFileRecorded(MemoryFileChange.Unknown, null);
            outcomes.Add(new MemoryFileOutcome(path.Value, recorded.Change, recorded.Version, file?.Id));
        }

        return outcomes;
    }

    /// <summary>The owner's projects that have memory, with counts, most recently changed first.</summary>
    public async Task<IReadOnlyList<MemoryProjectSummary>> ListProjectsAsync(RegistryCaller caller, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<MemoryService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Memory).Caller(caller);
        try
        {
            var projects = await ListProjectsCoreAsync(caller, cancellationToken);
            activity.Items(projects.Count).Outcome(ProtostarOutcome.Ok);
            return projects;
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    private async Task<IReadOnlyList<MemoryProjectSummary>> ListProjectsCoreAsync(RegistryCaller caller, CancellationToken cancellationToken)
    {
        var ownerId = caller.UserId;
        var groups = await _db.MemoryFiles.AsNoTracking()
            .Where(f => f.OwnerId == ownerId)
            .GroupBy(f => f.ProjectId)
            .Select(g => new
            {
                ProjectId = g.Key,
                Files = g.Count(),
                Versions = g.Sum(f => f.Versions.Count),
                UpdatedAt = g.Max(f => f.UpdatedAt),
            })
            .ToListAsync(cancellationToken);

        var ids = groups.Select(g => g.ProjectId).ToList();
        var names = await _db.Projects.AsNoTracking()
            .Where(p => ids.Contains(p.Id))
            .Select(p => new { p.Id, p.Name, p.Origin, StandIn = p.Keys.Any() && p.Keys.All(k => k.Kind == ProjectKeyKind.HarnessFolder) })
            .ToDictionaryAsync(p => p.Id, cancellationToken);
        var machines = await _db.MemoryFiles.AsNoTracking()
            .Where(f => f.OwnerId == ownerId)
            .SelectMany(f => f.Copies.Select(c => new { f.ProjectId, c.MachineId }))
            .Distinct()
            .ToListAsync(cancellationToken);

        return groups
            .Select(g => new MemoryProjectSummary(
                g.ProjectId, names.GetValueOrDefault(g.ProjectId)?.Name ?? "", g.Files, g.Versions,
                machines.Count(m => m.ProjectId == g.ProjectId), g.UpdatedAt, names.GetValueOrDefault(g.ProjectId)?.StandIn ?? false,
                names.GetValueOrDefault(g.ProjectId)?.Origin ?? ""))
            .OrderByDescending(s => s.UpdatedAt)
            .ToList();
    }

    /// <summary>Every memory file of one of the owner's projects, with its versions and copies but no content; <c>null</c> when the project is not the owner's.</summary>
    public async Task<MemoryProjectFiles?> ListFilesAsync(RegistryCaller caller, Guid projectId, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<MemoryService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Memory).Caller(caller).Project(projectId);
        try
        {
            var files = await ListFilesAsync(caller.UserId, projectId, null, cancellationToken);
            if (files is null)
                activity.Refused("not-found");
            else
                activity.Items(files.Files.Count).Outcome(ProtostarOutcome.Ok);
            return files;
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    // The project's files, or only the one with id `only`; `null` when the project is not the owner's.
    private async Task<MemoryProjectFiles?> ListFilesAsync(Guid ownerId, Guid projectId, Guid? only, CancellationToken cancellationToken)
    {
        var name = await _db.Projects.AsNoTracking()
            .Where(p => p.OwnerId == ownerId && p.Id == projectId)
            .Select(p => p.Name)
            .SingleOrDefaultAsync(cancellationToken);
        if (name is null)
            return null;

        var query = _db.MemoryFiles.AsNoTracking().Where(f => f.OwnerId == ownerId && f.ProjectId == projectId);
        if (only is { } id)
            query = query.Where(f => f.Id == id);
        // Projected, so listing never loads file content. One query, not split (registry#335): the rows are narrow, without content, so
        // repeating each version once per copy (a file has few copies) costs less than a round trip per collection, and a listing read in
        // one statement shows the versions and copies of one moment.
        var files = await query.AsSingleQuery()
            .Select(f => new
            {
                f.Id,
                f.Path,
                f.UpdatedAt,
                f.DeletedAt,
                f.ErasedAt,
                Versions = f.Versions.OrderBy(v => v.Number).Select(v => new MemoryVersionView(v.Number, v.Sha256.Value, v.Size, v.MachineId, v.CreatedAt, v.WrittenAt ?? v.CreatedAt, v.Provenance)).ToList(),
                Copies = f.Copies.Select(c => new { c.MachineId, c.Folder, c.VersionNumber, c.DeletedAt, c.UpdatedAt }).ToList(),
            })
            .ToListAsync(cancellationToken);

        var machineIds = files.SelectMany(f => f.Copies.Select(c => c.MachineId)).Distinct().ToList();
        var machineNames = await _db.Machines.AsNoTracking()
            .Where(m => m.OwnerId == ownerId && machineIds.Contains(m.Id))
            .ToDictionaryAsync(m => m.Id, m => m.Name, cancellationToken);

        return new MemoryProjectFiles(
            projectId,
            name,
            files.OrderBy(f => f.Path.Value, StringComparer.Ordinal)
                .Select(f => new MemoryFileView(
                    f.Id,
                    f.Path.Value,
                    f.Versions.Select(v => v with { Provenance = Provenance.OrMachine(v.Provenance, v.MachineId) }).ToList(),
                    f.Copies.OrderBy(c => c.MachineId).ThenBy(c => c.Folder, StringComparer.Ordinal)
                        .Select(c => new MemoryCopyView(c.MachineId, machineNames.GetValueOrDefault(c.MachineId), c.Folder, c.VersionNumber, c.DeletedAt, c.UpdatedAt))
                        .ToList(),
                    f.UpdatedAt,
                    f.DeletedAt,
                    f.ErasedAt is not null))
                .ToList());
    }
    /// <summary>The content of one of the owner's projects' memory files: each file's current version, or one given version of one file.</summary>
    /// <remarks>
    /// <c>path</c> limits the answer to one file, and <c>version</c> (which needs <c>path</c>) asks for that version
    /// instead of the current one. The current version is <see cref="MemoryFile.Current"/>. Copies are loaded to choose it, and then only the
    /// chosen versions' content, so a file with a long history costs one version's bytes.
    /// <para>
    /// With <paramref name="redacted"/>, each file's content is read as UTF-8 text and passed through
    /// <see cref="SecretRedactor"/>, as search indexes it, and its <c>sha256</c> and <c>size</c> describe the redacted
    /// bytes served. That is for reading memory as a person or an agent should; a pull needs the stored bytes and
    /// never asks for it.
    /// </para>
    /// </remarks>
    public async Task<MemoryResult<MemoryProjectContent>> GetContentAsync(
        RegistryCaller caller, Guid projectId, string? path, int? version, bool redacted, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<MemoryService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Memory).Caller(caller).Project(projectId).ResourceName(path).ResourceVersion(version);
        try
        {
            var result = Record(activity, await GetContentCoreAsync(caller, projectId, path, version, redacted, cancellationToken));
            if (result.Value is { } read)
                activity.Items(read.Files.Count).Bytes(read.Files.Sum(f => f.Size));
            return result;
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    private async Task<MemoryResult<MemoryProjectContent>> GetContentCoreAsync(
        RegistryCaller caller, Guid projectId, string? path, int? version, bool redacted, CancellationToken cancellationToken)
    {
        var ownerId = caller.UserId;
        RelativePath? wanted = null;
        if (path is not null)
        {
            if (path.Length > MemoryLimits.MaxPathLength || !RelativePath.TryCreate(path, out var valid))
                return MemoryResult<MemoryProjectContent>.Invalid($"'{path}' is not a valid relative path of at most {MemoryLimits.MaxPathLength} characters.");
            wanted = valid;
        }
        else if (version is not null)
        {
            return MemoryResult<MemoryProjectContent>.Invalid("A version needs the path of the file it is a version of.");
        }

        var name = await _db.Projects.AsNoTracking()
            .Where(p => p.OwnerId == ownerId && p.Id == projectId)
            .Select(p => p.Name)
            .SingleOrDefaultAsync(cancellationToken);
        if (name is null)
            return MemoryResult<MemoryProjectContent>.UnknownProject($"No project {projectId}.");

        var query = _db.MemoryFiles.AsNoTracking().Include(f => f.Copies).Where(f => f.OwnerId == ownerId && f.ProjectId == projectId);
        if (wanted is not null)
            query = query.Where(f => f.Path == wanted);
        var files = await query.ToListAsync(cancellationToken);
        if (wanted is not null && files.Count == 0)
            return MemoryResult<MemoryProjectContent>.UnknownFile($"Project {projectId} has no memory file {wanted.Value}.");
        if (wanted is not null && files[0].IsErased)
            return MemoryResult<MemoryProjectContent>.UnknownFile($"{wanted.Value} was erased with every version; nothing of it is kept.");

        // An erased file has no content left to serve; it is a marker only.
        files.RemoveAll(f => f.IsErased);

        var chosen = files.Select(f => (File: f, Current: f.Current())).Select(c => (c.File, c.Current, Number: version ?? c.Current.Version)).ToList();
        var ids = chosen.Select(c => c.File.Id).ToList();
        var numbers = chosen.Select(c => c.Number).Distinct().ToList();
        // Can fetch a few versions too many (another file's number); the exact pairs are matched below.
        var versions = (await _db.MemoryFileVersions.AsNoTracking()
                .Where(v => ids.Contains(v.MemoryFileId) && numbers.Contains(v.Number))
                .ToListAsync(cancellationToken))
            .ToDictionary(v => (v.MemoryFileId, v.Number));
        if (version is not null && !versions.ContainsKey((chosen[0].File.Id, version.Value)))
            return MemoryResult<MemoryProjectContent>.UnknownFile($"{wanted!.Value} has no version {version}.");

        // Every version's base, numbers only, so a client can tell which versions build on the one it has.
        var fileIds = files.Select(f => f.Id).ToList();
        var history = (await _db.MemoryFileVersions.AsNoTracking()
                .Where(v => fileIds.Contains(v.MemoryFileId))
                .Select(v => new { v.MemoryFileId, v.Number, v.BaseNumber })
                .ToListAsync(cancellationToken))
            .ToLookup(v => v.MemoryFileId, v => new MemoryVersionBase(v.Number, v.BaseNumber));

        var machineIds = files.SelectMany(f => f.Copies).Where(c => c.DeletedAt is not null).Select(c => c.MachineId)
            .Concat(versions.Values.Select(v => v.MachineId))
            .Distinct().ToList();
        var machineNames = await _db.Machines.AsNoTracking()
            .Where(m => m.OwnerId == ownerId && machineIds.Contains(m.Id))
            .ToDictionaryAsync(m => m.Id, m => m.Name, cancellationToken);

        return MemoryResult<MemoryProjectContent>.Ok(new MemoryProjectContent(
            projectId,
            name,
            chosen.OrderBy(c => c.File.Path.Value, StringComparer.Ordinal)
                .Select(c =>
                {
                    var v = versions[(c.File.Id, c.Number)];
                    var (content, sha256) = redacted ? Redact(v.Content, v.Sha256) : (v.Content, v.Sha256);
                    return new MemoryFileContent(
                        c.File.Id, c.File.Path.Value, v.Number, sha256.Value, content.LongLength, content, v.Number == c.Current.Version, c.Current.DeletedEverywhere,
                        v.MachineId, machineNames.GetValueOrDefault(v.MachineId),
                        [.. history[c.File.Id].OrderBy(h => h.Version)],
                        c.File.Copies.Where(k => k.DeletedAt is not null)
                            .OrderBy(k => k.MachineId).ThenBy(k => k.Folder, StringComparer.Ordinal)
                            .Select(k => new MemoryCopyView(k.MachineId, machineNames.GetValueOrDefault(k.MachineId), k.Folder, k.VersionNumber, k.DeletedAt, k.UpdatedAt))
                            .ToList(),
                        v.DatedAt,
                        Provenance.OrMachine(v.Provenance, v.MachineId));
                })
                .ToList()));
    }

    /// <summary>The redacted memory of the project <paramref name="project"/> names, or of its one file at <paramref name="path"/>, as an agent reads it.</summary>
    /// <param name="caller">The signed-in user whose memory is read.</param>
    /// <param name="project">The project's id or name, or text in its name or origin, matched against the caller's projects that have memory.</param>
    /// <param name="path">One file's path in the project's memory folder; <c>null</c> or blank for every file.</param>
    /// <param name="version">That file's version to read, which needs <paramref name="path"/> or <paramref name="id"/>; <c>null</c> for the current one.</param>
    /// <param name="id">One file by its id instead of <paramref name="project"/> and <paramref name="path"/> (ADR 0009); an id it absorbed finds it too.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <remarks>
    /// <see cref="ProjectService.FindAsync"/>'s rule: an id matches exactly, then a whole name ignoring case (ADR 0010); anything
    /// else is text in the name or the origin, ignoring case. When text matches several projects, one whose whole origin it is
    /// wins; otherwise the matches come back to choose from (ADR 0007, story 10.2). <c>.</c> is refused: it means the folder the CLI runs in.
    /// </remarks>
    public async Task<MemoryRead> ReadAsync(RegistryCaller caller, string? project, string? path, int? version, CancellationToken cancellationToken, string? id = null)
    {
        using var activity = ProtostarTelemetry.StartService<MemoryService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Memory).Caller(caller).ResourceName(path).ResourceVersion(version);
        try
        {
            var read = await ReadCoreAsync(caller, project, path, version, cancellationToken, id);
            if (read.Content is { } content)
                activity.Project(content.ProjectId).Items(content.Files.Count).Outcome(ProtostarOutcome.Ok);
            else
                activity.Refused(read.Outcome);
            return read;
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    private async Task<MemoryRead> ReadCoreAsync(RegistryCaller caller, string? project, string? path, int? version, CancellationToken cancellationToken, string? id = null)
    {
        if (version is < 1)
            return MemoryRead.Refused(MemoryReadOutcome.Invalid, "version must be 1 or more.");

        Guid projectId;
        string projectName;
        if (id is not null)
        {
            if (!string.IsNullOrWhiteSpace(project) || !string.IsNullOrWhiteSpace(path))
                return MemoryRead.Refused(MemoryReadOutcome.Invalid, "Give a file's id, or its project and path, not both.");
            if (await LocateAsync(caller, id, cancellationToken) is not { } located)
                return MemoryRead.Refused(MemoryReadOutcome.UnknownFile, $"No memory file has the id '{id}'.");
            (projectId, projectName, path) = (located.ProjectId, located.ProjectName, located.Path);
        }
        else
        {
            var (found, refused) = await FindWithMemoryAsync(caller, project, cancellationToken);
            if (found is null)
                return refused!;
            (projectId, projectName) = (found.ProjectId, found.ProjectName);
        }

        var content = await GetContentCoreAsync(caller, projectId, string.IsNullOrWhiteSpace(path) ? null : path, version, redacted: true, cancellationToken);
        return content.Failure switch
        {
            MemoryFailure.None => new MemoryRead(MemoryReadOutcome.Found, null, content.Value, []),
            MemoryFailure.Invalid => MemoryRead.Refused(MemoryReadOutcome.Invalid, content.Message!),
            // The service names the project by its id; the caller knows it by its name.
            _ => MemoryRead.Refused(MemoryReadOutcome.UnknownFile, content.Message!.Replace(projectId.ToString(), projectName, StringComparison.OrdinalIgnoreCase)),
        };
    }

    /// <summary>The memory files of every project of the caller's that has memory, or of the one <paramref name="project"/> names, without content.</summary>
    /// <remarks>Names the project as <see cref="ReadAsync"/> does. Each file lists which machine's copy holds which version.</remarks>
    public async Task<MemoryList> ListAsync(RegistryCaller caller, string? project, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<MemoryService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Memory).Caller(caller);
        try
        {
            var list = await ListCoreAsync(caller, project, cancellationToken);
            if (list.Refused is { } refused)
                activity.Refused(refused.Outcome);
            else
                activity.Items(list.Projects.Count).Outcome(ProtostarOutcome.Ok);
            return list;
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    private async Task<MemoryList> ListCoreAsync(RegistryCaller caller, string? project, CancellationToken cancellationToken)
    {
        IReadOnlyList<MemoryProjectSummary> chosen;
        if (string.IsNullOrWhiteSpace(project))
        {
            chosen = await ListProjectsCoreAsync(caller, cancellationToken);
        }
        else
        {
            var (found, refused) = await FindWithMemoryAsync(caller, project, cancellationToken);
            if (found is null)
                return new MemoryList(refused, []);
            chosen = [found];
        }

        var listed = new List<(MemoryProjectSummary, MemoryProjectFiles)>(chosen.Count);
        foreach (var summary in chosen)
        {
            if (await ListFilesAsync(caller.UserId, summary.ProjectId, null, cancellationToken) is { } files)
                listed.Add((summary, files));
        }

        return new MemoryList(null, listed);
    }

    // Tags the span with how a memory operation ended, and the file it acted on when there is one.
    private static MemoryResult<T> Record<T>(Activity? activity, MemoryResult<T> result)
    {
        if (result.Failure != MemoryFailure.None)
        {
            activity.Refused(result.Failure);
            return result;
        }

        switch (result.Value)
        {
            case MemoryWriteResult written:
                activity.ResourceId(written.Id).ResourceName(written.Path).ResourceVersion(written.Version).Project(written.ProjectId)
                    .Outcome(written.Change switch
                    {
                        MemoryFileChange.Created or MemoryFileChange.Versioned => ProtostarOutcome.Created,
                        MemoryFileChange.Unchanged => ProtostarOutcome.Unchanged,
                        _ => ProtostarOutcome.Ok,
                    });
                break;
            case MemoryDeleteResult deleted:
                activity.ResourceId(deleted.Id).ResourceName(deleted.Path).Project(deleted.ProjectId)
                    .Outcome(deleted.Change == MemoryFileChange.Unchanged ? ProtostarOutcome.Unchanged : ProtostarOutcome.Ok);
                break;
            case MemoryMoveResult moved:
                // Ids only: the span names the file it ended in and the project it went to, never a project's name.
                activity.ResourceId(moved.Id).ResourceName(moved.Path).Project(moved.ProjectId).Outcome(ProtostarOutcome.Ok);
                break;
            case MemoryPulledResult pulled:
                activity.Items(pulled.Files.Count).Outcome(ProtostarOutcome.Ok);
                break;
            default:
                activity.Outcome(ProtostarOutcome.Ok);
                break;
        }

        return result;
    }

    // The project with memory that `project` names, or the refusal, by ProjectReference's rule over the projects with memory.
    private async Task<(MemoryProjectSummary? Found, MemoryRead? Refused)> FindWithMemoryAsync(RegistryCaller caller, string? project, CancellationToken cancellationToken)
    {
        if (ProjectReference.Problem(project) is { } problem)
            return (null, MemoryRead.Refused(MemoryReadOutcome.Invalid, problem));

        var projects = await ListProjectsCoreAsync(caller, cancellationToken);
        var match = ProjectReference.Resolve(project, [.. projects.Select(p => new ProjectCandidate(p.ProjectId, p.ProjectName, p.ProjectOrigin))]);
        var typed = project!.Trim();
        return match.Outcome switch
        {
            ProjectReferenceOutcome.Found => (projects.First(p => p.ProjectId == match.Project!.Id), null),
            ProjectReferenceOutcome.Ambiguous => (null, new MemoryRead(MemoryReadOutcome.Ambiguous, $"'{typed}' matches more than one project with memory. Give its name.", null,
                [.. match.Candidates.Select(c => projects.First(p => p.ProjectId == c.Id))])),
            _ => (null, new MemoryRead(MemoryReadOutcome.UnknownProject, $"No project with memory matches '{typed}'.", null, projects)),
        };
    }

    // The content with known secrets replaced by markers, and its hash; content with none comes back as it was.
    private static (byte[] Content, Sha256Hash Sha256) Redact(byte[] content, Sha256Hash sha256)
    {
        var text = Encoding.UTF8.GetString(content);
        var redacted = SecretRedactor.Redact(text);
        if (ReferenceEquals(redacted, text))
            return (content, sha256);
        var bytes = Encoding.UTF8.GetBytes(redacted);
        return (bytes, Sha256Hash.Of(bytes));
    }
}

/// <summary>A memory push: the changed and deleted files of one project folder on one machine.</summary>
/// <param name="MachineId">The registered machine the folder is on.</param>
/// <param name="Project">The facts of the folder the memory belongs to, as for sessions.</param>
/// <param name="Files">Files whose content changed or is new, with their content.</param>
/// <param name="Deleted">Paths of files deleted in the folder since they were backed up.</param>
/// <param name="HarnessFolder">
/// The harness's own name for the memory folder (ADR 0008). Alone, for memory nobody can place: it is filed under that
/// folder's stand-in project on this machine. With <paramref name="Project"/>, the folder is placed now, and a stand-in it had
/// is replaced by the project the facts resolve to, its memory moving there first.
/// </param>
public sealed record MemoryPushRequest(
    Guid MachineId, ProjectFacts? Project, IReadOnlyList<MemoryFileUpload>? Files, IReadOnlyList<string>? Deleted, MemoryHarnessFolder? HarnessFolder = null);

/// <summary>A harness memory folder as a push names it.</summary>
/// <param name="Harness">The harness id, for example <c>claude-code</c>.</param>
/// <param name="Name">The folder's name in the harness's projects folder, as the harness wrote it, for example <c>-home-me-src-zoe</c>.</param>
public sealed record MemoryHarnessFolder(string? Harness, string? Name);

/// <summary>One file of a memory push.</summary>
/// <param name="Path">Its path within the memory folder, with <c>/</c> separators.</param>
/// <param name="Content">Its bytes (base64 in JSON).</param>
/// <param name="BaseVersion">The version this machine last synced for the file, which it edited; absent for a file new on this machine.</param>
/// <param name="Id">The id of the file this machine last synced it as (registry#160); when that is not the file's own id, <paramref name="BaseVersion"/> is ignored, since it is another file's number.</param>
/// <param name="WrittenAt">
/// When the content was last written on this machine, its modification time (registry#227); absent when unknown. Kept on the version the
/// push creates, unless it is more than a few minutes after the registry's clock or before the Unix epoch (<see cref="MemoryWrittenAtPolicy"/>).
/// </param>
public sealed record MemoryFileUpload(string? Path, byte[]? Content, int? BaseVersion = null, Guid? Id = null, DateTimeOffset? WrittenAt = null);

/// <summary>A write of one memory file: its new content, and the version it was edited from.</summary>
/// <param name="MachineId">The registered machine the write was made on.</param>
/// <param name="Path">The file's path within the memory folder, with <c>/</c> separators.</param>
/// <param name="Content">Its new bytes (base64 in JSON).</param>
/// <param name="BaseVersion">The version the writer edited, which must still be current; absent to create the file.</param>
public sealed record MemoryWriteRequest(Guid MachineId, string? Path, byte[]? Content, int? BaseVersion = null);

/// <summary>A write of one memory file named by its id: its new content, and the version it was edited from.</summary>
/// <param name="MachineId">The registered machine the write was made on.</param>
/// <param name="Content">Its new bytes (base64 in JSON).</param>
/// <param name="BaseVersion">The version the writer edited, which must still be current; absent to create the file again where it is deleted or erased.</param>
public sealed record MemoryFileWriteRequest(Guid MachineId, byte[]? Content, int? BaseVersion = null);

/// <summary>Where a memory file is filed now.</summary>
/// <param name="Id">The file's own id, which differs from the id asked for when that one was absorbed.</param>
/// <param name="ProjectId">The project it is filed under now.</param>
/// <param name="ProjectName">That project's name.</param>
/// <param name="Path">Its path in the project's memory folder.</param>
public sealed record MemoryFileLocation(Guid Id, Guid ProjectId, string ProjectName, string Path);

/// <summary>One memory file found by id: its project, its versions and copies, and the content asked for.</summary>
/// <param name="Content">The version read, when content was asked for and the file is not erased; otherwise <c>null</c>.</param>
public sealed record MemoryFileDetail(Guid ProjectId, string ProjectName, MemoryFileView File, MemoryFileContent? Content);

/// <summary>A pull's report of what one checkout took: the files it wrote or found equal, each at the version it downloaded.</summary>
/// <param name="MachineId">The registered machine the checkout is on.</param>
/// <param name="Project">The checkout's facts, as for a push; they name the folder its copy is filed by.</param>
/// <param name="Files">Each file the checkout now holds at the registry's version.</param>
public sealed record MemoryPulledRequest(Guid MachineId, ProjectFacts? Project, IReadOnlyList<MemoryPulledFile>? Files);

/// <summary>One file a pull took.</summary>
/// <param name="Path">Its path within the memory folder, with <c>/</c> separators.</param>
/// <param name="Version">The version the pull downloaded and the checkout now holds.</param>
public sealed record MemoryPulledFile(string? Path, int Version);

/// <summary>What recording a pull did: the project, the folder the copies are filed by, and each file's outcome.</summary>
public sealed record MemoryPulledResult(Guid ProjectId, string ProjectName, string Folder, IReadOnlyList<MemoryPulledOutcome> Files);

/// <summary>What happened to one reported file.</summary>
/// <param name="Path">The file's path.</param>
/// <param name="Change">What changed.</param>
/// <param name="Version">The version reported.</param>
/// <param name="Id">The file's id; <c>null</c> for <see cref="MemoryPulledChange.Unknown"/>.</param>
public sealed record MemoryPulledOutcome(string Path, MemoryPulledChange Change, int Version, Guid? Id);

/// <summary>What a delete did.</summary>
/// <param name="Change"><c>Deleted</c> (versions kept), <c>Erased</c> (every version removed), or <c>Unchanged</c> (it already was).</param>
/// <param name="Versions">How many versions the file keeps after a delete, or how many were erased.</param>
/// <param name="Id">The file's id, which an erased file keeps.</param>
public sealed record MemoryDeleteResult(Guid ProjectId, string ProjectName, string Path, MemoryFileChange Change, int Versions, Guid Id);

/// <summary>Where to move a memory file.</summary>
/// <param name="Project">The project, by id, short name or whole origin, ignoring case (ADR 0010).</param>
/// <param name="Path">A new path within the memory folder; absent to keep the file's.</param>
/// <param name="Merge">Whether to merge into a file the destination already has at the path, instead of refusing.</param>
public sealed record MemoryMoveRequest(string? Project, string? Path = null, bool Merge = false);

/// <summary>What a move did.</summary>
/// <param name="Id">The file's id now: its own, or for a merge the id of the file it was merged into (which its own id now reads).</param>
/// <param name="FromProjectId">The project it was in.</param>
/// <param name="FromProjectName">That project's name.</param>
/// <param name="FromPath">Its path there.</param>
/// <param name="ProjectId">The project it is in now.</param>
/// <param name="ProjectName">That project's name.</param>
/// <param name="Path">Its path now.</param>
/// <param name="Merged">Whether it was merged into a file already there.</param>
public sealed record MemoryMoveResult(
    Guid Id, Guid FromProjectId, string FromProjectName, string FromPath, Guid ProjectId, string ProjectName, string Path, bool Merged);

/// <summary>What a write did.</summary>
/// <param name="Change"><c>Created</c>, <c>Versioned</c>, or <c>Unchanged</c> (the content is a version already, which is now current).</param>
/// <param name="Version">The file's current version after the write.</param>
/// <param name="Id">The file's id: new for a file created at a path that had none, otherwise the file's own.</param>
public sealed record MemoryWriteResult(Guid ProjectId, string ProjectName, string Path, MemoryFileChange Change, int Version, Guid Id);

/// <summary>What a push did: the project and folder the memory was filed under, and each file's outcome.</summary>
public sealed record MemoryPushResult(Guid ProjectId, string ProjectName, string Folder, IReadOnlyList<MemoryFileOutcome> Files);

/// <summary>What happened to one file of a push.</summary>
/// <param name="Path">The file's path.</param>
/// <param name="Change">What changed.</param>
/// <param name="Version">The version this machine's copy now points at; <c>null</c> for a deletion of a path the registry has no file for.</param>
/// <param name="Id">The file's id; <c>null</c> for a deletion of a path the registry has no file for.</param>
public sealed record MemoryFileOutcome(string Path, MemoryFileChange Change, int? Version, Guid? Id);

/// <summary>A project that has memory.</summary>
/// <param name="ProjectId">The project.</param>
/// <param name="ProjectName">The project's short name (ADR 0010).</param>
/// <param name="Files">How many files it has.</param>
/// <param name="Versions">How many versions they have in all.</param>
/// <param name="Machines">How many machines have a copy of any of them.</param>
/// <param name="UpdatedAt">When a file last changed.</param>
/// <param name="StandIn">Whether it is the stand-in for a harness memory folder nobody could place (ADR 0008): it has no checkout anywhere.</param>
/// <param name="ProjectOrigin">Where the project was seen from: a remote or a folder. Display only.</param>
public sealed record MemoryProjectSummary(Guid ProjectId, string ProjectName, int Files, int Versions, int Machines, DateTimeOffset UpdatedAt, bool StandIn, string ProjectOrigin);

/// <summary>A project's memory files.</summary>
public sealed record MemoryProjectFiles(Guid ProjectId, string ProjectName, IReadOnlyList<MemoryFileView> Files);

/// <summary>One memory file, its versions and its copies, without content.</summary>
/// <param name="Id">The file's own id, which never changes (ADR 0009).</param>
/// <param name="DeletedAt">When the file was deleted from the registry for every machine (<c>memory delete</c>); <c>null</c> while it is not.</param>
/// <param name="Erased">Whether every version was erased (<c>memory delete --all-versions</c>): then it has no versions and no copies, and is listed only so a client knows the path is a marker.</param>
public sealed record MemoryFileView(
    Guid Id, string Path, IReadOnlyList<MemoryVersionView> Versions, IReadOnlyList<MemoryCopyView> Copies, DateTimeOffset UpdatedAt, DateTimeOffset? DeletedAt, bool Erased);

/// <summary>One version of a memory file.</summary>
/// <param name="Version">Its number, from 1.</param>
/// <param name="Sha256">Uppercase hex SHA-256 of its content.</param>
/// <param name="Size">Its size in bytes.</param>
/// <param name="MachineId">The machine that first sent this content.</param>
/// <param name="CreatedAt">When the registry first stored it.</param>
/// <param name="WrittenAt">
/// When its content was last written on the machine that sent it (registry#227), or <paramref name="CreatedAt"/> when that machine did not say.
/// </param>
/// <param name="Provenance">
/// Where the content first came from, as recorded when it was sent (ADR 0012): the machine's name and operating system then,
/// the CLI and harness versions, the source folder. For a version stored before the registry kept this, only its machine id is known.
/// </param>
public sealed record MemoryVersionView(
    int Version, string Sha256, long Size, Guid MachineId, DateTimeOffset CreatedAt, DateTimeOffset WrittenAt, Provenance? Provenance = null);

/// <summary>One checkout's copy of a memory file.</summary>
/// <param name="MachineId">The machine.</param>
/// <param name="MachineName">The machine's name, or <c>null</c> once it is no longer registered.</param>
/// <param name="Folder">The folder on that machine: the main worktree for git.</param>
/// <param name="Version">The version it last sent, or took in a pull.</param>
/// <param name="DeletedAt">When the file was found deleted there; <c>null</c> while present.</param>
/// <param name="UpdatedAt">When this copy last changed.</param>
public sealed record MemoryCopyView(Guid MachineId, string? MachineName, string Folder, int Version, DateTimeOffset? DeletedAt, DateTimeOffset UpdatedAt);

/// <summary>The content of a project's memory files.</summary>
public sealed record MemoryProjectContent(Guid ProjectId, string ProjectName, IReadOnlyList<MemoryFileContent> Files);

/// <summary>One version of one memory file, with its bytes.</summary>
/// <param name="Id">The file's id (ADR 0009).</param>
/// <param name="Path">The file's path.</param>
/// <param name="Version">The version's number.</param>
/// <param name="Sha256">Uppercase hex SHA-256 of <paramref name="Content"/>.</param>
/// <param name="Size">Its size in bytes.</param>
/// <param name="Content">Its bytes (base64 in JSON).</param>
/// <param name="Current">Whether this is the file's current version (<see cref="MemoryFile.Current"/>).</param>
/// <param name="DeletedEverywhere">Whether every machine's copy has deleted the file.</param>
/// <param name="MachineId">The machine that first sent this content, as <see cref="MemoryFileVersion.MachineId"/>.</param>
/// <param name="MachineName">That machine's name, or <c>null</c> once it is no longer registered.</param>
/// <param name="History">Every version of the file with the version it was edited from, oldest first.</param>
/// <param name="DeletedOn">The copies that deleted it; the others still hold it.</param>
/// <param name="Provenance">Where this version came from (ADR 0012), as <see cref="MemoryVersionView.Provenance"/>.</param>
/// <param name="WrittenAt">When this version's content was written, as <see cref="MemoryVersionView.WrittenAt"/> (registry#227).</param>
/// <remarks>
/// <paramref name="MachineId"/> and <paramref name="MachineName"/> let a pulling machine say where a version it cannot
/// take came from ("changed here and on vm-laptop") and name the copy it keeps beside its own; <paramref name="History"/>
/// lets it tell a version that builds on its own from a parallel edit (protostar-cli#47).
/// </remarks>
public sealed record MemoryFileContent(
    Guid Id, string Path, int Version, string Sha256, long Size, byte[] Content, bool Current, bool DeletedEverywhere,
    Guid MachineId, string? MachineName, IReadOnlyList<MemoryVersionBase> History, IReadOnlyList<MemoryCopyView> DeletedOn,
    DateTimeOffset WrittenAt, Provenance? Provenance = null);

/// <summary>One version of a memory file and the version it was edited from.</summary>
/// <param name="Version">Its number.</param>
/// <param name="Base">The version its sender had last synced (<see cref="MemoryFileVersion.BaseNumber"/>); <c>null</c> when unknown or none.</param>
public sealed record MemoryVersionBase(int Version, int? Base);

/// <summary>What <see cref="MemoryService.ReadAsync"/> found.</summary>
public enum MemoryReadOutcome
{
    Found,

    /// <summary>An argument was missing or malformed.</summary>
    Invalid,

    /// <summary>No project with memory matches; <see cref="MemoryRead.Projects"/> lists every one that has memory.</summary>
    UnknownProject,

    /// <summary>The project has no memory file at that path.</summary>
    UnknownFile,

    /// <summary>The text matches several projects and is none's whole name; <see cref="MemoryRead.Projects"/> lists them.</summary>
    Ambiguous,
}

/// <summary>A project's redacted memory as an agent reads it, or why it could not be read.</summary>
/// <param name="Message">For a refusal, why, in words.</param>
/// <param name="Projects">The projects to choose from, for <see cref="MemoryReadOutcome.UnknownProject"/> and <see cref="MemoryReadOutcome.Ambiguous"/>.</param>
public sealed record MemoryRead(MemoryReadOutcome Outcome, string? Message, MemoryProjectContent? Content, IReadOnlyList<MemoryProjectSummary> Projects)
{
    public static MemoryRead Refused(MemoryReadOutcome outcome, string message) => new(outcome, message, null, []);
}

/// <summary>Why a memory request was refused.</summary>
public enum MemoryFailure
{
    None,
    Invalid,
    TooLarge,
    UnknownMachine,
    UnknownProject,
    UnknownFile,

    /// <summary>A write named a base that is no longer the file's current version.</summary>
    Stale,

    /// <summary>A create named a path that is in use.</summary>
    Exists,

    /// <summary>A move's destination already has a file at the path, and no merge was asked for (or that file was erased).</summary>
    PathTaken,

    /// <summary>A name fits more than one of the caller's projects.</summary>
    AmbiguousProject,
}

/// <summary>A value, or why a memory request was refused.</summary>
/// <param name="CurrentVersion">For <see cref="MemoryFailure.Stale"/> and <see cref="MemoryFailure.Exists"/>, the file's current version.</param>
public sealed record MemoryResult<T>(T? Value, MemoryFailure Failure, string? Message, int? CurrentVersion = null)
{
    public static MemoryResult<T> Ok(T value) => new(value, MemoryFailure.None, null);

    public static MemoryResult<T> Invalid(string message) => new(default, MemoryFailure.Invalid, message);

    public static MemoryResult<T> TooLarge(string message) => new(default, MemoryFailure.TooLarge, message);

    public static MemoryResult<T> UnknownMachine(string message) => new(default, MemoryFailure.UnknownMachine, message);

    public static MemoryResult<T> UnknownProject(string message) => new(default, MemoryFailure.UnknownProject, message);

    public static MemoryResult<T> UnknownFile(string message) => new(default, MemoryFailure.UnknownFile, message);

    public static MemoryResult<T> Stale(string message, int currentVersion) => new(default, MemoryFailure.Stale, message, currentVersion);

    public static MemoryResult<T> Exists(string message, int currentVersion) => new(default, MemoryFailure.Exists, message, currentVersion);

    public static MemoryResult<T> PathTaken(string message, Guid takenBy) => new(default, MemoryFailure.PathTaken, message) { TakenBy = takenBy };

    public static MemoryResult<T> AmbiguousProject(string message) => new(default, MemoryFailure.AmbiguousProject, message);

    /// <summary>For <see cref="MemoryFailure.PathTaken"/>, the id of the file already at the path.</summary>
    public Guid? TakenBy { get; init; }
}

/// <summary>Memory listed for an agent: each project with its files, or the refusal of the project asked for.</summary>
/// <param name="Refused">Why the project asked for was not found; <c>null</c> when listed.</param>
/// <param name="Projects">Each project listed, with its files.</param>
public sealed record MemoryList(MemoryRead? Refused, IReadOnlyList<(MemoryProjectSummary Summary, MemoryProjectFiles Files)> Projects);
