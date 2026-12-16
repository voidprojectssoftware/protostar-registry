using System.ComponentModel;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.AspNetCore.WebUtilities;
using ModelContextProtocol.Authentication;
using ModelContextProtocol.Client;
using Xunit;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Protostar.Registry.Acceptance.Support;

/// <summary>Connects the MCP SDK's own client to the in-process registry's <c>/mcp</c>, as an agent configured with an access token does.</summary>
public static class RegistryMcp
{
    /// <summary>A client for <c>/mcp</c> that sends <paramref name="accessToken"/> as its bearer token, over the test host's handler.</summary>
    /// <param name="machineId">The machine to name in the <c>Protostar-Machine</c> header, as the CLI's proxy does; <c>null</c> for none.</param>
    public static async Task<McpClient> ConnectAsync(RegistryScenario scenario, string accessToken, Guid? machineId = null)
    {
        var headers = new Dictionary<string, string> { ["Authorization"] = "Bearer " + accessToken };
        if (machineId is { } machine)
            headers["Protostar-Machine"] = machine.ToString();
        var transport = new HttpClientTransport(
            new HttpClientTransportOptions
            {
                Endpoint = new Uri(scenario.BaseAddress, "/mcp"),
                TransportMode = HttpTransportMode.StreamableHttp,
                AdditionalHeaders = headers,
            },
            scenario.CreateAnonymousClient(),
            NullLoggerFactory.Instance,
            ownsHttpClient: true);
        return await McpClient.CreateAsync(transport);
    }

    /// <summary>A client for <c>/mcp</c> with no token, which signs in with the SDK's own OAuth client as <c>protostar-mcp</c> in <paramref name="browser"/>.</summary>
    /// <remarks>
    /// The SDK does what any MCP client does on a <c>401</c>: reads the protected resource metadata the challenge names, the
    /// authorization server's metadata, then sends the browser to <c>/connect/authorize</c> with PKCE and <c>resource</c>.
    /// <paramref name="browser"/> plays the user's browser: it follows the authorize request and hands back the code and state
    /// from the loopback redirect. <paramref name="tokens"/> receives each access token the client is issued.
    /// </remarks>
    public static async Task<McpClient> ConnectWithBrowserSignInAsync(RegistryScenario scenario, HttpClient browser, List<string>? tokens = null)
    {
        var redirectUri = new Uri("http://localhost:43117/callback");
        var http = scenario.CreateAnonymousClient();
        var transport = new HttpClientTransport(
            new HttpClientTransportOptions
            {
                Endpoint = new Uri(scenario.BaseAddress, "/mcp"),
                TransportMode = HttpTransportMode.StreamableHttp,
                OAuth = new ClientOAuthOptions
                {
                    ClientId = "protostar-mcp",
                    RedirectUri = redirectUri,
                    TokenCache = tokens is null ? null : new RecordingTokenCache(tokens),
                    AuthorizationCallbackHandler = async (context, cancellationToken) =>
                    {
                        var answer = await browser.GetAsync(context.AuthorizationUri, cancellationToken);
                        Assert.Equal(System.Net.HttpStatusCode.Redirect, answer.StatusCode);
                        var callback = answer.Headers.Location!;
                        Assert.StartsWith(redirectUri.ToString(), callback.ToString());
                        var query = QueryHelpers.ParseQuery(callback.Query);
                        return new AuthorizationResult { Code = query["code"].ToString(), State = query["state"].ToString(), Iss = query["iss"].ToString() };
                    },
                },
            },
            http,
            NullLoggerFactory.Instance,
            ownsHttpClient: true);
        return await McpClient.CreateAsync(transport);
    }

    /// <summary>The JSON text of a tool result, parsed.</summary>
    public static JsonObject Json(CallToolResult result) =>
        JsonNode.Parse(result.Content.OfType<TextContentBlock>().Single().Text)!.AsObject();
}

/// <summary>Keeps the tokens an OAuth client is issued, so a scenario can show where else they are accepted.</summary>
public sealed class RecordingTokenCache : ITokenCache
{
    private readonly List<string> _issued;
    private TokenContainer? _current;

    public RecordingTokenCache(List<string> issued) => _issued = issued;

    public ValueTask StoreTokensAsync(TokenContainer tokens, CancellationToken cancellationToken)
    {
        _current = tokens;
        _issued.Add(tokens.AccessToken);
        return ValueTask.CompletedTask;
    }

    public ValueTask<TokenContainer?> GetTokensAsync(CancellationToken cancellationToken) => ValueTask.FromResult(_current);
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
