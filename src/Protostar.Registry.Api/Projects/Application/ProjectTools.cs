using System.ComponentModel;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Protostar.Registry.Api.Mcp;
using Protostar.Registry.Api.Memory;

namespace Protostar.Registry.Api.Projects;

/// <summary>The project tools of the MCP endpoint (ADR 0007): list and rename projects, and link or unlink a folder, through <see cref="ProjectService"/>.</summary>
/// <remarks>
/// The registry cannot see a machine, so a folder is one it knows from a backed-up session, named by machine and path as
/// <c>list_projects</c> shows it; the link is the one <c>protostar project link</c> makes from that folder.
/// </remarks>
[McpServerToolType]
public sealed class ProjectTools
{
    private const string FolderHelp =
        "A folder is named by its machine (id or name) and its path, as list_projects shows them; only a folder a session was backed up " +
        "from can be named. The folder's sessions move with it, and so do its project skills and agents; when the destination already " +
        "has one of the same name, nothing changes. On a link its memory files move too, a file at a path the destination already has " +
        "merging into that file; an unlink moves no memory back.";

    private readonly ProjectService _projects;

    public ProjectTools(ProjectService projects) => _projects = projects;

    [McpServerTool(Name = "list_projects", Title = "List projects", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("List the developer's projects by name: each with id, name (short and unique, chosen by the developer), origin (the " +
        "remote or folder it was seen from, display only), createdAt, and folders: every folder on every machine its sessions came from " +
        "(machineId, machine, folder, lastBackedUpAt, linked when the developer linked it rather than the registry recognising it). A " +
        "project is one repo on every machine, or one folder outside git. Use a project's name or id wherever a tool takes project.")]
    public async Task<CallToolResult> ListProjectsAsync(RequestContext<CallToolRequestParams> context, CancellationToken cancellationToken = default) =>
        ToolResult.Ok(ToolResult.Fitted("projects", [.. (await _projects.ListAsync(McpEndpoint.Caller(context), cancellationToken)).Select(p => ToolResult.Node(p))]));

    [McpServerTool(Name = "rename_project", Title = "Rename a project", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Give one of the developer's projects a new short name: " + ProjectName.Rule + ". Refused with project-name-taken when " +
        "another of their projects has it, naming that project. The old name stops working at once; the id never changes. Answers " +
        "outcome (renamed or unchanged) and the project.")]
    public async Task<CallToolResult> RenameProjectAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("The project: its name or id, or its whole origin.")] string project,
        [Description("The new name.")] string name,
        CancellationToken cancellationToken = default)
    {
        var result = await _projects.RenameAsync(McpEndpoint.Caller(context), project, name, cancellationToken);
        return result.Failure switch
        {
            null => ToolResult.Ok(ToolResult.Node(new ProjectRenameResponse(result.Outcome, result.Project!)).AsObject()),
            ProjectRenameFailure.UnknownProject => ToolResult.Problem(MemoryProblemTypes.UnknownProject, result.Error!, StatusCodes.Status404NotFound),
            ProjectRenameFailure.NameTaken => ToolResult.Problem(ProjectProblemTypes.NameTaken, result.Error!, StatusCodes.Status409Conflict,
                new JsonObject { ["projectId"] = result.TakenBy!.ProjectId, ["name"] = result.TakenBy.Name }),
            ProjectRenameFailure.Busy => ToolResult.Problem(ProjectProblemTypes.NameTaken, result.Error!, StatusCodes.Status409Conflict),
            _ => ToolResult.Invalid(result.Error!),
        };
    }

    [McpServerTool(Name = "link_project", Title = "Link a folder to a project", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Description("Link a folder on one of the developer's machines to a project, so it belongs to that project until unlinked: for a fork " +
        "or a folder outside git the registry filed apart. " + FolderHelp + " Answers outcome, the project the folder belongs to now, " +
        "movedSkills, movedAgents, and movedMemory and mergedMemory (each file's id and path; a merged MEMORY.md may need tidying).")]
    public async Task<CallToolResult> LinkProjectAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("The folder's machine: its id, or its name.")] string machine,
        [Description("The folder's path, as list_projects shows it.")] string folder,
        [Description("The project to link it to: its name or id, or text in its name or origin.")] string project,
        CancellationToken cancellationToken = default) =>
        Answer(await _projects.LinkFolderAsync(McpEndpoint.Caller(context), machine, folder, project, cancellationToken));

    [McpServerTool(Name = "unlink_project", Title = "Unlink a folder", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Description("Unlink a folder on one of the developer's machines, so it belongs where it would on its own; a fork that shares a " +
        "project by its upstream's history and has no link is given a project of its own instead. " + FolderHelp + " Answers outcome " +
        "(unlinked, separated or nothingToUnlink), the project the folder belongs to now, and movedSkills and movedAgents.")]
    public async Task<CallToolResult> UnlinkProjectAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("The folder's machine: its id, or its name.")] string machine,
        [Description("The folder's path, as list_projects shows it.")] string folder,
        CancellationToken cancellationToken = default) =>
        Answer(await _projects.UnlinkFolderAsync(McpEndpoint.Caller(context), machine, folder, cancellationToken));

    private static CallToolResult Answer(ProjectLinkResult result)
    {
        if (result.Failure is null)
            return ToolResult.Ok(ToolResult.Node(ProjectLinkResponse.From(result)).AsObject());

        var message = result.Error!;
        var projects = new JsonObject
        {
            ["projects"] = new JsonArray([.. result.Choices.Select(p => (JsonNode)new JsonObject { ["projectId"] = p.ProjectId, ["project"] = p.Name })]),
            ["candidates"] = WriteResult.Candidates(result.Choices),
        };
        var folders = new JsonObject
        {
            ["folders"] = new JsonArray([.. result.Folders.Select(f => (JsonNode)new JsonObject
            {
                ["machineId"] = f.MachineId, ["machine"] = f.MachineName, ["folder"] = f.Folder, ["projectId"] = f.ProjectId,
            })]),
        };
        return result.Failure switch
        {
            ProjectLinkFailure.UnknownProject => ToolResult.Problem(MemoryProblemTypes.UnknownProject, message, StatusCodes.Status404NotFound, projects),
            ProjectLinkFailure.AmbiguousProject => ToolResult.Problem(MemoryProblemTypes.AmbiguousProject, message, StatusCodes.Status409Conflict, projects),
            ProjectLinkFailure.SkillNameClash or ProjectLinkFailure.AgentNameClash => ToolResult.Problem(ProjectProblemTypes.NameClash, message, StatusCodes.Status409Conflict),
            ProjectLinkFailure.ChangedMeanwhile => ToolResult.Problem(ProjectProblemTypes.ChangedMeanwhile, message, StatusCodes.Status409Conflict),
            ProjectLinkFailure.UnknownFolder => ToolResult.Problem(ProjectProblemTypes.UnknownFolder, message, StatusCodes.Status404NotFound, folders),
            ProjectLinkFailure.AmbiguousFolder => ToolResult.Problem(ProjectProblemTypes.AmbiguousFolder, message, StatusCodes.Status409Conflict, folders),
            _ => ToolResult.Invalid(message),
        };
    }
}
