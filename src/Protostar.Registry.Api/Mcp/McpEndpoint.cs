using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.AspNetCore.Authentication;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using OpenIddict.Abstractions;
using Protostar.Registry.Api.Agents;
using Protostar.Registry.Api.Clusters;
using Protostar.Registry.Api.Configurations;
using Protostar.Registry.Api.Identity;
using Protostar.Registry.Api.Memory;
using Protostar.Registry.Api.Projects;
using Protostar.Registry.Api.Search;
using Protostar.Registry.Api.Sessions;
using Protostar.Registry.Api.Skills;

namespace Protostar.Registry.Api.Mcp;

/// <summary>The registry's MCP face (ADR 0007): Streamable HTTP at <see cref="Path"/>, its tools calling the application services in process.</summary>
/// <remarks>
/// <para>
/// Stateless, as protocol revision 2026-07-28 is: each JSON-RPC request is its own HTTP request, nothing about a conversation
/// is kept between them, and any instance answers any request. The SDK answers older clients as its backward compatibility
/// allows; nothing is added for them.
/// </para>
/// <para>
/// Who may call: a registry access token (ADR 0006), or a browser sign-in's token issued for this endpoint (story 10.3,
/// <see cref="McpTokenHandler"/>); nothing here assumes the caller is a CLI or a container. A read-only credential may call
/// only the tools marked readable (<see cref="ReadOnlyTokens"/>).
/// </para>
/// </remarks>
public static class McpEndpoint
{
    /// <summary>Where the endpoint is served.</summary>
    public const string Path = "/mcp";

    /// <summary>The authorization policy of <see cref="Path"/>: a credential <see cref="McpTokenHandler"/> accepts, with either registry scope.</summary>
    public const string Policy = "registry-mcp";

    private const string Instructions =
        "The developer's backed-up coding sessions, skills, custom agents and agent memory, from every project and machine. " +
        "Use search to find a past session, memory or agent by what it says, get_session to read how the work was done, get_session_skills to " +
        "see the skills it used, get_session_agents to see the custom agents it delegated to and get_agent to read one (by its currentName), " +
        "list_sessions to browse, and get_memory to read a project's memory. list_skills, get_skill, list_agents and list_memory list and read " +
        "the rest. Secrets are redacted as [redacted:<type>]. With a token that may write, create_*, edit_* and rename_* change skills, agents " +
        "and memory as the protostar CLI does: an edit names the version it read and replaces text found in it, and a redacted secret is kept " +
        "as stored, never overwritten by its marker. list_clusters and get_cluster read the developer's clusters (named groups of skills, " +
        "agents and projects); create_cluster, rename_cluster, add_to_cluster and remove_from_cluster change them. list_projects and " +
        "list_machines show the projects and machines, and link_project and unlink_project move a folder's sessions between projects. " +
        "delete_skill, delete_agent, delete_memory, delete_session and delete_cluster delete one item each and cannot be undone: call the " +
        "matching preview_delete_* first, show the developer what goes, and pass its confirm, the item named in full.";

    /// <summary>Registers the MCP server, its tools, the read-only classification, the <c>Origin</c> check and <see cref="Policy"/>.</summary>
    public static IServiceCollection AddRegistryMcp(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddMcpServer(options =>
            {
                options.ServerInfo = new Implementation { Name = "protostar-registry", Version = ApiInfo.Version };
                options.ServerInstructions = Instructions;
            })
            .WithHttpTransport(options => options.SessionMode = HttpServerSessionMode.Stateless)
            .WithTools<SearchTools>()
            .WithTools<SessionTools>()
            .WithTools<MemoryTools>()
            .WithTools<AgentTools>()
            .WithTools<SkillTools>()
            .WithTools<ClusterTools>()
            .WithTools<ProjectTools>()
            .WithTools<MachineTools>()
            .WithTools<ConfigurationTools>()
            .WithRequestFilters(filters => filters.AddCallToolFilter(ReadOnlyTokens.Filter));

        services.AddOptions<McpOriginOptions>().Bind(configuration.GetSection(McpOriginOptions.Section));

        services.AddAuthentication()
            .AddScheme<McpAuthenticationOptions, McpTokenHandler>(McpTokenHandler.SchemeName, null, McpTokenHandler.Configure);

        services.AddAuthorization(options => options.AddPolicy(Policy, policy => policy
            .AddAuthenticationSchemes(McpTokenHandler.SchemeName)
            .RequireAuthenticatedUser()
            .RequireAssertion(context =>
                context.User.HasScope(RegistryAuthorization.FullScope) || context.User.HasScope(RegistryAuthorization.ReadScope))));
        return services;
    }

    /// <summary>Refuses a foreign <c>Origin</c> on <see cref="Path"/>; goes before authentication, so the answer is 403 whatever the credential.</summary>
    public static IApplicationBuilder UseMcpOriginCheck(this IApplicationBuilder app) =>
        app.UseWhen(context => context.Request.Path.StartsWithSegments(Path), branch => branch.UseMiddleware<McpOriginCheck>());

    /// <summary>Answers a read-only browser sign-in's call to a write tool with <c>403 insufficient_scope</c>; goes after authorization.</summary>
    public static IApplicationBuilder UseMcpScopeChallenge(this IApplicationBuilder app) =>
        app.UseWhen(context => context.Request.Path.StartsWithSegments(Path), branch => branch.UseMiddleware<McpScopeChallenge>());

    /// <summary>Makes the caller the machine a request names in <see cref="McpMachine.Header"/>; goes after authorization.</summary>
    public static IApplicationBuilder UseMcpMachine(this IApplicationBuilder app) =>
        app.UseWhen(context => context.Request.Path.StartsWithSegments(Path), branch => branch.UseMiddleware<McpMachine>());

    /// <summary>Maps <see cref="Path"/> behind <see cref="Policy"/>.</summary>
    public static IEndpointConventionBuilder MapRegistryMcp(this WebApplication app) =>
        app.MapMcp(Path).RequireAuthorization(Policy);

    /// <summary>The caller a tool acts for, from the principal the transport authenticated.</summary>
    /// <remarks><see cref="Policy"/> lets in only principals with a user, so a request without one never reaches a tool.</remarks>
    public static RegistryCaller Caller(RequestContext<CallToolRequestParams> context) =>
        context.User is { } user && RegistryCaller.From(user) is { } caller
            ? caller
            : throw new InvalidOperationException("An MCP tool ran without an authenticated caller; the endpoint's policy should have refused it.");
}

/// <summary>Read-only access fails closed for tools as it does for endpoints (ADR 0006, ADR 0007).</summary>
/// <remarks>
/// <para>
/// A tool is readable when it carries the SDK's own mark, <c>[McpServerTool(ReadOnly = true)]</c>, which clients also see as
/// <c>readOnlyHint</c>, so the classification and what clients are told cannot disagree. A tool without it is a write, and a
/// read-only token calling it is refused with problem <see cref="AccessTokenProblemTypes.ReadOnly"/> before the tool runs.
/// </para>
/// <para>
/// The check reads the tool the SDK matched from the request body, not the <c>Mcp-Method</c> and <c>Mcp-Name</c> headers,
/// which clients of revisions before 2026-07-28 do not send. <see cref="McpScopeChallenge"/> answers a read-only browser sign-in
/// at the HTTP level first, so an OAuth client can step up; this filter stays the rule.
/// </para>
/// </remarks>
public static class ReadOnlyTokens
{
    /// <summary>Whether <paramref name="tool"/> is marked readable.</summary>
    public static bool IsReadable(McpServerTool? tool) => tool?.ProtocolTool.Annotations?.ReadOnlyHint == true;

    /// <summary>The <c>tools/call</c> filter that refuses a read-only token everything not marked readable.</summary>
    public static McpRequestHandler<CallToolRequestParams, CallToolResult> Filter(McpRequestHandler<CallToolRequestParams, CallToolResult> next) =>
        async (context, cancellationToken) =>
            McpEndpoint.Caller(context).ReadOnly && !IsReadable(context.MatchedPrimitive as McpServerTool)
                ? ToolResult.Problem(
                    AccessTokenProblemTypes.ReadOnly,
                    $"This access token is read-only, so it cannot call {context.Params?.Name}, which may change something.",
                    StatusCodes.Status403Forbidden)
                : await next(context, cancellationToken);
}

/// <summary>Which browser origins besides the registry's own may call <see cref="McpEndpoint.Path"/> (configuration section <c>Mcp</c>).</summary>
public sealed class McpOriginOptions
{
    public const string Section = "Mcp";

    /// <summary>Origins (<c>https://host[:port]</c>) a browser-based MCP client may call from, such as a hosted agent's web app.</summary>
    /// <remarks>Empty by default. Clients that are not browsers (Claude Code, the CLI, a server-side connector) send no <c>Origin</c> and need no entry.</remarks>
    public string[] AllowedOrigins { get; set; } = [];
}

/// <summary>Answers 403 to a request on the MCP endpoint whose <c>Origin</c> is present and is neither the registry's nor an allowed one.</summary>
/// <remarks>
/// The Streamable HTTP transport requires it against DNS rebinding: a page in a browser must not reach a registry the browser
/// can see. The registry's own origin is <c>OpenIddict:Issuer</c> when it is set, as the deployment guides set it to the
/// public origin, since a rebinding page sends its own host in both <c>Host</c> and <c>Origin</c>. Without it, the origin
/// of the request itself is used (after forwarded headers), which still refuses every cross-site page. Requests without an
/// <c>Origin</c> are not from a browser page and pass on to authentication.
/// </remarks>
public sealed class McpOriginCheck
{
    private readonly RequestDelegate _next;
    private readonly IConfiguration _configuration;
    private readonly Microsoft.Extensions.Options.IOptionsMonitor<McpOriginOptions> _options;

    public McpOriginCheck(RequestDelegate next, IConfiguration configuration, Microsoft.Extensions.Options.IOptionsMonitor<McpOriginOptions> options)
    {
        _next = next;
        _configuration = configuration;
        _options = options;
    }

    public Task InvokeAsync(HttpContext context)
    {
        var origin = context.Request.Headers.Origin.ToString();
        if (origin.Length == 0 || Allowed(context.Request, origin))
            return _next(context);

        return Results.Problem(
            statusCode: StatusCodes.Status403Forbidden,
            type: McpProblemTypes.ForeignOrigin,
            title: "Requests to the MCP endpoint from another origin are refused.").ExecuteAsync(context);
    }

    private bool Allowed(HttpRequest request, string origin)
    {
        var own = _configuration["OpenIddict:Issuer"] is { Length: > 0 } issuer && Uri.TryCreate(issuer, UriKind.Absolute, out var pinned)
            ? pinned.GetLeftPart(UriPartial.Authority)
            : $"{request.Scheme}://{request.Host}";
        return Same(origin, own) || _options.CurrentValue.AllowedOrigins.Any(allowed => Same(origin, allowed));
    }

    // Origins compare by scheme, host and port, ignoring case and a trailing slash in configuration.
    private static bool Same(string origin, string other) =>
        Uri.TryCreate(origin, UriKind.Absolute, out var a) && Uri.TryCreate(other.TrimEnd('/'), UriKind.Absolute, out var b) &&
        Uri.Compare(a, b, UriComponents.SchemeAndServer, UriFormat.Unescaped, StringComparison.OrdinalIgnoreCase) == 0;
}

/// <summary>Problem <c>type</c> URIs only the MCP face answers with.</summary>
public static class McpProblemTypes
{
    /// <summary>A tool argument is missing, out of range or malformed (status <c>400</c>).</summary>
    public const string InvalidArgument = "https://protostar.dev/problems/invalid-argument";

    /// <summary>A request to the MCP endpoint carried an <c>Origin</c> that is not the registry's (status <c>403</c>).</summary>
    public const string ForeignOrigin = "https://protostar.dev/problems/foreign-origin";

    /// <summary>The request had no credential, or one <c>/mcp</c> does not accept, such as a sign-in not issued for it (status <c>401</c>).</summary>
    public const string SignInRequired = "https://protostar.dev/problems/mcp-sign-in-required";

    /// <summary>A browser sign-in lacks the scope a call needs; <c>WWW-Authenticate</c> names it (status <c>403</c>).</summary>
    public const string InsufficientScope = "https://protostar.dev/problems/insufficient-scope";
}
