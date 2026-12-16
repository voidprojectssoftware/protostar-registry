using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Protostar.Registry.Api.Clusters;
using Protostar.Registry.Api.Common;
using Protostar.Registry.Api.Identity;
using Protostar.Registry.Api.Infrastructure;

namespace Protostar.Registry.Api.Skills;

/// <summary>Application service for what deleting a skill removes, and for deleting one only when it is named in full (ADR 0007, registry#134).</summary>
/// <remarks>
/// The one source of a skill delete's facts: the HTTP preview the CLI's question reads, <c>preview_delete_skill</c>, and
/// what <c>delete_skill</c> answers went. The delete itself is <see cref="SkillChangeService.DeleteAsync"/>, as the HTTP
/// delete's, so it leaves the same tombstone.
/// </remarks>
public sealed class SkillDeleteService
{
    private readonly RegistryDbContext _db;
    private readonly SkillQueryService _queries;
    private readonly SkillChangeService _changes;
    private readonly ClusterService _clusters;

    public SkillDeleteService(RegistryDbContext db, SkillQueryService queries, SkillChangeService changes, ClusterService clusters)
    {
        _db = db;
        _queries = queries;
        _changes = changes;
        _clusters = clusters;
    }

    /// <summary>What deleting the skill <paramref name="name"/> would remove, found as <see cref="SkillQueryService.FindAsync"/> finds it.</summary>
    /// <param name="caller">The caller.</param>
    /// <param name="id">The skill's id (ADR 0009), which names it on its own; <c>null</c> to find it by name.</param>
    /// <param name="name">The skill's name.</param>
    /// <param name="project">Its project: its name or id, or text in its name or origin; <c>null</c> to look in every scope.</param>
    /// <param name="global">Only the global skill of that name.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    public async Task<DeleteStep<SkillFind, SkillDeletePreview>> PreviewAsync(
        RegistryCaller caller, string? id, string? name, string? project, bool global, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<SkillDeleteService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Skill, IdOf(id), name: name).Caller(caller);
        try
        {
            var result = await PreviewSkillAsync(caller, id, name, project, global, cancellationToken);
            Record(activity, result);
            return result;
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    private async Task<DeleteStep<SkillFind, SkillDeletePreview>> PreviewSkillAsync(
        RegistryCaller caller, string? id, string? name, string? project, bool global, CancellationToken cancellationToken)
    {
        var find = await _queries.FindAsync(caller, id, name, project, global, cancellationToken);
        if (find.Skill is not { } skill)
            return DeleteStep<SkillFind, SkillDeletePreview>.NotFound(find);

        var current = await _db.Skills.AsNoTracking()
            .Where(s => s.CreatorId == caller.UserId && s.ProjectId == skill.ProjectId && s.Name == skill.Name)
            .Select(s => (Guid?)s.Id)
            .SingleOrDefaultAsync(cancellationToken);
        if (current is not { } skillId)
            return DeleteStep<SkillFind, SkillDeletePreview>.Refused(find, DeleteRefusal.NotFound, $"The skill '{skill.Name}' is gone.");

        var versions = await _db.SkillVersions.CountAsync(v => v.SkillId == skillId, cancellationToken);
        var clusters = await _clusters.HoldingAsync(caller, skillId, cancellationToken);
        return new(find, SkillDeletePreview.Of(skill, versions, clusters));
    }

    /// <summary>Deletes the skill the arguments find when <paramref name="confirm"/> is its full name; answers what went.</summary>
    /// <param name="confirm">The skill's full name, as the preview's <see cref="SkillDeletePreview.Confirm"/> gives it.</param>
    /// <remarks>Nothing changes unless the skill is found and confirmed; then the delete is the HTTP delete's.</remarks>
    public async Task<DeleteStep<SkillFind, SkillDeletePreview>> DeleteAsync(
        RegistryCaller caller, string? id, string? name, string? project, bool global, string? confirm, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<SkillDeleteService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Skill, IdOf(id), name: name).Caller(caller);
        try
        {
            var result = await DeleteSkillAsync(caller, id, name, project, global, confirm, cancellationToken);
            Record(activity, result);
            return result;
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    private async Task<DeleteStep<SkillFind, SkillDeletePreview>> DeleteSkillAsync(
        RegistryCaller caller, string? id, string? name, string? project, bool global, string? confirm, CancellationToken cancellationToken)
    {
        var preview = await PreviewAsync(caller, id, name, project, global, cancellationToken);
        if (preview.Preview is not { } goes)
            return preview;
        if (DeleteConfirmation.Problem(goes.Confirm, confirm) is { } problem)
            return DeleteStep<SkillFind, SkillDeletePreview>.Refused(preview.Find, DeleteRefusal.NotConfirmed, problem);

        var deleted = await _changes.DeleteAsync(caller, goes.ProjectId, goes.Name, cancellationToken);
        return deleted.Error is null ? preview : DeleteStep<SkillFind, SkillDeletePreview>.Refused(preview.Find, DeleteRefusal.NotFound, deleted.Message!);
    }

    // An id argument as the span's resource id; one that is not a GUID is refused by the lookup, and tagged as nothing.
    private static Guid? IdOf(string? id) => Guid.TryParse(id, out var parsed) ? parsed : null;

    // Tags the span with the item a preview or delete found, or why it stopped.
    private static void Record(Activity? activity, DeleteStep<SkillFind, SkillDeletePreview> step)
    {
        if (step.Preview is { } preview)
            activity.ResourceId(preview.Id).ResourceName(preview.Name).Project(preview.ProjectId).Outcome(ProtostarOutcome.Ok);
        else if (step.Refusal != DeleteRefusal.None)
            activity.Refused(step.Refusal);
        else
            activity.Refused(step.Find.Outcome);
    }
}

/// <summary>What deleting a skill removes and what stays: the delete preview the CLI's question and <c>delete_skill</c> share.</summary>
/// <param name="Name">The skill's name.</param>
/// <param name="ProjectId">Its project; <c>null</c> for a global skill.</param>
/// <param name="Project">That project's name.</param>
/// <param name="Confirm">What <c>confirm</c> must be to delete it: its name, after its project's name and a <c>/</c> for a project's skill.</param>
/// <param name="Versions">How many versions the registry holds, all of which go.</param>
/// <param name="CurrentVersion">The current version's number.</param>
/// <param name="Files">How many files the current version has.</param>
/// <param name="Bytes">The current version's size in bytes.</param>
/// <param name="Clusters">The clusters it is a member of, which it leaves.</param>
/// <param name="NameStaysReserved">Always true: a push of the name is refused afterwards, so no machine's copy brings it back.</param>
/// <param name="Goes">What the delete removes, in a sentence.</param>
/// <param name="Stays">What it leaves, in a sentence.</param>
/// <param name="Id">The skill's id (ADR 0009).</param>
public sealed record SkillDeletePreview(
    string Name, Guid? ProjectId, string? Project, string Confirm, int Versions, int CurrentVersion, int Files, long Bytes,
    IReadOnlyList<string> Clusters, bool NameStaysReserved, string Goes, string Stays, Guid Id)
{
    internal static SkillDeletePreview Of(SkillSummary skill, int versions, IReadOnlyList<string> clusters)
    {
        var project = skill.ProjectId is null ? null : skill.ProjectName ?? skill.ProjectId.ToString();
        var what = project is null ? $"The global skill {skill.Name}" : $"The skill {skill.Name} of project {project}";
        var leaves = clusters.Count == 0 ? "" : $" It leaves the {(clusters.Count == 1 ? "cluster" : "clusters")} {string.Join(", ", clusters)}.";
        return new(
            skill.Name, skill.ProjectId, skill.ProjectName, DeleteConfirmation.FullName(skill.Name, project), versions, skill.Version, skill.FileCount,
            skill.TotalBytes, clusters, true,
            $"{what} goes from the registry with {Count(versions, "version")} and every file in them; it cannot be undone.{leaves}",
            "Copies on machines are not deleted. The name stays reserved: a push from a copy of it is refused, so no machine uploads it again " +
            "unless it is pushed with --force on purpose.",
            skill.Id);
    }

    private static string Count(int n, string noun) => n == 1 ? $"its 1 {noun}" : $"all {n} of its {noun}s";
}
