using System.ComponentModel;
using System.Text;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Protostar.Registry.Api.Mcp;

namespace Protostar.Registry.Api.Memory;

/// <summary>The memory tools of the MCP endpoint (ADR 0007): each maps its arguments to <see cref="MemoryService"/> or <see cref="MemoryWriteService"/> and shapes the answer.</summary>
[McpServerToolType]
public sealed class MemoryTools
{
    private static readonly WriteProblems Problems = new(
        MemoryProblemTypes.StaleVersion, MemoryProblemTypes.UnknownFile, null, MemoryProblemTypes.FileExists, null, null);

    private readonly MemoryService _memory;
    private readonly MemoryWriteService _writes;
    private readonly MemoryDeleteService _deletes;
    private readonly MemoryAnswerService _answers;

    public MemoryTools(MemoryService memory, MemoryWriteService writes, MemoryDeleteService deletes, MemoryAnswerService answers)
    {
        _memory = memory;
        _writes = writes;
        _deletes = deletes;
        _answers = answers;
    }

    [McpServerTool(Name = "list_memory", Title = "List memory", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("List the memory files the developer's agents keep, for every project that has memory or for one, without content: each project " +
        "with its files, and each file with its id, its versions (newest first: version, the machineId that wrote it, createdAt, and writtenAt: when it was written " +
        "on that machine, or createdAt when that machine did not say) and which " +
        "machine's copy holds which version (copies: machineName, folder, version, deleted). Read a file with get_memory.")]
    public async Task<CallToolResult> ListMemoryAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("Only this project: its name or id, or text in its name or origin.")] string? project = null,
        CancellationToken cancellationToken = default)
    {
        var list = await _memory.ListAsync(McpEndpoint.Caller(context), project, cancellationToken);
        if (list.Refused is { } refused)
            return Refusal(refused);
        return ToolResult.Ok(ToolResult.Fitted("projects", [.. list.Projects.Select(p => (JsonNode)new JsonObject
        {
            ["projectId"] = p.Summary.ProjectId, ["project"] = p.Summary.ProjectName, ["standIn"] = p.Summary.StandIn ? true : null,
            ["files"] = new JsonArray([.. p.Files.Files.Select(FileRecord)]),
        })]));
    }

    [McpServerTool(Name = "get_memory_template", Title = "Start a new memory note", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("The text a new memory note starts from, as path and text, before create_memory saves it. Changes nothing; a path in use is refused by create_memory.")]
    public CallToolResult GetMemoryTemplate(
        RequestContext<CallToolRequestParams> context,
        [Description("The new note's path in the project's memory folder, with / separators, for example notes/deploy.md.")] string path)
    {
        var template = _answers.Template(McpEndpoint.Caller(context), path);
        return template.Text is { } text
            ? ToolResult.Ok(new JsonObject { ["path"] = template.Path, ["text"] = text })
            : ToolResult.Invalid(template.Problem!);
    }

    [McpServerTool(Name = "create_memory", Title = "Create a memory file", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Description("Create a new memory file in a project's memory, as version 1, written by this token's machine. Refused when the path is in use. " +
        "Text containing [redacted: is refused: it comes only from a redacted read. MEMORY.md, the index, is not changed: edit it with edit_memory " +
        "to list the new file. Machines get the file on their next sync.")]
    public async Task<CallToolResult> CreateMemoryAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("The project: its name or id, or text in its name or origin.")] string project,
        [Description("The file's path in the project's memory folder, with / separators, for example notes/deploy.md.")] string path,
        [Description("The file's text.")] string content,
        CancellationToken cancellationToken = default) =>
        WriteResult.From(await _writes.CreateAsync(McpEndpoint.Caller(context), project, path, content, cancellationToken), Problems, "path");

    [McpServerTool(Name = "edit_memory", Title = "Edit a memory file", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Description("Edit one memory file, making a new version written by this token's machine. Name it by id, or by project and path. Give base_version (the version get_memory showed) " +
        "and edits: replacements, each old_text found exactly once in the text get_memory returned. Secrets you saw as [redacted:...] are kept as " +
        "they are stored: an old_text may not cover a marker, and new text may not contain [redacted:. content replaces the whole file instead, " +
        "only when it holds no redacted secret. Refused when the file changed since base_version: read it again.")]
    public async Task<CallToolResult> EditMemoryAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("The version the edit was made on, from get_memory.")] int base_version,
        [Description("The project: its name or id, or text in its name or origin. Not given with id.")] string? project = null,
        [Description("The file's path in the project's memory folder, as get_memory shows it. Not given with id.")] string? path = null,
        [Description("Replacements, each { old_text, new_text }, all matched in the text as read. Not given with content.")] IReadOnlyList<EditArgument>? edits = null,
        [Description("The whole new text. Only for a file with no [redacted:...] marker. Not given with edits.")] string? content = null,
        [Description("The file's id, as list_memory and get_memory show it, instead of project and path.")] string? id = null,
        CancellationToken cancellationToken = default) =>
        WriteResult.From(
            await _writes.EditAsync(McpEndpoint.Caller(context), project, path, base_version, WriteResult.Replacements(edits), content, cancellationToken, id),
            Problems, "path");

    [McpServerTool(Name = "preview_delete_memory", Title = "Preview deleting a memory file", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Say what delete_memory would do to one memory file, changing nothing: id (the file's), projectId, project, path, allVersions, outcome (deleted, " +
        "erased or unchanged), versions (how many the registry holds: kept by a delete, removed by an erase), currentVersion, alreadyDeleted, " +
        "alreadyErased, copies (which machine holds which version; none is deleted), goes and stays (in words), and confirm, the value " +
        "delete_memory needs. Show it to the developer before deleting.")]
    public async Task<CallToolResult> PreviewDeleteMemoryAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("The project: its id, or text in its name.")] string project,
        [Description("The file's path in the project's memory folder, as list_memory shows it.")] string path,
        [Description("True for the erase, which removes every version as well. Defaults to false: the versions are kept.")] bool all_versions = false,
        CancellationToken cancellationToken = default) =>
        DeleteResult.Preview(
            await _deletes.PreviewAsync(McpEndpoint.Caller(context), project, path, all_versions, cancellationToken), WriteResult.ProjectRefusal,
            MemoryProblemTypes.UnknownFile);

    [McpServerTool(Name = "delete_memory", Title = "Delete a memory file", ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = false)]
    [Description("Delete one memory file from the registry for every machine. By default its versions are kept, and anything secret in them " +
        "stays; an edit on any machine brings the file back. With all_versions it is erased instead: every version and its search entries " +
        "go, nothing of its content stays, and it cannot be undone. Files on machines are not deleted. Call preview_delete_memory first, with " +
        "the same all_versions, and show the developer what goes. Refused, with nothing changed, unless confirm is the file's full path. " +
        "Answers deleted: true with what went; outcome unchanged when it already was.")]
    public async Task<CallToolResult> DeleteMemoryAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("The project: its id, or text in its name.")] string project,
        [Description("The file's path in the project's memory folder, as list_memory shows it.")] string path,
        [Description("The file's full path, exactly as preview_delete_memory's confirm gives it. A prefix or any other value is refused. " +
            "It confirms all_versions too: an erase removes every version.")] string confirm,
        [Description("True to erase every version as well, which cannot be undone. Defaults to false: the versions are kept.")] bool all_versions = false,
        CancellationToken cancellationToken = default) =>
        DeleteResult.Deleted(
            await _deletes.DeleteAsync(McpEndpoint.Caller(context), project, path, all_versions, confirm, cancellationToken), WriteResult.ProjectRefusal,
            MemoryProblemTypes.UnknownFile);
    [McpServerTool(Name = "move_memory", Title = "Move a memory file to another project", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Description("Move one memory file, by id, to the project it is about, keeping its id and every version: for a note filed under the wrong " +
        "project, such as one in a parent folder's memory that is about one product. Optionally give it another path. Refused when the " +
        "project already has a file at that path (the answer names it), unless merge is true: then that file keeps both files' versions, the " +
        "copy changed last is the live content, and this id reads it. The text is not merged: tidy it with edit_memory. Machines of the old " +
        "project stop finding the file there on their next pull; machines of the new one get it. MEMORY.md, the index, is not changed in " +
        "either project: edit it with edit_memory.")]
    public async Task<CallToolResult> MoveMemoryAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("The file's id, as list_memory and get_memory show it.")] string id,
        [Description("The project to move it to: its name or id, as list_projects shows them.")] string project,
        [Description("A new path in that project's memory folder, with / separators. The file keeps its path when left out.")] string? path = null,
        [Description("true to merge into a file the project already has at the path, instead of refusing.")] bool merge = false,
        CancellationToken cancellationToken = default)
    {
        if (!Guid.TryParse(id?.Trim(), out var fileId))
            return ToolResult.Invalid("id must be a memory file's id, as list_memory shows it.");

        var result = await _memory.MoveAsync(McpEndpoint.Caller(context), fileId, new MemoryMoveRequest(project, path, merge), cancellationToken);
        return result.Failure switch
        {
            MemoryFailure.None => ToolResult.Ok(ToolResult.Node(MemoryMoveResponse.Of(result.Value!)).AsObject()),
            MemoryFailure.UnknownProject => ToolResult.Problem(MemoryProblemTypes.UnknownProject, result.Message!, StatusCodes.Status404NotFound),
            MemoryFailure.UnknownFile => ToolResult.Problem(MemoryProblemTypes.UnknownFile, result.Message!, StatusCodes.Status404NotFound),
            MemoryFailure.AmbiguousProject => ToolResult.Problem(MemoryProblemTypes.AmbiguousProject, result.Message!, StatusCodes.Status409Conflict),
            MemoryFailure.PathTaken => ToolResult.Problem(
                MemoryProblemTypes.PathTaken, result.Message!, StatusCodes.Status409Conflict, new JsonObject { ["id"] = result.TakenBy }),
            _ => ToolResult.Invalid(result.Message!),
        };
    }

    private static JsonNode FileRecord(MemoryFileView file) => new JsonObject
    {
        ["id"] = file.Id,
        ["path"] = file.Path,
        ["deleted"] = file.DeletedAt is null ? null : true,
        ["erased"] = file.Erased ? true : null,
        ["versions"] = new JsonArray([.. file.Versions.OrderByDescending(v => v.Version).Select(v => (JsonNode)new JsonObject
        {
            ["version"] = v.Version, ["machineId"] = v.MachineId, ["createdAt"] = v.CreatedAt, ["writtenAt"] = v.WrittenAt,
            ["provenance"] = ToolResult.Provenance(v.Provenance),
        })]),
        ["copies"] = new JsonArray([.. file.Copies.Select(c => (JsonNode)new JsonObject
        {
            ["machineId"] = c.MachineId, ["machineName"] = c.MachineName, ["folder"] = c.Folder, ["version"] = c.Version,
            ["deleted"] = c.DeletedAt is null ? null : true,
        })]),
    };

    [McpServerTool(Name = "get_memory", Title = "Read memory", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Read the memory files the developer's agents keep about a project, as the registry has them now, with secrets redacted: each " +
        "file's id, path, version, the machine that wrote it, writtenAt (when that version was written on the machine that sent it, or when the " +
        "registry stored it if that machine did not say) and its content. Name one file by id instead of project and path. Without path, every file of the project; files that do not fit are " +
        "listed under omitted, to read one at a time with path. To change a file, pass its version to edit_memory as base_version.")]
    public async Task<CallToolResult> GetMemoryAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("The project: its name or id, or text in its name or origin. search and list_sessions show projects. Not given with id.")] string? project = null,
        [Description("Only this file, by its path in the project's memory folder (for example MEMORY.md).")] string? path = null,
        [Description("That file's version to read, which needs path or id. The current one when left out.")] int? version = null,
        [Description("One file by its id, as list_memory shows it, instead of project and path.")] string? id = null,
        CancellationToken cancellationToken = default)
    {
        var read = await _memory.ReadAsync(McpEndpoint.Caller(context), project, path, version, cancellationToken, id);
        return read.Outcome == MemoryReadOutcome.Found ? ToolResult.Ok(Record(read.Content!, ToolResult.MaxChars)) : Refusal(read);
    }

    private static CallToolResult Refusal(MemoryRead read) =>
        read.Outcome switch
        {
            MemoryReadOutcome.Invalid => ToolResult.Invalid(read.Message!),
            MemoryReadOutcome.Ambiguous => ToolResult.Problem(MemoryProblemTypes.AmbiguousProject, read.Message!, StatusCodes.Status409Conflict, Projects(read.Projects)),
            MemoryReadOutcome.UnknownProject => ToolResult.Problem(MemoryProblemTypes.UnknownProject, read.Message!, StatusCodes.Status404NotFound, Projects(read.Projects)),
            _ => ToolResult.Problem(MemoryProblemTypes.UnknownFile, read.Message!, StatusCodes.Status404NotFound),
        };

    private static JsonObject Projects(IReadOnlyList<MemoryProjectSummary> projects) => new()
    {
        ["projects"] = new JsonArray([.. projects.Select(p => (JsonNode)new JsonObject { ["projectId"] = p.ProjectId, ["project"] = p.ProjectName, ["files"] = p.Files })]),
        ["candidates"] = WriteResult.Candidates(projects.Select(p => new Projects.ProjectChoice(p.ProjectId, p.ProjectName, p.ProjectOrigin))),
    };

    // The files with their text, in the registry's order (by path), until the next would not fit in `budget`; the rest are
    // named under `omitted`. A first file too long on its own is cut, with `truncated` set, so the answer is never empty.
    private static JsonObject Record(MemoryProjectContent content, int budget)
    {
        var files = new JsonArray();
        var omitted = new JsonArray();
        var used = ToolResult.EnvelopeChars;
        foreach (var file in content.Files)
        {
            var record = new JsonObject { ["id"] = file.Id, ["path"] = file.Path, ["version"] = file.Version, ["machineId"] = file.MachineId };
            if (file.MachineName is { } machine)
                record["machineName"] = machine;
            record["writtenAt"] = file.WrittenAt;
            if (file.DeletedEverywhere)
                record["deletedEverywhere"] = true;
            record["content"] = Encoding.UTF8.GetString(file.Content);

            var size = ToolResult.Serialize(record).Length + 1;
            if (omitted.Count > 0 || used + size > budget && files.Count > 0)
            {
                omitted.Add(file.Path);
                continue;
            }
            record = ToolResult.Cut(record, "content", budget - used);
            files.Add(record);
            used += ToolResult.Serialize(record).Length + 1;
        }

        var answer = new JsonObject { ["projectId"] = content.ProjectId, ["project"] = content.ProjectName, ["files"] = files };
        if (omitted.Count > 0)
            answer["omitted"] = omitted;
        return answer;
    }
}
