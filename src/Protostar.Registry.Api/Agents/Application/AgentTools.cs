using System.ComponentModel;
using System.Text;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Protostar.Registry.Api.Common;
using Protostar.Registry.Api.Mcp;
using Protostar.Registry.Api.Projects;

namespace Protostar.Registry.Api.Agents;

/// <summary>The agent tools of the MCP endpoint (ADR 0007): each maps its arguments to <see cref="AgentQueryService"/> or <see cref="AgentWriteService"/> and shapes the answer.</summary>
[McpServerToolType]
public sealed class AgentTools
{
    private const string ScopeHelp =
        "Name the agent by id (from list_agents), or by name; when the name is both a personal and a project agent, pass personal: true for " +
        "the personal one, or project for a project one, or both to consider just those two. A name in more than one of the scopes asked is refused " +
        "with candidates, each with its id; the registry never picks one. A project names one project by the rule of every project argument; text that names none, or several, is refused " +
        "with unknown-project or ambiguous-project and the projects as candidates.";

    private const string IdHelp = "The agent's id, as list_agents shows it. It names one agent on its own: not given with name, project or personal.";

    private static readonly WriteProblems Problems = new(
        AgentProblemTypes.StaleVersion, AgentProblemTypes.UnknownAgent, AgentProblemTypes.AmbiguousAgent, AgentProblemTypes.NameTaken,
        AgentProblemTypes.Deleted, AgentProblemTypes.Renamed);

    private readonly AgentQueryService _agents;
    private readonly AgentWriteService _writes;
    private readonly AgentDeleteService _deletes;

    public AgentTools(AgentQueryService agents, AgentWriteService writes, AgentDeleteService deletes)
    {
        _agents = agents;
        _writes = writes;
        _deletes = deletes;
    }

    [McpServerTool(Name = "list_agents", Title = "List custom agents", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("List the developer's custom agents (Claude Code subagent definitions) in the registry, personal and of every project, or of one " +
        "project: each with id (kept through a rename or a move to another project), name, projectId and project (absent for a personal agent), version (the current one), description, path and updatedAt. " +
        "Read one with get_agent.")]
    public async Task<CallToolResult> ListAgentsAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("Only this project's agents: its name or id, or text in its name or origin.")] string? project = null,
        CancellationToken cancellationToken = default)
    {
        var (agents, refused) = await _agents.ListAsync(McpEndpoint.Caller(context), project, cancellationToken);
        if (refused is not null)
            return WriteResult.ProjectRefusal(refused);
        return ToolResult.Ok(ToolResult.Fitted("agents", [.. agents.Select(a => (JsonNode)new JsonObject
        {
            ["id"] = a.Id, ["name"] = a.Name, ["projectId"] = a.ProjectId, ["project"] = a.ProjectName, ["version"] = a.Version,
            ["description"] = a.Description, ["path"] = a.Path, ["updatedAt"] = a.UpdatedAt,
            ["provenance"] = ToolResult.Provenance(a.Provenance),
        })]));
    }

    [McpServerTool(Name = "create_agent", Title = "Create a custom agent", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Description("Create a new custom agent in the registry, personal or in a project, as version 1, from its Markdown file: front matter with name " +
        "and description (and optionally tools, model), then the system prompt. Refused when the name is in use in that scope, or was deleted or " +
        "renamed away. Text containing [redacted: is refused: it comes only from a redacted read. Machines get the agent on their next sync.")]
    public async Task<CallToolResult> CreateAgentAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("The agent's whole Markdown file, starting with its front matter.")] string content,
        [Description("The project to create it in: its name or id, or text in its name or origin. A personal agent when left out.")] string? project = null,
        CancellationToken cancellationToken = default) =>
        WriteResult.From(await _writes.CreateAsync(McpEndpoint.Caller(context), content, project, cancellationToken), Problems);

    [McpServerTool(Name = "edit_agent", Title = "Edit a custom agent", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Description("Edit one of the developer's custom agents, making a new version. Give base_version (the version get_agent showed) and edits: " +
        "replacements, each old_text found exactly once in the text get_agent returned. Secrets you saw as [redacted:...] are kept as they are " +
        "stored: an old_text may not cover a marker, and new text may not contain [redacted:. content replaces the whole file instead, only when it " +
        "holds no redacted secret. A changed name: line is refused; use rename_agent. Refused when the agent changed since base_version: read it " +
        "again. " + ScopeHelp)]
    public async Task<CallToolResult> EditAgentAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("The version the edit was made on, from get_agent.")] int base_version,
        [Description("Replacements, each { old_text, new_text }, all matched in the text as read. Not given with content.")] IReadOnlyList<EditArgument>? edits = null,
        [Description("The whole new file. Only for a file with no [redacted:...] marker. Not given with edits.")] string? content = null,
        [Description("The agent's project: its name or id, or text in its name or origin. Needed only when the name is in several scopes.")] string? project = null,
        [Description("True for the personal agent of that name. With project too, both are considered. Defaults to false.")] bool personal = false,
        [Description("The agent's name. Not given with id.")] string? name = null,
        [Description(IdHelp)] string? id = null,
        CancellationToken cancellationToken = default) =>
        WriteResult.From(
            await _writes.EditAsync(McpEndpoint.Caller(context), id, name, project, personal, base_version, WriteResult.Replacements(edits), content, cancellationToken),
            Problems);

    [McpServerTool(Name = "rename_agent", Title = "Rename a custom agent", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Description("Rename one of the developer's custom agents, keeping its versions, and store its file with the new name: line as the next version, in one step. The old name stays reserved, so no machine's old copy brings it " +
        "back; machines install it under the new name on their next sync. " + ScopeHelp)]
    public async Task<CallToolResult> RenameAgentAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("The name it takes.")] string new_name,
        [Description("The agent's name now. Not given with id.")] string? name = null,
        [Description("The agent's project: its name or id, or text in its name or origin. Needed only when the name is in several scopes.")] string? project = null,
        [Description("True for the personal agent of that name. With project too, both are considered. Defaults to false.")] bool personal = false,
        [Description(IdHelp + " A rename keeps it.")] string? id = null,
        CancellationToken cancellationToken = default) =>
        WriteResult.From(await _writes.RenameAsync(McpEndpoint.Caller(context), id, name, project, personal, new_name, cancellationToken), Problems);

    [McpServerTool(Name = "get_agent", Title = "Read a custom agent", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Read one of the developer's custom agents (a Claude Code subagent definition) as the registry has it, with secrets redacted: id, name, " +
        "project, version, description, path (in the agents folder), pushedAt and content, the whole Markdown file with its front matter. Find agents " +
        "with search, kind agent, or get_session_agents (its currentName). When the name is both a personal and a project agent, pass personal: true " +
        "for the personal one, or project for a project one; or name it by id alone. To change it, pass this version to edit_agent as base_version.")]
    public async Task<CallToolResult> GetAgentAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("The agent's name, as search shows it. Not given with id.")] string? name = null,
        [Description("The agent's project: its name or id, or text in its name or origin. Needed only when the name is both a personal and a project agent, or in several projects.")] string? project = null,
        [Description("True to read the personal agent of that name (in ~/.claude/agents), never a project one. With project too, both are considered. Defaults to false.")] bool personal = false,
        [Description("The version to read. The current one when left out.")] int? version = null,
        [Description(IdHelp)] string? id = null,
        CancellationToken cancellationToken = default)
    {
        var read = await _agents.ReadAsync(McpEndpoint.Caller(context), id, name, project, personal, version, cancellationToken);
        return read.Outcome switch
        {
            AgentReadOutcome.Found => ToolResult.Ok(Record(read.Content!, read.ProjectName)),
            _ => Refusal(read.Outcome, read.Message!, read.Candidates, read.Project),
        };
    }

    [McpServerTool(Name = "preview_delete_agent", Title = "Preview deleting a custom agent", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Say what delete_agent would remove, changing nothing: name, projectId, project, versions (how many go), currentVersion, bytes, " +
        "clusters (which it leaves), nameStaysReserved, goes and stays (in words), and confirm, the value delete_agent needs. Show it to the " +
        "developer before deleting. " + ScopeHelp)]
    public async Task<CallToolResult> PreviewDeleteAgentAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("The agent's name, as list_agents shows it. Not given with id.")] string? name = null,
        [Description("The agent's project: its name or id, or text in its name or origin. Needed only when the name is in several scopes.")] string? project = null,
        [Description("True for the personal agent of that name. With project too, both are considered. Defaults to false.")] bool personal = false,
        [Description(IdHelp)] string? id = null,
        CancellationToken cancellationToken = default) =>
        DeleteResult.Preview(
            await _deletes.PreviewAsync(McpEndpoint.Caller(context), id, name, project, personal, cancellationToken), FindRefusal, AgentProblemTypes.UnknownAgent);

    [McpServerTool(Name = "delete_agent", Title = "Delete a custom agent", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false)]
    [Description("Delete one of the developer's custom agents from the registry with every version. It cannot be undone. It leaves its " +
        "clusters, and its name stays reserved, so no machine's file is pushed back; files on machines are not deleted. Call " +
        "preview_delete_agent first and show the developer what goes. Refused, with nothing changed, unless confirm is the agent's full name. " +
        "Answers deleted: true with what went. " + ScopeHelp)]
    public async Task<CallToolResult> DeleteAgentAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("The agent's full name, exactly as preview_delete_agent's confirm gives it: the name, or for a project's agent its project's " +
            "name, '/', and the name. A prefix or any other value is refused.")] string confirm,
        [Description("The agent's project: its name or id, or text in its name or origin. Needed only when the name is in several scopes.")] string? project = null,
        [Description("True for the personal agent of that name. With project too, both are considered. Defaults to false.")] bool personal = false,
        [Description("The agent's name, as list_agents shows it. Not given with id.")] string? name = null,
        [Description(IdHelp + " The confirm is still its full name.")] string? id = null,
        CancellationToken cancellationToken = default) =>
        DeleteResult.Deleted(
            await _deletes.DeleteAsync(McpEndpoint.Caller(context), id, name, project, personal, confirm, cancellationToken), FindRefusal, AgentProblemTypes.UnknownAgent);

    private static CallToolResult FindRefusal(AgentFind find) => Refusal(find.Outcome, find.Message!, find.Candidates, find.Project);

    // The refusal of a name or id that found no one agent: candidates in the shape GET /v1/agents/lookup refuses with (registry#181);
    // agents is the same list with each candidate's get_agent arguments, kept for agents that read it.
    private static CallToolResult Refusal(AgentReadOutcome outcome, string message, IReadOnlyList<AgentSummary> candidates, ProjectFind? project) => outcome switch
    {
        AgentReadOutcome.Invalid => ToolResult.Invalid(message),
        AgentReadOutcome.UnknownProject or AgentReadOutcome.AmbiguousProject => WriteResult.ProjectRefusal(project!),
        AgentReadOutcome.Ambiguous => ToolResult.Problem(
            AgentProblemTypes.AmbiguousAgent, message, StatusCodes.Status409Conflict,
            new JsonObject
            {
                ["candidates"] = NameCandidate.Json(AgentCandidates.Of(candidates)),
                ["agents"] = new JsonArray([.. candidates.Select(Candidate)]),
            }),
        _ => ToolResult.Problem(AgentProblemTypes.UnknownAgent, message, StatusCodes.Status404NotFound,
            candidates.Count == 0 ? null : new JsonObject { ["candidates"] = NameCandidate.Json(AgentCandidates.Of(candidates)) }),
    };

    [McpServerTool(Name = "get_agent_template", Title = "Start a new custom agent", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("The file a new custom agent starts from, as the registry defines it: front matter naming it and an empty description. " +
        "Fill in the description and the agent's instructions, then pass it to create_agent. Refused when the name cannot name an agent.")]
    public CallToolResult GetAgentTemplate(
        RequestContext<CallToolRequestParams> context,
        [Description("The new agent's name.")] string name)
    {
        var template = _agents.Template(McpEndpoint.Caller(context), name);
        return template.Content is { } content
            ? ToolResult.Ok(new JsonObject { ["name"] = template.Name, ["content"] = content })
            : ToolResult.Invalid(template.Problem!);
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
            ["id"] = agent.Id, ["name"] = agent.Name, ["projectId"] = agent.ProjectId, ["project"] = agent.ProjectName, ["version"] = agent.Version,
            ["arguments"] = arguments,
        };
    }

    private static JsonObject Record(AgentVersionContent agent, string? projectName) => ToolResult.Cut(
        new JsonObject
        {
            ["id"] = agent.Id, ["name"] = agent.Name, ["projectId"] = agent.ProjectId, ["project"] = projectName, ["version"] = agent.Version,
            ["description"] = agent.Description, ["path"] = agent.Path, ["pushedAt"] = agent.PushedAt,
            ["content"] = Encoding.UTF8.GetString(agent.Content),
        },
        "content",
        ToolResult.MaxChars);
}
