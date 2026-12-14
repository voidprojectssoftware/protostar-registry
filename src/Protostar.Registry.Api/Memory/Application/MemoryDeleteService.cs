using System.Diagnostics;
using Protostar.Registry.Api.Common;
using Protostar.Registry.Api.Identity;
using Protostar.Registry.Api.Infrastructure;
using Protostar.Registry.Api.Projects;
using Protostar.Registry.Api.Skills;

namespace Protostar.Registry.Api.Memory;

/// <summary>Application service for what deleting or erasing a memory file removes, and for doing it only when the file is named in full (ADR 0007, registry#134).</summary>
/// <remarks>
/// The one source of a memory delete's facts: the HTTP preview the CLI's question reads, <c>preview_delete_memory</c>, and
/// what <c>delete_memory</c> answers went. Both forms of CLI ADR 0002 are here: a delete that keeps the versions, and with
/// <c>allVersions</c> an erase that removes them. The delete itself is <see cref="MemoryService.DeleteAsync"/>, as the HTTP
/// delete's.
/// </remarks>
public sealed class MemoryDeleteService
{
    private readonly ProjectService _projects;
    private readonly MemoryService _memory;

    public MemoryDeleteService(ProjectService projects, MemoryService memory)
    {
        _projects = projects;
        _memory = memory;
    }

    /// <summary>What deleting (or with <paramref name="allVersions"/>, erasing) the memory file <paramref name="path"/> would remove.</summary>
    /// <param name="caller">The caller.</param>
    /// <param name="project">The project's id, or text in its name, as <see cref="ProjectService.FindAsync"/> takes it.</param>
    /// <param name="path">The file's path in the project's memory folder.</param>
    /// <param name="allVersions">Erase every version too, rather than keep them.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    public async Task<DeleteStep<ProjectFind, MemoryDeletePreview>> PreviewAsync(
        RegistryCaller caller, string? project, string? path, bool allVersions, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<MemoryDeleteService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Memory, name: path).Caller(caller);
        try
        {
            return Record(activity, await PreviewCoreAsync(caller, project, path, allVersions, cancellationToken));
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    private async Task<DeleteStep<ProjectFind, MemoryDeletePreview>> PreviewCoreAsync(
        RegistryCaller caller, string? project, string? path, bool allVersions, CancellationToken cancellationToken)
    {
        var found = await _projects.FindAsync(caller, project, cancellationToken);
        if (found.Project is not { } target)
            return DeleteStep<ProjectFind, MemoryDeletePreview>.NotFound(found);
        if (path is null || path.Length > MemoryLimits.MaxPathLength || !RelativePath.TryCreate(path, out var valid))
            return DeleteStep<ProjectFind, MemoryDeletePreview>.Refused(
                found, DeleteRefusal.Invalid, $"'{path}' is not a valid relative path of at most {MemoryLimits.MaxPathLength} characters.");

        var files = await _memory.ListFilesAsync(caller, target.ProjectId, cancellationToken);
        if (files?.Files.SingleOrDefault(f => f.Path == valid.Value) is not { } file)
            return DeleteStep<ProjectFind, MemoryDeletePreview>.Refused(
                found, DeleteRefusal.NotFound, $"Project {target.Name} has no memory file {valid.Value}. Use list_memory to see its files.");

        return new(found, MemoryDeletePreview.Of(files.ProjectId, files.ProjectName, file, allVersions));
    }

    /// <summary>Deletes or erases the file the arguments find when <paramref name="confirm"/> is its path in full; answers what went.</summary>
    /// <param name="confirm">The file's path, as the preview's <see cref="MemoryDeletePreview.Confirm"/> gives it.</param>
    /// <remarks>The answer's <see cref="MemoryDeletePreview.Outcome"/> is what the delete did, which a delete racing it may have made <c>unchanged</c>.</remarks>
    public async Task<DeleteStep<ProjectFind, MemoryDeletePreview>> DeleteAsync(
        RegistryCaller caller, string? project, string? path, bool allVersions, string? confirm, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<MemoryDeleteService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Memory, name: path).Caller(caller);
        try
        {
            var step = Record(activity, await DeleteCoreAsync(caller, project, path, allVersions, confirm, cancellationToken));
            if (step.Preview is { Outcome: "unchanged" })
                activity.Outcome(ProtostarOutcome.Unchanged);
            return step;
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    private async Task<DeleteStep<ProjectFind, MemoryDeletePreview>> DeleteCoreAsync(
        RegistryCaller caller, string? project, string? path, bool allVersions, string? confirm, CancellationToken cancellationToken)
    {
        var preview = await PreviewCoreAsync(caller, project, path, allVersions, cancellationToken);
        if (preview.Preview is not { } goes)
            return preview;
        if (DeleteConfirmation.Problem(goes.Confirm, confirm) is { } problem)
            return preview with { Preview = null, Refusal = DeleteRefusal.NotConfirmed, Message = problem };

        var deleted = await _memory.DeleteAsync(caller, goes.ProjectId, goes.Path, allVersions, cancellationToken);
        return deleted.Value is { } done
            ? preview with { Preview = goes with { Outcome = MemoryDeletePreview.OutcomeOf(done.Change) } }
            : preview with { Preview = null, Refusal = DeleteRefusal.NotFound, Message = deleted.Message };
    }

    // Tags the span with the project a preview or delete found and how it ended: a project lookup that found nothing carries the
    // lookup's own outcome as its refusal.
    private static DeleteStep<ProjectFind, MemoryDeletePreview> Record(Activity? activity, DeleteStep<ProjectFind, MemoryDeletePreview> step)
    {
        activity.Project(step.Find.Project?.ProjectId);
        if (step.Refusal != DeleteRefusal.None)
            activity.Refused(step.Refusal);
        else if (step.Preview is null)
            activity.Refused(step.Find.Outcome);
        else
            activity.Outcome(ProtostarOutcome.Ok);
        return step;
    }
}

/// <summary>What deleting or erasing a memory file removes and what stays: the delete preview the CLI's question and <c>delete_memory</c> share.</summary>
/// <param name="Id">The file's id (ADR 0009), which a delete keeps.</param>
/// <param name="ProjectId">The file's project.</param>
/// <param name="Project">That project's name.</param>
/// <param name="Path">The file's path in the project's memory folder.</param>
/// <param name="Confirm">What <c>confirm</c> must be to delete it: its path.</param>
/// <param name="AllVersions">Whether this is the erase, which removes every version, rather than the delete, which keeps them.</param>
/// <param name="Outcome">
/// <c>deleted</c> (marked deleted for every machine, versions kept), <c>erased</c> (every version removed), or <c>unchanged</c>
/// when the file already is.
/// </param>
/// <param name="Versions">How many versions the registry holds: kept by a delete, removed by an erase.</param>
/// <param name="CurrentVersion">The newest version's number; <c>null</c> when none is held.</param>
/// <param name="AlreadyDeleted">The file is already deleted for every machine.</param>
/// <param name="AlreadyErased">The file is already erased.</param>
/// <param name="Copies">The machines known to hold a copy, and which version; none of them is deleted.</param>
/// <param name="Goes">What the delete removes, in a sentence or two.</param>
/// <param name="Stays">What it leaves, in a sentence or two.</param>
public sealed record MemoryDeletePreview(
    Guid Id, Guid ProjectId, string Project, string Path, string Confirm, bool AllVersions, string Outcome, int Versions, int? CurrentVersion,
    bool AlreadyDeleted, bool AlreadyErased, IReadOnlyList<MemoryCopyView> Copies, string Goes, string Stays)
{
    internal static MemoryDeletePreview Of(Guid projectId, string projectName, MemoryFileView file, bool allVersions)
    {
        var versions = file.Versions.Count;
        var deleted = file.DeletedAt is not null;
        var unchanged = allVersions ? file.Erased : deleted;
        var count = versions == 1 ? "1 version" : $"{versions} versions";
        var goes = unchanged
            ? $"{file.Path} in {projectName} is already {(allVersions ? "erased" : "deleted")}: nothing changes."
            : allVersions
                ? $"{file.Path} in {projectName} is erased for every machine with its {count} and its search entries: nothing of its content " +
                  "stays in the registry, and it cannot be undone. A push of any erased content is refused afterwards."
                : $"{file.Path} in {projectName} is deleted for every machine. Its {count} stay in the registry, and anything secret written " +
                  "in them stays too; an edit on any machine brings the file back. all_versions erases them instead.";
        var holders = file.Copies.Where(c => c.DeletedAt is null).Select(c => c.MachineName ?? c.MachineId.ToString()).Distinct().ToList();
        var stays = holders.Count == 0
            ? "No machine's local file is deleted; the registry knows of no machine holding a copy."
            : $"No machine's local file is deleted: {string.Join(", ", holders)} {(holders.Count == 1 ? "keeps its copy" : "keep their copies")}" +
              (allVersions ? ", which the owner removes by hand if it holds a secret." : ".");
        return new(
            file.Id, projectId, projectName, file.Path, file.Path, allVersions, unchanged ? "unchanged" : allVersions ? "erased" : "deleted", versions,
            versions == 0 ? null : file.Versions.Max(v => v.Version), deleted, file.Erased, file.Copies, goes, stays);
    }

    /// <summary>The <see cref="Outcome"/> word for what <see cref="MemoryService.DeleteAsync"/> did.</summary>
    internal static string OutcomeOf(MemoryFileChange change) => change switch
    {
        MemoryFileChange.Erased => "erased",
        MemoryFileChange.Deleted => "deleted",
        _ => "unchanged",
    };
}
