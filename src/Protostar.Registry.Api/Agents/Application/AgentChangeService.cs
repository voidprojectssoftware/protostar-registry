using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Protostar.Registry.Api.Common;
using Protostar.Registry.Api.Identity;
using Protostar.Registry.Api.Infrastructure;

namespace Protostar.Registry.Api.Agents;

/// <summary>Application service for renaming and deleting an agent in the registry (registry#44, copied for agents by ADR 0003).</summary>
/// <remarks>
/// An agent is addressed like the reads address it: the caller's agent of that exact name in that project, where no
/// project means the personal agent. Another user's agent is never found, so it answers as missing rather than
/// forbidden; <see cref="Agent.Rename"/> and <see cref="Agent.EnsureCanDelete"/> still check the creator rule.
/// <para>
/// Both leave an <see cref="AgentTombstone"/> for the name that went away, so another machine's copy of it is not pushed
/// back (registry#58). The tombstones keep two rules: one exists only while its name has no live agent, so a rename
/// into a tombstoned name drops it; and a rename tombstone names the agent's current name, so a later rename moves
/// it along and a delete turns it into a delete.
/// </para>
/// </remarks>
public sealed class AgentChangeService
{
    private readonly RegistryDbContext _db;
    private readonly IDomainEventDispatcher _dispatcher;

    public AgentChangeService(RegistryDbContext db, IDomainEventDispatcher dispatcher)
    {
        _db = db;
        _dispatcher = dispatcher;
    }

    /// <summary>Renames the caller's agent <paramref name="name"/> to <paramref name="newName"/>, keeping its version history.</summary>
    /// <param name="caller">The caller.</param>
    /// <param name="projectId">The agent's project; <c>null</c> for the personal agent.</param>
    /// <param name="name">The agent's current name.</param>
    /// <param name="newName">The name it takes.</param>
    /// <param name="cancellationToken">Cancels the rename.</param>
    /// <param name="rewriteName">
    /// Also store the current version with its file's <c>name:</c> set to the new name, as the next version, in the same transaction
    /// (capability <c>rename-rewrites-name</c>, registry#181). A client that does not ask gets the rename alone, as before.
    /// </param>
    /// <param name="machineId">
    /// The machine the rename comes from, kept on the version a rewritten name stores, as a push keeps its <c>machineId</c>; the
    /// caller's own machine, when its credential names one, wins (registry#215).
    /// </param>
    public async Task<AgentChangeResult> RenameAsync(
        RegistryCaller caller, Guid? projectId, string name, string newName, CancellationToken cancellationToken, bool rewriteName = false,
        Guid? machineId = null)
    {
        using var activity = ProtostarTelemetry.StartService<AgentChangeService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Agent, name: name).Caller(caller).Project(projectId);
        try
        {
            var result = await RenameAgentAsync(caller, projectId, name, newName, rewriteName, caller.MachineId ?? machineId, cancellationToken);
            Record(activity, result);
            return result;
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    private async Task<AgentChangeResult> RenameAgentAsync(
        RegistryCaller caller, Guid? projectId, string name, string newName, bool rewriteName, Guid? pushedFrom, CancellationToken cancellationToken)
    {
        var creatorId = caller.UserId;
        var agent = rewriteName
            ? await _db.Agents.Include(a => a.CurrentVersion)
                .FirstOrDefaultAsync(a => a.CreatorId == creatorId && a.ProjectId == projectId && a.Name == name, cancellationToken)
            : await FindAsync(creatorId, projectId, name, cancellationToken);
        if (agent is null)
            return AgentChangeResult.Fail(AgentChangeError.NotFound, Missing(projectId, name));
        var renamed = AgentChangeResult.Ok(newName, agent);

        var namesInScope = await _db.Agents.AsNoTracking()
            .Where(s => s.CreatorId == creatorId && s.ProjectId == projectId)
            .Select(s => s.Name)
            .ToListAsync(cancellationToken);
        bool changedName;
        try
        {
            changedName = agent.Rename(creatorId, newName, namesInScope);
        }
        catch (ArgumentException)
        {
            return AgentChangeResult.Fail(AgentChangeError.InvalidName, $"'{newName}' cannot name an agent: it must not be blank or contain '/' or '\\'.");
        }
        catch (AgentNameTakenException ex)
        {
            return AgentChangeResult.Fail(AgentChangeError.NameTaken, ex.Message);
        }

        if (!rewriteName && !changedName)
            return AgentChangeResult.Ok(name, agent);

        // registry#181: the next version's file says the name the agent has now, saved with the rename in one transaction.
        AgentVersionPushOutcome? named = null;
        if (rewriteName)
        {
            var provenance = await PushProvenance.CaptureAsync(_db, caller, pushedFrom, cancellationToken);
            try
            {
                named = agent.NameFile(creatorId, DateTimeOffset.UtcNow, pushedFrom, provenance);
            }
            catch (AgentSizeExceededException ex)
            {
                return AgentChangeResult.Fail(AgentChangeError.TooLarge, ex.Message);
            }

            if (named is { IsUnchanged: false })
                _db.Add(named.Version);
        }

        if (changedName)
        {
            var tombstones = await TombstonesAsync(creatorId, projectId, cancellationToken);
            _db.AgentTombstones.RemoveRange(Tombstones.Renamed(tombstones, name, newName));
            var versions = await VersionsAsync(agent, cancellationToken);
            _db.AgentTombstones.Add(AgentTombstone.Renamed(
                agent, name, LastVersion(versions), DateTimeOffset.UtcNow, versions, named is { IsUnchanged: false } ? named.Version.VersionNumber : null));
        }

        try
        {
            if (rewriteName)
                await _db.SaveChangesRacingAndDispatchAsync(_dispatcher, cancellationToken);
            else
                await _db.SaveChangesRacingAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            // A push landed between the check and the save: of an agent with the new name, which the name index refused, or (with the
            // name rewritten) of this agent's next version, which the version index refused. Nothing was saved either way.
            _db.ChangeTracker.Clear();
            if (!rewriteName || await _db.Agents.AnyAsync(a => a.CreatorId == creatorId && a.ProjectId == projectId && a.Name == newName && a.Id != agent.Id, cancellationToken))
                return AgentChangeResult.Fail(AgentChangeError.NameTaken, new AgentNameTakenException(newName).Message);
            return AgentChangeResult.Fail(AgentChangeError.Raced, $"Another push of '{name}' landed during the rename, so nothing changed. Rename it again.");
        }

        var result = changedName ? renamed : AgentChangeResult.Ok(name, agent);
        return rewriteName
            ? result with { Version = agent.CurrentVersion?.VersionNumber, NameRewritten = named is { IsUnchanged: false } }
            : result;
    }

    /// <summary>Renames the caller's agent with id <paramref name="id"/> to <paramref name="newName"/>, as <see cref="RenameAsync"/> does.</summary>
    /// <param name="caller">The caller.</param>
    /// <param name="id">The agent's id (ADR 0009); or, for the route this shares its path with, an agent's name.</param>
    /// <param name="projectId">For a name only: the agent's project. An id names its agent on its own, so this is <c>null</c> with one.</param>
    /// <param name="newName">The name it takes.</param>
    /// <param name="cancellationToken">Cancels the rename.</param>
    /// <remarks>
    /// <c>/v1/agents/{id}/rename</c> and <c>/v1/agents/{name}/rename</c> are one path to the router, which sends a value shaped like an id
    /// here. An agent named like an id keeps working by its name, as it did before ids: a value that is not one of the caller's agent ids
    /// is taken as a name.
    /// </remarks>
    /// <param name="machineId">As for <see cref="RenameAsync"/>.</param>
    public async Task<AgentChangeResult> RenameByIdAsync(
        RegistryCaller caller, string id, Guid? projectId, string newName, CancellationToken cancellationToken, bool rewriteName = false,
        Guid? machineId = null)
    {
        using var activity = ProtostarTelemetry.StartService<AgentChangeService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Agent, IdOf(id)).Caller(caller).Project(projectId);
        try
        {
            var result = await LocateAsync(caller.UserId, id, projectId, cancellationToken) is { } agent
                ? await RenameAsync(caller, agent.ProjectId, agent.Name, newName, cancellationToken, rewriteName, machineId)
                : await RenameAsync(caller, projectId, id, newName, cancellationToken, rewriteName, machineId);
            Record(activity, result);
            return result;
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    /// <summary>Deletes the caller's agent with id <paramref name="id"/>, as <see cref="DeleteAsync"/> does.</summary>
    /// <param name="caller">The caller.</param>
    /// <param name="id">The agent's id (ADR 0009); or, for the route this shares its path with, an agent's name.</param>
    /// <param name="projectId">For a name only: the agent's project.</param>
    /// <param name="cancellationToken">Cancels the delete.</param>
    /// <remarks>As <see cref="RenameByIdAsync"/>: a value that is not one of the caller's agent ids is taken as a name.</remarks>
    public async Task<AgentChangeResult> DeleteByIdAsync(RegistryCaller caller, string id, Guid? projectId, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<AgentChangeService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Agent, IdOf(id)).Caller(caller).Project(projectId);
        try
        {
            var result = await LocateAsync(caller.UserId, id, projectId, cancellationToken) is { } agent
                ? await DeleteAsync(caller, agent.ProjectId, agent.Name, cancellationToken)
                : await DeleteAsync(caller, projectId, id, cancellationToken);
            Record(activity, result);
            return result;
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    // An id argument as the span's resource id. A value that is not a GUID is a name on the shared route, and tagged as nothing here.
    private static Guid? IdOf(string? id) => Guid.TryParse(id, out var parsed) ? parsed : null;

    // The scope and name of the caller's agent with this id; null for a value that is not one, or that comes with a project, which only a
    // name does.
    private async Task<(Guid? ProjectId, string Name)?> LocateAsync(Guid creatorId, string id, Guid? projectId, CancellationToken cancellationToken)
    {
        if (projectId is not null || !Guid.TryParse(id, out var agentId))
            return null;
        var found = await _db.Agents.AsNoTracking()
            .Where(a => a.CreatorId == creatorId && a.Id == agentId)
            .Select(a => new { a.ProjectId, a.Name })
            .FirstOrDefaultAsync(cancellationToken);
        return found is null ? null : (found.ProjectId, found.Name);
    }

    /// <summary>Deletes the caller's agent <paramref name="name"/> with every version and file it holds.</summary>
    /// <param name="caller">The caller.</param>
    /// <param name="projectId">The agent's project; <c>null</c> for the personal agent.</param>
    /// <param name="name">The agent's name.</param>
    /// <param name="cancellationToken">Cancels the delete.</param>
    /// <remarks>The versions are not loaded: the database cascades them from the agent row in the same statement.</remarks>
    public async Task<AgentChangeResult> DeleteAsync(RegistryCaller caller, Guid? projectId, string name, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<AgentChangeService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Agent, name: name).Caller(caller).Project(projectId);
        try
        {
            var result = await DeleteAgentAsync(caller, projectId, name, cancellationToken);
            Record(activity, result);
            return result;
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    private async Task<AgentChangeResult> DeleteAgentAsync(RegistryCaller caller, Guid? projectId, string name, CancellationToken cancellationToken)
    {
        var creatorId = caller.UserId;
        var agent = await FindAsync(creatorId, projectId, name, cancellationToken);
        if (agent is null)
            return AgentChangeResult.Fail(AgentChangeError.NotFound, Missing(projectId, name));

        agent.EnsureCanDelete(creatorId);
        Tombstones.Deleted(await TombstonesAsync(creatorId, projectId, cancellationToken), name);
        var versions = await VersionsAsync(agent, cancellationToken);
        _db.AgentTombstones.Add(AgentTombstone.Deleted(agent, LastVersion(versions), DateTimeOffset.UtcNow, versions));
        _db.Agents.Remove(agent);

        try
        {
            await _db.SaveChangesRacingAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (ex is DbUpdateConcurrencyException || ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            // Another delete of the same agent removed it (or saved its tombstone) first; the agent is gone either way.
            return AgentChangeResult.Fail(AgentChangeError.NotFound, Missing(projectId, name));
        }

        return AgentChangeResult.Ok(name, agent);
    }

    // Tags the span with how a rename or delete ended; a rename's new name is the skill's name now.
    private static void Record(Activity? activity, AgentChangeResult result)
    {
        if (result.Error is { } error)
            activity.Refused(error);
        else
            activity.Outcome(ProtostarOutcome.Ok);
    }

    private Task<Agent?> FindAsync(Guid creatorId, Guid? projectId, string name, CancellationToken cancellationToken) =>
        _db.Agents.FirstOrDefaultAsync(s => s.CreatorId == creatorId && s.ProjectId == projectId && s.Name == name, cancellationToken);

    // Read rather than loaded with the agent: a tracked version would make EF order the agent's delete around the
    // agent's pointer to it. Only the numbers and hashes, which the tombstone keeps.
    private async Task<List<RemovedAgentVersion>> VersionsAsync(Agent agent, CancellationToken cancellationToken)
    {
        var rows = await _db.AgentVersions.AsNoTracking().Where(v => v.AgentId == agent.Id)
            .Select(v => new { v.VersionNumber, v.ContentHash })
            .ToListAsync(cancellationToken);
        return rows.Select(v => new RemovedAgentVersion(v.VersionNumber, v.ContentHash.Value)).OrderBy(v => v.Number).ToList();
    }

    // An agent always has a version once pushed; 0 is an agent row whose first push never saved.
    private static int LastVersion(IReadOnlyList<RemovedAgentVersion> versions) => versions.Count == 0 ? 0 : versions[^1].Number;

    private Task<List<AgentTombstone>> TombstonesAsync(Guid creatorId, Guid? projectId, CancellationToken cancellationToken) =>
        _db.AgentTombstones.Where(t => t.CreatorId == creatorId && t.ProjectId == projectId).ToListAsync(cancellationToken);

    private static string Missing(Guid? projectId, string name) =>
        projectId is { } p ? $"You have no agent '{name}' in project {p}." : $"You have no personal agent '{name}'.";
}

/// <summary>Why a rename or delete failed, so the endpoint can map it to a status code.</summary>
public enum AgentChangeError
{
    /// <summary>The caller has no agent of that name in that scope.</summary>
    NotFound,

    /// <summary>The new name fails <see cref="Agent.IsValidName"/>.</summary>
    InvalidName,

    /// <summary>Another agent in the same scope already has the new name.</summary>
    NameTaken,

    /// <summary>With the name rewritten, the new file takes the agent over its size limit; nothing changed.</summary>
    TooLarge,

    /// <summary>With the name rewritten, a push of the agent landed during the rename; nothing changed.</summary>
    Raced,
}

/// <summary>The outcome of a rename or delete: the agent's name afterwards, or why nothing changed.</summary>
/// <remarks>On success <see cref="Id"/>, <see cref="OldName"/> and <see cref="ProjectId"/> say which agent it was, however it was named.</remarks>
public sealed record AgentChangeResult(string? Name, AgentChangeError? Error, string? Message)
{
    /// <summary>The agent's id (ADR 0009), which a rename keeps.</summary>
    public Guid? Id { get; init; }

    /// <summary>The agent's name before the change.</summary>
    public string? OldName { get; init; }

    /// <summary>The agent's project; <c>null</c> for a personal agent.</summary>
    public Guid? ProjectId { get; init; }

    /// <summary>With the name rewritten (registry#181), the agent's current version after the rename; otherwise <c>null</c>.</summary>
    public int? Version { get; init; }

    /// <summary>With the name rewritten, whether the rename stored a new version to do it; otherwise <c>null</c>.</summary>
    public bool? NameRewritten { get; init; }

    public static AgentChangeResult Ok(string name, Agent agent) => new(name, null, null) { Id = agent.Id, OldName = agent.Name, ProjectId = agent.ProjectId };

    public static AgentChangeResult Fail(AgentChangeError error, string message) => new(null, error, message);
}
