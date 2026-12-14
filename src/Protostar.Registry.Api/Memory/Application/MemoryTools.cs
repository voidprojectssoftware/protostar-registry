using System.ComponentModel;
using System.Text;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Protostar.Registry.Api.Mcp;

namespace Protostar.Registry.Api.Memory;

/// <summary>The <c>get_memory</c> tool of the MCP endpoint: maps its arguments to <see cref="MemoryService.ReadAsync"/> and fits the files in one result.</summary>
[McpServerToolType]
public sealed class MemoryTools
{
    private readonly MemoryService _memory;

    public MemoryTools(MemoryService memory) => _memory = memory;

    [McpServerTool(Name = "get_memory", Title = "Read memory", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Read the memory files the developer's agents keep about a project, as the registry has them now, with secrets redacted: each " +
        "file's path, version, the machine that wrote it and its content. Without path, every file of the project; files that do not fit are " +
        "listed under omitted, to read one at a time with path.")]
    public async Task<CallToolResult> GetMemoryAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("The project: its id, or text in its name. search and list_sessions show projects.")] string project,
        [Description("Only this file, by its path in the project's memory folder (for example MEMORY.md).")] string? path = null,
        CancellationToken cancellationToken = default)
    {
        var read = await _memory.ReadAsync(McpEndpoint.Caller(context), project, path, cancellationToken);
        return read.Outcome switch
        {
            MemoryReadOutcome.Found => ToolResult.Ok(Record(read.Content!, ToolResult.MaxChars)),
            MemoryReadOutcome.Invalid => ToolResult.Invalid(read.Message!),
            MemoryReadOutcome.Ambiguous => ToolResult.Problem(MemoryProblemTypes.AmbiguousProject, read.Message!, StatusCodes.Status409Conflict, Projects(read.Projects)),
            MemoryReadOutcome.UnknownProject => ToolResult.Problem(MemoryProblemTypes.UnknownProject, read.Message!, StatusCodes.Status404NotFound, Projects(read.Projects)),
            _ => ToolResult.Problem(MemoryProblemTypes.UnknownFile, read.Message!, StatusCodes.Status404NotFound),
        };
    }

    private static JsonObject Projects(IReadOnlyList<MemoryProjectSummary> projects) => new()
    {
        ["projects"] = new JsonArray([.. projects.Select(p => (JsonNode)new JsonObject { ["projectId"] = p.ProjectId, ["project"] = p.ProjectName, ["files"] = p.Files })]),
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
            var record = new JsonObject { ["path"] = file.Path, ["version"] = file.Version, ["machineId"] = file.MachineId };
            if (file.MachineName is { } machine)
                record["machineName"] = machine;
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
