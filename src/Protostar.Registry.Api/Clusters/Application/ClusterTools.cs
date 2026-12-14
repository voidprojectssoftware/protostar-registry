using System.ComponentModel;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Protostar.Registry.Api.Mcp;

namespace Protostar.Registry.Api.Clusters;

/// <summary>The cluster tools of the MCP endpoint (ADR 0007): each maps its arguments to <see cref="ClusterService"/> and shapes the answer as the HTTP API does.</summary>
/// <remarks><c>delete_cluster</c> is destructive: it takes a <c>confirm</c> naming the cluster in full (registry#134).</remarks>
[McpServerToolType]
public sealed class ClusterTools
{
    private const string ClusterShape =
        "A cluster is id, name, createdAt, and its members as skills, agents, projects and configurations, each with id and current name. " +
        "A project stands for everything in it: its skills, agents and memory. A cluster carries at most one configuration, which a machine " +
        "that syncs the cluster applies after a preview.";

    private readonly ClusterService _clusters;

    public ClusterTools(ClusterService clusters) => _clusters = clusters;

    [McpServerTool(Name = "list_clusters", Title = "List clusters", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("List the developer's clusters by name: named groups of personal skills, personal agents, projects and one configuration, which a machine can " +
        "sync on its own. " + ClusterShape)]
    public async Task<CallToolResult> ListClustersAsync(RequestContext<CallToolRequestParams> context, CancellationToken cancellationToken = default) =>
        ToolResult.Ok(ToolResult.Fitted("clusters", [.. (await _clusters.ListAsync(McpEndpoint.Caller(context), cancellationToken)).Select(Record)]));

    [McpServerTool(Name = "get_cluster", Title = "Read a cluster", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Read one of the developer's clusters with its members. " + ClusterShape)]
    public async Task<CallToolResult> GetClusterAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("The cluster's name.")] string name,
        CancellationToken cancellationToken = default) =>
        Answer(await _clusters.GetAsync(McpEndpoint.Caller(context), name, cancellationToken));

    [McpServerTool(Name = "get_cluster_coverage", Title = "What a cluster covers", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Every item one of the developer's clusters covers, by id: skills and agents (each id, name, projectId, project and via: member for a " +
        "personal one in the cluster itself, project for every skill and agent of a member project), projects (whose memory and sessions it covers " +
        "too) and configuration. Read it to know what a machine keeping to the cluster syncs.")]
    public async Task<CallToolResult> GetClusterCoverageAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("The cluster's name.")] string name,
        CancellationToken cancellationToken = default)
    {
        var result = await _clusters.CoverageAsync(McpEndpoint.Caller(context), name, cancellationToken);
        return result.Coverage is { } coverage ? ToolResult.Ok(ToolResult.Node(ClusterCoverageResponse.From(coverage)).AsObject()) : Refusal(result.Refused!);
    }

    [McpServerTool(Name = "create_cluster", Title = "Create a cluster", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Description("Create an empty cluster; fill it with add_to_cluster. Refused when the developer already has a cluster of that name.")]
    public async Task<CallToolResult> CreateClusterAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("1 to 64 letters, digits, '.', '_' or '-', starting with a letter or digit, and not 'all'.")] string name,
        CancellationToken cancellationToken = default) =>
        Answer(await _clusters.CreateAsync(McpEndpoint.Caller(context), name, cancellationToken));

    [McpServerTool(Name = "rename_cluster", Title = "Rename a cluster", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Description("Rename one of the developer's clusters. Its id and members stay. Refused when a cluster of the new name exists.")]
    public async Task<CallToolResult> RenameClusterAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("The cluster's name now.")] string name,
        [Description("The name it takes, by the rules of create_cluster.")] string new_name,
        CancellationToken cancellationToken = default) =>
        Answer(await _clusters.RenameAsync(McpEndpoint.Caller(context), name, new_name, cancellationToken));

    [McpServerTool(Name = "add_to_cluster", Title = "Add items to a cluster", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Add personal skills, personal agents, projects or a configuration to one of the developer's clusters. Every item is added or " +
        "none is. An item already in it is reported in unchanged. A project's own skill or agent cannot be added: add its project, which the " +
        "refusal offers. A cluster carries one configuration: adding another is refused (cluster-configuration-taken) naming the one it " +
        "carries as configuration; remove that first to replace it. A name that fits more than one item, or none, is refused with the candidates it may mean, each with kind, id, name and " +
        "nameIsUnique (when false, name it by its id). Answers the cluster afterwards, changed and unchanged.")]
    public async Task<CallToolResult> AddToClusterAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("The cluster's name.")] string cluster,
        [Description("The items to add, each { name, kind }.")] IReadOnlyList<ClusterItemText?> items,
        CancellationToken cancellationToken = default) =>
        Change(await _clusters.AddAsync(McpEndpoint.Caller(context), cluster, items, cancellationToken));

    [McpServerTool(Name = "remove_from_cluster", Title = "Remove items from a cluster", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Remove members from one of the developer's clusters; the items themselves are not touched. Names are looked up among the " +
        "members, and one that names no member is reported in unchanged. A name that fits more than one member is refused with the " +
        "candidates. Every item is removed or none is. Answers the cluster afterwards, changed and unchanged.")]
    public async Task<CallToolResult> RemoveFromClusterAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("The cluster's name.")] string cluster,
        [Description("The items to remove, each { name, kind }.")] IReadOnlyList<ClusterItemText?> items,
        CancellationToken cancellationToken = default) =>
        Change(await _clusters.RemoveAsync(McpEndpoint.Caller(context), cluster, items, cancellationToken));

    [McpServerTool(Name = "preview_delete_cluster", Title = "Preview deleting a cluster", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Say what delete_cluster would remove, changing nothing: id and name (the cluster's), members (each kind, id and name; they all stay), goes and " +
        "stays (in words), and confirm, the value delete_cluster needs. Show it to the developer before deleting.")]
    public async Task<CallToolResult> PreviewDeleteClusterAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("The cluster's name.")] string name,
        CancellationToken cancellationToken = default) =>
        DeleteResult.Preview(await _clusters.PreviewDeleteAsync(McpEndpoint.Caller(context), name, cancellationToken), Refusal, ClusterProblemTypes.UnknownCluster);

    [McpServerTool(Name = "delete_cluster", Title = "Delete a cluster", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false)]
    [Description("Delete one of the developer's clusters. It cannot be undone. Only the cluster goes: its skills, agents and projects stay in " +
        "the registry. Call preview_delete_cluster first and show the developer what goes. Refused, with nothing changed, unless confirm is " +
        "the cluster's full name. Answers deleted: true with what went.")]
    public async Task<CallToolResult> DeleteClusterAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("The cluster's name.")] string name,
        [Description("The cluster's full name, exactly as preview_delete_cluster's confirm gives it. A prefix or any other value is refused.")] string confirm,
        CancellationToken cancellationToken = default) =>
        DeleteResult.Deleted(await _clusters.DeleteAsync(McpEndpoint.Caller(context), name, confirm, cancellationToken), Refusal, ClusterProblemTypes.UnknownCluster);

    private static JsonObject Record(ClusterView cluster) => ToolResult.Node(ClusterResponse.From(cluster)).AsObject();

    private static CallToolResult Answer(ClusterResult result) => result.Cluster is { } cluster ? ToolResult.Ok(Record(cluster)) : Refusal(result);

    private static CallToolResult Change(ClusterResult result) => result.Cluster is { } cluster
        ? ToolResult.Ok(new JsonObject
        {
            ["cluster"] = Record(cluster),
            ["changed"] = ToolResult.Node(result.Changed.Select(i => new ClusterItemName(i.Kind, i.Name)).ToList()),
            ["unchanged"] = ToolResult.Node(result.Unchanged.Select(i => new ClusterItemName(i.Kind, i.Name)).ToList()),
        })
        : Refusal(result);

    // The HTTP API's problem for the same failure, with the item and its candidates when one item was refused.
    private static CallToolResult Refusal(ClusterResult result)
    {
        var message = result.Message!;
        var extra = result.Item is { } item
            ? new JsonObject
            {
                ["item"] = ToolResult.Node(new ClusterItemName(item.Kind, item.Name)),
                ["candidates"] = ToolResult.Node(result.Candidates.Select(c => new ClusterCandidateResponse(c.Item.Kind, c.Item.Id, c.Item.Name, c.NameIsUnique)).ToList()),
            }
            : null;
        if (extra is not null && result.Carried is { } carried)
            extra["configuration"] = ToolResult.Node(new ClusterMemberResponse(carried.Id, carried.Name));
        return result.Error switch
        {
            ClusterError.NotFound => ToolResult.Problem(ClusterProblemTypes.UnknownCluster, message, StatusCodes.Status404NotFound),
            ClusterError.NameTaken => ToolResult.Problem(ClusterProblemTypes.NameTaken, message, StatusCodes.Status409Conflict),
            ClusterError.ItemAmbiguous => ToolResult.Problem(ClusterProblemTypes.ItemAmbiguous, message, StatusCodes.Status409Conflict, extra),
            ClusterError.ItemInProject => ToolResult.Problem(ClusterProblemTypes.ItemInProject, message, StatusCodes.Status409Conflict, extra),
            ClusterError.ItemNotFound => ToolResult.Problem(ClusterProblemTypes.UnknownItem, message, StatusCodes.Status404NotFound, extra),
            ClusterError.ConfigurationTaken => ToolResult.Problem(ClusterProblemTypes.ConfigurationTaken, message, StatusCodes.Status409Conflict, extra),
            ClusterError.UnknownOwner => ToolResult.Problem(McpProblemTypes.SignInRequired, message, StatusCodes.Status401Unauthorized),
            _ => ToolResult.Invalid(message),
        };
    }
}
