using System.Diagnostics;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Protostar.Registry.Api.Common;
using Protostar.Registry.Api.Identity;
using Protostar.Registry.Api.Infrastructure;
using Protostar.Registry.Api.Projects;

namespace Protostar.Registry.Api.Skills;

/// <summary>One file of a skill as an agent writes it: its path from the skill's root and its text.</summary>
public sealed record SkillTextFile(string? Path, string? Text);

/// <summary>Application service for the registry's own skill writes (ADR 0007): create, edit and rename, as the CLI's verbs do them.</summary>
/// <remarks>
/// <para>
/// Every write ends in <see cref="SkillPushService.PushToAsync"/> or <see cref="SkillChangeService.RenameAsync"/>, the services
/// the CLI's push and rename reach over HTTP, so a refusal (stale base, removed name, size, creator) is the same one.
/// What is added here is what CLI ADR 0002 has the CLI do before it pushes: a create refuses a name in use or removed and starts
/// from no version; an edit starts from the stored bytes of the version read, carries every other file over and refuses a
/// changed <c>name:</c>; a rename pushes the SKILL.md with its <c>name:</c> set to the new name.
/// </para>
/// <para>
/// An edit is a list of replacements matched in the redacted view and applied to the stored text (<see cref="RedactedEdit"/>),
/// because the agent writing it only ever read the redacted text.
/// </para>
/// </remarks>
public sealed class SkillWriteService
{
    private readonly RegistryDbContext _db;
    private readonly SkillQueryService _queries;
    private readonly SkillPushService _push;
    private readonly SkillChangeService _changes;
    private readonly ProjectService _projects;

    public SkillWriteService(RegistryDbContext db, SkillQueryService queries, SkillPushService push, SkillChangeService changes, ProjectService projects)
    {
        _db = db;
        _queries = queries;
        _push = push;
        _changes = changes;
        _projects = projects;
    }

    /// <summary>Creates the skill <paramref name="name"/> from <paramref name="files"/>, global or in the project <paramref name="project"/> names.</summary>
    public async Task<ResourceWrite> CreateAsync(
        RegistryCaller caller, string? name, string? project, IReadOnlyList<SkillTextFile>? files, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<SkillWriteService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Skill, name: name).Caller(caller);
        try
        {
            var result = await CreateSkillAsync(caller, name, project, files, cancellationToken);
            Record(activity, result);
            return result;
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    private async Task<ResourceWrite> CreateSkillAsync(
        RegistryCaller caller, string? name, string? project, IReadOnlyList<SkillTextFile>? files, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(name) || !Skill.IsValidName(name.Trim()))
            return ResourceWrite.Fail(WriteFailure.Invalid, "name is required, and must not contain '/' or '\\'.");
        name = name.Trim();
        if (files is null || files.Count == 0)
            return ResourceWrite.Fail(WriteFailure.Invalid, "files is required: at least SKILL.md, each as { path, text }.");
        foreach (var file in files)
        {
            if (string.IsNullOrWhiteSpace(file.Path) || file.Text is null)
                return ResourceWrite.Fail(WriteFailure.Invalid, "Each file needs a path and a text.");
            if (RedactedEdit.PlaceholderProblem(file.Text, file.Path) is { } placeholder)
                return ResourceWrite.Refused(placeholder);
        }

        var manifest = files.FirstOrDefault(f => string.Equals(f.Path, SkillQueryService.SkillManifestPath, StringComparison.OrdinalIgnoreCase));
        if (manifest is not null && SkillManifestParser.Parse(manifest.Text!)?.Name is { Length: > 0 } declared && declared != name)
            return ResourceWrite.Fail(WriteFailure.Invalid, $"SKILL.md names the skill '{declared}', not '{name}'. Make them the same.");

        Guid? projectId = null;
        string? projectName = null;
        if (!string.IsNullOrWhiteSpace(project))
        {
            var found = await _projects.FindAsync(caller, project, cancellationToken);
            if (found.Project is null)
                return ResourceWrite.NoProject(found);
            (projectId, projectName) = (found.Project.ProjectId, found.Project.Name);
        }

        // The CLI's create refuses a name in use or removed (CLI ADR 0002); a push from version 0 would take a removed name.
        var creatorId = caller.UserId;
        var current = await _db.Skills.AsNoTracking()
            .Where(s => s.CreatorId == creatorId && s.ProjectId == projectId && s.Name == name && s.CurrentVersion != null)
            .Select(s => (int?)s.CurrentVersion!.VersionNumber).FirstOrDefaultAsync(cancellationToken);
        if (current is { } version)
            return new ResourceWrite { Failure = WriteFailure.Exists, CurrentVersion = version, Message = $"{Scope(name, projectName)} exists, at version {version}. Edit it instead." };
        var removed = await _db.SkillTombstones.AsNoTracking()
            .FirstOrDefaultAsync(t => t.CreatorId == creatorId && t.ProjectId == projectId && t.Name == name, cancellationToken);
        if (removed is not null)
        {
            return new ResourceWrite
            {
                Failure = removed.RenamedTo is null ? WriteFailure.Deleted : WriteFailure.Renamed,
                LastVersion = removed.LastVersion,
                RenamedTo = removed.RenamedTo,
                Message = removed.RenamedTo is { } renamedTo
                    ? $"{Scope(name, projectName)} was renamed to '{renamedTo}'; its old name stays reserved. Choose another name, or edit '{renamedTo}'."
                    : $"{Scope(name, projectName)} was deleted; its name stays reserved so no machine's old copy comes back. Choose another name.",
            };
        }

        var uploads = files.Select(f => new SkillFileUpload(f.Path!, Encoding.UTF8.GetBytes(f.Text!))).ToList();
        var pushed = await _push.PushToAsync(caller, projectId, name, uploads, 0, cancellationToken);
        return Outcome(pushed, projectId, projectName, "created");
    }

    /// <summary>Edits one file of the caller's skill <paramref name="name"/>, from version <paramref name="baseVersion"/>, carrying the others over.</summary>
    /// <param name="path">The file to edit, relative to the skill's root; <c>SKILL.md</c> when blank.</param>
    /// <param name="edits">Replacements matched in the redacted view; or <c>null</c> with <paramref name="content"/>.</param>
    /// <param name="content">The file's whole new text, allowed only when nothing in it is redacted; or <c>null</c> with <paramref name="edits"/>.</param>
    /// <param name="id">The skill's id (ADR 0009), in place of <paramref name="name"/> and its scope; <c>null</c> to find it by name.</param>
    public async Task<ResourceWrite> EditAsync(
        RegistryCaller caller, string? id, string? name, string? project, bool global, int baseVersion, string? path,
        IReadOnlyList<TextReplacement>? edits, string? content, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<SkillWriteService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Skill, IdOf(id), name: name).Caller(caller);
        try
        {
            var result = await EditSkillAsync(caller, id, name, project, global, baseVersion, path, edits, content, cancellationToken);
            Record(activity, result);
            return result;
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    private async Task<ResourceWrite> EditSkillAsync(
        RegistryCaller caller, string? id, string? name, string? project, bool global, int baseVersion, string? path,
        IReadOnlyList<TextReplacement>? edits, string? content, CancellationToken cancellationToken)
    {
        if ((edits is null) == (content is null))
            return ResourceWrite.Fail(WriteFailure.Invalid, "Give edits (a list of { old_text, new_text }) or content (the whole file), not both and not neither.");

        var find = await _queries.FindAsync(caller, id, name, project, global, cancellationToken);
        if (find.Skill is not { } skill)
            return NotFound(find);
        if (baseVersion != skill.Version)
            return Stale(skill, baseVersion);

        var stored = await _queries.GetContentAsync(caller, skill.ProjectId, skill.Name, baseVersion, redacted: false, cancellationToken);
        if (stored is null)
            return Stale(skill, baseVersion);

        path = string.IsNullOrWhiteSpace(path) ? SkillQueryService.SkillManifestPath : path.Trim();
        var file = stored.Files.FirstOrDefault(f => string.Equals(f.Path, path, StringComparison.Ordinal))
            ?? stored.Files.FirstOrDefault(f => string.Equals(f.Path, path, StringComparison.OrdinalIgnoreCase));
        if (file is null)
            return ResourceWrite.Fail(WriteFailure.NotFound, $"Version {baseVersion} of '{skill.Name}' has no file {path}. Its files: {string.Join(", ", stored.Files.Select(f => f.Path))}.");
        if (RedactedEdit.Text(file.Content) is not { } text)
            return ResourceWrite.Refused(RedactedEditResult.Refused(RedactedEditRefusal.NotText, $"{file.Path} is not UTF-8 text, so it cannot be edited as text."));

        var edited = edits is not null ? RedactedEdit.Apply(text, edits, file.Path) : RedactedEdit.Replace(text, content!, file.Path);
        if (edited.Text is not { } newText)
            return ResourceWrite.Refused(edited);

        var isManifest = string.Equals(file.Path, SkillQueryService.SkillManifestPath, StringComparison.OrdinalIgnoreCase);
        if (isManifest && ManifestName(newText) != ManifestName(text))
            return ResourceWrite.Fail(WriteFailure.NameChanged, $"The edit changes the name: line of SKILL.md. Rename a skill with rename_skill; nothing was stored.");

        var uploads = stored.Files
            .Select(f => new SkillFileUpload(f.Path, f == file ? Encoding.UTF8.GetBytes(newText) : f.Content))
            .Select(f => NamedAs(f, skill.Name))
            .ToList();
        var pushed = await _push.PushToAsync(caller, skill.ProjectId, skill.Name, uploads, baseVersion, cancellationToken);
        return Outcome(pushed, skill.ProjectId, skill.ProjectName, "versioned");
    }

    /// <summary>Renames the caller's skill <paramref name="name"/> to <paramref name="newName"/>, and pushes its SKILL.md with the new <c>name:</c>.</summary>
    /// <remarks>
    /// The CLI's <c>skills rename</c> does both (protostar-cli <c>SkillChangeService.RenameAsync</c>), so the skill's own content agrees
    /// with its name; the push is based on the version just renamed, so a push from another machine in between is not overwritten.
    /// A SKILL.md that declares no name is left as it is.
    /// </remarks>
    public async Task<ResourceWrite> RenameAsync(
        RegistryCaller caller, string? id, string? name, string? project, bool global, string? newName, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<SkillWriteService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Skill, IdOf(id), name: name).Caller(caller);
        try
        {
            var result = await RenameSkillAsync(caller, id, name, project, global, newName, cancellationToken);
            Record(activity, result);
            return result;
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    private async Task<ResourceWrite> RenameSkillAsync(
        RegistryCaller caller, string? id, string? name, string? project, bool global, string? newName, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(newName))
            return ResourceWrite.Fail(WriteFailure.Invalid, "new_name is required.");
        var find = await _queries.FindAsync(caller, id, name, project, global, cancellationToken);
        if (find.Skill is not { } skill)
            return NotFound(find);

        var renamed = await _changes.RenameAsync(caller, skill.ProjectId, skill.Name, newName.Trim(), cancellationToken);
        if (renamed.Error is { } error)
        {
            return ResourceWrite.Fail(
                error switch { SkillChangeError.NameTaken => WriteFailure.Exists, SkillChangeError.NotFound => WriteFailure.NotFound, _ => WriteFailure.Invalid },
                renamed.Message!);
        }

        var now = renamed.Name!;
        var stored = await _queries.GetContentAsync(caller, skill.ProjectId, now, null, redacted: false, cancellationToken);
        if (now == skill.Name || stored is null)
            return ResourceWrite.Ok(new Written(now, skill.ProjectId, skill.ProjectName, stored?.Version ?? skill.Version, now == skill.Name ? "unchanged" : "renamed", skill.Id));

        var uploads = stored.Files.Select(f => NamedAs(new SkillFileUpload(f.Path, f.Content), now)).ToList();
        if (uploads.Zip(stored.Files).All(p => ReferenceEquals(p.First.Content, p.Second.Content)))
            return ResourceWrite.Ok(new Written(now, skill.ProjectId, skill.ProjectName, stored.Version, "renamed", skill.Id));

        var pushed = await _push.PushToAsync(caller, skill.ProjectId, now, uploads, stored.Version, cancellationToken);
        if (pushed.Status == SkillPushStatus.Failed)
        {
            return ResourceWrite.Ok(new Written(now, skill.ProjectId, skill.ProjectName, stored.Version, "renamed", skill.Id)) with
            {
                Message = $"Renamed, but its SKILL.md still names '{skill.Name}': {pushed.Message}",
            };
        }

        return ResourceWrite.Ok(new Written(now, skill.ProjectId, skill.ProjectName, pushed.Version!.Value, "renamed", skill.Id));
    }

    // A SKILL.md whose name: differs from the skill's name now (renamed by a client that did not push the new name) is pushed with
    // it, or the push would file the content under the old name. Other files, and a SKILL.md that agrees, keep their bytes.
    private static SkillFileUpload NamedAs(SkillFileUpload file, string name)
    {
        if (!string.Equals(file.RelativePath, SkillQueryService.SkillManifestPath, StringComparison.OrdinalIgnoreCase)
            || RedactedEdit.Text(file.Content) is not { } text
            || ManifestName(text) is not { } declared || declared == name
            || FrontMatter.WithName(text, name) is not { } renamed)
            return file;
        return file with { Content = Encoding.UTF8.GetBytes(renamed) };
    }

    private static string? ManifestName(string text) => SkillManifestParser.Parse(text)?.Name;

    private static string Scope(string name, string? projectName) =>
        projectName is null ? $"The global skill '{name}'" : $"The skill '{name}' of project {projectName}";

    private static ResourceWrite NotFound(SkillFind find) => new()
    {
        Failure = find.Outcome switch { SkillFindOutcome.Invalid => WriteFailure.Invalid, SkillFindOutcome.Ambiguous => WriteFailure.Ambiguous, _ => WriteFailure.NotFound },
        Message = find.Message,
        Candidates = [.. find.Candidates.Select(s => s.ProjectId is { } id ? new ProjectChoice(id, s.ProjectName ?? "") : null)],
    };

    private static ResourceWrite Stale(SkillSummary skill, int baseVersion) => new()
    {
        Failure = WriteFailure.Stale,
        CurrentVersion = skill.Version,
        Message = $"The edit was based on version {baseVersion} of '{skill.Name}', but the registry is at version {skill.Version}. Read it again and edit that version.",
    };

    private static ResourceWrite Outcome(SkillPushResult pushed, Guid? projectId, string? projectName, string change) => pushed switch
    {
        { Status: SkillPushStatus.Created } => ResourceWrite.Ok(new Written(pushed.Name!, projectId, projectName, pushed.Version!.Value, change, pushed.SkillId)),
        { Status: SkillPushStatus.Unchanged } => ResourceWrite.Ok(new Written(pushed.Name!, projectId, projectName, pushed.Version!.Value, "unchanged", pushed.SkillId)),
        { Error: SkillPushError.StaleVersion } => new ResourceWrite { Failure = WriteFailure.Stale, CurrentVersion = pushed.CurrentVersion, Message = pushed.Message },
        { Error: SkillPushError.Removed } => new ResourceWrite
        {
            Failure = pushed.RenamedTo is null ? WriteFailure.Deleted : WriteFailure.Renamed, LastVersion = pushed.LastVersion, RenamedTo = pushed.RenamedTo,
            Message = pushed.Message,
        },
        { Error: SkillPushError.NotCreator } => ResourceWrite.Fail(WriteFailure.NotCreator, pushed.Message!),
        { Error: SkillPushError.TooLarge } => ResourceWrite.Fail(WriteFailure.TooLarge, pushed.Message!),
        _ => ResourceWrite.Fail(WriteFailure.Invalid, pushed.Message!),
    };

    // Tags the span with the item a write stored and how, or why it refused.
    private static void Record(Activity? activity, ResourceWrite result)
    {
        if (result.Value is not { } written)
        {
            activity.Refused(result.Failure);
            return;
        }

        activity.ResourceName(written.Name).ResourceId(written.Id).ResourceVersion(written.Version).Project(written.ProjectId);
        activity.Outcome(written.Change switch
        {
            "created" => ProtostarOutcome.Created,
            "unchanged" => ProtostarOutcome.Unchanged,
            _ => ProtostarOutcome.Ok,
        });
    }

    // An id argument as the span's resource id; one that is not a GUID is refused by the lookup, and tagged as nothing.
    private static Guid? IdOf(string? id) => Guid.TryParse(id, out var parsed) ? parsed : null;
}
