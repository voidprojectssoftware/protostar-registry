using System.ComponentModel;
using System.Security.Claims;
using Protostar.Registry.Api.Common;
using Protostar.Registry.Api.Identity;
using Protostar.Registry.Api.Infrastructure;
using Protostar.Registry.Api.Skills;

namespace Protostar.Registry.Api.Clusters;

/// <summary>The cluster API: named groups of the caller's skills, agents, projects and one configuration (ADR 0005, ADR 0004).</summary>
public static class ClusterEndpoints
{
    private const string ItemRules =
        """
        Each item is a `name` and an optional `kind` (`skill`, `agent`, `project` or `configuration`). A project or a configuration can also
        be named by its id.
        Every item is changed or none is.
        """;

    private static readonly string AddDescription =
        $"""
        {ItemRules} An item that is a member already is listed in `unchanged`.

        These problem types carry the `item` and the `candidates` it may have meant, each with `nameIsUnique` (when false, use
        its id): `{ClusterProblemTypes.ItemAmbiguous}` (`409`), `{ClusterProblemTypes.ItemInProject}` (`409`) for a project's
        skill or agent, whose candidates are the projects to add instead, and `{ClusterProblemTypes.UnknownItem}` (`404`). A cluster carries at most one configuration: adding
        another is `409` with problem type `{ClusterProblemTypes.ConfigurationTaken}`, carrying `item` and the `configuration` it carries.
        """;

    private static readonly string RemoveDescription =
        $"""
        {ItemRules} Names are looked up among the members, and one that names no member is listed in `unchanged`. The items
        themselves are not touched. `409` with problem type `{ClusterProblemTypes.ItemAmbiguous}` when a name fits more than one member.
        """;

    public static void MapClusterEndpoints(this WebApplication app)
    {
        var clusters = app.MapGroup("/v1/clusters").RequireAuthorization(SkillEndpoints.Policy).DisableAntiforgery().WithTags(ApiTags.Clusters);

        clusters.MapGet("", ListAsync)
            .AllowReadOnlyTokens()
            .WithName("ListClusters")
            .WithSummary("List my clusters")
            .WithDescription("Your clusters by name, each with its members under their current names.")
            .Produces<ClusterResponse[]>();
        clusters.MapPost("", CreateAsync)
            .WithName("CreateCluster")
            .WithSummary("Create a cluster")
            .WithDescription("Creates an empty cluster. `409` when you already have one of that name.")
            .Produces<ClusterResponse>(StatusCodes.Status201Created)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status409Conflict);
        clusters.MapGet("/{name}", GetAsync)
            .AllowReadOnlyTokens()
            .WithName("GetCluster")
            .WithSummary("Show a cluster")
            .WithDescription(
                "A cluster and its members: personal skills, personal agents, projects and at most one configuration, each with its id and current name. " +
                $"A project stands for everything in it. `404` with problem type `{ClusterProblemTypes.UnknownCluster}` when you have none of that name.")
            .Produces<ClusterResponse>()
            .ProducesProblem(StatusCodes.Status404NotFound);
        clusters.MapPost("/{name}/rename", RenameAsync)
            .WithName("RenameCluster")
            .WithSummary("Rename a cluster")
            .WithDescription("Its id and members stay. `409` when you already have a cluster of the new name.")
            .Produces<ClusterResponse>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);
        clusters.MapDelete("/{name}", DeleteAsync)
            .WithName("DeleteCluster")
            .WithSummary("Delete a cluster")
            .WithDescription("Deletes the cluster and none of its members.")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status404NotFound);
        clusters.MapGet("/{name}/delete-preview", PreviewDeleteAsync)
            .AllowReadOnlyTokens()
            .WithName("PreviewDeleteCluster")
            .WithSummary("Say what deleting a cluster removes")
            .WithDescription(
                "What `DELETE /v1/clusters/{name}` would remove, changing nothing: the cluster alone, with its members, which stay, and " +
                $"`confirm`, its name, which the MCP tool `delete_cluster` needs. `404` with problem type `{ClusterProblemTypes.UnknownCluster}` " +
                "when you have none of that name.")
            .Produces<ClusterDeletePreview>()
            .ProducesProblem(StatusCodes.Status404NotFound);
        clusters.MapGet("/{name}/coverage", CoverageAsync)
            .AllowReadOnlyTokens()
            .WithName("GetClusterCoverage")
            .WithSummary("Every item a cluster covers, by id")
            .WithDescription(
                "What the cluster covers (capability `cluster-coverage`, registry#133): `skills` and `agents`, each `{id, name, projectId, project, via}`, " +
                "where `via` is `member` for a personal skill or agent in the cluster itself and `project` for every skill and agent of a member project " +
                "(including ones made after it joined); `projects`, whose memory and sessions it covers too; and `configuration`, the one it carries or " +
                "null. A machine's own choices, such as items it leaves alone, are not part of it. " +
                $"`404` with problem type `{ClusterProblemTypes.UnknownCluster}` when you have none of that name.")
            .Produces<ClusterCoverageResponse>()
            .ProducesProblem(StatusCodes.Status404NotFound);
        clusters.MapPost("/{name}/members", AddAsync)
            .WithName("AddClusterMembers")
            .WithSummary("Add items to a cluster")
            .WithDescription(AddDescription)
            .Produces<ClusterChangeResponse>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);
        clusters.MapPost("/{name}/members/remove", RemoveAsync)
            .WithName("RemoveClusterMembers")
            .WithSummary("Remove items from a cluster")
            .WithDescription(RemoveDescription)
            .Produces<ClusterChangeResponse>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);
    }

    private static async Task<IResult> ListAsync(ClaimsPrincipal user, ClusterService service, CancellationToken cancellationToken) =>
        RegistryCaller.From(user) is { } caller
            ? Results.Ok((await service.ListAsync(caller, cancellationToken)).Select(ClusterResponse.From).ToArray())
            : Results.Unauthorized();

    private static async Task<IResult> GetAsync(
        [Description("The cluster's name.")] string name, ClaimsPrincipal user, ClusterService service, CancellationToken cancellationToken) =>
        RegistryCaller.From(user) is { } caller
            ? ToResult(await service.GetAsync(caller, name, cancellationToken))
            : Results.Unauthorized();

    private static async Task<IResult> CoverageAsync(
        [Description("The cluster's name.")] string name, ClaimsPrincipal user, ClusterService service, CancellationToken cancellationToken)
    {
        if (RegistryCaller.From(user) is not { } caller)
            return Results.Unauthorized();
        var result = await service.CoverageAsync(caller, name, cancellationToken);
        return result.Coverage is { } coverage ? Results.Ok(ClusterCoverageResponse.From(coverage)) : ToResult(result.Refused!);
    }

    private static async Task<IResult> CreateAsync(CreateClusterRequest request, ClaimsPrincipal user, ClusterService service, CancellationToken cancellationToken)
    {
        if (RegistryCaller.From(user) is not { } caller)
            return Results.Unauthorized();
        var result = await service.CreateAsync(caller, request.Name, cancellationToken);
        return result.Cluster is { } cluster ? Results.Created($"/v1/clusters/{cluster.Name}", ClusterResponse.From(cluster)) : ToResult(result);
    }

    private static async Task<IResult> RenameAsync(
        [Description("The cluster's current name.")] string name, RenameClusterRequest request, ClaimsPrincipal user, ClusterService service, CancellationToken cancellationToken) =>
        RegistryCaller.From(user) is { } caller
            ? ToResult(await service.RenameAsync(caller, name, request.NewName, cancellationToken))
            : Results.Unauthorized();

    private static async Task<IResult> DeleteAsync(
        [Description("The cluster's name.")] string name, ClaimsPrincipal user, ClusterService service, CancellationToken cancellationToken)
    {
        if (RegistryCaller.From(user) is not { } caller)
            return Results.Unauthorized();
        var result = await service.DeleteAsync(caller, name, cancellationToken);
        return result.Error is null ? Results.NoContent() : ToResult(result);
    }

    private static async Task<IResult> PreviewDeleteAsync(
        [Description("The cluster's name.")] string name, ClaimsPrincipal user, ClusterService service, CancellationToken cancellationToken) =>
        RegistryCaller.From(user) is { } caller
            ? DeletePreviewResults.From(await service.PreviewDeleteAsync(caller, name, cancellationToken), ToResult, ClusterProblemTypes.UnknownCluster)
            : Results.Unauthorized();

    private static Task<IResult> AddAsync(
        [Description("The cluster's name.")] string name, ClusterMembersRequest request, ClaimsPrincipal user, ClusterService service, CancellationToken cancellationToken) =>
        ChangeAsync(user, caller => service.AddAsync(caller, name, request.Items, cancellationToken));

    private static Task<IResult> RemoveAsync(
        [Description("The cluster's name.")] string name, ClusterMembersRequest request, ClaimsPrincipal user, ClusterService service, CancellationToken cancellationToken) =>
        ChangeAsync(user, caller => service.RemoveAsync(caller, name, request.Items, cancellationToken));

    private static async Task<IResult> ChangeAsync(
        ClaimsPrincipal user, Func<RegistryCaller, Task<ClusterResult>> change)
    {
        if (RegistryCaller.From(user) is not { } caller)
            return Results.Unauthorized();

        var result = await change(caller);
        return result.Cluster is { } cluster
            ? Results.Ok(new ClusterChangeResponse(
                ClusterResponse.From(cluster),
                result.Changed.Select(i => new ClusterItemName(i.Kind, i.Name)).ToList(),
                result.Unchanged.Select(i => new ClusterItemName(i.Kind, i.Name)).ToList()))
            : ToResult(result);
    }

    private static IResult ToResult(ClusterResult result)
    {
        var (status, type) = result.Error switch
        {
            null => (StatusCodes.Status200OK, null),
            ClusterError.NotFound => (StatusCodes.Status404NotFound, ClusterProblemTypes.UnknownCluster),
            ClusterError.Invalid => (StatusCodes.Status400BadRequest, null),
            ClusterError.NameTaken => (StatusCodes.Status409Conflict, ClusterProblemTypes.NameTaken),
            ClusterError.UnknownOwner => (StatusCodes.Status401Unauthorized, null),
            ClusterError.ItemAmbiguous => (StatusCodes.Status409Conflict, ClusterProblemTypes.ItemAmbiguous),
            ClusterError.ItemNotFound => (StatusCodes.Status404NotFound, ClusterProblemTypes.UnknownItem),
            ClusterError.ItemInProject => (StatusCodes.Status409Conflict, ClusterProblemTypes.ItemInProject),
            ClusterError.ConfigurationTaken => (StatusCodes.Status409Conflict, ClusterProblemTypes.ConfigurationTaken),
            _ => throw new InvalidOperationException($"Unmapped cluster error {result.Error}."),
        };
        if (result.Cluster is { } cluster)
            return Results.Ok(ClusterResponse.From(cluster));

        Dictionary<string, object?>? extensions = null;
        if (result.Item is { } item)
        {
            extensions = new()
            {
                ["item"] = new ClusterItemName(item.Kind, item.Name),
                ["candidates"] = result.Candidates.Select(c => new ClusterCandidateResponse(c.Item.Kind, c.Item.Id, c.Item.Name, c.NameIsUnique)).ToList(),
            };
            if (result.Carried is { } carried)
                extensions["configuration"] = new ClusterMemberResponse(carried.Id, carried.Name);
        }

        return Results.Problem(statusCode: status, title: result.Message, type: type, extensions: extensions);
    }
}

/// <summary>Problem <c>type</c> URIs of the cluster API; clients branch on these, never on the title.</summary>
public static class ClusterProblemTypes
{
    /// <summary>The caller has no cluster of that name (404).</summary>
    /// <remarks>Tells a missing cluster apart from a registry without clusters, which answers a bare 404.</remarks>
    public const string UnknownCluster = "https://protostar.dev/problems/unknown-cluster";

    /// <summary>The caller already has a cluster of that name (409).</summary>
    public const string NameTaken = "https://protostar.dev/problems/cluster-name-taken";

    /// <summary>An item's name fits more than one item (409); carries <c>item</c> and <c>candidates</c>.</summary>
    public const string ItemAmbiguous = "https://protostar.dev/problems/cluster-item-ambiguous";

    /// <summary>An item is a project's skill or agent (409); carries <c>item</c>, and the projects to add as <c>candidates</c>.</summary>
    public const string ItemInProject = "https://protostar.dev/problems/cluster-item-in-project";

    /// <summary>The caller has no such item (404); carries <c>item</c>, and projects with a similar name as <c>candidates</c>.</summary>
    public const string UnknownItem = "https://protostar.dev/problems/unknown-cluster-item";

    /// <summary>The item is a configuration and the cluster carries another (409); carries <c>item</c>, and the one it carries as <c>configuration</c>.</summary>
    public const string ConfigurationTaken = "https://protostar.dev/problems/cluster-configuration-taken";
}

/// <summary>The cluster to create.</summary>
/// <param name="Name">1 to 64 letters, digits, `.`, `_` or `-`, starting with a letter or digit, and not `all`.</param>
public sealed record CreateClusterRequest(string? Name);

/// <summary>A cluster's new name.</summary>
/// <param name="NewName">As for a new cluster.</param>
public sealed record RenameClusterRequest(string? NewName);

/// <summary>The items to add or remove.</summary>
/// <param name="Items">At least one.</param>
public sealed record ClusterMembersRequest(IReadOnlyList<ClusterItemRequest?>? Items);

/// <summary>An item to add or remove.</summary>
/// <param name="Name">Its exact name; for a project, its name ignoring case, or its id; for a configuration, its name or its id.</param>
/// <param name="Kind">`skill`, `agent`, `project` or `configuration`; may be left out when only one item has the name.</param>
public sealed record ClusterItemRequest(string? Name, ClusterItemKind? Kind = null);

/// <summary>A cluster and its members.</summary>
/// <param name="Id">Its id, which a rename keeps.</param>
/// <param name="Name">Its name.</param>
/// <param name="CreatedAt">When it was created.</param>
/// <param name="Skills">The personal skills in it, by name.</param>
/// <param name="Agents">The personal agents in it, by name.</param>
/// <param name="Projects">The projects in it, by name. Each brings its skills, agents and memory.</param>
/// <param name="Configurations">The configuration it carries, at most one, which <c>protostar sync</c> applies after a preview.</param>
public sealed record ClusterResponse(
    Guid Id, string Name, DateTimeOffset CreatedAt,
    IReadOnlyList<ClusterMemberResponse> Skills, IReadOnlyList<ClusterMemberResponse> Agents, IReadOnlyList<ClusterMemberResponse> Projects,
    IReadOnlyList<ClusterMemberResponse> Configurations)
{
    internal static ClusterResponse From(ClusterView cluster) => new(
        cluster.Id, cluster.Name, cluster.CreatedAt,
        Of(cluster, ClusterItemKind.Skill), Of(cluster, ClusterItemKind.Agent), Of(cluster, ClusterItemKind.Project),
        Of(cluster, ClusterItemKind.Configuration));

    private static List<ClusterMemberResponse> Of(ClusterView cluster, ClusterItemKind kind) =>
        cluster.Members.Where(m => m.Kind == kind).Select(m => new ClusterMemberResponse(m.Id, m.Name)).ToList();
}

/// <summary>A member of a cluster.</summary>
/// <param name="Id">The skill's, agent's, project's or configuration's id.</param>
/// <param name="Name">Its current name.</param>
public sealed record ClusterMemberResponse(Guid Id, string Name);

/// <summary>What adding or removing items did.</summary>
/// <param name="Cluster">The cluster afterwards.</param>
/// <param name="Changed">The items that were added or removed.</param>
/// <param name="Unchanged">The items that were a member already, or were not one to remove.</param>
public sealed record ClusterChangeResponse(ClusterResponse Cluster, IReadOnlyList<ClusterItemName> Changed, IReadOnlyList<ClusterItemName> Unchanged);

/// <summary>An item by kind and name.</summary>
/// <param name="Kind">Its kind; null when the request gave none and no member fits.</param>
/// <param name="Name">Its name.</param>
public sealed record ClusterItemName(ClusterItemKind? Kind, string Name);

/// <summary>An item a refused request may have meant.</summary>
/// <param name="Kind">Its kind.</param>
/// <param name="Id">Its id.</param>
/// <param name="Name">Its name.</param>
/// <param name="NameIsUnique">Whether its kind and name are enough to name it. When not, name the project by its id.</param>
public sealed record ClusterCandidateResponse(ClusterItemKind Kind, Guid Id, string Name, bool NameIsUnique);

/// <summary>What a cluster covers, by id (capability <c>cluster-coverage</c>).</summary>
/// <param name="Id">The cluster's id.</param>
/// <param name="Name">The cluster's name.</param>
/// <param name="Skills">Every skill it covers.</param>
/// <param name="Agents">Every agent it covers.</param>
/// <param name="Projects">Its member projects.</param>
/// <param name="Configuration">The configuration it carries; null when none.</param>
public sealed record ClusterCoverageResponse(
    Guid Id, string Name, IReadOnlyList<ClusterCoveredResponse> Skills, IReadOnlyList<ClusterCoveredResponse> Agents,
    IReadOnlyList<ClusterMemberResponse> Projects, ClusterMemberResponse? Configuration)
{
    internal static ClusterCoverageResponse From(ClusterCoverageView coverage) => new(
        coverage.Id, coverage.Name, [.. coverage.Skills.Select(ClusterCoveredResponse.From)], [.. coverage.Agents.Select(ClusterCoveredResponse.From)],
        [.. coverage.Projects.Select(p => new ClusterMemberResponse(p.Id, p.Name))],
        coverage.Configuration is { } configuration ? new ClusterMemberResponse(configuration.Id, configuration.Name) : null);
}

/// <summary>A skill or agent a cluster covers.</summary>
/// <param name="Id">The skill's or agent's id.</param>
/// <param name="Name">Its current name.</param>
/// <param name="ProjectId">Its project; null for a personal one.</param>
/// <param name="Project">That project's short name.</param>
/// <param name="Via">`member` (in the cluster itself) or `project` (through a member project).</param>
public sealed record ClusterCoveredResponse(Guid Id, string Name, Guid? ProjectId, string? Project, CoverageReason Via)
{
    internal static ClusterCoveredResponse From(ClusterCoveredItem item) => new(item.Id, item.Name, item.ProjectId, item.Project, item.Via);
}
