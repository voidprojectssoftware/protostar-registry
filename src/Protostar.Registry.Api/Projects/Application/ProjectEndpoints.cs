using System.Security.Claims;
using Protostar.Registry.Api.Identity;
using Protostar.Registry.Api.Infrastructure;
using Protostar.Registry.Api.Memory;
using Protostar.Registry.Api.Skills;

namespace Protostar.Registry.Api.Projects;

/// <summary>The project API: listing, showing and renaming projects, which project a folder belongs to, and linking or unlinking a folder.</summary>
/// <remarks>
/// Each call carries the client's <see cref="ProjectFacts"/> for the folder and is answered by the same
/// matching that files sessions (<see cref="ProjectService"/>), so the answer is where the folder's sessions go.
/// </remarks>
public static class ProjectEndpoints
{
    public static void MapProjectEndpoints(this WebApplication app)
    {
        var projects = app.MapGroup("/v1/projects").RequireAuthorization(SkillEndpoints.Policy).DisableAntiforgery().WithTags(ApiTags.Projects);

        projects.MapGet("", ListAsync)
            .AllowReadOnlyTokens()
            .WithName("ListProjects")
            .WithSummary("List your projects")
            .WithDescription("Every project of yours, by name: its short `name` (unique among yours, ADR 0010), its `origin` (the remote or folder it was seen from, display only), and each folder on each machine its sessions came from.")
            .Produces<ProjectListing[]>();
        projects.MapGet("/{project}", GetAsync)
            .AllowReadOnlyTokens()
            .WithName("GetProject")
            .WithSummary("Show a project")
            .WithDescription("One project, named by its id, its name (ignoring case), or its whole origin (ignoring case), in that order. 404 when none of yours answers to it, or when two share that origin.")
            .Produces<ProjectListing>()
            .ProducesProblem(StatusCodes.Status404NotFound);
        projects.MapPatch("/{project}", RenameAsync)
            .WithName("RenameProject")
            .WithSummary("Rename a project")
            .WithDescription("Gives the project, named as for GET, a new short name: " + ProjectName.Rule + ". 409 with the `project-name-taken` problem type when another of your projects has it, naming that project in `projectId` and `name`. The old name is free at once and does not redirect; the id never changes. Pushes never change a name.")
            .Produces<ProjectRenameResponse>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);
        projects.MapPost("/resolve", ResolveAsync)
            .AllowReadOnlyTokens()
            .WithName("ResolveProject")
            .WithSummary("Which project is this folder in")
            .WithDescription("Resolves a folder's facts to a project without changing anything. A folder no backup has created a project for yet has no `projectId`; folders outside git also get suggested projects to link, never applied.")
            .Produces<ProjectViewResponse>()
            .ProducesProblem(StatusCodes.Status400BadRequest);
        projects.MapPost("/lookup", LookupAsync)
            .AllowReadOnlyTokens()
            .WithName("LookUpProject")
            .WithSummary("Which project a typed project argument names")
            .WithDescription(
                "The one rule for a `project` argument a person or agent types (capability `project-lookup`, registry#133): `project` is an id, " +
                "which matches exactly; else a whole short name, ignoring case, which wins; else text in a project's name or origin, ignoring case, " +
                "where of several matches the one whose whole origin it is wins when only one has it. One project answers `200` as " +
                "`GET /v1/projects/{project}` describes it. Several are `409` with problem `type` `ambiguous-project` and `candidates`, none is " +
                "`404` `unknown-project` with every project considered as `candidates`, each `{id, name, origin}`. With `withMemory: true` only " +
                "projects with memory are considered, as a memory read does. A blank `project`, or `.` (a client's own folder, which only it can " +
                "resolve), is `400`. Read-only tokens may ask. Sessions, search and memory over MCP resolve a `project` by this rule.")
            .Produces<ProjectListing>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);
        projects.MapPost("/link", LinkAsync)
            .WithName("LinkFolder")
            .WithSummary("Link a folder to a project")
            .WithDescription("Links the folder on this machine to a project, named as for GET: id, name or whole origin. Its sessions move with it, and it resolves to that project until unlinked. Its project skills and agents move too: all of them when the folder had a project of its own, otherwise only those an earlier link or unlink of this folder carried in. 409 when the target already has a skill (or an agent) of the same name; then nothing changes. `movedSkills` and `movedAgents` name what moved. Its memory files move as well (capability `memory-follows-link`): all of them when the folder had a project of its own, otherwise those no other folder holds. A file at a path the target already has, typically `MEMORY.md`, is merged into the target's file, keeping every version of both, and its id then reads the target's file. `movedMemory` and `mergedMemory` list them, each by its id now and its path. An unlink never moves memory back.")
            .Produces<ProjectLinkResponse>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);
        projects.MapPost("/unlink", UnlinkAsync)
            .WithName("UnlinkFolder")
            .WithSummary("Unlink a folder")
            .WithDescription("Removes the folder's link, so it belongs where it would on its own. A folder that shares a project by a common root commit (a fork) and has no link is given a project of its own instead. Project skills and agents move as on a link, so an unlink undoes what the link moved; 409 on a name clash, and then nothing changes. Memory files do not move back: the folder's next push files what it holds wherever it then resolves.")
            .Produces<ProjectLinkResponse>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status409Conflict);
    }

    private static async Task<IResult> ListAsync(ClaimsPrincipal user, ProjectService service, CancellationToken cancellationToken) =>
        RegistryCaller.From(user) is not { } caller ? Results.Unauthorized() : Results.Ok(await service.ListAsync(caller, cancellationToken));

    private static async Task<IResult> GetAsync(string project, ClaimsPrincipal user, ProjectService service, CancellationToken cancellationToken)
    {
        if (RegistryCaller.From(user) is not { } caller)
            return Results.Unauthorized();

        // A whole origin holds '/', which a client sends as %2F and routing leaves encoded.
        var found = await service.GetAsync(caller, Uri.UnescapeDataString(project), cancellationToken);
        return found.Project is not null ? Results.Ok(found.Project) : ToResult(found.Refused!);
    }

    private static async Task<IResult> RenameAsync(string project, RenameProjectRequest request, ClaimsPrincipal user, ProjectService service, CancellationToken cancellationToken)
    {
        if (RegistryCaller.From(user) is not { } caller)
            return Results.Unauthorized();

        var result = await service.RenameAsync(caller, Uri.UnescapeDataString(project), request.Name, cancellationToken);
        return result.Failure switch
        {
            null => Results.Ok(new ProjectRenameResponse(result.Outcome, result.Project!)),
            ProjectRenameFailure.Invalid => Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: result.Error),
            ProjectRenameFailure.UnknownProject => Results.Problem(statusCode: StatusCodes.Status404NotFound, title: result.Error, type: MemoryProblemTypes.UnknownProject),
            ProjectRenameFailure.NameTaken => Results.Problem(
                statusCode: StatusCodes.Status409Conflict, title: result.Error, type: ProjectProblemTypes.NameTaken,
                extensions: new Dictionary<string, object?> { ["projectId"] = result.TakenBy!.ProjectId, ["name"] = result.TakenBy.Name }),
            _ => Results.Problem(statusCode: StatusCodes.Status409Conflict, title: result.Error),
        };
    }

    private static async Task<IResult> ResolveAsync(ProjectFolderRequest request, ClaimsPrincipal user, ProjectService service, CancellationToken cancellationToken)
    {
        if (RegistryCaller.From(user) is not { } caller)
            return Results.Unauthorized();

        var (view, problem) = await service.ShowAsync(caller, request, cancellationToken);
        return view is null ? Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: problem) : Results.Ok(ProjectViewResponse.From(view));
    }

    private static async Task<IResult> LookupAsync(ProjectLookupRequest? request, ClaimsPrincipal user, ProjectService service, CancellationToken cancellationToken)
    {
        if (RegistryCaller.From(user) is not { } caller)
            return Results.Unauthorized();
        var found = await service.LookupAsync(caller, request?.Project, request?.WithMemory ?? false, cancellationToken);
        var candidates = new Dictionary<string, object?> { ["candidates"] = found.Match.Candidates.Select(ProjectCandidateResponse.From).ToArray() };
        return found.Match.Outcome switch
        {
            ProjectReferenceOutcome.Found => Results.Ok(found.Project),
            ProjectReferenceOutcome.Ambiguous => Results.Problem(
                statusCode: StatusCodes.Status409Conflict, title: $"'{request!.Project!.Trim()}' matches more than one of your projects. Give its name or id.",
                type: MemoryProblemTypes.AmbiguousProject, extensions: candidates),
            ProjectReferenceOutcome.Unknown => Results.Problem(
                statusCode: StatusCodes.Status404NotFound, title: $"None of your projects matches '{request!.Project!.Trim()}'.",
                type: MemoryProblemTypes.UnknownProject, extensions: candidates),
            _ => Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: found.Match.Problem),
        };
    }

    private static async Task<IResult> LinkAsync(LinkFolderRequest request, ClaimsPrincipal user, ProjectService service, CancellationToken cancellationToken)
    {
        if (RegistryCaller.From(user) is not { } caller)
            return Results.Unauthorized();

        var result = await service.LinkAsync(caller, request, cancellationToken);
        return ToResult(result);
    }

    private static async Task<IResult> UnlinkAsync(ProjectFolderRequest request, ClaimsPrincipal user, ProjectService service, CancellationToken cancellationToken)
    {
        if (RegistryCaller.From(user) is not { } caller)
            return Results.Unauthorized();

        var result = await service.UnlinkAsync(caller, request, cancellationToken);
        return ToResult(result);
    }

    private static IResult ToResult(ProjectLinkResult result) => result.Failure switch
    {
        null => Results.Ok(ProjectLinkResponse.From(result)),
        ProjectLinkFailure.Invalid => Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: result.Error),
        ProjectLinkFailure.SkillNameClash or ProjectLinkFailure.AgentNameClash =>
            Results.Problem(statusCode: StatusCodes.Status409Conflict, title: result.Error, type: ProjectProblemTypes.NameClash),
        ProjectLinkFailure.Busy => Results.Problem(statusCode: StatusCodes.Status409Conflict, title: result.Error),
        ProjectLinkFailure.ChangedMeanwhile =>
            Results.Problem(statusCode: StatusCodes.Status409Conflict, title: result.Error, type: ProjectProblemTypes.ChangedMeanwhile),
        _ => Results.Problem(statusCode: StatusCodes.Status404NotFound, title: result.Error),
    };
}

/// <summary>Problem <c>type</c> URIs of linking and unlinking; clients branch on these, never on the title.</summary>
public static class ProjectProblemTypes
{
    /// <summary>The destination already has a skill or agent of a name the folder would bring with it, so nothing changed (409).</summary>
    public const string NameClash = "https://protostar.dev/problems/project-name-clash";

    /// <summary>Another of the caller's projects already has the name a rename asked for (409); carries that project's <c>projectId</c> and <c>name</c>.</summary>
    public const string NameTaken = "https://protostar.dev/problems/project-name-taken";
    /// <summary>Something the folder would bring was created in the destination while the link was made, so nothing changed (409); run it again.</summary>
    public const string ChangedMeanwhile = "https://protostar.dev/problems/project-changed-meanwhile";

    /// <summary>No session was backed up from the folder an agent named on that machine (404); carries the machine's known <c>folders</c>.</summary>
    public const string UnknownFolder = "https://protostar.dev/problems/unknown-folder";

    /// <summary>The machine an agent named by name is more than one machine with that folder (409); carries the <c>folders</c> by machine id.</summary>
    public const string AmbiguousFolder = "https://protostar.dev/problems/ambiguous-folder";
}

/// <summary>A folder on a machine, described by the client's facts.</summary>
/// <param name="MachineId">The machine the folder is on, the id it backs up sessions under.</param>
/// <param name="Facts">What the client found out about the folder.</param>
public sealed record ProjectFolderRequest(Guid MachineId, ProjectFacts Facts);

/// <summary>A folder to link, and the project to link it to.</summary>
/// <param name="MachineId">The machine the folder is on.</param>
/// <param name="Facts">What the client found out about the folder.</param>
/// <param name="Project">The project's id, its name, or its whole origin, ignoring case.</param>
public sealed record LinkFolderRequest(Guid MachineId, ProjectFacts Facts, string Project);

/// <summary>A project's new name.</summary>
/// <param name="Name">The new short name; uppercase is stored as lowercase.</param>
public sealed record RenameProjectRequest(string? Name);

/// <summary>What a rename did, and the project as it is now.</summary>
/// <param name="Outcome">`renamed`, or `unchanged` when it already had the name.</param>
/// <param name="Project">The project.</param>
public sealed record ProjectRenameResponse(ProjectRenameOutcome Outcome, ProjectListing Project);

/// <summary>Which project a folder belongs to.</summary>
/// <param name="ProjectId">The project, or <c>null</c> when the first backup from here would create it.</param>
/// <param name="Name">Its short name, or the name it would get.</param>
/// <param name="Origin">Where it was seen from (a remote or a folder), display only; or what the first backup would record.</param>
/// <param name="RecognisedBy">`link`, `rootCommit`, `previousRootCommit`, `remote`, `folder`, or `new`.</param>
/// <param name="Folder">The folder it is filed by: the main worktree for git.</param>
/// <param name="Subpath">The path within the repo, in a subfolder.</param>
/// <param name="Suggestions">Projects a folder outside git looks like. Never applied; link one to accept it.</param>
public sealed record ProjectViewResponse(
    Guid? ProjectId, string Name, string Origin, ProjectRecognition RecognisedBy, string Folder, string? Subpath, IReadOnlyList<ProjectSuggestion> Suggestions)
{
    internal static ProjectViewResponse From(ProjectView v) => new(v.ProjectId, v.Name, v.Origin, v.RecognisedBy, v.Folder, v.Subpath, v.Suggestions);
}

/// <summary>What a link or unlink did, and where the folder belongs now.</summary>
/// <param name="Outcome">`linked`, `unlinked`, `separated` or `nothingToUnlink`.</param>
/// <param name="Project">Where the folder belongs now.</param>
/// <param name="MovedSkills">The names of the project skills that moved with the folder, sorted; empty when none did.</param>
/// <param name="MovedAgents">The names of the project agents that moved with the folder, sorted; empty when none did.</param>
/// <param name="MovedMemory">The memory files that moved with the folder, keeping their ids, by path; empty when none did and always on an unlink.</param>
/// <param name="MergedMemory">
/// The memory files merged into the destination's file at the same path, each with that file's id (which the moved file's id now
/// reads too), by path. The live content is whichever copy changed last; the other machines' next pulls treat the rest as parallel
/// edits. A merged <c>MEMORY.md</c> index may need tidying by hand.
/// </param>
public sealed record ProjectLinkResponse(
    ProjectLinkOutcome Outcome, ProjectViewResponse Project, IReadOnlyList<string> MovedSkills, IReadOnlyList<string> MovedAgents,
    IReadOnlyList<MovedMemoryFile> MovedMemory, IReadOnlyList<MovedMemoryFile> MergedMemory)
{
    internal static ProjectLinkResponse From(ProjectLinkResult r) =>
        new(r.Outcome, ProjectViewResponse.From(r.View!), r.MovedSkills, r.MovedAgents, r.Memory.Moved, r.Memory.Merged);
}

/// <summary>A typed project argument to resolve.</summary>
/// <param name="Project">The argument as typed: an id, a name, or text in a name or origin.</param>
/// <param name="WithMemory">Consider only projects with memory.</param>
public sealed record ProjectLookupRequest(string? Project, bool? WithMemory = null);

/// <summary>A project a typed argument could mean, offered to choose from.</summary>
/// <param name="Id">The project's id.</param>
/// <param name="Name">Its short name.</param>
/// <param name="Origin">The remote or folder it was seen from, display only.</param>
public sealed record ProjectCandidateResponse(Guid Id, string Name, string Origin)
{
    public static ProjectCandidateResponse From(ProjectCandidate candidate) => new(candidate.Id, candidate.Name, candidate.Origin);
}

/// <summary>The HTTP refusal of a project argument that named no one project, as <c>POST /v1/projects/lookup</c> refuses it.</summary>
public static class ProjectProblems
{
    /// <summary><c>409</c> <c>ambiguous-project</c> or <c>404</c> <c>unknown-project</c> with <c>candidates</c> of <c>{id, name, origin}</c>; <c>400</c> otherwise.</summary>
    public static IResult From(ProjectFind find)
    {
        var candidates = new Dictionary<string, object?>
        {
            ["candidates"] = find.Choices.Select(p => new ProjectCandidateResponse(p.ProjectId, p.Name, p.Origin)).ToArray(),
        };
        return find.Outcome switch
        {
            ProjectFindOutcome.Ambiguous => Results.Problem(
                statusCode: StatusCodes.Status409Conflict, title: find.Message, type: MemoryProblemTypes.AmbiguousProject, extensions: candidates),
            ProjectFindOutcome.Unknown => Results.Problem(
                statusCode: StatusCodes.Status404NotFound, title: find.Message, type: MemoryProblemTypes.UnknownProject, extensions: candidates),
            _ => Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: find.Message),
        };
    }
}
