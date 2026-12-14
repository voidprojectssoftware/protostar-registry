using System.ComponentModel;
using System.Text;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Protostar.Registry.Api.Mcp;

namespace Protostar.Registry.Api.Agents;

/// <summary>The <c>get_agent</c> tool of the MCP endpoint: maps its arguments to <see cref="AgentQueryService.ReadAsync"/> and shapes the file.</summary>
[McpServerToolType]
public sealed class AgentTools
{
    private readonly AgentQueryService _agents;

    public AgentTools(AgentQueryService agents) => _agents = agents;

    [McpServerTool(Name = "get_agent", Title = "Read a custom agent", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Read one of the developer's custom agents (a Claude Code subagent definition) as the registry has it, with secrets redacted: name, " +
        "project, version, description, path (in the agents folder), pushedAt and content, the whole Markdown file with its front matter. Find agents " +
        "with search, kind agent, or get_session_agents (its currentName). When the name is both a personal and a project agent, pass personal: true " +
        "for the personal one, or project for a project one. Read-only: installing an agent is done with the protostar CLI.")]
    public async Task<CallToolResult> GetAgentAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("The agent's name, as search shows it.")] string name,
        [Description("The agent's project: its id, or text in its name. Needed only when the name is both a personal and a project agent, or in several projects.")] string? project = null,
        [Description("True to read the personal agent of that name (in ~/.claude/agents), never a project one. Not given with project. Defaults to false.")] bool personal = false,
        [Description("The version to read. The current one when left out.")] int? version = null,
        CancellationToken cancellationToken = default)
    {
        var read = await _agents.ReadAsync(McpEndpoint.Caller(context), name, project, personal, version, cancellationToken);
        return read.Outcome switch
        {
            AgentReadOutcome.Found => ToolResult.Ok(Record(read.Content!, read.ProjectName)),
            AgentReadOutcome.Invalid => ToolResult.Invalid(read.Message!),
            AgentReadOutcome.Ambiguous => ToolResult.Problem(
                AgentProblemTypes.AmbiguousAgent, read.Message!, StatusCodes.Status409Conflict,
                new JsonObject { ["agents"] = new JsonArray([.. read.Candidates.Select(Candidate)]) }),
            _ => ToolResult.Problem(AgentProblemTypes.UnknownAgent, read.Message!, StatusCodes.Status404NotFound),
        };
    }

    // One candidate, with the get_agent `arguments` that read it; a project is named by id, since one project's name may be text in another's.
    private static JsonNode Candidate(AgentSummary agent)
    {
        var arguments = new JsonObject { ["name"] = agent.Name };
        if (agent.ProjectId is { } projectId)
            arguments["project"] = projectId.ToString();
        else
            arguments["personal"] = true;

        return new JsonObject
        {
            ["name"] = agent.Name, ["projectId"] = agent.ProjectId, ["project"] = agent.ProjectName, ["version"] = agent.Version,
            ["arguments"] = arguments,
        };
    }

    private static JsonObject Record(AgentVersionContent agent, string? projectName) => ToolResult.Cut(
        new JsonObject
        {
            ["name"] = agent.Name, ["projectId"] = agent.ProjectId, ["project"] = projectName, ["version"] = agent.Version,
            ["description"] = agent.Description, ["path"] = agent.Path, ["pushedAt"] = agent.PushedAt,
            ["content"] = Encoding.UTF8.GetString(agent.Content),
        },
        "content",
        ToolResult.MaxChars);
}
