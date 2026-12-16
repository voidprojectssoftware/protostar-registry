using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Protostar.Registry.Api.Clusters;
using Protostar.Registry.Api.Common;
using Protostar.Registry.Api.Identity;
using Protostar.Registry.Api.Infrastructure;

namespace Protostar.Registry.Api.Agents;

/// <summary>Application service for what deleting a custom agent removes, and for deleting one only when it is named in full (ADR 0007, registry#134).</summary>
/// <remarks>
/// The one source of an agent delete's facts: the HTTP preview the CLI's question reads, <c>preview_delete_agent</c>, and
/// what <c>delete_agent</c> answers went. The delete itself is <see cref="AgentChangeService.DeleteAsync"/>, as the HTTP
/// delete's, so it leaves the same tombstone. Versions are counted as stored, which is what goes.
/// </remarks>
public sealed class AgentDeleteService
{
    private readonly RegistryDbContext _db;
    private readonly AgentQueryService _queries;
    private readonly AgentChangeService _changes;
    private readonly ClusterService _clusters;

    public AgentDeleteService(RegistryDbContext db, AgentQueryService queries, AgentChangeService changes, ClusterService clusters)
    {
        _db = db;
        _queries = queries;
        _changes = changes;
        _clusters = clusters;
    }

    /// <summary>What deleting the agent <paramref name="name"/> would remove, found as <see cref="AgentQueryService.FindAsync"/> finds it.</summary>
    /// <param name="caller">The caller.</param>
    /// <param name="id">The agent's id (ADR 0009), which names it on its own; <c>null</c> to find it by name.</param>
    /// <param name="name">The agent's name.</param>
    /// <param name="project">Its project: its name or id, or text in its name or origin; <c>null</c> to look in every scope.</param>
    /// <param name="personal">Only the personal agent of that name.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    public async Task<DeleteStep<AgentFind, AgentDeletePreview>> PreviewAsync(
        RegistryCaller caller, string? id, string? name, string? project, bool personal, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<AgentDeleteService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Agent, IdOf(id), name: name).Caller(caller);
        try
        {
            var result = await PreviewAgentAsync(caller, id, name, project, personal, cancellationToken);
            Record(activity, result);
            return result;
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    private async Task<DeleteStep<AgentFind, AgentDeletePreview>> PreviewAgentAsync(
        RegistryCaller caller, string? id, string? name, string? project, bool personal, CancellationToken cancellationToken)
    {
        var find = await _queries.FindAsync(caller, id, name, project, personal, cancellationToken);
        if (find.Agent is not { } agent)
            return DeleteStep<AgentFind, AgentDeletePreview>.NotFound(find);

        var current = await _db.Agents.AsNoTracking()
            .Where(a => a.CreatorId == caller.UserId && a.ProjectId == agent.ProjectId && a.Name == agent.Name)
            .Select(a => (Guid?)a.Id)
            .SingleOrDefaultAsync(cancellationToken);
        if (current is not { } agentId)
            return DeleteStep<AgentFind, AgentDeletePreview>.Refused(find, DeleteRefusal.NotFound, $"The agent '{agent.Name}' is gone.");

        var versions = await _db.AgentVersions.CountAsync(v => v.AgentId == agentId, cancellationToken);
        var clusters = await _clusters.HoldingAsync(caller, agentId, cancellationToken);
        return new(find, AgentDeletePreview.Of(agent, versions, clusters));
    }

    /// <summary>Deletes the agent the arguments find when <paramref name="confirm"/> is its full name; answers what went.</summary>
    /// <param name="confirm">The agent's full name, as the preview's <see cref="AgentDeletePreview.Confirm"/> gives it.</param>
    public async Task<DeleteStep<AgentFind, AgentDeletePreview>> DeleteAsync(
        RegistryCaller caller, string? id, string? name, string? project, bool personal, string? confirm, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<AgentDeleteService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Agent, IdOf(id), name: name).Caller(caller);
        try
        {
            var result = await DeleteAgentAsync(caller, id, name, project, personal, confirm, cancellationToken);
            Record(activity, result);
            return result;
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    private async Task<DeleteStep<AgentFind, AgentDeletePreview>> DeleteAgentAsync(
        RegistryCaller caller, string? id, string? name, string? project, bool personal, string? confirm, CancellationToken cancellationToken)
    {
        var preview = await PreviewAsync(caller, id, name, project, personal, cancellationToken);
        if (preview.Preview is not { } goes)
            return preview;
        if (DeleteConfirmation.Problem(goes.Confirm, confirm) is { } problem)
            return DeleteStep<AgentFind, AgentDeletePreview>.Refused(preview.Find, DeleteRefusal.NotConfirmed, problem);

        var deleted = await _changes.DeleteAsync(caller, goes.ProjectId, goes.Name, cancellationToken);
        return deleted.Error is null ? preview : DeleteStep<AgentFind, AgentDeletePreview>.Refused(preview.Find, DeleteRefusal.NotFound, deleted.Message!);
    }

    // An id argument as the span's resource id; one that is not a GUID is refused by the lookup, and tagged as nothing.
    private static Guid? IdOf(string? id) => Guid.TryParse(id, out var parsed) ? parsed : null;

    // Tags the span with the item a preview or delete found, or why it stopped.
    private static void Record(Activity? activity, DeleteStep<AgentFind, AgentDeletePreview> step)
    {
        if (step.Preview is { } preview)
            activity.ResourceId(preview.Id).ResourceName(preview.Name).Project(preview.ProjectId).Outcome(ProtostarOutcome.Ok);
        else if (step.Refusal != DeleteRefusal.None)
            activity.Refused(step.Refusal);
        else
            activity.Refused(step.Find.Outcome);
    }
}

/// <summary>What deleting a custom agent removes and what stays: the delete preview the CLI's question and <c>delete_agent</c> share.</summary>
/// <param name="Name">The agent's name.</param>
/// <param name="ProjectId">Its project; <c>null</c> for a personal agent.</param>
/// <param name="Project">That project's name.</param>
/// <param name="Confirm">What <c>confirm</c> must be to delete it: its name, after its project's name and a <c>/</c> for a project's agent.</param>
/// <param name="Versions">How many versions the registry holds, all of which go.</param>
/// <param name="CurrentVersion">The current version's number.</param>
/// <param name="Bytes">The current version's size in bytes.</param>
/// <param name="Clusters">The clusters it is a member of, which it leaves.</param>
/// <param name="NameStaysReserved">Always true: a push of the name is refused afterwards, so no machine's copy brings it back.</param>
/// <param name="Goes">What the delete removes, in a sentence.</param>
/// <param name="Stays">What it leaves, in a sentence.</param>
/// <param name="Id">The agent's id (ADR 0009).</param>
public sealed record AgentDeletePreview(
    string Name, Guid? ProjectId, string? Project, string Confirm, int Versions, int CurrentVersion, long Bytes,
    IReadOnlyList<string> Clusters, bool NameStaysReserved, string Goes, string Stays, Guid Id)
{
    internal static AgentDeletePreview Of(AgentSummary agent, int versions, IReadOnlyList<string> clusters)
    {
        var project = agent.ProjectId is null ? null : agent.ProjectName ?? agent.ProjectId.ToString();
        var what = project is null ? $"The personal agent {agent.Name}" : $"The agent {agent.Name} of project {project}";
        var leaves = clusters.Count == 0 ? "" : $" It leaves the {(clusters.Count == 1 ? "cluster" : "clusters")} {string.Join(", ", clusters)}.";
        return new(
            agent.Name, agent.ProjectId, agent.ProjectName, DeleteConfirmation.FullName(agent.Name, project), versions, agent.Version, agent.Size,
            clusters, true,
            $"{what} goes from the registry with {(versions == 1 ? "its 1 version" : $"all {versions} of its versions")}; it cannot be undone.{leaves}",
            "Files on machines are not deleted. The name stays reserved: a push from a copy of it is refused, so no machine uploads it again " +
            "unless it is pushed with --force on purpose.",
            agent.Id);
    }
}
