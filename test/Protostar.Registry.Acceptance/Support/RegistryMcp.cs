using System.ComponentModel;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Protostar.Registry.Acceptance.Support;

/// <summary>Connects the MCP SDK's own client to the in-process registry's <c>/mcp</c>, as an agent configured with an access token does.</summary>
public static class RegistryMcp
{
    /// <summary>A client for <c>/mcp</c> that sends <paramref name="accessToken"/> as its bearer token, over the test host's handler.</summary>
    public static async Task<McpClient> ConnectAsync(RegistryScenario scenario, string accessToken)
    {
        var transport = new HttpClientTransport(
            new HttpClientTransportOptions
            {
                Endpoint = new Uri("https://localhost/mcp"),
                TransportMode = HttpTransportMode.StreamableHttp,
                AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = "Bearer " + accessToken },
            },
            scenario.CreateAnonymousClient(),
            NullLoggerFactory.Instance,
            ownsHttpClient: true);
        return await McpClient.CreateAsync(transport);
    }

    /// <summary>The JSON text of a tool result, parsed.</summary>
    public static JsonObject Json(CallToolResult result) =>
        JsonNode.Parse(result.Content.OfType<TextContentBlock>().Single().Text)!.AsObject();
}

/// <summary>A tool that is not marked readable, added to the host only by the scenario that needs one, since the registry has no write tool yet.</summary>
/// <remarks>Counts its calls, so a scenario can show that a refused call never ran.</remarks>
[McpServerToolType]
public sealed class ProbeWriteTool
{
    public const string Name = "acceptance_write";

    private readonly ProbeWriteCalls _calls;

    public ProbeWriteTool(ProbeWriteCalls calls) => _calls = calls;

    [McpServerTool(Name = Name), Description("Test only: counts its calls.")]
    public string Write()
    {
        Interlocked.Increment(ref _calls.Count);
        return "written";
    }

    /// <summary>Adds the tool and its counter to a test host's services.</summary>
    public static void AddTo(IServiceCollection services)
    {
        services.AddSingleton<ProbeWriteCalls>();
        services.AddMcpServer().WithTools<ProbeWriteTool>();
    }
}

/// <summary>How many times <see cref="ProbeWriteTool"/> ran in this host.</summary>
public sealed class ProbeWriteCalls
{
    public int Count;
}
