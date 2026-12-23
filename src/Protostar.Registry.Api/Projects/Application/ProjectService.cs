using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Protostar.Registry.Api.Agents;
using Protostar.Registry.Api.Common;
using Protostar.Registry.Api.Identity;
using Protostar.Registry.Api.Infrastructure;
using Protostar.Registry.Api.Memory;
using Protostar.Registry.Api.Skills;

namespace Protostar.Registry.Api.Projects;

/// <summary>Application service that resolves a directory's identity to one of the owner's projects.</summary>
/// <remarks>
/// Loads the keys that could match, lets <see cref="ProjectMatcher"/> decide, and attaches the keys the
/// matched or new project should carry. Showing, linking and unlinking go through the same match, so "which
/// project is this folder in" can never disagree with where its sessions are filed. Every operation is scoped
/// to <c>ownerId</c>: projects are per owner.
/// </remarks>
public sealed class ProjectService
{
    private readonly RegistryDbContext _db;
    private readonly IFolderFilings _filings;
    private readonly IDomainEventDispatcher _events;
    private readonly IFolderMemory _memory;

    public ProjectService(RegistryDbContext db, IFolderFilings filings, IDomainEventDispatcher events, IFolderMemory memory)
    {
        _db = db;
        _filings = filings;
        _events = events;
        _memory = memory;
    }

    /// <summary>Finds or creates the project for <paramref name="identity"/>, and attaches the keys it should carry.</summary>
    /// <param name="ownerId">The caller.</param>
    /// <param name="identity">The directory's identity.</param>
    /// <param name="cancellationToken">Cancels the lookups and the save.</param>
    /// <remarks>
    /// The project and its keys are saved before this returns, without dispatching the events they raised; the
    /// caller's <c>SaveChangesAndDispatchAsync</c> dispatches them with its own changes. Two clients resolving
    /// the same new repo at once collide on the unique key index; the loser clears the change tracker, looks
    /// again and finds the winner's project. Two new projects given the same default name collide on the name index the same
    /// way, and the loser's next attempt picks the next free name. So call this before tracking changes of your own.
    /// </remarks>
    public async Task<ProjectResolution> ResolveAsync(
        Guid ownerId, ProjectIdentity identity, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<ProjectService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Project).Owner(ownerId);
        try
        {
            var (resolution, created) = await ResolveCoreAsync(ownerId, identity, cancellationToken);
            activity.ResourceId(resolution.ProjectId).Outcome(created ? ProtostarOutcome.Created : ProtostarOutcome.Ok);
            return resolution;
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    // The resolution, and whether it made a new project.
    private async Task<(ProjectResolution Resolution, bool Created)> ResolveCoreAsync(
        Guid ownerId, ProjectIdentity identity, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            var match = await MatchAsync(ownerId, identity, cancellationToken);

            var now = DateTimeOffset.UtcNow;
            var project = match.ProjectId is { } id
                ? await LoadAsync(id, cancellationToken)
                : _db.Projects.Add(Project.Create(ownerId, await FreeNameAsync(ownerId, identity.DefaultName, cancellationToken), identity.Name, now)).Entity;

            if (ProjectMatcher.Renames(identity, match.RecognisedBy))
                project.SeeOrigin(identity.Name, now);

            await AttachKeysAsync(ownerId, project, identity, match.RecognisedBy, now, cancellationToken);

            try
            {
                // The last attempt's violation is not handled, so only the earlier ones are saved as racing.
                if (attempt < 3)
                    await _db.SaveChangesRacingAsync(cancellationToken);
                else
                    await _db.SaveChangesAsync(cancellationToken);
                return (new ProjectResolution(project.Id, project.Name, match.RecognisedBy), match.ProjectId is null);
            }
            catch (DbUpdateException ex) when (attempt < 3 && ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
            {
                // Another request attached one of these keys first. Forget this attempt and resolve again.
                _db.ChangeTracker.Clear();
            }
        }
    }

    /// <summary>Deletes the projects among <paramref name="replacements"/> that only ever stood for a folder (<see cref="Project.StandsOnlyForFolders"/>).</summary>
    /// <param name="ownerId">The caller.</param>
    /// <param name="replacements">Each project to forget, with the one project its sessions moved to, or null when there is not one.</param>
    /// <param name="cancellationToken">Cancels the lookup, the dispatch and the save.</param>
    /// <remarks>
    /// The caller checks no transcript is filed under them. A project that has skills, agents or memory is kept: they are
    /// keyed by it, and deleting it would either fail on the foreign key or orphan their history. A project with a
    /// replacement raises <see cref="ProjectReplaced"/>, dispatched before the delete, so what refers to it moves across
    /// first: a crash between the two leaves an empty stand-in, never a lost reference.
    /// <para>
    /// A replacement created after the project it replaces, and still named by the registry's default for its origin, takes
    /// that project's name once it is gone (ADR 0010): a shallow clone's project was the one the person knew, and the full
    /// clone's, made later from the same remote, only got the name with <c>-2</c> because the shallow one still held it. A
    /// replacement that is older, or that a person renamed, keeps its own name.
    /// </para>
    /// </remarks>
    public async Task ForgetFolderProjectsAsync(Guid ownerId, IReadOnlyDictionary<Guid, Guid?> replacements, CancellationToken cancellationToken)
    {
        if (replacements.Count == 0)
            return;
        var projectIds = replacements.Keys.ToList();
        var projects = (await _db.Projects.Include(p => p.Keys)
            .Where(p => p.OwnerId == ownerId && projectIds.Contains(p.Id))
            .Where(p => !_db.Skills.Any(s => s.ProjectId == p.Id))
            .Where(p => !_db.Agents.Any(a => a.ProjectId == p.Id))
            .Where(p => !_db.MemoryFiles.Any(m => m.ProjectId == p.Id))
            .ToListAsync(cancellationToken))
            .Where(p => p.StandsOnlyForFolders)
            .ToList();

        foreach (var project in projects)
        {
            if (replacements[project.Id] is { } replacement && replacement != project.Id)
                project.ReplaceWith(replacement);
        }

        // Only these events, not whatever else this context is tracking: the delete is what they announce.
        var replaced = projects.SelectMany(p => p.DomainEvents).ToList();
        projects.ForEach(p => p.ClearDomainEvents());
        if (replaced.Count > 0)
            await _events.DispatchAsync(replaced, cancellationToken);

        _db.Projects.RemoveRange(projects);
        await _db.SaveChangesAsync(cancellationToken);

        // After the delete, in a save of its own: the name is still the stand-in's until its row is gone.
        var inheriting = projects.Where(p => replacements[p.Id] is { } r && r != p.Id).GroupBy(p => replacements[p.Id]!.Value)
            .Select(g => (ReplacementId: g.Key, From: g.OrderBy(p => p.CreatedAt).ThenBy(p => p.Id).First())).ToList();
        foreach (var (replacementId, from) in inheriting)
        {
            var replacement = await _db.Projects.SingleOrDefaultAsync(p => p.Id == replacementId && p.OwnerId == ownerId, cancellationToken);
            if (replacement is null || replacement.CreatedAt <= from.CreatedAt || !ProjectName.DefaultFor(replacement.Origin).IsOrNumbers(replacement.Name) ||
                !replacement.Rename(ProjectName.FromTrusted(from.Name), DateTimeOffset.UtcNow))
                continue;
            try
            {
                await _db.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException ex) when (IsNameTaken(ex))
            {
                // A new project took the freed name first; the replacement keeps the one it had.
                await _db.Entry(replacement).ReloadAsync(cancellationToken);
            }
        }
    }

    /// <summary>The project the folder <paramref name="request"/> describes belongs to, or why the description cannot be read.</summary>
    /// <remarks>As <see cref="ShowAsync(Guid, ProjectIdentity, CancellationToken)"/>: nothing is created or attached.</remarks>
    public async Task<(ProjectView? View, string? Problem)> ShowAsync(RegistryCaller caller, ProjectFolderRequest request, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<ProjectService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Project).Caller(caller).Machine(request.MachineId);
        try
        {
            if (FolderProblem(request.MachineId, request.Facts) is { } problem)
            {
                activity.Refused(ProjectLinkFailure.Invalid);
                return (null, problem);
            }

            var view = await ShowAsync(caller.UserId, ProjectIdentity.From(request.MachineId, request.Facts), cancellationToken);
            activity.ResourceId(view.ProjectId).Outcome(ProtostarOutcome.Ok);
            return (view, null);
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    /// <summary>Links the folder <paramref name="request"/> describes to the project it names, by id or exact name.</summary>
    /// <remarks>See <see cref="LinkAsync(Guid, ProjectIdentity, string, CancellationToken)"/>.</remarks>
    public async Task<ProjectLinkResult> LinkAsync(RegistryCaller caller, LinkFolderRequest request, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<ProjectService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Project).Caller(caller).Machine(request.MachineId);
        try
        {
            if (FolderProblem(request.MachineId, request.Facts) is { } problem)
                return Record(activity, ProjectLinkResult.Fail(ProjectLinkFailure.Invalid, problem));
            if (string.IsNullOrWhiteSpace(request.Project))
                return Record(activity, ProjectLinkResult.Fail(ProjectLinkFailure.Invalid, "Name the project to link to, by id or name."));

            return Record(activity, await LinkAsync(caller.UserId, ProjectIdentity.From(request.MachineId, request.Facts), request.Project.Trim(), cancellationToken));
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    /// <summary>Unlinks the folder <paramref name="request"/> describes.</summary>
    /// <remarks>See <see cref="UnlinkAsync(Guid, ProjectIdentity, CancellationToken)"/>.</remarks>
    public async Task<ProjectLinkResult> UnlinkAsync(RegistryCaller caller, ProjectFolderRequest request, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<ProjectService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Project).Caller(caller).Machine(request.MachineId);
        try
        {
            return Record(activity, FolderProblem(request.MachineId, request.Facts) is { } problem
                ? ProjectLinkResult.Fail(ProjectLinkFailure.Invalid, problem)
                : await UnlinkAsync(caller.UserId, ProjectIdentity.From(request.MachineId, request.Facts), cancellationToken));
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    // Tags the span with the project a link or unlink left the folder in, and how it ended. A project's name is not
    // recorded: it can be a local remote's path.
    private static ProjectLinkResult Record(Activity? activity, ProjectLinkResult result)
    {
        if (result.Failure is { } failure)
            activity.Refused(failure);
        else
            activity.ResourceId(result.View?.ProjectId).Items(result.MovedSkills.Count + result.MovedAgents.Count)
                .Outcome(result.Outcome == ProjectLinkOutcome.NothingToUnlink ? ProtostarOutcome.Unchanged : ProtostarOutcome.Ok);
        return result;
    }

    // A body that leaves out a part binds it as null or empty; say which part, rather than fail on it further in.
    private static string? FolderProblem(Guid machineId, ProjectFacts? facts) =>
        facts is null ? "facts is required: what the client found out about the folder."
        : machineId == Guid.Empty ? "machineId is required: the id of the machine the folder is on."
        : facts.Problem("facts");

    /// <summary>The caller's project <paramref name="project"/> names, by its id, its name, or text in its name or origin, as an agent names one.</summary>
    /// <remarks>
    /// <see cref="ProjectReference"/>'s rule over every project of the caller (ADR 0007, ADR 0010, registry#133): an id matches
    /// exactly, then a project's whole name ignoring case. Anything else is text in the name or the origin, ignoring case, and
    /// when it matches several projects one whose whole origin it is wins. Otherwise the matches come back to choose from.
    /// <c>.</c> is refused: it means the folder the CLI runs in, which the registry cannot see.
    /// </remarks>
    public async Task<ProjectFind> FindAsync(RegistryCaller caller, string? project, CancellationToken cancellationToken)
    {
        if (ProjectReference.Problem(project) is { } problem)
            return new ProjectFind(ProjectFindOutcome.Invalid, null, problem, []);

        var match = ProjectReference.Resolve(project, await CandidatesAsync(caller.UserId, withMemory: false, cancellationToken));
        var typed = project!.Trim();
        return match.Outcome switch
        {
            ProjectReferenceOutcome.Found => new ProjectFind(ProjectFindOutcome.Found, new ProjectChoice(match.Project!.Id, match.Project.Name, match.Project.Origin), null, []),
            ProjectReferenceOutcome.Ambiguous => new ProjectFind(ProjectFindOutcome.Ambiguous, null, $"'{typed}' matches more than one of your projects. Give its name.",
                [.. match.Candidates.Select(p => new ProjectChoice(p.Id, p.Name, p.Origin))]),
            _ => new ProjectFind(ProjectFindOutcome.Unknown, null, $"None of your projects matches '{typed}'.",
                [.. match.Candidates.Select(p => new ProjectChoice(p.Id, p.Name, p.Origin))]),
        };
    }

    /// <summary>The project a typed argument names by <see cref="ProjectReference"/>'s rule, as <c>GET /v1/projects/{project}</c> describes it, or the candidates.</summary>
    /// <param name="caller">The signed-in user whose projects are considered.</param>
    /// <param name="project">The argument as a person or agent typed it.</param>
    /// <param name="withMemory">Consider only projects with memory, as a memory read does.</param>
    /// <param name="cancellationToken">Cancels the queries.</param>
    /// <remarks>Lets a client resolve <c>--project</c> text once, by the registry's rule, and send the id (registry#133).</remarks>
    public async Task<ProjectLookup> LookupAsync(RegistryCaller caller, string? project, bool withMemory, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<ProjectService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Project).Caller(caller);
        try
        {
            var match = ProjectReference.Resolve(project, await CandidatesAsync(caller.UserId, withMemory, cancellationToken));
            if (match.Outcome != ProjectReferenceOutcome.Found)
            {
                activity.Refused(match.Outcome);
                return new ProjectLookup(null, match);
            }

            var found = await _db.Projects.AsNoTracking().Include(p => p.Keys).SingleAsync(p => p.Id == match.Project!.Id, cancellationToken);
            var folders = (await _filings.FoldersAsync(caller.UserId, cancellationToken)).Where(f => f.ProjectId == found.Id);
            activity.ResourceId(found.Id).Outcome(ProtostarOutcome.Ok);
            return new ProjectLookup(Listing(found, folders), match);
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    // The caller's projects a typed argument is matched against: every one, or those with memory.
    private async Task<List<ProjectCandidate>> CandidatesAsync(Guid ownerId, bool withMemory, CancellationToken cancellationToken)
    {
        var owned = _db.Projects.AsNoTracking().Where(p => p.OwnerId == ownerId);
        if (withMemory)
            owned = owned.Where(p => _db.MemoryFiles.Any(f => f.OwnerId == ownerId && f.ProjectId == p.Id));
        return await owned.Select(p => new ProjectCandidate(p.Id, p.Name, p.Origin)).ToListAsync(cancellationToken);
    }

    /// <summary>The caller's projects by name, each with the folders on each machine its sessions came from.</summary>
    /// <remarks>A folder is marked linked when the user linked it to the project, rather than the registry recognising it.</remarks>
    public async Task<IReadOnlyList<ProjectListing>> ListAsync(RegistryCaller caller, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<ProjectService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Project).Caller(caller);
        try
        {
            var ownerId = caller.UserId;
            var projects = await _db.Projects.AsNoTracking().Include(p => p.Keys).Where(p => p.OwnerId == ownerId).ToListAsync(cancellationToken);
            var folders = (await _filings.FoldersAsync(ownerId, cancellationToken)).ToLookup(f => f.ProjectId);
            activity.Items(projects.Count).Outcome(ProtostarOutcome.Ok);
            return projects.OrderBy(p => p.Name, StringComparer.Ordinal).Select(p => Listing(p, folders[p.Id])).ToList();
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    /// <summary>The caller's project a person named exactly (<see cref="NamedAsync"/>), with the folders its sessions came from.</summary>
    public async Task<ProjectGet> GetAsync(RegistryCaller caller, string? project, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<ProjectService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Project).Caller(caller);
        try
        {
            var got = await GetCoreAsync(caller, project, cancellationToken);
            if (got.Project is { } listing)
                activity.ResourceId(listing.Id).Outcome(ProtostarOutcome.Ok);
            else if (got.Refused?.Failure is { } failure)
                activity.Refused(failure);
            else
                activity.Refused("not-found");
            return got;
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    private async Task<ProjectGet> GetCoreAsync(RegistryCaller caller, string? project, CancellationToken cancellationToken)
    {
        var (found, refused) = await NamedAsync(caller.UserId, project, cancellationToken);
        if (found is null)
            return new ProjectGet(null, refused!);
        var folders = (await _filings.FoldersAsync(caller.UserId, cancellationToken)).Where(f => f.ProjectId == found.Id);
        return new ProjectGet(Listing(found, folders), null);
    }

    /// <summary>Renames the caller's project a person named exactly to <paramref name="newName"/> (ADR 0010).</summary>
    /// <remarks>
    /// A name another of the caller's projects has is refused, naming that project. The old name is free at once: nothing
    /// redirects from it, since the id is what stays. Renaming to the name it has is <see cref="ProjectRenameOutcome.Unchanged"/>.
    /// </remarks>
    public async Task<ProjectRenameResult> RenameAsync(RegistryCaller caller, string? project, string? newName, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<ProjectService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Project).Caller(caller);
        try
        {
            var renamed = await RenameCoreAsync(caller, project, newName, cancellationToken);
            if (renamed.Failure is { } failure)
                activity.Refused(failure);
            else
                activity.ResourceId(renamed.Project?.Id).Outcome(renamed.Outcome == ProjectRenameOutcome.Unchanged ? ProtostarOutcome.Unchanged : ProtostarOutcome.Ok);
            return renamed;
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    private async Task<ProjectRenameResult> RenameCoreAsync(RegistryCaller caller, string? project, string? newName, CancellationToken cancellationToken)
    {
        if (!ProjectName.TryCreate(newName, out var name))
            return ProjectRenameResult.Fail(ProjectRenameFailure.Invalid, $"A project's name is {ProjectName.Rule}.");
        var (found, refused) = await NamedAsync(caller.UserId, project, cancellationToken);
        if (found is null)
            return ProjectRenameResult.Fail(refused!.Failure == ProjectLinkFailure.Invalid ? ProjectRenameFailure.Invalid : ProjectRenameFailure.UnknownProject, refused.Error!);

        if (await HolderAsync(caller.UserId, found.Id, name, cancellationToken) is { } holder)
            return Taken(name, holder);
        if (!found.Rename(name, DateTimeOffset.UtcNow))
            return ProjectRenameResult.Ok(ProjectRenameOutcome.Unchanged, await ListingAsync(caller.UserId, found, cancellationToken));

        try
        {
            await _db.SaveChangesRacingAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (IsNameTaken(ex))
        {
            // Another request gave the name to another project after the check.
            _db.ChangeTracker.Clear();
            return await HolderAsync(caller.UserId, found.Id, name, cancellationToken) is { } racing
                ? Taken(name, racing)
                : ProjectRenameResult.Fail(ProjectRenameFailure.Busy, $"'{name}' was being given to another project at the same time. Run it again.");
        }

        return ProjectRenameResult.Ok(ProjectRenameOutcome.Renamed, await ListingAsync(caller.UserId, found, cancellationToken));
    }

    private static ProjectRenameResult Taken(ProjectName name, ProjectChoice holder) =>
        ProjectRenameResult.Fail(ProjectRenameFailure.NameTaken, $"Another of your projects is named '{name}' ({holder.ProjectId}). Rename that one first, or pick another name.")
            with { TakenBy = holder };

    private async Task<ProjectChoice?> HolderAsync(Guid ownerId, Guid except, ProjectName name, CancellationToken cancellationToken) =>
        await _db.Projects.AsNoTracking().Where(p => p.OwnerId == ownerId && p.Id != except && p.Name == name.Value)
            .Select(p => new ProjectChoice(p.Id, p.Name)).SingleOrDefaultAsync(cancellationToken);

    private async Task<ProjectListing> ListingAsync(Guid ownerId, Project project, CancellationToken cancellationToken) =>
        Listing(project, (await _filings.FoldersAsync(ownerId, cancellationToken)).Where(f => f.ProjectId == project.Id));

    private static ProjectListing Listing(Project p, IEnumerable<KnownFolder> folders) => new(
        p.Id, p.Name, p.Origin, p.CreatedAt,
        folders
            .OrderBy(f => f.MachineName, StringComparer.OrdinalIgnoreCase).ThenBy(f => f.Folder, StringComparer.Ordinal)
            .Select(f => new ProjectFolderListing(
                f.MachineId, f.MachineName, f.Folder, f.LastBackedUpAt,
                p.Keys.Any(k => k.Kind == ProjectKeyKind.Link && k.Key == ProjectIdentity.FolderKeyFor(f.MachineId, f.Folder))))
            .ToList());

    /// <summary>The caller's project <paramref name="text"/> names exactly, as a person types one; or why there is none.</summary>
    /// <remarks>
    /// <see cref="ProjectsNamedExactly"/>'s rule (ADR 0010); only an origin two projects share is refused. The project is
    /// tracked, with its keys, for the caller to change.
    /// </remarks>
    private async Task<(Project? Project, ProjectLinkResult? Refused)> NamedAsync(Guid ownerId, string? text, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(text))
            return (null, ProjectLinkResult.Fail(ProjectLinkFailure.Invalid, "Name the project, by its name or id."));
        text = text.Trim();
        var found = await ProjectsNamedExactly.FindAsync(_db.Projects.Include(p => p.Keys).Where(p => p.OwnerId == ownerId), text, cancellationToken);

        return found.Count switch
        {
            1 => (found[0], null),
            0 => (null, ProjectLinkResult.Fail(ProjectLinkFailure.UnknownProject, $"No project '{text}'. Use its name or id, as `protostar projects list` shows them.")),
            _ => (null, ProjectLinkResult.Fail(ProjectLinkFailure.UnknownProject,
                $"More than one project has the origin '{text}'. Use its name: {string.Join(", ", found.Select(p => p.Name).Order(StringComparer.Ordinal))}.")),
        };
    }

    /// <summary><paramref name="name"/>, or the first of its numbered forms no project of the owner's has, counting projects added but not saved yet.</summary>
    private async Task<ProjectName> FreeNameAsync(Guid ownerId, ProjectName name, CancellationToken cancellationToken)
    {
        var taken = (await _db.Projects.AsNoTracking().Where(p => p.OwnerId == ownerId).Select(p => p.Name).ToListAsync(cancellationToken))
            .Concat(_db.Projects.Local.Where(p => p.OwnerId == ownerId).Select(p => p.Name))
            .ToHashSet(StringComparer.Ordinal);
        return name.FirstFree(taken);
    }

    // The unique index on (owner, name): the one violation that means a name was taken, not a key or a skill.
    private static bool IsNameTaken(DbUpdateException ex) =>
        ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: ProjectConfiguration.NameIndex };

    /// <summary>Links a folder the registry knows from its sessions to the project <paramref name="project"/> names, as an agent names them.</summary>
    /// <param name="caller">The caller.</param>
    /// <param name="machine">The folder's machine: its id, or its name ignoring case.</param>
    /// <param name="folder">The folder, exactly as <see cref="ListAsync"/> shows it.</param>
    /// <param name="project">The project: its name or id, or text in its origin (<see cref="FindAsync"/>).</param>
    /// <param name="cancellationToken">Cancels the lookups and the save.</param>
    /// <remarks>
    /// The folder is described by the facts its latest backed-up session sent, so the link is the one <c>protostar project link</c>
    /// makes from that folder. A folder no session came from is refused: only its machine can describe it.
    /// </remarks>
    public async Task<ProjectLinkResult> LinkFolderAsync(RegistryCaller caller, string? machine, string? folder, string? project, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<ProjectService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Project).Caller(caller);
        try
        {
            var (identity, refused) = await KnownFolderAsync(caller.UserId, machine, folder, cancellationToken);
            if (refused is not null)
                return Record(activity, refused);

            var find = await FindAsync(caller, project, cancellationToken);
            return Record(activity, find.Outcome switch
            {
                ProjectFindOutcome.Found => await LinkAsync(caller.UserId, identity!, find.Project!.ProjectId.ToString(), cancellationToken),
                ProjectFindOutcome.Ambiguous => ProjectLinkResult.Fail(ProjectLinkFailure.AmbiguousProject, find.Message!) with { Choices = find.Choices },
                ProjectFindOutcome.Unknown => ProjectLinkResult.Fail(ProjectLinkFailure.UnknownProject, find.Message!) with { Choices = find.Choices },
                _ => ProjectLinkResult.Fail(ProjectLinkFailure.Invalid, find.Message!),
            });
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    /// <summary>Unlinks a folder the registry knows from its sessions, as <see cref="LinkFolderAsync"/> names it.</summary>
    /// <remarks>As <c>protostar project unlink</c> from that folder: see <see cref="UnlinkAsync(Guid, ProjectIdentity, CancellationToken)"/>.</remarks>
    public async Task<ProjectLinkResult> UnlinkFolderAsync(RegistryCaller caller, string? machine, string? folder, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<ProjectService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Project).Caller(caller);
        try
        {
            var (identity, refused) = await KnownFolderAsync(caller.UserId, machine, folder, cancellationToken);
            return Record(activity, refused ?? await UnlinkAsync(caller.UserId, identity!, cancellationToken));
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    // The identity of the folder an agent named by machine and path, from its latest session; or why it cannot be had.
    private async Task<(ProjectIdentity? Identity, ProjectLinkResult? Refused)> KnownFolderAsync(
        Guid ownerId, string? machine, string? folder, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(machine))
            return (null, ProjectLinkResult.Fail(ProjectLinkFailure.Invalid, "machine is required: the id or name of the machine the folder is on."));
        if (string.IsNullOrWhiteSpace(folder))
            return (null, ProjectLinkResult.Fail(ProjectLinkFailure.Invalid, "folder is required: the folder's path as list_projects shows it."));
        machine = machine.Trim();
        folder = folder.Trim();

        var known = await _filings.FoldersAsync(ownerId, cancellationToken);
        var onMachine = known
            .Where(f => Guid.TryParse(machine, out var id) ? f.MachineId == id : string.Equals(f.MachineName, machine, StringComparison.OrdinalIgnoreCase))
            .ToList();
        var matches = onMachine.Where(f => f.Folder == folder).DistinctBy(f => f.MachineId).ToList();
        if (matches.Count > 1)
        {
            return (null, ProjectLinkResult.Fail(
                ProjectLinkFailure.AmbiguousFolder,
                $"More than one of your machines is named '{machine}' and has '{folder}'. Name the machine by its id.") with { Folders = matches });
        }

        if (matches.Count == 0)
        {
            return (null, ProjectLinkResult.Fail(
                ProjectLinkFailure.UnknownFolder,
                $"No session was backed up from '{folder}' on a machine '{machine}', so the registry cannot tell what that folder is. " +
                "Use a folder as list_projects shows it, or link it on that machine with `protostar project link`.")
                with { Folders = onMachine.DistinctBy(f => f.Folder).OrderBy(f => f.Folder, StringComparer.Ordinal).ToList() });
        }

        var identity = await _filings.IdentityOfFolderAsync(ownerId, matches[0].MachineId, folder, cancellationToken);
        return identity is null
            ? (null, ProjectLinkResult.Fail(ProjectLinkFailure.UnknownFolder, $"No session was backed up from '{folder}' on '{machine}'."))
            : (identity, null);
    }

    /// <summary>Replaces the stand-in for a harness memory folder with <paramref name="replacementId"/>, now that the folder is placed (ADR 0008).</summary>
    /// <param name="ownerId">The caller.</param>
    /// <param name="standIn">The stand-in's identity (<see cref="ProjectIdentity.ForHarnessFolder"/>).</param>
    /// <param name="replacementId">The project the folder resolved to.</param>
    /// <param name="cancellationToken">Cancels the lookup, the dispatch and the save.</param>
    /// <returns>Whether a stand-in was replaced; false when there was none, or it is the replacement.</returns>
    /// <remarks>
    /// The same path as <see cref="ForgetFolderProjectsAsync"/>: <see cref="ProjectReplaced"/> is dispatched before the delete,
    /// so the stand-in's memory and cluster memberships follow it first, and a crash between the two leaves an empty stand-in
    /// that the next push replaces. Call it before tracking changes of your own: the handlers save, and so does this.
    /// </remarks>
    public async Task<bool> ReplaceStandInAsync(Guid ownerId, ProjectIdentity standIn, Guid replacementId, CancellationToken cancellationToken)
    {
        if (standIn.HarnessFolderKey is not { } key)
            throw new ArgumentException("Only a harness folder's identity has a stand-in.", nameof(standIn));
        var project = await _db.Projects.Include(p => p.Keys)
            .Where(p => p.OwnerId == ownerId && p.Id != replacementId)
            .SingleOrDefaultAsync(p => p.Keys.Any(k => k.Kind == ProjectKeyKind.HarnessFolder && k.Key == key), cancellationToken);
        if (project is null || !project.StandsOnlyForFolders)
            return false;

        project.ReplaceWith(replacementId);
        var replaced = project.DomainEvents.ToList();
        project.ClearDomainEvents();
        await _events.DispatchAsync(replaced, cancellationToken);

        _db.Projects.Remove(project);
        await _db.SaveChangesAsync(cancellationToken);
        return true;
    }

    /// <summary>The project <paramref name="identity"/> belongs to, without creating or attaching anything.</summary>
    /// <remarks>For a folder outside git that is not linked, also the projects it looks like (never applied).</remarks>
    private async Task<ProjectView> ShowAsync(Guid ownerId, ProjectIdentity identity, CancellationToken cancellationToken)
    {
        var match = await MatchAsync(ownerId, identity, cancellationToken);
        var found = match.ProjectId is { } id ? await _db.Projects.Where(p => p.Id == id).Select(p => new { p.Name, p.Origin }).SingleAsync(cancellationToken) : null;
        var (name, origin) = found is not null
            ? (found.Name, found.Origin)
            : ((await FreeNameAsync(ownerId, identity.DefaultName, cancellationToken)).Value, identity.Name);

        IReadOnlyList<ProjectSuggestion> suggestions = [];
        if (identity.RootCommit is null && !identity.Shallow && match.RecognisedBy != ProjectRecognition.Link)
        {
            var projects = await _db.Projects.AsNoTracking().Include(p => p.Keys).Where(p => p.OwnerId == ownerId).ToListAsync(cancellationToken);
            suggestions = ProjectSuggestions.For(identity, match.RecognisedBy, match.ProjectId, projects);
        }

        return new ProjectView(match.ProjectId, name, origin, match.RecognisedBy, identity.Folder, identity.Subpath, suggestions);
    }

    /// <summary>Links the folder of <paramref name="identity"/> to the project <paramref name="target"/> names exactly (<see cref="NamedAsync"/>).</summary>
    /// <remarks>
    /// Replaces any link the folder had. The folder's transcripts move with it (<see cref="FolderLinkChanged"/>),
    /// and so do its project skills and agents (<see cref="FolderMove"/>) and its memory files (<see cref="IFolderMemory"/>),
    /// in the same save as the link. If the target already has a skill (or an agent) of a name the folder would bring,
    /// nothing changes and the clash is reported. A memory file at a path the target already has is merged, never refused.
    /// </remarks>
    private async Task<ProjectLinkResult> LinkAsync(Guid ownerId, ProjectIdentity identity, string target, CancellationToken cancellationToken)
    {
        var (project, refused) = await NamedAsync(ownerId, target, cancellationToken);
        if (project is null)
            return refused!;

        var now = DateTimeOffset.UtcNow;
        var match = await MatchAsync(ownerId, identity, cancellationToken);
        var following = FolderContents.None;
        (Guid Id, bool All)? memoryFrom = null;
        if (match.ProjectId is { } fromId && fromId != project.Id)
        {
            var from = await LoadAsync(fromId, cancellationToken);
            following = await FollowingAsync(from, identity.FolderKey, cancellationToken);
            // Before the keys change: whether the project is the folder's alone decides which memory goes.
            memoryFrom = (from.Id, from.StandsOnlyFor(identity.FolderKey));
            if (match.RecognisedBy == ProjectRecognition.Link)
                from.Unlink(identity.FolderKey, now);
        }

        project.Link(identity.FolderKey, now);
        return await MoveAndSaveAsync(ProjectLinkOutcome.Linked, ownerId, identity, following, project, cancellationToken, memoryFrom);
    }

    /// <summary>Unlinks the folder of <paramref name="identity"/>: back to where it would belong on its own, or, if it already is there by a shared key, apart.</summary>
    /// <remarks>
    /// A linked folder loses its link. A folder that belongs to a project by a key other copies share (a fork by
    /// its upstream's root commit, ADR 0002's owner decision 1) is given a project of its own and linked to it,
    /// so its sessions stay apart. A folder that is already its own project is left alone. The folder's project
    /// skills and agents move with it as on a link (<see cref="FolderMove"/>), so unlinking undoes what linking moved.
    /// </remarks>
    private async Task<ProjectLinkResult> UnlinkAsync(Guid ownerId, ProjectIdentity identity, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var match = await MatchAsync(ownerId, identity, cancellationToken);
        if (match.ProjectId is not { } fromId || match.RecognisedBy is not (ProjectRecognition.Link or ProjectRecognition.RootCommit or ProjectRecognition.PreviousRootCommit or ProjectRecognition.Remote))
            return ProjectLinkResult.Ok(ProjectLinkOutcome.NothingToUnlink, await ShowAsync(ownerId, identity, cancellationToken), [], []);

        var from = await LoadAsync(fromId, cancellationToken);
        var following = await FollowingAsync(from, identity.FolderKey, cancellationToken);
        ProjectLinkOutcome outcome;
        Project? to;
        if (match.RecognisedBy == ProjectRecognition.Link)
        {
            from.Unlink(identity.FolderKey, now);
            outcome = ProjectLinkOutcome.Unlinked;
            var own = await MatchAsync(ownerId, identity, cancellationToken, ignoringLink: true);
            to = own.ProjectId is { } ownId ? await LoadAsync(ownId, cancellationToken)
                : following.Any ? await CreateOwnProjectAsync(ownerId, identity, now, cancellationToken)
                : null;
        }
        else
        {
            var origin = $"{identity.Name} ({identity.Folder})";
            to = _db.Projects.Add(Project.Create(ownerId, await FreeNameAsync(ownerId, ProjectName.DefaultFor(origin), cancellationToken), origin, now)).Entity;
            to.Link(identity.FolderKey, now);
            outcome = ProjectLinkOutcome.Separated;
        }

        if (to is null || to.Id == from.Id)
            following = FolderContents.None;
        return await MoveAndSaveAsync(outcome, ownerId, identity, following, to, cancellationToken);
    }

    /// <summary>The skills and agents of <paramref name="from"/> that go with the folder when it leaves; call before changing the folder's keys.</summary>
    private async Task<FolderContents> FollowingAsync(Project from, string folderKey, CancellationToken cancellationToken)
    {
        var skills = await _db.Skills.Where(s => s.ProjectId == from.Id).ToListAsync(cancellationToken);
        var agents = await _db.Agents.Where(a => a.ProjectId == from.Id).ToListAsync(cancellationToken);
        return new FolderContents(FolderMove.Following(from, skills, folderKey), FolderMove.Following(from, agents, folderKey));
    }

    /// <summary>Moves <paramref name="following"/> into <paramref name="to"/> and saves it with the key changes already made, or refuses everything on a name clash.</summary>
    /// <remarks>
    /// One <c>SaveChanges</c> is one transaction, so a link never lands with half its skills or agents moved. A clash
    /// found here leaves the tracked changes unsaved; one that a concurrent push creates after the check fails the
    /// (creator, project, name) unique index, which rolls back the same way. Skills and agents are checked against their
    /// own tables: a skill and an agent may share a name. Memory moves only on a link (<paramref name="memoryFrom"/>): an unlink
    /// leaves it where the link put it, since merged files cannot be told apart again.
    /// </remarks>
    private async Task<ProjectLinkResult> MoveAndSaveAsync(
        ProjectLinkOutcome outcome, Guid ownerId, ProjectIdentity identity, FolderContents following, Project? to, CancellationToken cancellationToken,
        (Guid Id, bool All)? memoryFrom = null)
    {
        if (following.Skills.Count > 0)
        {
            var present = await _db.Skills.AsNoTracking().Where(s => s.ProjectId == to!.Id)
                .Select(s => new { s.CreatorId, s.Name }).ToListAsync(cancellationToken);
            var clashes = FolderMove.Clashes(following.Skills, present.Select(p => (p.CreatorId, p.Name)));
            if (clashes.Count > 0)
                return ProjectLinkResult.Fail(
                    ProjectLinkFailure.SkillNameClash,
                    $"Nothing changed: '{to!.Name}' already has {(clashes.Count == 1 ? "a skill" : "skills")} named {string.Join(", ", clashes)}, " +
                    "and this folder's project skills of the same name would go there with it. Two version histories are never merged.");
        }

        if (following.Agents.Count > 0)
        {
            var present = await _db.Agents.AsNoTracking().Where(a => a.ProjectId == to!.Id)
                .Select(a => new { a.CreatorId, a.Name }).ToListAsync(cancellationToken);
            var clashes = FolderMove.Clashes(following.Agents, present.Select(p => (p.CreatorId, p.Name)));
            if (clashes.Count > 0)
                return ProjectLinkResult.Fail(
                    ProjectLinkFailure.AgentNameClash,
                    $"Nothing changed: '{to!.Name}' already has {(clashes.Count == 1 ? "an agent" : "agents")} named {string.Join(", ", clashes)}, " +
                    "and this folder's project agents of the same name would go there with it. Two version histories are never merged.");
        }

        if (following.Any)
        {
            FolderMove.Move(following.Skills, to!, identity.FolderKey);
            FolderMove.Move(following.Agents, to!, identity.FolderKey);
        }

        FolderMemoryMoved memory;
        try
        {
            memory = memoryFrom is { } m
                ? await _memory.MoveAsync(ownerId, m.Id, m.All, identity.FolderKey, to!.Id, cancellationToken)
                : FolderMemoryMoved.None;
        }
        catch (MemoryFileReadRaceException)
        {
            return ProjectLinkResult.Fail(
                ProjectLinkFailure.ChangedMeanwhile,
                "Nothing changed: a memory file of this folder or of the destination changed while this folder was moving. Run it again.");
        }

        try
        {
            await _db.SaveChangesRacingAndDispatchAsync(_events, cancellationToken);
        }
        catch (DbUpdateException ex) when (IsNameTaken(ex))
        {
            return ProjectLinkResult.Fail(ProjectLinkFailure.Busy, "Nothing changed: another project took the name this folder's new project was given. Run it again.");
        }
        catch (DbUpdateConcurrencyException)
        {
            // A memory file that moves or takes one in changed after it was read (ADR 0023): saving would delete what was stored meanwhile.
            return ProjectLinkResult.Fail(
                ProjectLinkFailure.ChangedMeanwhile,
                "Nothing changed: a memory file of this folder or of the destination changed while this folder was moving. Run it again.");
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            if (!following.Any)
                return ProjectLinkResult.Fail(
                    ProjectLinkFailure.ChangedMeanwhile,
                    "Nothing changed: a memory file was pushed to the destination while this folder was moving. Run it again.");
            return following.Agents.Count == 0
                ? ProjectLinkResult.Fail(
                    ProjectLinkFailure.SkillNameClash,
                    "Nothing changed: a skill of the same name was pushed to the destination while this folder was moving. Run it again to see which.")
                : ProjectLinkResult.Fail(
                    ProjectLinkFailure.AgentNameClash,
                    "Nothing changed: a skill or agent of the same name was pushed to the destination while this folder was moving. Run it again to see which.");
        }

        var movedSkills = following.Skills.Select(s => s.Name).Order(StringComparer.Ordinal).ToList();
        var movedAgents = following.Agents.Select(a => a.Name).Order(StringComparer.Ordinal).ToList();
        return ProjectLinkResult.Ok(outcome, await ShowAsync(ownerId, identity, cancellationToken), movedSkills, movedAgents) with { Memory = memory };
    }

    /// <summary>Creates the project a folder would get from its first backup, for skills and agents to go back to when there is none.</summary>
    private async Task<Project> CreateOwnProjectAsync(Guid ownerId, ProjectIdentity identity, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var project = _db.Projects.Add(Project.Create(ownerId, await FreeNameAsync(ownerId, identity.DefaultName, cancellationToken), identity.Name, now)).Entity;
        await AttachKeysAsync(ownerId, project, identity, ProjectRecognition.New, now, cancellationToken);
        return project;
    }

    /// <summary>Attaches the keys <paramref name="identity"/> gives its project, except those another of the owner's projects already holds.</summary>
    private async Task AttachKeysAsync(
        Guid ownerId, Project project, ProjectIdentity identity, ProjectRecognition recognisedBy, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var toAttach = ProjectMatcher.KeysToAttach(identity, recognisedBy);
        var claimed = await KnownKeysAsync(ownerId, toAttach, cancellationToken);
        foreach (var (kind, key) in toAttach)
        {
            if (!claimed.Any(k => k.Kind == kind && k.Key == key && k.ProjectId != project.Id))
                project.Attach(kind, key, now);
        }
    }

    private Task<Project> LoadAsync(Guid projectId, CancellationToken cancellationToken) =>
        _db.Projects.Include(p => p.Keys).SingleAsync(p => p.Id == projectId, cancellationToken);

    /// <summary>Matches <paramref name="identity"/>; with <paramref name="ignoringLink"/>, as if the folder had no link (where an unlink sends it).</summary>
    private async Task<ProjectMatch> MatchAsync(Guid ownerId, ProjectIdentity identity, CancellationToken cancellationToken, bool ignoringLink = false)
    {
        var known = await KnownKeysAsync(ownerId, ProjectMatcher.CandidateKeys(identity), cancellationToken);
        if (ignoringLink)
            known.RemoveAll(k => k.Kind == ProjectKeyKind.Link);
        var folderProjects = await _filings.ProjectsOfFolderAsync(ownerId, identity, cancellationToken);
        return ProjectMatcher.Match(identity, known, folderProjects);
    }

    private async Task<List<ProjectKey>> KnownKeysAsync(
        Guid ownerId, IReadOnlyList<(ProjectKeyKind Kind, string Key)> keys, CancellationToken cancellationToken)
    {
        if (keys.Count == 0)
            return [];
        var values = keys.Select(k => k.Key).Distinct().ToList();
        var found = await _db.ProjectKeys.AsNoTracking()
            .Where(k => k.OwnerId == ownerId && values.Contains(k.Key))
            .ToListAsync(cancellationToken);
        return found.Where(f => keys.Contains((f.Kind, f.Key))).ToList();
    }
}

/// <summary>The project a directory resolved to.</summary>
/// <param name="ProjectId">The project.</param>
/// <param name="Name">Its short name.</param>
/// <param name="RecognisedBy">How it was matched.</param>
public sealed record ProjectResolution(Guid ProjectId, string Name, ProjectRecognition RecognisedBy);

/// <summary>Which project a folder belongs to, as <c>protostar project</c> shows it.</summary>
/// <param name="ProjectId">The project, or <c>null</c> when none exists yet: the first backup from here would create it.</param>
/// <param name="Name">Its short name, or the name it would get.</param>
/// <param name="Origin">Where it was seen from (a remote or a folder), or what the first backup would record.</param>
/// <param name="RecognisedBy">How the folder was matched.</param>
/// <param name="Folder">The folder it is filed by on its machine: the main worktree for git.</param>
/// <param name="Subpath">The path within the repo, when in a subfolder.</param>
/// <param name="Suggestions">Projects a folder outside git looks like; never applied without the user.</param>
public sealed record ProjectView(
    Guid? ProjectId, string Name, string Origin, ProjectRecognition RecognisedBy, string Folder, string? Subpath, IReadOnlyList<ProjectSuggestion> Suggestions);

/// <summary>One of the caller's projects, with the folders its sessions came from.</summary>
/// <param name="Id">The project's id.</param>
/// <param name="Name">Its short name, unique among the caller's projects (ADR 0010).</param>
/// <param name="Origin">Where it was seen from: a repo's remote, or a folder. Display only.</param>
/// <param name="CreatedAt">When the registry first saw it.</param>
/// <param name="Folders">Each folder on each machine whose sessions are filed under it.</param>
public sealed record ProjectListing(Guid Id, string Name, string Origin, DateTimeOffset CreatedAt, IReadOnlyList<ProjectFolderListing> Folders);

/// <summary>What <see cref="ProjectService.LookupAsync"/> found: the project, or the rule's refusal with its candidates.</summary>
/// <param name="Project">The project, when the argument named one.</param>
/// <param name="Match">The rule's answer, with the candidates of a refusal.</param>
public sealed record ProjectLookup(ProjectListing? Project, ProjectReferenceMatch Match);

/// <summary>A project found by <see cref="ProjectService.GetAsync"/>, or why there is none.</summary>
public sealed record ProjectGet(ProjectListing? Project, ProjectLinkResult? Refused);

/// <summary>What a rename did.</summary>
public enum ProjectRenameOutcome
{
    Renamed,

    /// <summary>The project already had the name.</summary>
    Unchanged,
}

/// <summary>Why a rename was refused.</summary>
public enum ProjectRenameFailure
{
    /// <summary>The new name breaks the rule, or no project was named.</summary>
    Invalid,

    /// <summary>No project, or more than one, answers to what was typed.</summary>
    UnknownProject,

    /// <summary>Another of the caller's projects has the name; <see cref="ProjectRenameResult.TakenBy"/> says which.</summary>
    NameTaken,

    /// <summary>The name was being given to another project at the same moment; running it again settles it.</summary>
    Busy,
}

/// <summary>The result of a rename: the project as it is now, or why nothing changed.</summary>
public sealed record ProjectRenameResult(ProjectRenameOutcome Outcome, ProjectListing? Project, ProjectRenameFailure? Failure, string? Error)
{
    public static ProjectRenameResult Ok(ProjectRenameOutcome outcome, ProjectListing project) => new(outcome, project, null, null);

    public static ProjectRenameResult Fail(ProjectRenameFailure failure, string error) => new(default, null, failure, error);

    /// <summary>For <see cref="ProjectRenameFailure.NameTaken"/>, the project that has the name.</summary>
    public ProjectChoice? TakenBy { get; init; }
}

/// <summary>A folder on one machine whose sessions are filed under a project.</summary>
/// <param name="MachineId">The machine's id.</param>
/// <param name="Machine">The machine's name.</param>
/// <param name="Folder">The folder: the main worktree for git.</param>
/// <param name="LastBackedUpAt">When a session from it last changed.</param>
/// <param name="Linked">Whether the user linked it to this project, rather than the registry recognising it.</param>
public sealed record ProjectFolderListing(Guid MachineId, string Machine, string Folder, DateTimeOffset LastBackedUpAt, bool Linked);

/// <summary>What linking or unlinking did.</summary>
public enum ProjectLinkOutcome
{
    /// <summary>The folder is now linked to the project asked for.</summary>
    Linked,

    /// <summary>The folder's link was removed; it belongs where it would on its own.</summary>
    Unlinked,

    /// <summary>The folder shared its project by a common key (a fork) and now has a project of its own.</summary>
    Separated,

    /// <summary>The folder was not linked and already is its own project.</summary>
    NothingToUnlink,
}

/// <summary>Why a link or unlink was refused.</summary>
public enum ProjectLinkFailure
{
    /// <summary>No project, or more than one, answers to the name or id given.</summary>
    UnknownProject,

    /// <summary>The request does not describe a folder, or names no project to link to.</summary>
    Invalid,

    /// <summary>The destination already has a skill of a name the folder's skills would bring (<see cref="FolderMove"/>).</summary>
    SkillNameClash,

    /// <summary>The destination already has an agent of a name the folder's agents would bring (<see cref="FolderMove"/>).</summary>
    AgentNameClash,

    /// <summary>An agent's <c>project</c> text fits several projects and is none's whole name.</summary>
    AmbiguousProject,

    /// <summary>No session was backed up from that folder on that machine, so the registry cannot tell what the folder is.</summary>
    UnknownFolder,

    /// <summary>The machine's name fits more than one machine that has the folder; name it by id.</summary>
    AmbiguousFolder,

    /// <summary>The new project an unlink makes lost its name to another made at the same moment; nothing changed.</summary>
    Busy,
    /// <summary>Something the folder would bring was created in the destination while the link was being made; nothing changed.</summary>
    ChangedMeanwhile,
}

/// <summary>The result of a link or unlink: the outcome, where the folder belongs now and which skills and agents moved with it, or why it failed.</summary>
public sealed record ProjectLinkResult(
    ProjectLinkOutcome Outcome, ProjectView? View, IReadOnlyList<string> MovedSkills, IReadOnlyList<string> MovedAgents, ProjectLinkFailure? Failure, string? Error)
{
    public static ProjectLinkResult Ok(ProjectLinkOutcome outcome, ProjectView view, IReadOnlyList<string> movedSkills, IReadOnlyList<string> movedAgents) =>
        new(outcome, view, movedSkills, movedAgents, null, null);

    public static ProjectLinkResult Fail(ProjectLinkFailure failure, string error) => new(default, null, [], [], failure, error);

    /// <summary>For <see cref="ProjectLinkFailure.UnknownProject"/> and <see cref="ProjectLinkFailure.AmbiguousProject"/> from an agent's <c>project</c> argument, the projects to choose from.</summary>
    public IReadOnlyList<ProjectChoice> Choices { get; init; } = [];

    /// <summary>For <see cref="ProjectLinkFailure.UnknownFolder"/> and <see cref="ProjectLinkFailure.AmbiguousFolder"/>, the known folders it may have meant.</summary>
    public IReadOnlyList<KnownFolder> Folders { get; init; } = [];

    /// <summary>The memory files that moved with the folder on a link, and those merged into the destination's file at the same path.</summary>
    public FolderMemoryMoved Memory { get; init; } = FolderMemoryMoved.None;
}

/// <summary>The project skills and agents that go with a folder when it is linked or unlinked (<see cref="FolderMove.Following"/>).</summary>
internal sealed record FolderContents(IReadOnlyList<Skill> Skills, IReadOnlyList<Agent> Agents)
{
    public static readonly FolderContents None = new([], []);

    /// <summary>True when anything goes with the folder.</summary>
    public bool Any => Skills.Count > 0 || Agents.Count > 0;
}

/// <summary>Which projects a folder's sessions are filed under now: the port the Sessions feature fills.</summary>
/// <remarks>
/// Keeps Projects free of any dependency on Sessions. Used for ADR 0002's "first-parent root moved" rule: a
/// checkout stays on a project it is already filed under.
/// </remarks>
public interface IFolderFilings
{
    /// <summary>The projects transcripts from the identity's machine and folder are filed under.</summary>
    Task<IReadOnlyCollection<Guid>> ProjectsOfFolderAsync(Guid ownerId, ProjectIdentity identity, CancellationToken cancellationToken);

    /// <summary>Every folder the owner's sessions were backed up from, on each machine, with the project its sessions are filed under.</summary>
    Task<IReadOnlyList<KnownFolder>> FoldersAsync(Guid ownerId, CancellationToken cancellationToken);

    /// <summary>The identity of <paramref name="folder"/> on <paramref name="machineId"/>, from the facts its latest backed-up session sent; <c>null</c> when no session came from it.</summary>
    Task<ProjectIdentity?> IdentityOfFolderAsync(Guid ownerId, Guid machineId, string folder, CancellationToken cancellationToken);
}

/// <summary>Moves a folder's memory files with it when it is linked to another project: the port the Memory feature fills (registry#160).</summary>
/// <remarks>Keeps Projects free of any dependency on Memory, as <see cref="IFolderFilings"/> does for Sessions.</remarks>
public interface IFolderMemory
{
    /// <summary>Moves the memory of <paramref name="from"/> that goes with the folder into <paramref name="toProjectId"/>, tracked but not saved.</summary>
    /// <param name="ownerId">The owner of both projects.</param>
    /// <param name="from">The project the folder is leaving.</param>
    /// <param name="all">Whether every file of <paramref name="from"/> goes (the project was the folder's alone), or only those no other folder holds.</param>
    /// <param name="folderKey">The folder, <c>&lt;machine id&gt;:&lt;path&gt;</c>.</param>
    /// <param name="toProjectId">The project the folder now belongs to.</param>
    /// <param name="cancellationToken">Cancels the lookups.</param>
    /// <remarks>The caller saves, in the same transaction as the link, so a link never lands with half its memory moved.</remarks>
    Task<FolderMemoryMoved> MoveAsync(Guid ownerId, Guid from, bool all, string folderKey, Guid toProjectId, CancellationToken cancellationToken);
}

/// <summary>The memory files a link moved: those the destination had no file at the path for, and those merged into the destination's file at the same path.</summary>
public sealed record FolderMemoryMoved(IReadOnlyList<MovedMemoryFile> Moved, IReadOnlyList<MovedMemoryFile> Merged)
{
    public static readonly FolderMemoryMoved None = new([], []);
}

/// <summary>One memory file a link moved or merged: its id now (the destination file's, for a merge) and its path.</summary>
public sealed record MovedMemoryFile(Guid Id, string Path);

/// <summary>A folder on one of the owner's machines that sessions were backed up from.</summary>
/// <param name="MachineId">The machine.</param>
/// <param name="MachineName">Its display name.</param>
/// <param name="Folder">The folder its sessions are filed by: the main worktree for git.</param>
/// <param name="ProjectId">The project its sessions are filed under.</param>
/// <param name="LastBackedUpAt">When a session from it last changed.</param>
public sealed record KnownFolder(Guid MachineId, string MachineName, string Folder, Guid ProjectId, DateTimeOffset LastBackedUpAt);

/// <summary>What <see cref="ProjectService.FindAsync"/> found.</summary>
public enum ProjectFindOutcome
{
    Found,

    /// <summary>The argument was missing or names the CLI's own folder.</summary>
    Invalid,

    /// <summary>No project matches; <see cref="ProjectFind.Choices"/> lists every one of the caller's.</summary>
    Unknown,

    /// <summary>The text matches several projects and is none's whole name; <see cref="ProjectFind.Choices"/> lists them.</summary>
    Ambiguous,
}

/// <summary>A project found by id or name, or why none was.</summary>
/// <param name="Project">The project found, for <see cref="ProjectFindOutcome.Found"/>.</param>
/// <param name="Message">For a refusal, why, in words.</param>
/// <param name="Choices">The projects to choose from, for <see cref="ProjectFindOutcome.Unknown"/> and <see cref="ProjectFindOutcome.Ambiguous"/>.</param>
public sealed record ProjectFind(ProjectFindOutcome Outcome, ProjectChoice? Project, string? Message, IReadOnlyList<ProjectChoice> Choices);

/// <summary>One of the caller's projects, by id and short name.</summary>
public sealed record ProjectChoice(Guid ProjectId, string Name, string Origin = "");
