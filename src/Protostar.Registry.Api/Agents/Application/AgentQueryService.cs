using System.Diagnostics;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Protostar.Registry.Api.Common;
using Protostar.Registry.Api.Identity;
using Protostar.Registry.Api.Infrastructure;
using Protostar.Registry.Api.Projects;
using Protostar.Registry.Api.Search;

namespace Protostar.Registry.Api.Agents;

/// <summary>Application service for the read side of agents: listing a creator's agents and the names they removed, and downloading one version.</summary>
/// <remarks>Reads bypass the aggregate and project straight from the store. Every query is scoped to the caller as creator.</remarks>
public sealed class AgentQueryService
{
    private readonly RegistryDbContext _db;
    private readonly ProjectService _projects;

    public AgentQueryService(RegistryDbContext db, ProjectService projects)
    {
        _db = db;
        _projects = projects;
    }

    /// <summary>The caller's agents, of every project or of the one <paramref name="project"/> names (its name or id, or text in its name or origin).</summary>
    /// <returns>The agents, or the refusal of <paramref name="project"/> when it names none or several.</returns>
    public async Task<(IReadOnlyList<AgentSummary> Agents, ProjectFind? Refused)> ListAsync(RegistryCaller caller, string? project, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<AgentQueryService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Agent).Caller(caller);
        try
        {
            var result = await ListInProjectAsync(caller, project, cancellationToken);
            Record(activity, result);
            return result;
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    private async Task<(IReadOnlyList<AgentSummary> Agents, ProjectFind? Refused)> ListInProjectAsync(RegistryCaller caller, string? project, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(project))
            return (await ListAsync(caller, new AgentListFilter(IncludeProjects: true), cancellationToken), null);

        var found = await _projects.FindAsync(caller, project, cancellationToken);
        return found.Project is { } match
            ? (await ListAsync(caller, new AgentListFilter(ProjectId: match.ProjectId), cancellationToken), null)
            : ([], found);
    }

    /// <summary>The agents <paramref name="caller"/> has pushed that <paramref name="filter"/> selects, with their current versions, ordered by name.</summary>
    public async Task<IReadOnlyList<AgentSummary>> ListAsync(RegistryCaller caller, AgentListFilter filter, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<AgentQueryService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Agent, filter.AgentId).Caller(caller).Project(filter.ProjectId);
        try
        {
            var result = await ListAgentsAsync(caller, filter, cancellationToken);
            activity.Items(result.Count).Outcome(ProtostarOutcome.Ok);
            return result;
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    private async Task<IReadOnlyList<AgentSummary>> ListAgentsAsync(RegistryCaller caller, AgentListFilter filter, CancellationToken cancellationToken)
    {
        var creatorId = caller.UserId;
        var query = _db.Agents.AsNoTracking().Where(a => a.CreatorId == creatorId && a.CurrentVersion != null);
        query = filter switch
        {
            { AgentId: { } agentId } => query.Where(a => a.Id == agentId),
            { ProjectId: { } projectId } => query.Where(a => a.ProjectId == projectId),
            { IncludeProjects: true } => query,
            _ => query.Where(a => a.ProjectId == null),
        };

        var rows = await query
            .Select(a => new
            {
                a.Id,
                a.Name,
                a.ProjectId,
                ProjectName = _db.Projects.Where(p => p.Id == a.ProjectId).Select(p => p.Name).FirstOrDefault(),
                a.CurrentVersion!.Description,
                a.CurrentVersion.Path,
                a.CurrentVersion.VersionNumber,
                a.CurrentVersion.ContentHash,
                a.CurrentVersion.CreatedAt,
                a.CurrentVersion.Size,
                a.CurrentVersion.PushedFromMachineId,
                a.CurrentVersion.Provenance,
                FirstVersion = _db.AgentVersions.Where(v => v.AgentId == a.Id).Min(v => v.VersionNumber),
            })
            .ToListAsync(cancellationToken);

        return rows
            .Select(r => new AgentSummary(r.Name, r.Description, r.Path.Value, r.VersionNumber, r.ContentHash.Value, r.CreatedAt, r.Size, r.ProjectId, r.ProjectName, r.FirstVersion, r.Id,
                Provenance.OrMachine(r.Provenance, r.PushedFromMachineId)))
            .OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(a => a.ProjectName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>One version of the caller's agent, with its file; <c>null</c> when the caller has no such agent or version.</summary>
    /// <param name="caller">The caller; only their agents are visible.</param>
    /// <param name="projectId">The agent's project; <c>null</c> for the personal agent of that name.</param>
    /// <param name="name">The agent's exact name, as <see cref="ListAsync"/> reports it.</param>
    /// <param name="version">The version number to fetch; <c>null</c> for the current version.</param>
    /// <param name="redacted">
    /// Read the file as UTF-8 text and pass it through <see cref="SecretRedactor"/>, as search indexes it, for an agent
    /// or person to read; <see cref="AgentVersionContent.Size"/> is then the redacted size. A pull wants the stored bytes.
    /// </param>
    /// <param name="cancellationToken">Cancels the query.</param>
    public async Task<AgentVersionContent?> GetContentAsync(
        RegistryCaller caller, Guid? projectId, string name, int? version, bool redacted, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<AgentQueryService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Agent, name: name, version: version).Caller(caller).Project(projectId);
        try
        {
            var result = await GetAgentContentAsync(caller, projectId, name, version, redacted, cancellationToken);
            Record(activity, result);
            return result;
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    private async Task<AgentVersionContent?> GetAgentContentAsync(
        RegistryCaller caller, Guid? projectId, string name, int? version, bool redacted, CancellationToken cancellationToken)
    {
        var creatorId = caller.UserId;
        var agent = await _db.Agents.AsNoTracking()
            .Where(a => a.CreatorId == creatorId && a.ProjectId == projectId && a.Name == name)
            .Select(a => new { a.Id, a.Name, a.ProjectId, a.CurrentVersionId })
            .FirstOrDefaultAsync(cancellationToken);
        if (agent is null)
            return null;

        var query = _db.AgentVersions.AsNoTracking().Where(v => v.AgentId == agent.Id);
        query = version is { } number ? query.Where(v => v.VersionNumber == number) : query.Where(v => v.Id == agent.CurrentVersionId);
        var found = await query.FirstOrDefaultAsync(cancellationToken);
        if (found is null)
            return null;

        var content = redacted ? Encoding.UTF8.GetBytes(SecretRedactor.Redact(Encoding.UTF8.GetString(found.Content))) : found.Content;
        return new AgentVersionContent(
            agent.Name, agent.ProjectId, found.VersionNumber, found.Description, found.Path.Value, found.ContentHash.Value, found.CreatedAt,
            redacted, content.LongLength, content, agent.Id, Provenance.OrMachine(found.Provenance, found.PushedFromMachineId));
    }

    /// <summary>The caller's agent with id <paramref name="id"/>, described by its current version, and one version's file when asked for.</summary>
    /// <param name="caller">The caller; only their agents are found.</param>
    /// <param name="id">The agent's id (ADR 0009).</param>
    /// <param name="content">Also return the current version's file, or <paramref name="version"/>'s.</param>
    /// <param name="version">The version whose file to return; implies <paramref name="content"/>.</param>
    /// <param name="redacted">Read the file redacted, as <see cref="GetContentAsync"/> does.</param>
    /// <param name="cancellationToken">Cancels the query.</param>
    public async Task<AgentById> GetByIdAsync(
        RegistryCaller caller, Guid id, bool content, int? version, bool redacted, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<AgentQueryService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Agent, id, version: version).Caller(caller);
        try
        {
            var agents = await ListAsync(caller, new AgentListFilter(AgentId: id), cancellationToken);
            if (agents.Count == 0)
            {
                activity.Refused(AgentReadOutcome.NotFound);
                return new AgentById(null, null, $"You have no agent with id {id}.");
            }

            var agent = agents[0];
            activity.Project(agent.ProjectId);
            if (!content && version is null)
            {
                activity.ResourceVersion(agent.Version).Outcome(ProtostarOutcome.Ok);
                return new AgentById(agent, null, null);
            }

            var file = await GetContentAsync(caller, agent.ProjectId, agent.Name, version, redacted, cancellationToken);
            Record(activity, file);
            return file is null
                ? new AgentById(null, null, $"Your agent '{agent.Name}' ({id}) has no version {version}.")
                : new AgentById(agent, file, null);
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    /// <summary>
    /// The history of the caller's agent named <paramref name="name"/>, newest first, or of the agent deleted under that name;
    /// <c>null</c> when the caller has neither.
    /// </summary>
    /// <param name="caller">The caller; only their agents are visible.</param>
    /// <param name="projectId">The agent's project; <c>null</c> for the personal agent of that name.</param>
    /// <param name="name">The agent's exact name, or the name it was deleted under.</param>
    /// <param name="cancellationToken">Cancels the query.</param>
    /// <remarks>The read <see cref="Skills.SkillQueryService.GetHistoryAsync"/> is for skills; <see cref="VersionHistory"/> says what a history holds.</remarks>
    public async Task<ItemHistory?> GetHistoryAsync(RegistryCaller caller, Guid? projectId, string name, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<AgentQueryService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Agent, name: name).Caller(caller).Project(projectId);
        try
        {
            var history = await GetHistoryCoreAsync(caller, projectId, name, cancellationToken);
            _ = history is null ? activity.Refused("not-found") : activity.Items(history.Entries.Count).Outcome(ProtostarOutcome.Ok);
            return history;
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    private async Task<ItemHistory?> GetHistoryCoreAsync(RegistryCaller caller, Guid? projectId, string name, CancellationToken cancellationToken)
    {
        var creatorId = caller.UserId;
        var agentId = await _db.Agents.AsNoTracking()
            .Where(a => a.CreatorId == creatorId && a.ProjectId == projectId && a.Name == name)
            .Select(a => (Guid?)a.Id)
            .FirstOrDefaultAsync(cancellationToken);
        var tombstones = _db.AgentTombstones.AsNoTracking().Where(t => t.CreatorId == creatorId && t.ProjectId == projectId);

        if (agentId is { } id)
        {
            var versions = await _db.AgentVersions.AsNoTracking()
                .Where(v => v.AgentId == id)
                .Select(v => new { v.VersionNumber, v.CreatedAt, v.ContentHash, v.PushedFromMachineId, v.Provenance })
                .ToListAsync(cancellationToken);
            var renamedFrom = await tombstones.Where(t => t.RenamedTo == name)
                .Select(t => new RemovedName(t.Name, t.LastVersion, t.RemovedAt, t.StoredVersion))
                .ToListAsync(cancellationToken);
            var entries = VersionHistory.OfLive(
                name, versions.Select(v => new PushedVersion(v.VersionNumber, v.CreatedAt, v.ContentHash.Value, v.PushedFromMachineId, v.Provenance)), renamedFrom);
            return new ItemHistory(id, name, projectId, Deleted: false, entries, await ItemHistory.MachineNamesAsync(_db, creatorId, entries, cancellationToken));
        }

        var asked = await tombstones.Where(t => t.Name == name && t.RenamedTo == null)
            .Select(t => new { t.AgentId, t.Name, t.LastVersion, t.RemovedAt, t.Versions })
            .FirstOrDefaultAsync(cancellationToken);
        if (asked is null)
            return null;

        // The name asked for can be an old name of an item renamed and then deleted under a later one: the delete cleared the old
        // name's RenamedTo, so its tombstone reads like a delete, but it keeps the item's id. The item's history is the one deleted
        // under its last name, the latest tombstone with that id, which says what the old name became (registry#226). A name the
        // item was deleted under, or that has no id, is its own.
        var deleted = asked.AgentId is { } askedId
            ? await tombstones.Where(t => t.AgentId == askedId && t.RenamedTo == null && t.RemovedAt >= asked.RemovedAt)
                .OrderByDescending(t => t.RemovedAt)
                .Select(t => new { t.AgentId, t.Name, t.LastVersion, t.RemovedAt, t.Versions })
                .FirstAsync(cancellationToken)
            : asked;

        // The tombstones of its old names keep its id: those removed before the one it was deleted under.
        var oldNames = deleted.AgentId is { } deletedId
            ? await tombstones.Where(t => t.AgentId == deletedId && t.Name != deleted.Name && t.RemovedAt < deleted.RemovedAt)
                .Select(t => new RemovedName(t.Name, t.LastVersion, t.RemovedAt, t.StoredVersion))
                .ToListAsync(cancellationToken)
            : [];
        var kept = VersionHistory.OfDeleted(
            new RemovedName(deleted.Name, deleted.LastVersion, deleted.RemovedAt), deleted.Versions.Select(v => (v.Number, v.ContentHash)), oldNames);
        return new ItemHistory(deleted.AgentId, deleted.Name, projectId, Deleted: true, kept, new Dictionary<Guid, string>(), deleted.RemovedAt);
    }

    /// <summary>One of the caller's agents found by name as an agent asks for it, with its file redacted, or why it was not found.</summary>
    /// <param name="name">The agent's exact name.</param>
    /// <param name="project">The agent's project: its name or id, or text in its name or origin; <c>null</c> when the name alone says which agent.</param>
    /// <param name="personal">Only the personal agent of that name; not given with <paramref name="project"/>.</param>
    /// <param name="version">The version to read, 1 or more; <c>null</c> for the current one.</param>
    /// <param name="id">The agent's id (ADR 0009), in place of <paramref name="name"/> and its scope; <c>null</c> to find it by name.</param>
    /// <remarks>
    /// The registry never picks between scopes (ADR 0005): a name that is both a personal and a project agent, or in several
    /// projects, comes back with the candidates. This was the CLI's local MCP server's rule (ADR 0007, story 10.2).
    /// </remarks>
    public async Task<AgentRead> ReadAsync(
        RegistryCaller caller, string? id, string? name, string? project, bool personal, int? version, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<AgentQueryService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Agent, IdOf(id), version: version).Caller(caller);
        try
        {
            var result = await ReadAgentAsync(caller, id, name, project, personal, version, cancellationToken);
            Record(activity, result);
            return result;
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    private async Task<AgentRead> ReadAgentAsync(
        RegistryCaller caller, string? id, string? name, string? project, bool personal, int? version, CancellationToken cancellationToken)
    {
        if (version is < 1)
            return AgentRead.Refused(AgentReadOutcome.Invalid, "version must be 1 or more.");
        var find = await FindAsync(caller, id, name, project, personal, cancellationToken);
        if (find.Agent is not { } agent)
            return new AgentRead(find.Outcome, find.Message, null, null, find.Candidates) { Project = find.Project };

        var content = await GetContentAsync(caller, agent.ProjectId, agent.Name, version, redacted: true, cancellationToken);
        return content is null
            ? AgentRead.Refused(AgentReadOutcome.NotFound, $"Your agent '{agent.Name}' has no version {version}.")
            : new AgentRead(AgentReadOutcome.Found, null, content, agent.ProjectName, []);
    }

    /// <summary>One of the caller's agents found by name as an agent asks for it, or why it was not found.</summary>
    /// <param name="name">The agent's exact name.</param>
    /// <param name="project">The agent's project: its name or id, or text in its name or origin; <c>null</c> when the name alone says which agent.</param>
    /// <param name="personal">Only the personal agent of that name; not given with <paramref name="project"/>.</param>
    /// <remarks>
    /// The registry never picks between scopes (ADR 0005): a name that is both a personal and a project agent, or in several
    /// projects, comes back with the candidates. This was the CLI's local MCP server's rule (ADR 0007, story 10.2).
    /// </remarks>
    public Task<AgentFind> FindAsync(RegistryCaller caller, string? name, string? project, bool personal, CancellationToken cancellationToken) =>
        FindAsync(caller, null, name, project, personal, cancellationToken);

    /// <summary>One of the caller's agents found by its id, or by name as <see cref="FindAsync(RegistryCaller, string?, string?, bool, CancellationToken)"/> finds it.</summary>
    /// <param name="id">The agent's id (ADR 0009); <c>null</c> to find it by name. Not given with a name, project or personal.</param>
    public async Task<AgentFind> FindAsync(
        RegistryCaller caller, string? id, string? name, string? project, bool personal, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<AgentQueryService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Agent, IdOf(id)).Caller(caller);
        try
        {
            var result = await FindAgentAsync(caller, id, name, project, personal, cancellationToken);
            Record(activity, result);
            return result;
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    private async Task<AgentFind> FindAgentAsync(
        RegistryCaller caller, string? id, string? name, string? project, bool personal, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(id))
        {
            if (!string.IsNullOrWhiteSpace(name) || !string.IsNullOrWhiteSpace(project) || personal)
                return AgentFind.Refused(AgentReadOutcome.Invalid, "Give id, or name (with project or personal), not both: an id names one agent on its own.");
            if (!Guid.TryParse(id.Trim(), out var agentId))
                return AgentFind.Refused(AgentReadOutcome.Invalid, $"'{id}' is not an agent id: give the id list_agents shows.");
            var byId = await ListAsync(caller, new AgentListFilter(AgentId: agentId), cancellationToken);
            return byId.Count == 0
                ? AgentFind.Refused(AgentReadOutcome.NotFound, $"You have no agent with id {agentId}. Use list_agents to see them.")
                : new AgentFind(AgentReadOutcome.Found, null, byId[0], []);
        }

        if (string.IsNullOrWhiteSpace(name))
            return AgentFind.Refused(AgentReadOutcome.Invalid, "id or name is required: an agent's id or name from list_agents, or its name from search with kind agent.");
        name = name.Trim();
        project = string.IsNullOrWhiteSpace(project) ? null : project.Trim();
        Guid? projectId = null;
        if (project is not null)
        {
            var found = await _projects.FindAsync(caller, project, cancellationToken);
            if (found.Project is not { } match)
                return AgentFind.NoProject(found);
            projectId = match.ProjectId;
        }

        var named = (await ListAsync(caller, new AgentListFilter(IncludeProjects: true), cancellationToken))
            .Where(a => string.Equals(a.Name, name, StringComparison.Ordinal)).ToList();
        var lookup = NameLookup.Decide(named, new NameScope(personal, projectId), a => a.ProjectId);
        return lookup.Outcome switch
        {
            NameLookupOutcome.Found => new AgentFind(AgentReadOutcome.Found, null, lookup.Item, []),
            NameLookupOutcome.Ambiguous => new AgentFind(
                AgentReadOutcome.Ambiguous,
                $"More than one of your agents is named '{name}'. Ask again by one candidate's id, or with its arguments: personal: true " +
                "for the personal agent, or project set to a project agent's projectId.",
                null, lookup.Candidates),
            _ => new AgentFind(AgentReadOutcome.NotFound, NotFoundMessage(name, project, personal, lookup.Candidates), null, lookup.Candidates),
        };
    }

    // Why a name found nothing in the scopes asked, naming the scopes it is in instead.
    private static string NotFoundMessage(string name, string? project, bool personal, IReadOnlyList<AgentSummary> elsewhere)
    {
        var where = (personal, project) switch
        {
            (true, null) => " among your personal agents",
            (false, { } p) => $" in a project matching '{p}'",
            (true, { } p) => $" among your personal agents or in a project matching '{p}'",
            _ => "",
        };
        var message = $"You have no agent named '{name}'{where}.";
        if (elsewhere.Count > 0)
            message += " It is " + string.Join(", ", elsewhere.Select(a => a.ProjectName is { } p ? $"an agent of project {p}" : "your personal agent")) + ": see candidates.";
        return message + " Use list_agents, or search with kind agent, to find one.";
    }

    /// <summary>The names <paramref name="caller"/> deleted or renamed away that <paramref name="filter"/> selects, ordered by name.</summary>
    public async Task<IReadOnlyList<AgentRemoval>> ListRemovedAsync(RegistryCaller caller, AgentListFilter filter, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<AgentQueryService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Agent).Caller(caller).Project(filter.ProjectId);
        try
        {
            var result = await ListRemovedAgentsAsync(caller, filter, cancellationToken);
            activity.Items(result.Count).Outcome(ProtostarOutcome.Ok);
            return result;
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    private async Task<IReadOnlyList<AgentRemoval>> ListRemovedAgentsAsync(RegistryCaller caller, AgentListFilter filter, CancellationToken cancellationToken)
    {
        var creatorId = caller.UserId;
        var query = _db.AgentTombstones.AsNoTracking().Where(t => t.CreatorId == creatorId);
        query = filter switch
        {
            { ProjectId: { } projectId } => query.Where(t => t.ProjectId == projectId),
            { IncludeProjects: true } => query,
            _ => query.Where(t => t.ProjectId == null),
        };

        var rows = await query.Select(t => new AgentRemoval(t.Name, t.ProjectId, t.LastVersion, t.RenamedTo, t.RemovedAt, t.Versions)).ToListAsync(cancellationToken);
        return rows.OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>The file a new custom agent named <paramref name="name"/> starts from (<see cref="NewItemTemplate"/>), or why the name cannot name an agent.</summary>
    /// <param name="caller">The caller.</param>
    /// <param name="name">The new agent's name; surrounding spaces are dropped.</param>
    /// <remarks>Reads nothing: a name in use or reserved is refused by the create itself. Where the file goes on a machine is the client's.</remarks>
    public AgentTemplate Template(RegistryCaller caller, string? name)
    {
        using var activity = ProtostarTelemetry.StartService<AgentQueryService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Agent, name: name).Caller(caller);
        var trimmed = name?.Trim();
        if (string.IsNullOrEmpty(trimmed) || !Agent.IsValidName(trimmed))
        {
            activity.Refused(AgentReadOutcome.Invalid);
            return new AgentTemplate(null, null, "name is required, and must not contain '/' or '\\'.");
        }

        activity.Outcome(ProtostarOutcome.Ok);
        return new AgentTemplate(trimmed, NewItemTemplate.Markdown(trimmed), null);
    }

    // Tags the span with how many agents a list found, or the refusal of its project argument.
    private static void Record(Activity? activity, (IReadOnlyList<AgentSummary> Agents, ProjectFind? Refused) result)
    {
        if (result.Refused is { } refused)
            activity.Refused(refused.Outcome);
        else
            activity.Items(result.Agents.Count).Outcome(ProtostarOutcome.Ok);
    }

    // An id argument as the span's resource id; one that is not a GUID is refused by the lookup, and tagged as nothing.
    private static Guid? IdOf(string? id) => Guid.TryParse(id, out var parsed) ? parsed : null;

    // Tags the span with the version read, or a refusal when there is no such agent or version.
    private static void Record(Activity? activity, AgentVersionContent? content)
    {
        if (content is null)
            activity.Refused(AgentReadOutcome.NotFound);
        else
            activity.ResourceVersion(content.Version).Bytes(content.Size).Outcome(ProtostarOutcome.Ok);
    }

    // Tags the span with the agent read, or why it was not.
    private static void Record(Activity? activity, AgentRead read)
    {
        if (read.Content is { } content)
            activity.ResourceId(content.Id).ResourceName(content.Name).ResourceVersion(content.Version).Project(content.ProjectId).Outcome(ProtostarOutcome.Ok);
        else
            activity.Refused(read.Outcome);
    }

    // Tags the span with the agent found, or why it was not.
    private static void Record(Activity? activity, AgentFind find)
    {
        if (find.Agent is { } agent)
            activity.ResourceId(agent.Id).ResourceName(agent.Name).ResourceVersion(agent.Version).Project(agent.ProjectId).Outcome(ProtostarOutcome.Ok);
        else
            activity.Refused(find.Outcome);
    }
}

/// <summary>What <see cref="AgentQueryService.ReadAsync"/> found.</summary>
public enum AgentReadOutcome
{
    Found,

    /// <summary>An argument was missing, malformed, or contradicted another.</summary>
    Invalid,

    /// <summary>The caller has no agent of that name (in that scope), or no such version.</summary>
    NotFound,

    /// <summary>The name matches agents in more than one scope; <see cref="AgentRead.Candidates"/> lists them.</summary>
    Ambiguous,

    /// <summary>The project argument names none of the caller's projects; <see cref="AgentFind.Project"/> holds the projects to choose from.</summary>
    UnknownProject,

    /// <summary>The project argument matches several projects and names none; <see cref="AgentFind.Project"/> holds them.</summary>
    AmbiguousProject,
}

/// <summary>One agent's redacted file as an agent reads it, or why it could not be read.</summary>
/// <param name="Message">For a refusal, why, in words.</param>
/// <param name="ProjectName">The project of the agent found, for a project agent.</param>
/// <param name="Candidates">For <see cref="AgentReadOutcome.Ambiguous"/>, the agents of that name.</param>
public sealed record AgentRead(
    AgentReadOutcome Outcome, string? Message, AgentVersionContent? Content, string? ProjectName, IReadOnlyList<AgentSummary> Candidates)
{
    /// <summary>For <see cref="AgentReadOutcome.UnknownProject"/> and <see cref="AgentReadOutcome.AmbiguousProject"/>, the project argument's refusal.</summary>
    public ProjectFind? Project { get; init; }

    public static AgentRead Refused(AgentReadOutcome outcome, string message) => new(outcome, message, null, null, []);
}

/// <summary>Which of a creator's agents to list.</summary>
/// <param name="IncludeProjects">List every project's agents as well as the personal ones.</param>
/// <param name="ProjectId">List only this project's agents; wins over <paramref name="IncludeProjects"/>.</param>
/// <param name="AgentId">Only the agent with this id, whatever its project; wins over the others.</param>
public sealed record AgentListFilter(bool IncludeProjects = false, Guid? ProjectId = null, Guid? AgentId = null);

/// <summary>What <see cref="AgentQueryService.GetByIdAsync"/> found.</summary>
/// <param name="Agent">The agent, described by its current version; <c>null</c> when not found.</param>
/// <param name="Content">The version's file, when it was asked for.</param>
/// <param name="Missing">Why nothing was found, in words.</param>
public sealed record AgentById(AgentSummary? Agent, AgentVersionContent? Content, string? Missing);

/// <summary>One agent in a creator's list, described by its current version.</summary>
/// <param name="Name">The agent's name, unique per creator and project.</param>
/// <param name="Description">The current version's description.</param>
/// <param name="Path">The path the current version was pushed from, relative to the agents folder.</param>
/// <param name="Version">The current version number.</param>
/// <param name="ContentHash">SHA-256 of the current version's file, uppercase hex.</param>
/// <param name="UpdatedAt">When the current version was pushed.</param>
/// <param name="Size">The current version's size in bytes.</param>
/// <param name="ProjectId">The agent's project; <c>null</c> for a personal agent.</param>
/// <param name="ProjectName">That project's short name; <c>null</c> for a personal agent.</param>
/// <param name="FirstVersion">1, or above it for an agent that reused a removed agent's name (<see cref="AgentTombstone"/>).</param>
/// <param name="Id">The agent's id (ADR 0009), which a rename or a move to another project keeps.</param>
/// <param name="Provenance">Where the current version came from (ADR 0012); <c>null</c> when nothing is known.</param>
public sealed record AgentSummary(
    string Name, string Description, string Path, int Version, string ContentHash, DateTimeOffset UpdatedAt, long Size,
    Guid? ProjectId, string? ProjectName, int FirstVersion, Guid Id = default, Provenance? Provenance = null);

/// <summary>One version of an agent, with its file.</summary>
/// <param name="Name">The agent's current name (a renamed agent's file keeps the name it was pushed with).</param>
/// <param name="ProjectId">The agent's project; <c>null</c> for a personal agent.</param>
/// <param name="Version">The version number.</param>
/// <param name="Description">The version's description.</param>
/// <param name="Path">The file's path relative to the agents folder, as it was pushed.</param>
/// <param name="ContentHash">SHA-256 of the stored file, uppercase hex: the version's identity, whether or not <paramref name="Content"/> is redacted.</param>
/// <param name="PushedAt">When the version was pushed.</param>
/// <param name="Redacted">True when <paramref name="Content"/> has known secrets replaced by markers, so it may not hash to <paramref name="ContentHash"/>.</param>
/// <param name="Size">The size of <paramref name="Content"/> in bytes.</param>
/// <param name="Content">The file: the stored bytes, or the redacted text as UTF-8.</param>
/// <param name="Id">The agent's id (ADR 0009).</param>
/// <param name="Provenance">Where that version came from (ADR 0012); <c>null</c> when nothing is known.</param>
public sealed record AgentVersionContent(
    string Name, Guid? ProjectId, int Version, string Description, string Path, string ContentHash, DateTimeOffset PushedAt,
    bool Redacted, long Size, byte[] Content, Guid Id = default, Provenance? Provenance = null);

/// <summary>An agent name the creator deleted or renamed away (an <see cref="AgentTombstone"/>).</summary>
/// <param name="Name">The removed name.</param>
/// <param name="ProjectId">Its project; <c>null</c> for a personal agent.</param>
/// <param name="LastVersion">The agent's last version under this name.</param>
/// <param name="RenamedTo">The agent's name now, when it was renamed; <c>null</c> when it was deleted.</param>
/// <param name="RemovedAt">When the name was removed.</param>
/// <param name="Versions">Each version's content hash under this name (<see cref="AgentTombstone.Versions"/>).</param>
public sealed record AgentRemoval(
    string Name, Guid? ProjectId, int LastVersion, string? RenamedTo, DateTimeOffset RemovedAt, IReadOnlyList<RemovedAgentVersion> Versions);

/// <summary>One of the caller's agents found by name, or why it was not found.</summary>
/// <param name="Message">For a refusal, why, in words.</param>
/// <param name="Agent">The agent found, for <see cref="AgentReadOutcome.Found"/>.</param>
/// <param name="Candidates">
/// For <see cref="AgentReadOutcome.Ambiguous"/>, the agents of that name in the scopes asked; for <see cref="AgentReadOutcome.NotFound"/> by name,
/// the agents of that name in other scopes (<see cref="NameLookup"/>).
/// </param>
public sealed record AgentFind(AgentReadOutcome Outcome, string? Message, AgentSummary? Agent, IReadOnlyList<AgentSummary> Candidates)
{
    /// <summary>For <see cref="AgentReadOutcome.UnknownProject"/> and <see cref="AgentReadOutcome.AmbiguousProject"/>, the project argument's refusal.</summary>
    public ProjectFind? Project { get; init; }

    /// <summary>The refusal of a project argument that named no one project (<see cref="ProjectService.FindAsync"/>).</summary>
    public static AgentFind NoProject(ProjectFind project) => new(
        project.Outcome switch
        {
            ProjectFindOutcome.Ambiguous => AgentReadOutcome.AmbiguousProject,
            ProjectFindOutcome.Unknown => AgentReadOutcome.UnknownProject,
            _ => AgentReadOutcome.Invalid,
        },
        project.Message, null, []) { Project = project };

    /// <summary><see cref="Candidates"/> as a refusal lists them, over HTTP and MCP alike.</summary>
    public IEnumerable<NameCandidate> NameCandidates => AgentCandidates.Of(Candidates);

    public static AgentFind Refused(AgentReadOutcome outcome, string message) => new(outcome, message, null, []);
}

/// <summary>Agents as a name refusal lists them (<see cref="NameCandidate"/>).</summary>
public static class AgentCandidates
{
    /// <summary><paramref name="agents"/> as candidates.</summary>
    public static IEnumerable<NameCandidate> Of(IEnumerable<AgentSummary> agents) =>
        agents.Select(a => new NameCandidate(a.Id, a.Name, a.ProjectId, a.ProjectName, a.Version));
}

/// <summary>What a new custom agent starts from (<see cref="AgentQueryService.Template"/>), or why the name was refused.</summary>
/// <param name="Name">The agent's name; <c>null</c> when refused.</param>
/// <param name="Content">Its file's text; <c>null</c> when refused.</param>
/// <param name="Problem">Why the name cannot name an agent; <c>null</c> when it can.</param>
public sealed record AgentTemplate(string? Name, string? Content, string? Problem);
