using System.Diagnostics;
using System.Text;
using Protostar.Registry.Api.Common;
using Protostar.Registry.Api.Identity;
using Protostar.Registry.Api.Infrastructure;
using Protostar.Registry.Api.Projects;

namespace Protostar.Registry.Api.Memory;

/// <summary>Application service for the registry's own memory writes (ADR 0007): create and edit one file, as <c>memory create</c> and <c>memory edit</c> do.</summary>
/// <remarks>
/// Both end in <see cref="MemoryService.WriteAsync"/>, the memory-write service the CLI's commands reach over HTTP, so a refusal
/// (a path in use, a stale base, an erased file, the size limit) is the same one. The write is the caller's machine's: the
/// machine an access token reports as. An edit is a list of replacements matched in the redacted view and applied to the stored
/// bytes of the version read (<see cref="RedactedEdit"/>). Neither touches <c>MEMORY.md</c> on its own; editing the index is an
/// edit of that file, merged by line on the machines' next pull (ADR 0007).
/// </remarks>
public sealed class MemoryWriteService
{
    private readonly MemoryService _memory;
    private readonly ProjectService _projects;

    public MemoryWriteService(MemoryService memory, ProjectService projects)
    {
        _memory = memory;
        _projects = projects;
    }

    /// <summary>Creates the memory file <paramref name="path"/> of the project <paramref name="project"/> names, with <paramref name="content"/>.</summary>
    public async Task<ResourceWrite> CreateAsync(RegistryCaller caller, string? project, string? path, string? content, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<MemoryWriteService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Memory, name: path).Caller(caller);
        try
        {
            return Record(activity, await CreateCoreAsync(caller, project, path, content, cancellationToken));
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    private async Task<ResourceWrite> CreateCoreAsync(RegistryCaller caller, string? project, string? path, string? content, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(path))
            return ResourceWrite.Fail(WriteFailure.Invalid, "path is required: the file's path in the project's memory folder, for example notes/deploy.md.");
        if (content is null)
            return ResourceWrite.Fail(WriteFailure.Invalid, "content is required.");
        if (RedactedEdit.PlaceholderProblem(content, path) is { } placeholder)
            return ResourceWrite.Refused(placeholder);
        if (caller.MachineId is not { } machine)
            return NoMachine();

        var found = await _projects.FindAsync(caller, project, cancellationToken);
        if (found.Project is not { } target)
            return ResourceWrite.NoProject(found);

        return Outcome(await _memory.WriteAsync(caller, target.ProjectId, new MemoryWriteRequest(machine, path, Encoding.UTF8.GetBytes(content)), cancellationToken));
    }

    /// <summary>Edits the memory file <paramref name="path"/>, or the one <paramref name="id"/> names, from version <paramref name="baseVersion"/>.</summary>
    /// <param name="id">The file's id instead of <paramref name="project"/> and <paramref name="path"/> (ADR 0009); <c>null</c> to name it by those.</param>
    /// <param name="edits">Replacements matched in the redacted view; or <c>null</c> with <paramref name="content"/>.</param>
    /// <param name="content">The file's whole new text, allowed only when nothing in it is redacted; or <c>null</c> with <paramref name="edits"/>.</param>
    public async Task<ResourceWrite> EditAsync(
        RegistryCaller caller, string? project, string? path, int baseVersion, IReadOnlyList<TextReplacement>? edits, string? content,
        CancellationToken cancellationToken, string? id = null)
    {
        using var activity = ProtostarTelemetry.StartService<MemoryWriteService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Memory, name: path).Caller(caller);
        if (Guid.TryParse(id, out var fileId))
            activity.ResourceId(fileId);
        try
        {
            return Record(activity, await EditCoreAsync(caller, project, path, baseVersion, edits, content, cancellationToken, id));
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    private async Task<ResourceWrite> EditCoreAsync(
        RegistryCaller caller, string? project, string? path, int baseVersion, IReadOnlyList<TextReplacement>? edits, string? content,
        CancellationToken cancellationToken, string? id)
    {
        if ((edits is null) == (content is null))
            return ResourceWrite.Fail(WriteFailure.Invalid, "Give edits (a list of { old_text, new_text }) or content (the whole file), not both and not neither.");
        if (id is not null && (!string.IsNullOrWhiteSpace(project) || !string.IsNullOrWhiteSpace(path)))
            return ResourceWrite.Fail(WriteFailure.Invalid, "Give a file's id, or its project and path, not both.");
        if (id is null && string.IsNullOrWhiteSpace(path))
            return ResourceWrite.Fail(WriteFailure.Invalid, "path is required: the file's path in the project's memory folder, or give the file's id instead.");
        if (baseVersion < 1)
            return ResourceWrite.Fail(WriteFailure.Invalid, "base_version must be the version read, 1 or more.");
        if (caller.MachineId is not { } machine)
            return NoMachine();

        ProjectChoice target;
        if (id is not null)
        {
            if (await _memory.LocateAsync(caller, id, cancellationToken) is not { } located)
                return ResourceWrite.Fail(WriteFailure.NotFound, $"No memory file has the id '{id}'.");
            (target, path) = (new ProjectChoice(located.ProjectId, located.ProjectName), located.Path);
        }
        else
        {
            var found = await _projects.FindAsync(caller, project, cancellationToken);
            if (found.Project is not { } chosen)
                return ResourceWrite.NoProject(found);
            target = chosen;
        }

        var read = await _memory.GetContentAsync(caller, target.ProjectId, path, baseVersion, redacted: false, cancellationToken);
        if (read.Value?.Files.SingleOrDefault() is not { } stored)
            return Outcome(new MemoryResult<MemoryWriteResult>(null, read.Failure, read.Message?.Replace(target.ProjectId.ToString(), target.Name, StringComparison.OrdinalIgnoreCase)));
        if (RedactedEdit.Text(stored.Content) is not { } text)
            return ResourceWrite.Refused(RedactedEditResult.Refused(RedactedEditRefusal.NotText, $"{stored.Path} is not UTF-8 text, so it cannot be edited as text."));

        var edited = edits is not null ? RedactedEdit.Apply(text, edits, stored.Path) : RedactedEdit.Replace(text, content!, stored.Path);
        if (edited.Text is not { } newText)
            return ResourceWrite.Refused(edited);

        return Outcome(await _memory.WriteAsync(
            caller, target.ProjectId, new MemoryWriteRequest(machine, stored.Path, Encoding.UTF8.GetBytes(newText), baseVersion), cancellationToken));
    }

    // Tags the span with the file a write stored and how it ended.
    private static ResourceWrite Record(Activity? activity, ResourceWrite write)
    {
        if (write.Value is { } written)
        {
            activity.ResourceId(written.Id).ResourceName(written.Name).ResourceVersion(written.Version).Project(written.ProjectId)
                .Outcome(written.Change == "unchanged" ? ProtostarOutcome.Unchanged : ProtostarOutcome.Created);
        }
        else if (write.Failure == WriteFailure.Edit)
            activity.Refused(write.Edit);
        else
            activity.Refused(write.Failure);
        return write;
    }

    private static ResourceWrite NoMachine() => ResourceWrite.Fail(
        WriteFailure.Invalid,
        "Writing memory needs a credential that names a machine, which a registry access token does; this sign-in names none.");

    private static ResourceWrite Outcome(MemoryResult<MemoryWriteResult> written) => written.Failure switch
    {
        MemoryFailure.None => ResourceWrite.Ok(new Written(
            written.Value!.Path, written.Value.ProjectId, written.Value.ProjectName, written.Value.Version, written.Value.Change.ToString().ToLowerInvariant(),
            written.Value.Id)),
        MemoryFailure.Stale => new ResourceWrite { Failure = WriteFailure.Stale, CurrentVersion = written.CurrentVersion, Message = written.Message },
        MemoryFailure.Exists => new ResourceWrite { Failure = WriteFailure.Exists, CurrentVersion = written.CurrentVersion, Message = written.Message },
        MemoryFailure.TooLarge => ResourceWrite.Fail(WriteFailure.TooLarge, written.Message!),
        MemoryFailure.UnknownProject => ResourceWrite.Fail(WriteFailure.UnknownProject, written.Message!),
        MemoryFailure.UnknownFile => ResourceWrite.Fail(WriteFailure.NotFound, written.Message!),
        _ => ResourceWrite.Fail(WriteFailure.Invalid, written.Message!),
    };
}
