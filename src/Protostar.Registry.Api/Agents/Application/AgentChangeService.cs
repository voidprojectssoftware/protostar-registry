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

    public AgentChangeService(RegistryDbContext db) => _db = db;

    /// <summary>Renames the caller's agent <paramref name="name"/> to <paramref name="newName"/>, keeping its version history.</summary>
    /// <param name="caller">The caller.</param>
    /// <param name="projectId">The agent's project; <c>null</c> for the personal agent.</param>
    /// <param name="name">The agent's current name.</param>
    /// <param name="newName">The name it takes.</param>
    /// <param name="cancellationToken">Cancels the rename.</param>
    public async Task<AgentChangeResult> RenameAsync(RegistryCaller caller, Guid? projectId, string name, string newName, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<AgentChangeService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Agent, name: name).Caller(caller).Project(projectId);
        try
        {
            var result = await RenameAgentAsync(caller, projectId, name, newName, cancellationToken);
            Record(activity, result);
            return result;
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    private async Task<AgentChangeResult> RenameAgentAsync(RegistryCaller caller, Guid? projectId, string name, string newName, CancellationToken cancellationToken)
    {
        var creatorId = caller.UserId;
        var agent = await FindAsync(creatorId, projectId, name, cancellationToken);
        if (agent is null)
            return AgentChangeResult.Fail(AgentChangeError.NotFound, Missing(projectId, name));

        var namesInScope = await _db.Agents.AsNoTracking()
            .Where(s => s.CreatorId == creatorId && s.ProjectId == projectId)
            .Select(s => s.Name)
            .ToListAsync(cancellationToken);
        try
        {
            if (!agent.Rename(creatorId, newName, namesInScope))
                return AgentChangeResult.Ok(name);
        }
        catch (ArgumentException)
        {
            return AgentChangeResult.Fail(AgentChangeError.InvalidName, $"'{newName}' cannot name an agent: it must not be blank or contain '/' or '\\'.");
        }
        catch (AgentNameTakenException ex)
        {
            return AgentChangeResult.Fail(AgentChangeError.NameTaken, ex.Message);
        }

        var tombstones = await TombstonesAsync(creatorId, projectId, cancellationToken);
        _db.AgentTombstones.RemoveRange(Tombstones.Renamed(tombstones, name, newName));
        var versions = await VersionsAsync(agent, cancellationToken);
        _db.AgentTombstones.Add(AgentTombstone.Renamed(agent, name, LastVersion(versions), DateTimeOffset.UtcNow, versions));

        try
        {
            await _db.SaveChangesRacingAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            // A push of an agent with the new name landed between the check and the save; the unique index refused it.
            return AgentChangeResult.Fail(AgentChangeError.NameTaken, new AgentNameTakenException(newName).Message);
        }

        return AgentChangeResult.Ok(newName);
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

        return AgentChangeResult.Ok(name);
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
}

/// <summary>The outcome of a rename or delete: the agent's name afterwards, or why nothing changed.</summary>
public sealed record AgentChangeResult(string? Name, AgentChangeError? Error, string? Message)
{
    public static AgentChangeResult Ok(string name) => new(name, null, null);

    public static AgentChangeResult Fail(AgentChangeError error, string message) => new(null, error, message);
}
