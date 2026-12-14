using System.ComponentModel;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Protostar.Registry.Api.Common;
using Protostar.Registry.Api.Mcp;

namespace Protostar.Registry.Api.Search;

/// <summary>The <c>search</c> tool of the MCP endpoint: maps its arguments to <see cref="SearchService"/> and shapes the hits as the CLI's local server did.</summary>
[McpServerToolType]
public sealed class SearchTools
{
    private readonly SearchService _search;

    public SearchTools(SearchService search) => _search = search;

    [McpServerTool(Name = "search", Title = "Search history and memory", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Search the developer's backed-up sessions and memory, from every project and machine, by what they say. Returns hits best first: " +
        "kind (session or memory), id (the session's id, for get_session, or the memory file's, for get_memory), key (a session's harness " +
        "key), project, machineName, date and a snippet with each match between « and ». " +
        "With kind agent, searches the developer's custom agents (Claude Code subagent definitions) by what they do instead: each hit has name, " +
        "version, description, project and id, for get_agent. Secrets are redacted by the registry.")]
    public async Task<CallToolResult> SearchAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("The words to find. All are required; \"quoted words\" are a phrase, `or` gives an alternative, -word excludes.")] string query,
        [Description("Only `session` (sessions and their subagents) or `memory`; or `agent` for custom agents, which are searched only then. Sessions and memory when left out.")] string? kind = null,
        [Description("Only this project: its name or id, or text in its name or origin. Text that fits several projects is refused with them as candidates.")] string? project = null,
        [Description("How many hits, 1 to 100. Defaults to 20.")] int limit = 20,
        CancellationToken cancellationToken = default)
    {
        var result = await _search.SearchForAgentAsync(McpEndpoint.Caller(context), new SearchQuery(query, kind, project, limit), cancellationToken);
        if (result.ProjectRefused is { } refused)
            return WriteResult.ProjectRefusal(refused);
        return result.Hits is { } hits
            ? ToolResult.Ok(ToolResult.Fitted("hits", [.. hits.Select(Record)]))
            : ToolResult.Invalid(result.Problem!);
    }

    // A hit as the CLI's `search --json` prints it: the id of what matched as `id` (ADR 0009), a session's harness key as `key` and its
    // parent's as `parentKey`, the project's name as `project`.
    private static JsonNode Record(SearchHit hit) => ToolResult.Node(new HitRecord(
        hit.Kind, hit.Id, hit.Key, hit.Harness, hit.ParentKey, hit.Title, hit.Path, hit.Name, hit.Version, hit.Description, hit.ProjectId, hit.ProjectName,
        hit.MachineId, hit.MachineName, hit.Date, hit.Snippet, hit.Provenance));

    private sealed record HitRecord(
        SearchSource Kind, Guid Id, string? Key, string? Harness, string? ParentKey, string? Title, string? Path, string? Name, int? Version,
        string? Description, Guid? ProjectId, string? Project, Guid? MachineId, string? MachineName, DateTimeOffset? Date, string Snippet,
        Provenance? Provenance);
}
