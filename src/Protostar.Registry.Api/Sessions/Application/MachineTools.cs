using System.ComponentModel;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Protostar.Registry.Api.Mcp;

namespace Protostar.Registry.Api.Sessions;

/// <summary>The machine tool of the MCP endpoint (ADR 0007): the developer's machines, through <see cref="TranscriptService"/>.</summary>
[McpServerToolType]
public sealed class MachineTools
{
    private readonly TranscriptService _transcripts;

    public MachineTools(TranscriptService transcripts) => _transcripts = transcripts;

    [McpServerTool(Name = "list_machines", Title = "List machines", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("List the developer's machines, most recently seen first: id, name, operatingSystem, registeredAt and lastSeenAt. A machine " +
        "is a computer, VM or container that backs up to the registry, or an MCP client that signed in to write.")]
    public async Task<CallToolResult> ListMachinesAsync(RequestContext<CallToolRequestParams> context, CancellationToken cancellationToken = default) =>
        ToolResult.Ok(ToolResult.Fitted(
            "machines", [.. (await _transcripts.ListMachinesAsync(McpEndpoint.Caller(context), cancellationToken)).Select(m => ToolResult.Node(MachineResponse.From(m)))]));
}
