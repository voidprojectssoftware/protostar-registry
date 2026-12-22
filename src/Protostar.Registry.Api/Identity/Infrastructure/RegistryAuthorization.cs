using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using OpenIddict.Abstractions;
using Protostar.Registry.Api.Skills;

namespace Protostar.Registry.Api.Identity;

/// <summary>Who may call the registry API: the credentials it accepts, and the two policies its endpoints choose from.</summary>
/// <remarks>
/// Read-only access tokens fail closed (ADR 0006). They carry <see cref="ReadScope"/> and not <see cref="FullScope"/>, and the
/// API policy accepts that only on an endpoint marked with <see cref="AllowReadOnlyTokens"/>. An endpoint nobody marked
/// refuses them.
/// </remarks>
public static class RegistryAuthorization
{
    /// <summary>The policy of endpoints that manage the account itself: a signed-in user, never an access token.</summary>
    public const string SignedInPolicy = "registry-signed-in";

    /// <summary>The scope of a signed-in client and of an access token that is not read-only.</summary>
    public const string FullScope = "registry";

    /// <summary>The scope of a read-only access token, and of a browser sign-in for <c>/mcp</c> that asked only to read.</summary>
    public const string ReadScope = "registry:read";

    /// <summary>The scope a token needs to administer the registry, besides its account being an administrator's (ADR 0021).</summary>
    /// <remarks>Only the CLI's client may ask for it, and only an administrator's account is given it. No access token carries it.</remarks>
    public const string AdminScope = "registry:admin";

    /// <summary>The policy of the administrator's endpoints: a signed-in client's token with <see cref="AdminScope"/>, never an access token.</summary>
    /// <remarks>Whether the account is an administrator's is asked by the service, on every call, so taking it away applies at once.</remarks>
    public const string AdministratorPolicy = "registry-administrator";

    /// <summary>The scheme both policies use: it hands a bearer value to the one handler that understands it.</summary>
    private const string BearerScheme = "RegistryBearer";

    /// <summary>Registers the access token scheme and both policies.</summary>
    public static IServiceCollection AddRegistryAuthorization(this IServiceCollection services)
    {
        // Choosing by prefix keeps an access token away from OpenIddict, which would try to read it as a JWT.
        // A signed-in client's token goes through ApiSignInTokenHandler, which refuses one issued for /mcp.
        services.AddAuthentication()
            .AddScheme<AuthenticationSchemeOptions, AccessTokenHandler>(AccessTokenHandler.SchemeName, null)
            .AddScheme<AuthenticationSchemeOptions, ApiSignInTokenHandler>(ApiSignInTokenHandler.SchemeName, null, ApiSignInTokenHandler.Configure)
            .AddPolicyScheme(BearerScheme, null, options => options.ForwardDefaultSelector = context =>
                AccessTokenHandler.Presented(context.Request) is null
                    ? ApiSignInTokenHandler.SchemeName
                    : AccessTokenHandler.SchemeName);

        services.AddAuthorization(options =>
        {
            options.AddPolicy(SkillEndpoints.Policy, policy => policy
                .AddAuthenticationSchemes(BearerScheme)
                .RequireAuthenticatedUser()
                .RequireAssertion(context => context.User.HasScope(FullScope) ||
                    context.User.HasScope(ReadScope) && context.Resource is HttpContext http && AllowsReadOnlyTokens(http.GetEndpoint())));
            options.AddPolicy(SignedInPolicy, policy => policy
                .AddAuthenticationSchemes(BearerScheme)
                .RequireAuthenticatedUser()
                .RequireAssertion(context => context.User.HasScope(FullScope) && !context.User.HasClaim(c => c.Type == AccessTokenHandler.TokenIdClaim)));
            options.AddPolicy(AdministratorPolicy, policy => policy
                .AddAuthenticationSchemes(BearerScheme)
                .RequireAuthenticatedUser()
                .RequireAssertion(context => context.User.HasScope(AdminScope) && !context.User.HasClaim(c => c.Type == AccessTokenHandler.TokenIdClaim)));
        });
        services.AddSingleton<Microsoft.AspNetCore.Authorization.IAuthorizationMiddlewareResultHandler, AdministratorScopeRefusal>();
        return services;
    }

    /// <summary>Lets read-only access tokens call this endpoint. Only for one that changes nothing, whatever its method.</summary>
    /// <remarks>Offered for single endpoints, not groups, so a write added to a group later cannot inherit it.</remarks>
    public static RouteHandlerBuilder AllowReadOnlyTokens(this RouteHandlerBuilder endpoint) =>
        endpoint.WithMetadata(new ReadOnlyTokensAllowed());

    /// <summary>Lets only a caller with a token, read-only or not, ask <c>/health</c>, whose checks open a database connection.</summary>
    /// <remarks>For a registry with <c>SignIn__Key</c>, where a request without proof opens none (ADR 0017 section 8). <c>/alive</c> stays open.</remarks>
    public static void RequireTokenForHealth(IEndpointConventionBuilder health) =>
        health.RequireAuthorization(SkillEndpoints.Policy).WithMetadata(new ReadOnlyTokensAllowed());

    /// <summary>Whether <paramref name="endpoint"/> opted in with <see cref="AllowReadOnlyTokens"/>.</summary>
    public static bool AllowsReadOnlyTokens(Endpoint? endpoint) => endpoint?.Metadata.GetMetadata<ReadOnlyTokensAllowed>() is not null;

    private sealed class ReadOnlyTokensAllowed;
}
