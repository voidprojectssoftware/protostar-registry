using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Protostar.Registry.Api.Common;
using Protostar.Registry.Api.Identity;
using Protostar.Registry.Api.Infrastructure;
using Protostar.Registry.Api.Projects;
using Protostar.Registry.Api.Search;

namespace Protostar.Registry.Api.Skills;

/// <summary>
/// Application service for the read side of skills: listing a creator's skills and fetching one version's
/// files so a machine can install it.
/// </summary>
/// <remarks>
/// Reads change no state, so they bypass the aggregate and project straight from the store without
/// tracking. Every query is scoped to the caller as creator: a user only ever sees the skills they pushed.
/// A skill is addressed by its name and its project, where no project means the global skill.
/// </remarks>
public sealed class SkillQueryService
{
    private readonly RegistryDbContext _db;
    private readonly ProjectService _projects;

    public SkillQueryService(RegistryDbContext db, ProjectService projects)
    {
        _db = db;
        _projects = projects;
    }

    /// <summary>The skills <paramref name="caller"/> has pushed that <paramref name="filter"/> selects, with their current versions, ordered by name.</summary>
    public async Task<IReadOnlyList<SkillSummary>> ListAsync(RegistryCaller caller, SkillListFilter filter, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<SkillQueryService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Skill, filter.SkillId).Caller(caller).Project(filter.ProjectId);
        try
        {
            var creatorId = caller.UserId;
            var query = _db.Skills.AsNoTracking().Where(s => s.CreatorId == creatorId && s.CurrentVersion != null);
            query = filter switch
            {
                { SkillId: { } skillId } => query.Where(s => s.Id == skillId),
                { ProjectId: { } projectId } => query.Where(s => s.ProjectId == projectId),
                { IncludeProjects: true } => query,
                _ => query.Where(s => s.ProjectId == null),
            };

            var rows = await query
                .Select(s => new
                {
                    s.Id,
                    s.Name,
                    s.ProjectId,
                    ProjectName = _db.Projects.Where(p => p.Id == s.ProjectId).Select(p => p.Name).FirstOrDefault(),
                    s.CurrentVersion!.Description,
                    s.CurrentVersion.VersionNumber,
                    s.CurrentVersion.ContentHash,
                    s.CurrentVersion.CreatedAt,
                    s.CurrentVersion.PushedFromMachineId,
                    s.CurrentVersion.Provenance,
                    FirstVersion = _db.SkillVersions.Where(v => v.SkillId == s.Id).Min(v => v.VersionNumber),
                    FileCount = s.CurrentVersion.Files.Count,
                    TotalBytes = s.CurrentVersion.Files.Sum(f => f.Size),
                })
                .ToListAsync(cancellationToken);

            var skills = rows
                .Select(r => new SkillSummary(r.Name, r.Description, r.VersionNumber, r.ContentHash.Value, r.CreatedAt, r.FileCount, r.TotalBytes, r.ProjectId, r.ProjectName, r.FirstVersion, r.Id,
                    Provenance.OrMachine(r.Provenance, r.PushedFromMachineId)))
                .OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(s => s.ProjectName, StringComparer.OrdinalIgnoreCase)
                .ToList();
            activity.Items(skills.Count).Outcome(ProtostarOutcome.Ok);
            return skills;
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    /// <summary>The names <paramref name="caller"/> deleted or renamed away that <paramref name="filter"/> selects, ordered by name.</summary>
    /// <remarks>Listed with the skills so a client can tell a copy of a removed skill from a skill the registry never had, at no extra request.</remarks>
    public async Task<IReadOnlyList<SkillRemoval>> ListRemovedAsync(RegistryCaller caller, SkillListFilter filter, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<SkillQueryService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Skill).Caller(caller).Project(filter.ProjectId);
        try
        {
            var creatorId = caller.UserId;
            var query = _db.SkillTombstones.AsNoTracking().Where(t => t.CreatorId == creatorId);
            query = filter switch
            {
                { ProjectId: { } projectId } => query.Where(t => t.ProjectId == projectId),
                { IncludeProjects: true } => query,
                _ => query.Where(t => t.ProjectId == null),
            };

            var rows = await query.Select(t => new SkillRemoval(t.Name, t.ProjectId, t.LastVersion, t.RenamedTo, t.RemovedAt, t.Versions)).ToListAsync(cancellationToken);
            activity.Items(rows.Count).Outcome(ProtostarOutcome.Ok);
            return rows.OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    /// <summary>
    /// One version of the skill named <paramref name="name"/> with every file's bytes, or <c>null</c> when
    /// the caller has no such skill or the skill has no such version.
    /// </summary>
    /// <param name="caller">The caller; only their skills are visible.</param>
    /// <param name="projectId">The skill's project; <c>null</c> for the global skill of that name.</param>
    /// <param name="name">The skill's exact name, as <see cref="ListAsync"/> reports it.</param>
    /// <param name="version">The version number to fetch; <c>null</c> for the current version.</param>
    /// <param name="redacted">
    /// Read each file as UTF-8 text and pass it through <see cref="SecretRedactor"/>, as search and the agent read do, for
    /// an agent or person to read; each file's size and hash then describe the redacted bytes. A file that is not valid
    /// UTF-8 comes back with no content and <see cref="SkillFileData.Binary"/> set, because no marker can be put in it. A
    /// pull wants the stored bytes.
    /// </param>
    /// <param name="cancellationToken">Cancels the query.</param>
    public async Task<SkillVersionContent?> GetContentAsync(
        RegistryCaller caller, Guid? projectId, string name, int? version, bool redacted, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<SkillQueryService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Skill, name: name, version: version).Caller(caller).Project(projectId);
        try
        {
            var creatorId = caller.UserId;
            var skill = await _db.Skills
                .AsNoTracking()
                .Where(s => s.CreatorId == creatorId && s.ProjectId == projectId && s.Name == name)
                .Select(s => new { s.Id, s.Name, s.ProjectId, s.CurrentVersionId })
                .FirstOrDefaultAsync(cancellationToken);
            if (skill is null)
            {
                activity.Refused(SkillFindOutcome.NotFound);
                return null;
            }

            activity.ResourceId(skill.Id);
            var query = _db.SkillVersions.AsNoTracking().Include(v => v.Files).Where(v => v.SkillId == skill.Id);
            query = version is { } number
                ? query.Where(v => v.VersionNumber == number)
                : query.Where(v => v.Id == skill.CurrentVersionId);

            // At most one row matches (a version number is unique within a skill), so a single query with the
            // files joined in is enough: no split query, and no ordering is needed for FirstOrDefault.
            var found = await query.FirstOrDefaultAsync(cancellationToken);
            if (found is null)
            {
                activity.Refused(SkillFindOutcome.NotFound);
                return null;
            }

            var files = found.Files
                .OrderBy(f => f.RelativePath.Value, StringComparer.Ordinal)
                .Select(f => new SkillFileData(f.RelativePath.Value, f.Size, f.Sha256.Value, f.Content))
                .Select(f => redacted ? Redact(f) : f)
                .ToList();

            activity.ResourceVersion(found.VersionNumber).Items(files.Count).Bytes(files.Sum(f => f.Size)).Outcome(ProtostarOutcome.Ok);
            return new SkillVersionContent(skill.Name, skill.ProjectId, found.VersionNumber, found.Description, found.ContentHash.Value, found.CreatedAt, files, redacted, skill.Id,
                Provenance.OrMachine(found.Provenance, found.PushedFromMachineId));
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    /// <summary>
    /// The history of the caller's skill named <paramref name="name"/>, newest first, or of the skill deleted under that name;
    /// <c>null</c> when the caller has neither.
    /// </summary>
    /// <param name="caller">The caller; only their skills are visible.</param>
    /// <param name="projectId">The skill's project; <c>null</c> for the global skill of that name.</param>
    /// <param name="name">The skill's exact name, or the name it was deleted under.</param>
    /// <param name="cancellationToken">Cancels the query.</param>
    /// <remarks>What a history holds, and what it cannot, is <see cref="VersionHistory"/>'s to say.</remarks>
    public async Task<ItemHistory?> GetHistoryAsync(RegistryCaller caller, Guid? projectId, string name, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<SkillQueryService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Skill, name: name).Caller(caller).Project(projectId);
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
        var skillId = await _db.Skills.AsNoTracking()
            .Where(s => s.CreatorId == creatorId && s.ProjectId == projectId && s.Name == name)
            .Select(s => (Guid?)s.Id)
            .FirstOrDefaultAsync(cancellationToken);
        var tombstones = _db.SkillTombstones.AsNoTracking().Where(t => t.CreatorId == creatorId && t.ProjectId == projectId);

        if (skillId is { } id)
        {
            var versions = await _db.SkillVersions.AsNoTracking()
                .Where(v => v.SkillId == id)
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
            .Select(t => new { t.SkillId, t.Name, t.LastVersion, t.RemovedAt, t.Versions })
            .FirstOrDefaultAsync(cancellationToken);
        if (asked is null)
            return null;

        // The name asked for can be an old name of an item renamed and then deleted under a later one: the delete cleared the old
        // name's RenamedTo, so its tombstone reads like a delete, but it keeps the item's id. The item's history is the one deleted
        // under its last name, the latest tombstone with that id, which says what the old name became (registry#226). A name the
        // item was deleted under, or that has no id, is its own.
        var deleted = asked.SkillId is { } askedId
            ? await tombstones.Where(t => t.SkillId == askedId && t.RenamedTo == null && t.RemovedAt >= asked.RemovedAt)
                .OrderByDescending(t => t.RemovedAt)
                .Select(t => new { t.SkillId, t.Name, t.LastVersion, t.RemovedAt, t.Versions })
                .FirstAsync(cancellationToken)
            : asked;

        // The tombstones of its old names keep its id: those removed before the one it was deleted under.
        var oldNames = deleted.SkillId is { } deletedId
            ? await tombstones.Where(t => t.SkillId == deletedId && t.Name != deleted.Name && t.RemovedAt < deleted.RemovedAt)
                .Select(t => new RemovedName(t.Name, t.LastVersion, t.RemovedAt, t.StoredVersion))
                .ToListAsync(cancellationToken)
            : [];
        var kept = VersionHistory.OfDeleted(
            new RemovedName(deleted.Name, deleted.LastVersion, deleted.RemovedAt), deleted.Versions.Select(v => (v.Number, v.ContentHash)), oldNames);
        return new ItemHistory(deleted.SkillId, deleted.Name, projectId, Deleted: true, kept, new Dictionary<Guid, string>(), deleted.RemovedAt);
    }

    /// <summary>The caller's skill with id <paramref name="id"/>, described by its current version, and one version's files when asked for.</summary>
    /// <param name="caller">The caller; only their skills are found.</param>
    /// <param name="id">The skill's id (ADR 0009).</param>
    /// <param name="content">Also return the files of the current version, or of <paramref name="version"/>.</param>
    /// <param name="version">The version whose files to return; implies <paramref name="content"/>.</param>
    /// <param name="redacted">Read the files redacted, as <see cref="GetContentAsync"/> does.</param>
    /// <param name="cancellationToken">Cancels the query.</param>
    /// <returns>The skill, or <c>null</c> in <see cref="SkillById.Skill"/> with why in <see cref="SkillById.Missing"/>.</returns>
    public async Task<SkillById> GetByIdAsync(
        RegistryCaller caller, Guid id, bool content, int? version, bool redacted, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<SkillQueryService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Skill, id, version: version).Caller(caller);
        try
        {
            var skills = await ListAsync(caller, new SkillListFilter(SkillId: id), cancellationToken);
            if (skills.Count == 0)
            {
                activity.Refused(SkillFindOutcome.NotFound);
                return new SkillById(null, null, $"You have no skill with id {id}.");
            }

            var skill = skills[0];
            activity.Project(skill.ProjectId);
            if (!content && version is null)
            {
                activity.ResourceVersion(skill.Version).Outcome(ProtostarOutcome.Ok);
                return new SkillById(skill, null, null);
            }

            var files = await GetContentAsync(caller, skill.ProjectId, skill.Name, version, redacted, cancellationToken);
            if (files is null)
            {
                activity.Refused(SkillFindOutcome.NotFound);
                return new SkillById(null, null, $"Your skill '{skill.Name}' ({id}) has no version {version}.");
            }

            activity.ResourceVersion(files.Version).Outcome(ProtostarOutcome.Ok);
            return new SkillById(skill, files, null);
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    /// <summary>The caller's skills, of every project or of the one <paramref name="project"/> names (its name or id, or text in its name or origin).</summary>
    /// <returns>The skills, or the refusal of <paramref name="project"/> when it names none or several.</returns>
    public async Task<(IReadOnlyList<SkillSummary> Skills, ProjectFind? Refused)> ListAsync(
        RegistryCaller caller, string? project, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<SkillQueryService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Skill).Caller(caller);
        try
        {
            if (string.IsNullOrWhiteSpace(project))
            {
                var all = await ListAsync(caller, new SkillListFilter(IncludeProjects: true), cancellationToken);
                activity.Items(all.Count).Outcome(ProtostarOutcome.Ok);
                return (all, null);
            }

            var found = await _projects.FindAsync(caller, project, cancellationToken);
            if (found.Project is not { } match)
            {
                activity.Refused(found.Outcome);
                return ([], found);
            }

            activity.Project(match.ProjectId);
            var skills = await ListAsync(caller, new SkillListFilter(ProjectId: match.ProjectId), cancellationToken);
            activity.Items(skills.Count).Outcome(ProtostarOutcome.Ok);
            return (skills, null);
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    /// <summary>One of the caller's skills found by name as an agent asks for it, or why it was not found.</summary>
    /// <param name="caller">The caller; only their skills are found.</param>
    /// <param name="name">The skill's exact name.</param>
    /// <param name="project">The skill's project: its name or id, or text in its name or origin; <c>null</c> when the name alone says which skill.</param>
    /// <param name="global">Only the global skill of that name; not given with <paramref name="project"/>.</param>
    /// <param name="cancellationToken">Cancels the query.</param>
    /// <remarks>
    /// The registry never picks between scopes (ADR 0005): a name that is both a global and a project skill, or in several projects,
    /// comes back with the candidates. The rule <see cref="Agents.AgentQueryService.FindAsync"/> has for agents.
    /// </remarks>
    public Task<SkillFind> FindAsync(RegistryCaller caller, string? name, string? project, bool global, CancellationToken cancellationToken) =>
        FindAsync(caller, null, name, project, global, cancellationToken);

    /// <summary>One of the caller's skills found by its id, or by name as <see cref="FindAsync(RegistryCaller, string?, string?, bool, CancellationToken)"/> finds it.</summary>
    /// <param name="caller">The caller; only their skills are found.</param>
    /// <param name="id">The skill's id (ADR 0009); <c>null</c> to find it by name. Not given with a name, project or global.</param>
    /// <param name="name">The skill's exact name, when no id is given.</param>
    /// <param name="project">The skill's project: its name or id, or text in its name or origin.</param>
    /// <param name="global">Only the global skill of that name.</param>
    /// <param name="cancellationToken">Cancels the query.</param>
    public async Task<SkillFind> FindAsync(
        RegistryCaller caller, string? id, string? name, string? project, bool global, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<SkillQueryService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Skill, IdOf(id)).Caller(caller);
        try
        {
            return Record(activity, await FindSkillAsync(caller, id, name, project, global, cancellationToken));
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    private async Task<SkillFind> FindSkillAsync(
        RegistryCaller caller, string? id, string? name, string? project, bool global, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(id))
        {
            if (!string.IsNullOrWhiteSpace(name) || !string.IsNullOrWhiteSpace(project) || global)
                return SkillFind.Refused(SkillFindOutcome.Invalid, "Give id, or name (with project or global), not both: an id names one skill on its own.");
            if (!Guid.TryParse(id.Trim(), out var skillId))
                return SkillFind.Refused(SkillFindOutcome.Invalid, $"'{id}' is not a skill id: give the id list_skills shows.");
            var byId = await ListAsync(caller, new SkillListFilter(SkillId: skillId), cancellationToken);
            return byId.Count == 0
                ? SkillFind.Refused(SkillFindOutcome.NotFound, $"You have no skill with id {skillId}. Use list_skills to see them.")
                : new SkillFind(SkillFindOutcome.Found, null, byId[0], []);
        }

        if (string.IsNullOrWhiteSpace(name))
            return SkillFind.Refused(SkillFindOutcome.Invalid, "id or name is required: a skill's id or name from list_skills.");
        name = name.Trim();
        project = string.IsNullOrWhiteSpace(project) ? null : project.Trim();
        Guid? projectId = null;
        if (project is not null)
        {
            var found = await _projects.FindAsync(caller, project, cancellationToken);
            if (found.Project is not { } match)
                return SkillFind.NoProject(found);
            projectId = match.ProjectId;
        }

        var named = (await ListAsync(caller, new SkillListFilter(IncludeProjects: true), cancellationToken))
            .Where(s => string.Equals(s.Name, name, StringComparison.Ordinal)).ToList();
        var lookup = NameLookup.Decide(named, new NameScope(global, projectId), s => s.ProjectId);
        return lookup.Outcome switch
        {
            NameLookupOutcome.Found => new SkillFind(SkillFindOutcome.Found, null, lookup.Item, []),
            NameLookupOutcome.Ambiguous => new SkillFind(
                SkillFindOutcome.Ambiguous,
                $"More than one of your skills is named '{name}'. Ask again by one candidate's id, or with global: true for the global skill, or project set to a project skill's projectId.",
                null, lookup.Candidates),
            _ => new SkillFind(SkillFindOutcome.NotFound, NotFoundMessage(name, project, global, lookup.Candidates), null, lookup.Candidates),
        };
    }

    // Why a name found nothing in the scopes asked, naming the scopes it is in instead.
    private static string NotFoundMessage(string name, string? project, bool global, IReadOnlyList<SkillSummary> elsewhere)
    {
        var where = (global, project) switch
        {
            (true, null) => " among your global skills",
            (false, { } p) => $" in a project matching '{p}'",
            (true, { } p) => $" among your global skills or in a project matching '{p}'",
            _ => "",
        };
        var message = $"You have no skill named '{name}'{where}.";
        if (elsewhere.Count > 0)
            message += " It is " + string.Join(", ", elsewhere.Select(s => s.ProjectName is { } p ? $"a skill of project {p}" : "your global skill")) + ": see candidates.";
        return message + " Use list_skills to see them.";
    }

    // An id argument as the span's resource id; one that is not a GUID is refused by the lookup, and tagged as nothing.
    private static Guid? IdOf(string? id) => Guid.TryParse(id, out var parsed) ? parsed : null;

    /// <summary>The files a new skill named <paramref name="name"/> starts from (<see cref="NewItemTemplate"/>), or why the name cannot name a skill.</summary>
    /// <param name="caller">The caller.</param>
    /// <param name="name">The new skill's name; surrounding spaces are dropped.</param>
    /// <remarks>Reads nothing: a name in use or reserved is refused by the create itself, as a push of version 0 is.</remarks>
    public SkillTemplate Template(RegistryCaller caller, string? name)
    {
        using var activity = ProtostarTelemetry.StartService<SkillQueryService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Skill, name: name).Caller(caller);
        var trimmed = name?.Trim();
        if (string.IsNullOrEmpty(trimmed) || !Skill.IsValidName(trimmed))
        {
            activity.Refused(SkillFindOutcome.Invalid);
            return new SkillTemplate(null, null, "name is required, and must not contain '/' or '\\'.");
        }

        activity.Outcome(ProtostarOutcome.Ok);
        return new SkillTemplate(trimmed, [new SkillTextFile(SkillManifestPath, NewItemTemplate.Markdown(trimmed))], null);
    }

    // Tags the span with the skill found, or the refusal.
    private static SkillFind Record(Activity? activity, SkillFind find)
    {
        if (find.Skill is { } skill)
        {
            activity.ResourceId(skill.Id).ResourceName(skill.Name).ResourceVersion(skill.Version).Project(skill.ProjectId).Outcome(ProtostarOutcome.Ok);
            return find;
        }

        activity.Refused(find.Outcome);
        return find;
    }

    /// <summary>One version of one of the caller's skills, redacted, as an agent reads it: every file's path and size, and one file's text.</summary>
    /// <param name="path">The file whose text to return, relative to the skill's root; <c>SKILL.md</c> when <c>null</c> or blank.</param>
    /// <remarks>Finds the skill as <see cref="FindAsync"/> does.</remarks>
    public async Task<SkillRead> ReadAsync(
        RegistryCaller caller, string? id, string? name, string? project, bool global, int? version, string? path, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<SkillQueryService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Skill, IdOf(id), version: version).Caller(caller);
        try
        {
            var read = await ReadSkillAsync(caller, id, name, project, global, version, path, cancellationToken);
            if (read.Content is { } content)
                activity.ResourceId(content.Id).ResourceName(content.Name).ResourceVersion(content.Version).Project(content.ProjectId).Outcome(ProtostarOutcome.Ok);
            else
                activity.Refused(read.Find.Outcome);
            return read;
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    private async Task<SkillRead> ReadSkillAsync(
        RegistryCaller caller, string? id, string? name, string? project, bool global, int? version, string? path, CancellationToken cancellationToken)
    {
        if (version is < 1)
            return new SkillRead(SkillFind.Refused(SkillFindOutcome.Invalid, "version must be 1 or more."), null, null);
        var find = await FindAsync(caller, id, name, project, global, cancellationToken);
        if (find.Skill is not { } skill)
            return new SkillRead(find, null, null);

        var content = await GetContentAsync(caller, skill.ProjectId, skill.Name, version, redacted: true, cancellationToken);
        if (content is null)
            return new SkillRead(SkillFind.Refused(SkillFindOutcome.NotFound, $"Your skill '{skill.Name}' has no version {version}."), null, null);

        path = string.IsNullOrWhiteSpace(path) ? SkillManifestPath : path.Trim();
        var file = content.Files.FirstOrDefault(f => string.Equals(f.Path, path, StringComparison.Ordinal))
            ?? content.Files.FirstOrDefault(f => string.Equals(f.Path, path, StringComparison.OrdinalIgnoreCase));
        return file is null
            ? new SkillRead(
                SkillFind.Refused(SkillFindOutcome.NotFound, $"Version {content.Version} of '{skill.Name}' has no file {path}. Its files: {string.Join(", ", content.Files.Select(f => f.Path))}."),
                null, null)
            : new SkillRead(find, content, file);
    }

    /// <summary>The path of a skill's manifest, relative to its root.</summary>
    public const string SkillManifestPath = "SKILL.md";

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    // The file with known secrets replaced by markers, its size and hash those of what is returned; a file with none comes
    // back as it was, and one that is not text comes back empty.
    private static SkillFileData Redact(SkillFileData file)
    {
        string text;
        try
        {
            text = StrictUtf8.GetString(file.Content);
        }
        catch (DecoderFallbackException)
        {
            return file with { Content = [], Binary = true };
        }

        var redacted = SecretRedactor.Redact(text);
        if (ReferenceEquals(redacted, text))
            return file;
        var bytes = Encoding.UTF8.GetBytes(redacted);
        return file with { Content = bytes, Size = bytes.LongLength, Sha256 = Convert.ToHexString(SHA256.HashData(bytes)) };
    }
}

/// <summary>Which of a creator's skills to list.</summary>
/// <param name="IncludeProjects">List every project's skills as well as the global ones.</param>
/// <param name="ProjectId">List only this project's skills; wins over <paramref name="IncludeProjects"/>.</param>
/// <param name="SkillId">Only the skill with this id, whatever its project; wins over the others.</param>
/// <remarks>The default lists only global skills, which is all a client from before project skills understands.</remarks>
public sealed record SkillListFilter(bool IncludeProjects = false, Guid? ProjectId = null, Guid? SkillId = null);

/// <summary>One skill in a creator's list, described by its current version.</summary>
/// <param name="Name">The skill's name, unique per creator and project.</param>
/// <param name="Description">The current version's SKILL.md description; <c>null</c> when omitted.</param>
/// <param name="Version">The current version number.</param>
/// <param name="ContentHash">The current version's content hash (see <see cref="Sha256Hash.OfFiles"/>).</param>
/// <param name="UpdatedAt">When the current version was pushed.</param>
/// <param name="FileCount">How many files the current version holds.</param>
/// <param name="TotalBytes">The current version's total size in bytes.</param>
/// <param name="ProjectId">The skill's project; <c>null</c> for a global skill.</param>
/// <param name="ProjectName">That project's short name; <c>null</c> for a global skill.</param>
/// <param name="FirstVersion">
/// The skill's first version number: 1, or above it for a skill that reused a removed skill's name, whose versions are
/// numbered after the removed skill's (<see cref="SkillTombstone"/>).
/// </param>
/// <param name="Id">The skill's id (ADR 0009), which a rename or a move to another project keeps.</param>
/// <param name="Provenance">Where the current version came from (ADR 0012); <c>null</c> when nothing is known.</param>
public sealed record SkillSummary(
    string Name, string? Description, int Version, string ContentHash, DateTimeOffset UpdatedAt, int FileCount, long TotalBytes,
    Guid? ProjectId = null, string? ProjectName = null, int FirstVersion = 1, Guid Id = default, Provenance? Provenance = null);

/// <summary>A skill name the creator deleted or renamed away (a <see cref="SkillTombstone"/>).</summary>
/// <param name="Name">The removed name.</param>
/// <param name="ProjectId">Its project; <c>null</c> for a global skill.</param>
/// <param name="LastVersion">The skill's last version under this name.</param>
/// <param name="RenamedTo">The skill's name now, when it was renamed; <c>null</c> when it was deleted.</param>
/// <param name="RemovedAt">When the name was removed.</param>
/// <param name="Versions">Each version's content hash under this name (<see cref="SkillTombstone.Versions"/>).</param>
public sealed record SkillRemoval(
    string Name, Guid? ProjectId, int LastVersion, string? RenamedTo, DateTimeOffset RemovedAt, IReadOnlyList<RemovedSkillVersion> Versions);

/// <summary>One version of a skill with every file's bytes.</summary>
/// <param name="Name">The skill's name, exactly as stored.</param>
/// <param name="ProjectId">The skill's project; <c>null</c> for a global skill.</param>
/// <param name="Version">The version number returned.</param>
/// <param name="Description">That version's SKILL.md description; <c>null</c> when omitted.</param>
/// <param name="ContentHash">That version's content hash (see <see cref="Sha256Hash.OfFiles"/>).</param>
/// <param name="PushedAt">When that version was pushed.</param>
/// <param name="Files">Every file of the version, ordered by path (ordinal).</param>
/// <param name="Redacted">True when the files are the redacted read, so they may not hash to <paramref name="ContentHash"/>.</param>
/// <param name="Id">The skill's id (ADR 0009).</param>
/// <param name="Provenance">Where that version came from (ADR 0012); <c>null</c> when nothing is known.</param>
public sealed record SkillVersionContent(
    string Name, Guid? ProjectId, int Version, string? Description, string ContentHash, DateTimeOffset PushedAt, IReadOnlyList<SkillFileData> Files,
    bool Redacted = false, Guid Id = default, Provenance? Provenance = null);

/// <summary>One file of a fetched skill version.</summary>
/// <param name="Path">The path relative to the skill root, with <c>/</c> separators.</param>
/// <param name="Size">The file size in bytes.</param>
/// <param name="Sha256">The uppercase hex SHA-256 of <paramref name="Content"/>.</param>
/// <param name="Content">The file's bytes, verbatim, or the redacted text as UTF-8; empty for a <paramref name="Binary"/> file in a redacted read.</param>
/// <param name="Binary">True in a redacted read for a file that is not UTF-8 text, whose content is left out.</param>
public sealed record SkillFileData(string Path, long Size, string Sha256, byte[] Content, bool Binary = false);

/// <summary>What <see cref="SkillQueryService.GetByIdAsync"/> found.</summary>
/// <param name="Skill">The skill, described by its current version; <c>null</c> when not found.</param>
/// <param name="Content">The version's files, when they were asked for.</param>
/// <param name="Missing">Why nothing was found, in words.</param>
public sealed record SkillById(SkillSummary? Skill, SkillVersionContent? Content, string? Missing);

/// <summary>What <see cref="SkillQueryService.FindAsync"/> found.</summary>
public enum SkillFindOutcome
{
    Found,

    /// <summary>An argument was missing, malformed, or contradicted another.</summary>
    Invalid,

    /// <summary>The caller has no skill of that name (in that scope), or no such version or file.</summary>
    NotFound,

    /// <summary>The name is a skill in more than one scope; <see cref="SkillFind.Candidates"/> lists them.</summary>
    Ambiguous,

    /// <summary>The project argument names none of the caller's projects; <see cref="SkillFind.Project"/> holds the projects to choose from.</summary>
    UnknownProject,

    /// <summary>The project argument matches several projects and names none; <see cref="SkillFind.Project"/> holds them.</summary>
    AmbiguousProject,
}

/// <summary>One of the caller's skills found by name, or why it was not found.</summary>
/// <param name="Message">For a refusal, why, in words.</param>
/// <param name="Skill">The skill found, for <see cref="SkillFindOutcome.Found"/>.</param>
/// <param name="Candidates">
/// For <see cref="SkillFindOutcome.Ambiguous"/>, the skills of that name in the scopes asked; for <see cref="SkillFindOutcome.NotFound"/> by name,
/// the skills of that name in other scopes (<see cref="NameLookup"/>).
/// </param>
public sealed record SkillFind(SkillFindOutcome Outcome, string? Message, SkillSummary? Skill, IReadOnlyList<SkillSummary> Candidates)
{
    /// <summary>For <see cref="SkillFindOutcome.UnknownProject"/> and <see cref="SkillFindOutcome.AmbiguousProject"/>, the project argument's refusal.</summary>
    public ProjectFind? Project { get; init; }

    /// <summary>The refusal of a project argument that named no one project (<see cref="ProjectService.FindAsync"/>).</summary>
    public static SkillFind NoProject(ProjectFind project) => new(
        project.Outcome switch
        {
            ProjectFindOutcome.Ambiguous => SkillFindOutcome.AmbiguousProject,
            ProjectFindOutcome.Unknown => SkillFindOutcome.UnknownProject,
            _ => SkillFindOutcome.Invalid,
        },
        project.Message, null, []) { Project = project };

    /// <summary><see cref="Candidates"/> as a refusal lists them, over HTTP and MCP alike.</summary>
    public IEnumerable<NameCandidate> NameCandidates => Candidates.Select(s => new NameCandidate(s.Id, s.Name, s.ProjectId, s.ProjectName, s.Version));

    public static SkillFind Refused(SkillFindOutcome outcome, string message) => new(outcome, message, null, []);
}

/// <summary>A skill version read as an agent reads it: how it was found, its redacted files, and the one file asked for.</summary>
/// <param name="Find">How the skill was found; a refusal when <paramref name="Content"/> is <c>null</c>.</param>
/// <param name="Content">The version, its files redacted.</param>
/// <param name="File">The file asked for, from <paramref name="Content"/>.</param>
public sealed record SkillRead(SkillFind Find, SkillVersionContent? Content, SkillFileData? File);

/// <summary>What a new skill starts from (<see cref="SkillQueryService.Template"/>), or why the name was refused.</summary>
/// <param name="Name">The skill's name; <c>null</c> when refused.</param>
/// <param name="Files">Its files, SKILL.md alone; <c>null</c> when refused.</param>
/// <param name="Problem">Why the name cannot name a skill; <c>null</c> when it can.</param>
public sealed record SkillTemplate(string? Name, IReadOnlyList<SkillTextFile>? Files, string? Problem);
