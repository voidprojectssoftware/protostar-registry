using System.ComponentModel;
using System.Text;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Protostar.Registry.Api.Common;
using Protostar.Registry.Api.Mcp;

namespace Protostar.Registry.Api.Skills;

/// <summary>The skill tools of the MCP endpoint (ADR 0007): each maps its arguments to <see cref="SkillQueryService"/> or <see cref="SkillWriteService"/> and shapes the answer.</summary>
[McpServerToolType]
public sealed class SkillTools
{
    private const string ScopeHelp =
        "Name the skill by id (from list_skills), or by name; when the name is both a global and a project skill, pass global: true for the " +
        "global one, or project for a project one, or both to consider just those two. A name in more than one of the scopes asked is refused with " +
        "candidates, each with its id; the registry never picks one. A project names one project by the rule of every project argument; text that names none, or several, is refused " +
        "with unknown-project or ambiguous-project and the projects as candidates.";

    private const string IdHelp = "The skill's id, as list_skills shows it. It names one skill on its own: not given with name, project or global.";

    private static readonly WriteProblems Problems = new(
        SkillProblemTypes.StaleVersion, SkillProblemTypes.UnknownSkill, SkillProblemTypes.AmbiguousSkill, SkillProblemTypes.NameTaken,
        SkillProblemTypes.Deleted, SkillProblemTypes.Renamed);

    private readonly SkillQueryService _queries;
    private readonly SkillWriteService _writes;
    private readonly SkillDeleteService _deletes;

    public SkillTools(SkillQueryService queries, SkillWriteService writes, SkillDeleteService deletes)
    {
        _queries = queries;
        _writes = writes;
        _deletes = deletes;
    }

    [McpServerTool(Name = "list_skills", Title = "List skills", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("List the developer's skills in the registry, global and of every project, or of one project: each with id (kept through a rename " +
        "or a move to another project), name, projectId and project (absent for a global skill), version (the current one), description, updatedAt and fileCount. Read one with get_skill.")]
    public async Task<CallToolResult> ListSkillsAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("Only this project's skills: its name or id, or text in its name or origin.")] string? project = null,
        CancellationToken cancellationToken = default)
    {
        var (skills, refused) = await _queries.ListAsync(McpEndpoint.Caller(context), project, cancellationToken);
        if (refused is not null)
            return WriteResult.ProjectRefusal(refused);
        return ToolResult.Ok(ToolResult.Fitted("skills", [.. skills.Select(s => (JsonNode)new JsonObject
        {
            ["id"] = s.Id, ["name"] = s.Name, ["projectId"] = s.ProjectId, ["project"] = s.ProjectName, ["version"] = s.Version,
            ["description"] = s.Description, ["updatedAt"] = s.UpdatedAt, ["fileCount"] = s.FileCount,
            ["provenance"] = ToolResult.Provenance(s.Provenance),
        })]));
    }

    [McpServerTool(Name = "get_skill", Title = "Read a skill", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Read one of the developer's skills as the registry has it, with secrets redacted as [redacted:<type>]: id, name, projectId, project, " +
        "version, description, pushedAt, files (every file's path, size and whether it is binary) and the text of one file, SKILL.md unless path " +
        "names another. " + ScopeHelp + " To change it, pass this version to edit_skill as base_version.")]
    public async Task<CallToolResult> GetSkillAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("The skill's name, as list_skills shows it. Not given with id.")] string? name = null,
        [Description("The skill's project: its name or id, or text in its name or origin. Needed only when the name is in several scopes.")] string? project = null,
        [Description("True for the global skill of that name, never a project one. With project too, both are considered. Defaults to false.")] bool global = false,
        [Description("The version to read. The current one when left out.")] int? version = null,
        [Description("The file whose text to return, relative to the skill's root. SKILL.md when left out.")] string? path = null,
        [Description(IdHelp)] string? id = null,
        CancellationToken cancellationToken = default)
    {
        var read = await _queries.ReadAsync(McpEndpoint.Caller(context), id, name, project, global, version, path, cancellationToken);
        if (read.Content is not { } content)
            return FindRefusal(read.Find);

        var file = read.File!;
        return ToolResult.Ok(ToolResult.Cut(
            new JsonObject
            {
                ["id"] = content.Id, ["name"] = content.Name, ["projectId"] = content.ProjectId, ["project"] = read.Find.Skill!.ProjectName, ["version"] = content.Version,
                ["description"] = content.Description, ["pushedAt"] = content.PushedAt,
                ["files"] = new JsonArray([.. content.Files.Select(f => (JsonNode)new JsonObject { ["path"] = f.Path, ["size"] = f.Size, ["binary"] = f.Binary })]),
                ["path"] = file.Path, ["content"] = Encoding.UTF8.GetString(file.Content),
            },
            "content",
            ToolResult.MaxChars));
    }

    [McpServerTool(Name = "create_skill", Title = "Create a skill", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Description("Create a new skill in the registry from its files, global or in a project, as version 1. SKILL.md is required: front matter with " +
        "name (the same as name) and description, then the instructions. Refused when the name is in use in that scope, or was deleted or renamed " +
        "away (its name stays reserved). Text containing [redacted: is refused: it comes only from a redacted read. Machines get the skill on their next sync.")]
    public async Task<CallToolResult> CreateSkillAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("The skill's name.")] string name,
        [Description("The skill's files, each { path, text }, path relative to the skill's root with / separators. SKILL.md is required.")] IReadOnlyList<SkillFileArgument> files,
        [Description("The project to create it in: its name or id, or text in its name or origin. A global skill when left out.")] string? project = null,
        CancellationToken cancellationToken = default)
    {
        var write = await _writes.CreateAsync(
            McpEndpoint.Caller(context), name, project, files?.Select(f => new SkillTextFile(f.Path, f.Text)).ToList(), cancellationToken);
        return WriteResult.From(write, Problems);
    }

    [McpServerTool(Name = "edit_skill", Title = "Edit a skill", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Description("Edit one file of one of the developer's skills, making a new version; every other file is carried over. Give base_version (the " +
        "version get_skill showed) and edits: replacements, each old_text found exactly once in the text get_skill returned. Secrets you saw as " +
        "[redacted:...] are kept as they are stored: an old_text may not cover a marker, and new text may not contain [redacted:. content replaces " +
        "the whole file instead, only when it holds no redacted secret. A changed name: line is refused; use rename_skill. Refused when the skill " +
        "changed since base_version: read it again. " + ScopeHelp)]
    public async Task<CallToolResult> EditSkillAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("The version the edit was made on, from get_skill.")] int base_version,
        [Description("Replacements, each { old_text, new_text }, all matched in the text as read. Not given with content.")] IReadOnlyList<EditArgument>? edits = null,
        [Description("The whole new text of the file. Only for a file with no [redacted:...] marker. Not given with edits.")] string? content = null,
        [Description("The file to edit, relative to the skill's root. SKILL.md when left out.")] string? path = null,
        [Description("The skill's project: its name or id, or text in its name or origin. Needed only when the name is in several scopes.")] string? project = null,
        [Description("True for the global skill of that name. With project too, both are considered. Defaults to false.")] bool global = false,
        [Description("The skill's name. Not given with id.")] string? name = null,
        [Description(IdHelp)] string? id = null,
        CancellationToken cancellationToken = default)
    {
        var write = await _writes.EditAsync(
            McpEndpoint.Caller(context), id, name, project, global, base_version, path, WriteResult.Replacements(edits), content, cancellationToken);
        return WriteResult.From(write, Problems);
    }

    [McpServerTool(Name = "rename_skill", Title = "Rename a skill", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Description("Rename one of the developer's skills, keeping its versions, and store its SKILL.md with the new name: line as the next version, in one step. " +
        "The old name stays reserved, so no machine's old copy brings it back; machines rename their copies on their next sync. " + ScopeHelp)]
    public async Task<CallToolResult> RenameSkillAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("The name it takes.")] string new_name,
        [Description("The skill's name now. Not given with id.")] string? name = null,
        [Description("The skill's project: its name or id, or text in its name or origin. Needed only when the name is in several scopes.")] string? project = null,
        [Description("True for the global skill of that name. With project too, both are considered. Defaults to false.")] bool global = false,
        [Description(IdHelp + " A rename keeps it.")] string? id = null,
        CancellationToken cancellationToken = default) =>
        WriteResult.From(await _writes.RenameAsync(McpEndpoint.Caller(context), id, name, project, global, new_name, cancellationToken), Problems);

    [McpServerTool(Name = "preview_delete_skill", Title = "Preview deleting a skill", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Say what delete_skill would remove, changing nothing: name, projectId, project, versions (how many go), currentVersion, files, " +
        "bytes, clusters (which it leaves), nameStaysReserved, goes and stays (in words), and confirm, the value delete_skill needs. Show it to " +
        "the developer before deleting. " + ScopeHelp)]
    public async Task<CallToolResult> PreviewDeleteSkillAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("The skill's name, as list_skills shows it. Not given with id.")] string? name = null,
        [Description("The skill's project: its name or id, or text in its name or origin. Needed only when the name is in several scopes.")] string? project = null,
        [Description("True for the global skill of that name. With project too, both are considered. Defaults to false.")] bool global = false,
        [Description(IdHelp)] string? id = null,
        CancellationToken cancellationToken = default) =>
        DeleteResult.Preview(
            await _deletes.PreviewAsync(McpEndpoint.Caller(context), id, name, project, global, cancellationToken), FindRefusal, SkillProblemTypes.UnknownSkill);

    [McpServerTool(Name = "delete_skill", Title = "Delete a skill", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false)]
    [Description("Delete one of the developer's skills from the registry with every version and file. It cannot be undone. It leaves its " +
        "clusters, and its name stays reserved, so no machine's copy is pushed back; copies on machines are not deleted. Call " +
        "preview_delete_skill first and show the developer what goes. Refused, with nothing changed, unless confirm is the skill's full name. " +
        "Answers deleted: true with what went. " + ScopeHelp)]
    public async Task<CallToolResult> DeleteSkillAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("The skill's full name, exactly as preview_delete_skill's confirm gives it: the name, or for a project's skill its project's " +
            "name, '/', and the name. A prefix or any other value is refused.")] string confirm,
        [Description("The skill's project: its name or id, or text in its name or origin. Needed only when the name is in several scopes.")] string? project = null,
        [Description("True for the global skill of that name. With project too, both are considered. Defaults to false.")] bool global = false,
        [Description("The skill's name, as list_skills shows it. Not given with id.")] string? name = null,
        [Description(IdHelp + " The confirm is still its full name.")] string? id = null,
        CancellationToken cancellationToken = default) =>
        DeleteResult.Deleted(
            await _deletes.DeleteAsync(McpEndpoint.Caller(context), id, name, project, global, confirm, cancellationToken), FindRefusal, SkillProblemTypes.UnknownSkill);

    // The refusal of a name or id that found no one skill: candidates in the shape GET /v1/skills/lookup refuses with (registry#181);
    // skills is the same list under its older name, kept for agents that read it.
    private static CallToolResult FindRefusal(SkillFind find) => find.Outcome switch
    {
        SkillFindOutcome.Invalid => ToolResult.Invalid(find.Message!),
        SkillFindOutcome.UnknownProject or SkillFindOutcome.AmbiguousProject => WriteResult.ProjectRefusal(find.Project!),
        SkillFindOutcome.Ambiguous => ToolResult.Problem(
            SkillProblemTypes.AmbiguousSkill, find.Message!, StatusCodes.Status409Conflict,
            new JsonObject { ["candidates"] = NameCandidate.Json(find.NameCandidates), ["skills"] = NameCandidate.Json(find.NameCandidates) }),
        _ => ToolResult.Problem(SkillProblemTypes.UnknownSkill, find.Message!, StatusCodes.Status404NotFound,
            find.Candidates.Count == 0 ? null : new JsonObject { ["candidates"] = NameCandidate.Json(find.NameCandidates) }),
    };

    [McpServerTool(Name = "get_skill_template", Title = "Start a new skill", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("The files a new skill starts from, as the registry defines them: SKILL.md with front matter naming it and an empty " +
        "description. Fill in the description and instructions, then pass the files to create_skill. Refused when the name cannot name a skill.")]
    public CallToolResult GetSkillTemplate(
        RequestContext<CallToolRequestParams> context,
        [Description("The new skill's name.")] string name)
    {
        var template = _queries.Template(McpEndpoint.Caller(context), name);
        return template.Files is { } files
            ? ToolResult.Ok(new JsonObject
            {
                ["name"] = template.Name,
                ["files"] = new JsonArray([.. files.Select(f => (JsonNode)new JsonObject { ["path"] = f.Path, ["text"] = f.Text })]),
            })
            : ToolResult.Invalid(template.Problem!);
    }
}

/// <summary>One file of a skill as <c>create_skill</c> takes it.</summary>
public sealed record SkillFileArgument(
    [property: Description("The path relative to the skill's root, with / separators, for example SKILL.md or reference/api.md.")] string? Path,
    [property: Description("The file's text.")] string? Text);
