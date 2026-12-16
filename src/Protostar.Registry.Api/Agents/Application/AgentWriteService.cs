using System.Diagnostics;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Protostar.Registry.Api.Common;
using Protostar.Registry.Api.Identity;
using Protostar.Registry.Api.Infrastructure;
using Protostar.Registry.Api.Projects;

namespace Protostar.Registry.Api.Agents;

/// <summary>Application service for the registry's own agent writes (ADR 0007): create, edit and rename, as the CLI's verbs do them.</summary>
/// <remarks>
/// The agents copy of <see cref="Skills.SkillWriteService"/> for a single file (ADR 0003): every write ends in
/// <see cref="AgentPushService.PushToAsync"/> or <see cref="AgentChangeService.RenameAsync"/>, as the CLI's push and rename do.
/// A rename stores the file with its <c>name:</c> set to the new name as the next version, in the rename's transaction (registry#181);
/// before it, the stored file kept the old name and every machine installing it rewrote the line (protostar-cli <c>AgentInstaller</c>). An edit pushes the file with its
/// <c>name:</c> set to the agent's name now for the same reason, since a push files an agent under the name its file declares.
/// </remarks>
public sealed class AgentWriteService
{
    private readonly RegistryDbContext _db;
    private readonly AgentQueryService _queries;
    private readonly AgentPushService _push;
    private readonly AgentChangeService _changes;
    private readonly ProjectService _projects;

    public AgentWriteService(RegistryDbContext db, AgentQueryService queries, AgentPushService push, AgentChangeService changes, ProjectService projects)
    {
        _db = db;
        _queries = queries;
        _push = push;
        _changes = changes;
        _projects = projects;
    }

    /// <summary>Creates an agent from <paramref name="content"/>, named by its front matter, personal or in the project <paramref name="project"/> names.</summary>
    public async Task<ResourceWrite> CreateAsync(RegistryCaller caller, string? content, string? project, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<AgentWriteService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Agent).Caller(caller);
        try
        {
            var result = await CreateAgentAsync(caller, content, project, cancellationToken);
            Record(activity, result);
            return result;
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    private async Task<ResourceWrite> CreateAgentAsync(RegistryCaller caller, string? content, string? project, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(content))
            return ResourceWrite.Fail(WriteFailure.Invalid, "content is required: the agent's Markdown file, front matter with its name and description first.");
        var (manifest, problem) = AgentManifestParser.Parse(content);
        if (manifest is null)
            return ResourceWrite.Fail(WriteFailure.Invalid, problem!);
        var name = manifest.Name;
        var file = $"{name}.md";
        if (RedactedEdit.PlaceholderProblem(content, file) is { } placeholder)
            return ResourceWrite.Refused(placeholder);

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
        var current = await _db.Agents.AsNoTracking()
            .Where(a => a.CreatorId == creatorId && a.ProjectId == projectId && a.Name == name && a.CurrentVersion != null)
            .Select(a => (int?)a.CurrentVersion!.VersionNumber).FirstOrDefaultAsync(cancellationToken);
        if (current is { } version)
            return new ResourceWrite { Failure = WriteFailure.Exists, CurrentVersion = version, Message = $"{Scope(name, projectName)} exists, at version {version}. Edit it instead." };
        var removed = await _db.AgentTombstones.AsNoTracking()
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

        var pushed = await _push.PushToAsync(caller, projectId, file, Encoding.UTF8.GetBytes(content), 0, cancellationToken);
        return Outcome(pushed, projectId, projectName, "created");
    }

    /// <summary>Edits the caller's agent <paramref name="name"/> from version <paramref name="baseVersion"/>.</summary>
    /// <param name="edits">Replacements matched in the redacted view; or <c>null</c> with <paramref name="content"/>.</param>
    /// <param name="content">The file's whole new text, allowed only when nothing in it is redacted; or <c>null</c> with <paramref name="edits"/>.</param>
    /// <param name="id">The agent's id (ADR 0009), in place of <paramref name="name"/> and its scope; <c>null</c> to find it by name.</param>
    public async Task<ResourceWrite> EditAsync(
        RegistryCaller caller, string? id, string? name, string? project, bool personal, int baseVersion,
        IReadOnlyList<TextReplacement>? edits, string? content, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<AgentWriteService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Agent, IdOf(id), name: name).Caller(caller);
        try
        {
            var result = await EditAgentAsync(caller, id, name, project, personal, baseVersion, edits, content, cancellationToken);
            Record(activity, result);
            return result;
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    private async Task<ResourceWrite> EditAgentAsync(
        RegistryCaller caller, string? id, string? name, string? project, bool personal, int baseVersion,
        IReadOnlyList<TextReplacement>? edits, string? content, CancellationToken cancellationToken)
    {
        if ((edits is null) == (content is null))
            return ResourceWrite.Fail(WriteFailure.Invalid, "Give edits (a list of { old_text, new_text }) or content (the whole file), not both and not neither.");

        var find = await _queries.FindAsync(caller, id, name, project, personal, cancellationToken);
        if (find.Agent is not { } agent)
            return NotFound(find);
        if (baseVersion != agent.Version)
            return Stale(agent, baseVersion);

        var stored = await _queries.GetContentAsync(caller, agent.ProjectId, agent.Name, baseVersion, redacted: false, cancellationToken);
        if (stored is null)
            return Stale(agent, baseVersion);
        if (RedactedEdit.Text(stored.Content) is not { } text)
            return ResourceWrite.Refused(RedactedEditResult.Refused(RedactedEditRefusal.NotText, $"{stored.Path} is not UTF-8 text, so it cannot be edited as text."));

        var edited = edits is not null ? RedactedEdit.Apply(text, edits, stored.Path) : RedactedEdit.Replace(text, content!, stored.Path);
        if (edited.Text is not { } newText)
            return ResourceWrite.Refused(edited);
        if (DeclaredName(newText) != DeclaredName(text))
            return ResourceWrite.Fail(WriteFailure.NameChanged, "The edit changes the agent's name: line. Rename an agent with rename_agent; nothing was stored.");

        if (DeclaredName(newText) != agent.Name && FrontMatter.WithName(newText, agent.Name) is { } named)
            newText = named;
        var pushed = await _push.PushToAsync(caller, agent.ProjectId, stored.Path, Encoding.UTF8.GetBytes(newText), baseVersion, cancellationToken);
        return Outcome(pushed, agent.ProjectId, agent.ProjectName, "versioned");
    }

    /// <summary>Renames the caller's agent <paramref name="name"/> to <paramref name="newName"/>, keeping its versions, and stores its file with the new <c>name:</c>.</summary>
    public async Task<ResourceWrite> RenameAsync(
        RegistryCaller caller, string? id, string? name, string? project, bool personal, string? newName, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<AgentWriteService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Agent, IdOf(id), name: name).Caller(caller);
        try
        {
            var result = await RenameAgentAsync(caller, id, name, project, personal, newName, cancellationToken);
            Record(activity, result);
            return result;
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    private async Task<ResourceWrite> RenameAgentAsync(
        RegistryCaller caller, string? id, string? name, string? project, bool personal, string? newName, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(newName))
            return ResourceWrite.Fail(WriteFailure.Invalid, "new_name is required.");
        var find = await _queries.FindAsync(caller, id, name, project, personal, cancellationToken);
        if (find.Agent is not { } agent)
            return NotFound(find);

        // The rename and the file that says the new name are one transaction (registry#181), as HTTP gives them with rewriteName.
        var renamed = await _changes.RenameAsync(caller, agent.ProjectId, agent.Name, newName.Trim(), cancellationToken, rewriteName: true);
        if (renamed.Error is { } error)
        {
            return ResourceWrite.Fail(
                error switch
                {
                    AgentChangeError.NameTaken => WriteFailure.Exists,
                    AgentChangeError.NotFound => WriteFailure.NotFound,
                    AgentChangeError.TooLarge => WriteFailure.TooLarge,
                    AgentChangeError.Raced => WriteFailure.Stale,
                    _ => WriteFailure.Invalid,
                },
                renamed.Message!);
        }

        var change = renamed.Name != agent.Name ? "renamed" : renamed.NameRewritten == true ? "versioned" : "unchanged";
        return ResourceWrite.Ok(new Written(renamed.Name!, agent.ProjectId, agent.ProjectName, renamed.Version ?? agent.Version, change, agent.Id));
    }

    private static string? DeclaredName(string text) => AgentManifestParser.Parse(text).Manifest?.Name;

    private static string Scope(string name, string? projectName) =>
        projectName is null ? $"Your personal agent '{name}'" : $"The agent '{name}' of project {projectName}";

    private static ResourceWrite NotFound(AgentFind find) => find.Project is { } project ? ResourceWrite.NoProject(project) : new()
    {
        Failure = find.Outcome switch { AgentReadOutcome.Invalid => WriteFailure.Invalid, AgentReadOutcome.Ambiguous => WriteFailure.Ambiguous, _ => WriteFailure.NotFound },
        Message = find.Message,
        Candidates = [.. find.NameCandidates],
    };

    private static ResourceWrite Stale(AgentSummary agent, int baseVersion) => new()
    {
        Failure = WriteFailure.Stale,
        CurrentVersion = agent.Version,
        Message = $"The edit was based on version {baseVersion} of '{agent.Name}', but the registry is at version {agent.Version}. Read it again and edit that version.",
    };

    private static ResourceWrite Outcome(AgentPushResult pushed, Guid? projectId, string? projectName, string change) => pushed switch
    {
        { Status: AgentPushStatus.Created } => ResourceWrite.Ok(new Written(pushed.Name!, projectId, projectName, pushed.Version!.Value, change, pushed.AgentId)),
        { Status: AgentPushStatus.Unchanged } => ResourceWrite.Ok(new Written(pushed.Name!, projectId, projectName, pushed.Version!.Value, "unchanged", pushed.AgentId)),
        { Error: AgentPushError.StaleVersion } => new ResourceWrite { Failure = WriteFailure.Stale, CurrentVersion = pushed.CurrentVersion, Message = pushed.Message },
        { Error: AgentPushError.Removed } => new ResourceWrite
        {
            Failure = pushed.RenamedTo is null ? WriteFailure.Deleted : WriteFailure.Renamed, LastVersion = pushed.LastVersion, RenamedTo = pushed.RenamedTo,
            Message = pushed.Message,
        },
        { Error: AgentPushError.NotCreator } => ResourceWrite.Fail(WriteFailure.NotCreator, pushed.Message!),
        { Error: AgentPushError.TooLarge } => ResourceWrite.Fail(WriteFailure.TooLarge, pushed.Message!),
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
