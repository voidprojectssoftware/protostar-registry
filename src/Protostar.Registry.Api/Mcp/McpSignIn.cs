using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using ModelContextProtocol.AspNetCore.Authentication;
using ModelContextProtocol.Authentication;
using ModelContextProtocol.Server;
using OpenIddict.Abstractions;
using OpenIddict.Validation.AspNetCore;
using Protostar.Registry.Api.Identity;

namespace Protostar.Registry.Api.Mcp;

/// <summary>Where the MCP endpoint sits as an OAuth protected resource (RFC 9728), and which authorization server signs for it.</summary>
/// <remarks>
/// Both are read from the request, as OpenIddict reads its issuer, unless <c>OpenIddict:Issuer</c> pins them: a stack on another
/// port and a registry behind a proxy (after forwarded headers) each name themselves. With <c>PublicOrigin</c> set, the request
/// already carries that origin (<see cref="Infrastructure.PublicOrigin"/>), so both name it. Every place that names the resource uses
/// <see cref="Of"/>, so the metadata, the <c>resource</c> a sign-in may ask for and the audience <c>/mcp</c> accepts cannot
/// disagree.
/// </remarks>
public static class McpResource
{
    /// <summary>The path of the endpoint's protected resource metadata: RFC 9728's well-known prefix before the endpoint's path.</summary>
    public const string MetadataPath = "/.well-known/oauth-protected-resource" + McpEndpoint.Path;

    /// <summary>The scope a client is told to ask for first: reading. Writing asks for <see cref="RegistryAuthorization.FullScope"/> (step-up).</summary>
    public const string DefaultScope = RegistryAuthorization.ReadScope;

    /// <summary>The registry's issuer, exactly as its authorization server metadata names it (with the trailing slash OpenIddict writes).</summary>
    public static string Issuer(HttpRequest request, IConfiguration configuration) =>
        configuration["OpenIddict:Issuer"] is { Length: > 0 } pinned
            ? new Uri(pinned, UriKind.Absolute).AbsoluteUri
            : new Uri($"{request.Scheme}://{request.Host}{request.PathBase}/", UriKind.Absolute).AbsoluteUri;

    /// <summary>The endpoint's resource identifier (RFC 8707): the issuer's origin and path with <see cref="McpEndpoint.Path"/>, no trailing slash.</summary>
    public static string Of(HttpRequest request, IConfiguration configuration) =>
        Issuer(request, configuration).TrimEnd('/') + McpEndpoint.Path;

    /// <summary>The absolute URL of the protected resource metadata, as the <c>401</c> challenge names it.</summary>
    public static string MetadataUrl(HttpRequest request, IConfiguration configuration) =>
        Issuer(request, configuration).TrimEnd('/') + MetadataPath;

    /// <summary>Whether <paramref name="resource"/> names the MCP endpoint, compared as URIs (scheme and host ignore case).</summary>
    public static bool IsMcp(string resource, HttpRequest request, IConfiguration configuration) =>
        Uri.TryCreate(resource, UriKind.Absolute, out var asked) &&
        string.Equals(asked.AbsoluteUri, new Uri(Of(request, configuration)).AbsoluteUri, StringComparison.Ordinal);
}

/// <summary>Who may call <c>/mcp</c>: a registry access token (ADR 0006), or a browser sign-in's token issued for <c>/mcp</c> (ADR 0007).</summary>
/// <remarks>
/// <para>
/// It is the SDK's MCP authentication handler, so it serves the protected resource metadata at <see cref="McpResource.MetadataPath"/>
/// (filled in per request by <see cref="Configure"/>), with two answers of its own. Authentication: a <c>protostar_pat_</c> value is
/// handed to <see cref="AccessTokenHandler"/>; anything else must be an OpenIddict access token whose audience is this endpoint, so a
/// token issued without <c>resource=&lt;registry&gt;/mcp</c> (every CLI sign-in so far) is refused, as the MCP authorization
/// specification requires (RFC 8707). The challenge: <c>401</c> naming the metadata and the scope to ask for, which the SDK's own
/// challenge leaves out.
/// </para>
/// <para>
/// A token with neither registry scope is answered <c>403 insufficient_scope</c>; a read-only one calling a write tool is answered
/// the same way by <see cref="McpScopeChallenge"/>, so an OAuth client can step up.
/// </para>
/// </remarks>
public sealed class McpTokenHandler : McpAuthenticationHandler
{
    public const string SchemeName = "McpToken";

    private readonly IConfiguration _configuration;
    private readonly ProofTags _tags;

    public McpTokenHandler(
        IOptionsMonitor<McpAuthenticationOptions> options, ILoggerFactory logger, UrlEncoder encoder, IConfiguration configuration, ProofTags tags)
        : base(options, logger, encoder) => (_configuration, _tags) = (configuration, tags);

    /// <summary>Sets up the metadata document: read-only scope by default, header tokens only, resource and issuer per request.</summary>
    public static void Configure(McpAuthenticationOptions options)
    {
        // The SDK's options forward authentication to a "Bearer" scheme by default; this handler authenticates itself.
        options.ForwardAuthenticate = null;
        options.ResourceMetadataUri = new Uri(McpResource.MetadataPath, UriKind.Relative);
        options.ResourceMetadata = new ProtectedResourceMetadata
        {
            // Read-only unless asked (ADR 0007): a client that requests every listed scope still gets a token that cannot write.
            ScopesSupported = [McpResource.DefaultScope],
            BearerMethodsSupported = ["header"],
            ResourceName = "Protostar registry",
        };
        options.Events.OnResourceMetadataRequest = context =>
        {
            var configuration = context.HttpContext.RequestServices.GetRequiredService<IConfiguration>();
            context.ResourceMetadata!.Resource = McpResource.Of(context.Request, configuration);
            context.ResourceMetadata.AuthorizationServers = [McpResource.Issuer(context.Request, configuration)];
            return Task.CompletedTask;
        };
    }

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (AccessTokenHandler.Presented(Request) is not null)
            return await Context.AuthenticateAsync(AccessTokenHandler.SchemeName);

        var result = await Context.AuthenticateAsync(OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme);
        if (!result.Succeeded)
            return result.None ? AuthenticateResult.NoResult() : AuthenticateResult.Fail("The token is not valid.");

        if (!result.Principal.HasAudience(McpResource.Of(Request, _configuration)))
            return AuthenticateResult.Fail("The token was not issued for the MCP endpoint.");

        // The account is looked up on every request: a closed account's client is refused from its next request (ADR 0022). An access token's
        // account is looked up by AccessTokenHandler, above.
        if (!await ClosedAccount.IsOpenAsync(
            Context.RequestServices.GetRequiredService<Infrastructure.RegistryDbContext>(), result.Principal.GetClaim(OpenIddictConstants.Claims.Subject), Context.RequestAborted))
            return AuthenticateResult.Fail(ClosedAccount.TokenRefusal);

        // An access token is a signed JWT, good until it expires unless something is looked up. The sign-in it came from is: a
        // client whose consent the user revoked (ClientConsentService) is refused from its next request, not an hour later.
        if (result.Principal.GetAuthorizationId() is { } authorizationId)
        {
            var authorizations = Context.RequestServices.GetRequiredService<IOpenIddictAuthorizationManager>();
            if (await authorizations.FindByIdAsync(authorizationId, Context.RequestAborted) is not { } authorization ||
                !await authorizations.HasStatusAsync(authorization, OpenIddictConstants.Statuses.Valid, Context.RequestAborted))
                return AuthenticateResult.Fail("The sign-in this token came from was revoked.");
        }

        return AuthenticateResult.Success(new AuthenticationTicket(result.Principal, Scheme.Name));
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        var presented = Request.Headers.Authorization.Count > 0;
        Response.Headers.WWWAuthenticate = Challenge(presented ? "error=\"invalid_token\", " : "", McpResource.DefaultScope);
        return (AccessTokenHandler.Presented(Request) is { } accessToken
            ? Results.Problem(
                statusCode: StatusCodes.Status401Unauthorized,
                type: AccessTokenProblemTypes.Refused,
                title: AccessTokenHandler.RefusedTitle(accessToken, _tags))
            : Results.Problem(
                statusCode: StatusCodes.Status401Unauthorized,
                type: McpProblemTypes.SignInRequired,
                title: presented
                    ? "The token was not issued for the MCP endpoint, or is no longer valid. Sign in again for this endpoint."
                    : "Sign in to use the MCP endpoint.")).ExecuteAsync(Context);
    }

    // Reached only by a token that carries neither registry scope (the endpoint's policy asks for one of them).
    protected override Task HandleForbiddenAsync(AuthenticationProperties properties)
    {
        Response.Headers.WWWAuthenticate = Challenge("error=\"insufficient_scope\", ", McpResource.DefaultScope);
        return Results.Problem(
            statusCode: StatusCodes.Status403Forbidden,
            type: McpProblemTypes.InsufficientScope,
            title: $"The token has neither the {RegistryAuthorization.ReadScope} nor the {RegistryAuthorization.FullScope} scope.").ExecuteAsync(Context);
    }

    private string Challenge(string error, string scope) =>
        $"Bearer {error}resource_metadata=\"{McpResource.MetadataUrl(Request, _configuration)}\", scope=\"{scope}\"";

    /// <summary>The <c>403</c> answer asking a client for <paramref name="scope"/> (the MCP authorization specification's scope challenge).</summary>
    internal static Task InsufficientScopeAsync(HttpContext context, string scope, string title)
    {
        var configuration = context.RequestServices.GetRequiredService<IConfiguration>();
        context.Response.Headers.WWWAuthenticate =
            $"Bearer error=\"insufficient_scope\", resource_metadata=\"{McpResource.MetadataUrl(context.Request, configuration)}\", scope=\"{scope}\"";
        return Results.Problem(statusCode: StatusCodes.Status403Forbidden, type: McpProblemTypes.InsufficientScope, title: title)
            .ExecuteAsync(context);
    }
}

/// <summary>Answers a read-only browser sign-in that calls a write tool with <c>403 insufficient_scope</c>, before the tool runs.</summary>
/// <remarks>
/// <para>
/// An HTTP answer, so an OAuth client can ask the user for <see cref="RegistryAuthorization.FullScope"/> and retry (step-up). It reads
/// the <c>Mcp-Method</c> and <c>Mcp-Name</c> headers that revision 2026-07-28 requires and the SDK checks against the body. A request
/// without them, a tool this server does not serve, and a registry access token pass on: <see cref="ReadOnlyTokens"/> stays the rule
/// and refuses the call as a tool result. A read-only access token cannot gain a scope, so telling it to step up would mislead.
/// </para>
/// </remarks>
public sealed class McpScopeChallenge
{
    private readonly RequestDelegate _next;
    private readonly IOptions<McpServerOptions> _server;

    public McpScopeChallenge(RequestDelegate next, IOptions<McpServerOptions> server)
    {
        _next = next;
        _server = server;
    }

    public Task InvokeAsync(HttpContext context)
    {
        if (!HttpMethods.IsPost(context.Request.Method) ||
            context.Request.Headers["Mcp-Method"] != "tools/call" ||
            context.Request.Headers["Mcp-Name"].ToString() is not { Length: > 0 } name ||
            RegistryCaller.From(context.User) is not { ReadOnly: true, AccessTokenId: null } ||
            _server.Value.ToolCollection is not { } tools ||
            !tools.TryGetPrimitive(name, out var tool) ||
            ReadOnlyTokens.IsReadable(tool))
        {
            return _next(context);
        }

        return McpTokenHandler.InsufficientScopeAsync(context, RegistryAuthorization.FullScope,
            $"This sign-in is read-only, so it cannot call {name}, which may change something. Sign in again with the {RegistryAuthorization.FullScope} scope.");
    }
}
