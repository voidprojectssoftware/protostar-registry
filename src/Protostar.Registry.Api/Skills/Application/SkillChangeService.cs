using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Protostar.Registry.Api.Common;
using Protostar.Registry.Api.Identity;
using Protostar.Registry.Api.Infrastructure;

namespace Protostar.Registry.Api.Skills;

/// <summary>Application service for renaming and deleting a skill in the registry (registry#44).</summary>
/// <remarks>
/// A skill is addressed like the reads address it: the caller's skill of that exact name in that project, where no
/// project means the global skill. Another user's skill is never found, so it answers as missing rather than
/// forbidden; <see cref="Skill.Rename"/> and <see cref="Skill.EnsureCanDelete"/> still check the creator rule.
/// <para>
/// Both leave a <see cref="SkillTombstone"/> for the name that went away, so another machine's copy of it is not pushed
/// back (registry#58). The tombstones keep two rules: one exists only while its name has no live skill, so a rename
/// into a tombstoned name drops it; and a rename tombstone names the skill's current name, so a later rename moves
/// it along and a delete turns it into a delete.
/// </para>
/// </remarks>
public sealed class SkillChangeService
{
    private readonly RegistryDbContext _db;
    private readonly IDomainEventDispatcher _dispatcher;

    public SkillChangeService(RegistryDbContext db, IDomainEventDispatcher dispatcher)
    {
        _db = db;
        _dispatcher = dispatcher;
    }

    /// <summary>Renames the caller's skill <paramref name="name"/> to <paramref name="newName"/>, keeping its version history.</summary>
    /// <param name="caller">The caller.</param>
    /// <param name="projectId">The skill's project; <c>null</c> for the global skill.</param>
    /// <param name="name">The skill's current name.</param>
    /// <param name="newName">The name it takes.</param>
    /// <param name="cancellationToken">Cancels the rename.</param>
    /// <param name="rewriteName">
    /// Also store the current version with its SKILL.md <c>name:</c> set to the new name, as the next version, in the same transaction
    /// (capability <c>rename-rewrites-name</c>, registry#181). A client that does not ask gets the rename alone, as before.
    /// </param>
    /// <param name="machineId">
    /// The machine the rename comes from, kept on the version a rewritten name stores, as a push keeps its <c>machineId</c>; the
    /// caller's own machine, when its credential names one, wins (registry#215).
    /// </param>
    public async Task<SkillChangeResult> RenameAsync(
        RegistryCaller caller, Guid? projectId, string name, string newName, CancellationToken cancellationToken, bool rewriteName = false,
        Guid? machineId = null)
    {
        using var activity = ProtostarTelemetry.StartService<SkillChangeService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Skill, name: name).Caller(caller).Project(projectId);
        try
        {
            var result = await RenameSkillAsync(caller, projectId, name, newName, rewriteName, caller.MachineId ?? machineId, cancellationToken);
            Record(activity, result);
            return result;
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    private async Task<SkillChangeResult> RenameSkillAsync(
        RegistryCaller caller, Guid? projectId, string name, string newName, bool rewriteName, Guid? pushedFrom, CancellationToken cancellationToken)
    {
        var creatorId = caller.UserId;
        var skill = rewriteName
            ? await _db.Skills.Include(s => s.CurrentVersion!).ThenInclude(v => v.Files)
                .FirstOrDefaultAsync(s => s.CreatorId == creatorId && s.ProjectId == projectId && s.Name == name, cancellationToken)
            : await FindAsync(creatorId, projectId, name, cancellationToken);
        if (skill is null)
            return SkillChangeResult.Fail(SkillChangeError.NotFound, Missing(projectId, name));
        var renamed = SkillChangeResult.Ok(newName, skill);

        var namesInScope = await _db.Skills.AsNoTracking()
            .Where(s => s.CreatorId == creatorId && s.ProjectId == projectId)
            .Select(s => s.Name)
            .ToListAsync(cancellationToken);
        bool changedName;
        try
        {
            changedName = skill.Rename(creatorId, newName, namesInScope);
        }
        catch (ArgumentException)
        {
            return SkillChangeResult.Fail(SkillChangeError.InvalidName, $"'{newName}' cannot name a skill: it must not be blank or contain '/' or '\\'.");
        }
        catch (SkillNameTakenException ex)
        {
            return SkillChangeResult.Fail(SkillChangeError.NameTaken, ex.Message);
        }

        if (!rewriteName && !changedName)
            return SkillChangeResult.Ok(name, skill);

        // registry#181: the next version's SKILL.md says the name the skill has now, saved with the rename in one transaction.
        SkillVersionPushOutcome? named = null;
        if (rewriteName)
        {
            var provenance = await PushProvenance.CaptureAsync(_db, caller, pushedFrom, cancellationToken);
            try
            {
                named = skill.NameManifest(creatorId, DateTimeOffset.UtcNow, pushedFrom, provenance);
            }
            catch (SkillSizeExceededException ex)
            {
                return SkillChangeResult.Fail(SkillChangeError.TooLarge, ex.Message);
            }

            if (named is { IsUnchanged: false })
                _db.Add(named.Version);
        }

        if (changedName)
        {
            var tombstones = await TombstonesAsync(creatorId, projectId, cancellationToken);
            _db.SkillTombstones.RemoveRange(Tombstones.Renamed(tombstones, name, newName));
            var versions = await VersionsAsync(skill, cancellationToken);
            _db.SkillTombstones.Add(SkillTombstone.Renamed(
                skill, name, LastVersion(versions), DateTimeOffset.UtcNow, versions, named is { IsUnchanged: false } ? named.Version.VersionNumber : null));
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
            // A push landed between the check and the save: of a skill with the new name, which the name index refused, or (with the
            // name rewritten) of this skill's next version, which the version index refused. Nothing was saved either way.
            _db.ChangeTracker.Clear();
            if (!rewriteName || await _db.Skills.AnyAsync(s => s.CreatorId == creatorId && s.ProjectId == projectId && s.Name == newName && s.Id != skill.Id, cancellationToken))
                return SkillChangeResult.Fail(SkillChangeError.NameTaken, new SkillNameTakenException(newName).Message);
            return SkillChangeResult.Fail(SkillChangeError.Raced, $"Another push of '{name}' landed during the rename, so nothing changed. Rename it again.");
        }

        var result = changedName ? renamed : SkillChangeResult.Ok(name, skill);
        return rewriteName
            ? result with { Version = skill.CurrentVersion?.VersionNumber, NameRewritten = named is { IsUnchanged: false } }
            : result;
    }

    /// <summary>Renames the caller's skill with id <paramref name="id"/> to <paramref name="newName"/>, as <see cref="RenameAsync"/> does.</summary>
    /// <param name="caller">The caller.</param>
    /// <param name="id">The skill's id (ADR 0009); or, for the route this shares its path with, a skill's name.</param>
    /// <param name="projectId">For a name only: the skill's project. An id names its skill on its own, so this is <c>null</c> with one.</param>
    /// <param name="newName">The name it takes.</param>
    /// <param name="cancellationToken">Cancels the rename.</param>
    /// <remarks>
    /// <c>/v1/skills/{id}/rename</c> and <c>/v1/skills/{name}/rename</c> are one path to the router, which sends a value shaped like an id
    /// here. A skill named like an id keeps working by its name, as it did before ids: a value that is not one of the caller's skill ids
    /// is taken as a name.
    /// </remarks>
    /// <param name="machineId">As for <see cref="RenameAsync"/>.</param>
    public async Task<SkillChangeResult> RenameByIdAsync(
        RegistryCaller caller, string id, Guid? projectId, string newName, CancellationToken cancellationToken, bool rewriteName = false,
        Guid? machineId = null)
    {
        using var activity = ProtostarTelemetry.StartService<SkillChangeService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Skill, IdOf(id)).Caller(caller).Project(projectId);
        try
        {
            var result = await LocateAsync(caller.UserId, id, projectId, cancellationToken) is { } skill
                ? await RenameAsync(caller, skill.ProjectId, skill.Name, newName, cancellationToken, rewriteName, machineId)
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

    /// <summary>Deletes the caller's skill with id <paramref name="id"/>, as <see cref="DeleteAsync"/> does.</summary>
    /// <param name="caller">The caller.</param>
    /// <param name="id">The skill's id (ADR 0009); or, for the route this shares its path with, a skill's name.</param>
    /// <param name="projectId">For a name only: the skill's project.</param>
    /// <param name="cancellationToken">Cancels the delete.</param>
    /// <remarks>As <see cref="RenameByIdAsync"/>: a value that is not one of the caller's skill ids is taken as a name.</remarks>
    public async Task<SkillChangeResult> DeleteByIdAsync(RegistryCaller caller, string id, Guid? projectId, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<SkillChangeService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Skill, IdOf(id)).Caller(caller).Project(projectId);
        try
        {
            var result = await LocateAsync(caller.UserId, id, projectId, cancellationToken) is { } skill
                ? await DeleteAsync(caller, skill.ProjectId, skill.Name, cancellationToken)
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

    // The scope and name of the caller's skill with this id; null for a value that is not one, or that comes with a project, which only a
    // name does.
    private async Task<(Guid? ProjectId, string Name)?> LocateAsync(Guid creatorId, string id, Guid? projectId, CancellationToken cancellationToken)
    {
        if (projectId is not null || !Guid.TryParse(id, out var skillId))
            return null;
        var found = await _db.Skills.AsNoTracking()
            .Where(s => s.CreatorId == creatorId && s.Id == skillId)
            .Select(s => new { s.ProjectId, s.Name })
            .FirstOrDefaultAsync(cancellationToken);
        return found is null ? null : (found.ProjectId, found.Name);
    }

    /// <summary>Deletes the caller's skill <paramref name="name"/> with every version and file it holds.</summary>
    /// <param name="caller">The caller.</param>
    /// <param name="projectId">The skill's project; <c>null</c> for the global skill.</param>
    /// <param name="name">The skill's name.</param>
    /// <param name="cancellationToken">Cancels the delete.</param>
    /// <remarks>The versions and files are not loaded: the database cascades them from the skill row in the same statement.</remarks>
    public async Task<SkillChangeResult> DeleteAsync(RegistryCaller caller, Guid? projectId, string name, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<SkillChangeService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Skill, name: name).Caller(caller).Project(projectId);
        try
        {
            var result = await DeleteSkillAsync(caller, projectId, name, cancellationToken);
            Record(activity, result);
            return result;
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    private async Task<SkillChangeResult> DeleteSkillAsync(RegistryCaller caller, Guid? projectId, string name, CancellationToken cancellationToken)
    {
        var creatorId = caller.UserId;
        var skill = await FindAsync(creatorId, projectId, name, cancellationToken);
        if (skill is null)
            return SkillChangeResult.Fail(SkillChangeError.NotFound, Missing(projectId, name));

        skill.EnsureCanDelete(creatorId);
        Tombstones.Deleted(await TombstonesAsync(creatorId, projectId, cancellationToken), name);
        var versions = await VersionsAsync(skill, cancellationToken);
        _db.SkillTombstones.Add(SkillTombstone.Deleted(skill, LastVersion(versions), DateTimeOffset.UtcNow, versions));
        _db.Skills.Remove(skill);

        try
        {
            await _db.SaveChangesRacingAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (ex is DbUpdateConcurrencyException || ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            // Another delete of the same skill removed it (or saved its tombstone) first; the skill is gone either way.
            return SkillChangeResult.Fail(SkillChangeError.NotFound, Missing(projectId, name));
        }

        return SkillChangeResult.Ok(name, skill);
    }

    // Tags the span with how a rename or delete ended; a rename's new name is the skill's name now.
    private static void Record(Activity? activity, SkillChangeResult result)
    {
        if (result.Error is { } error)
            activity.Refused(error);
        else
            activity.Outcome(ProtostarOutcome.Ok);
    }

    private Task<Skill?> FindAsync(Guid creatorId, Guid? projectId, string name, CancellationToken cancellationToken) =>
        _db.Skills.FirstOrDefaultAsync(s => s.CreatorId == creatorId && s.ProjectId == projectId && s.Name == name, cancellationToken);

    // Read rather than loaded with the skill: a tracked version would make EF order the skill's delete around the
    // skill's pointer to it. Only the numbers and hashes, which the tombstone keeps.
    private async Task<List<RemovedSkillVersion>> VersionsAsync(Skill skill, CancellationToken cancellationToken)
    {
        var rows = await _db.SkillVersions.AsNoTracking().Where(v => v.SkillId == skill.Id)
            .Select(v => new { v.VersionNumber, v.ContentHash })
            .ToListAsync(cancellationToken);
        return rows.Select(v => new RemovedSkillVersion(v.VersionNumber, v.ContentHash.Value)).OrderBy(v => v.Number).ToList();
    }

    // A skill always has a version once pushed; 0 is a skill row whose first push never saved.
    private static int LastVersion(IReadOnlyList<RemovedSkillVersion> versions) => versions.Count == 0 ? 0 : versions[^1].Number;

    private Task<List<SkillTombstone>> TombstonesAsync(Guid creatorId, Guid? projectId, CancellationToken cancellationToken) =>
        _db.SkillTombstones.Where(t => t.CreatorId == creatorId && t.ProjectId == projectId).ToListAsync(cancellationToken);

    private static string Missing(Guid? projectId, string name) =>
        projectId is { } p ? $"You have no skill '{name}' in project {p}." : $"You have no global skill '{name}'.";
}

/// <summary>Why a rename or delete failed, so the endpoint can map it to a status code.</summary>
public enum SkillChangeError
{
    /// <summary>The caller has no skill of that name in that scope.</summary>
    NotFound,

    /// <summary>The new name fails <see cref="Skill.IsValidName"/>.</summary>
    InvalidName,

    /// <summary>Another skill in the same scope already has the new name.</summary>
    NameTaken,

    /// <summary>With the name rewritten, the new SKILL.md takes the skill over its size limit; nothing changed.</summary>
    TooLarge,

    /// <summary>With the name rewritten, a push of the skill landed during the rename; nothing changed.</summary>
    Raced,
}

/// <summary>The outcome of a rename or delete: the skill's name afterwards, or why nothing changed.</summary>
/// <remarks>On success <see cref="Id"/>, <see cref="OldName"/> and <see cref="ProjectId"/> say which skill it was, however it was named.</remarks>
public sealed record SkillChangeResult(string? Name, SkillChangeError? Error, string? Message)
{
    /// <summary>The skill's id (ADR 0009), which a rename keeps.</summary>
    public Guid? Id { get; init; }

    /// <summary>The skill's name before the change.</summary>
    public string? OldName { get; init; }

    /// <summary>The skill's project; <c>null</c> for a global skill.</summary>
    public Guid? ProjectId { get; init; }

    /// <summary>With the name rewritten (registry#181), the skill's current version after the rename; otherwise <c>null</c>.</summary>
    public int? Version { get; init; }

    /// <summary>With the name rewritten, whether the rename stored a new version to do it; otherwise <c>null</c>.</summary>
    public bool? NameRewritten { get; init; }

    public static SkillChangeResult Ok(string name, Skill skill) => new(name, null, null) { Id = skill.Id, OldName = skill.Name, ProjectId = skill.ProjectId };

    public static SkillChangeResult Fail(SkillChangeError error, string message) => new(null, error, message);
}
