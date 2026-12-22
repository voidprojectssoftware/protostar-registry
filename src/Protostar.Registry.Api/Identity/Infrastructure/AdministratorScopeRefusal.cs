using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;

namespace Protostar.Registry.Api.Identity;

/// <summary>Answers a signed-in client whose token lacks <see cref="RegistryAuthorization.AdminScope"/> on an administrator's endpoint, so the client knows to ask for it.</summary>
/// <remarks>
/// <c>403</c> with <c>WWW-Authenticate: Bearer error="insufficient_scope", scope="registry:admin"</c> (RFC 6750 section 3.1) and the problem type
/// <see cref="AdministrationProblemTypes.AdminScopeRequired"/> (ADR 0021). An access token keeps its own answer, that a token cannot do this, and every
/// other refusal is answered as before.
/// </remarks>
public sealed class AdministratorScopeRefusal : IAuthorizationMiddlewareResultHandler
{
    private readonly AuthorizationMiddlewareResultHandler _default = new();

    public Task HandleAsync(RequestDelegate next, HttpContext context, AuthorizationPolicy policy, PolicyAuthorizationResult authorizeResult)
    {
        var administrators = context.GetEndpoint()?.Metadata.GetOrderedMetadata<IAuthorizeData>()
            .Any(data => data.Policy == RegistryAuthorization.AdministratorPolicy) == true;
        if (!administrators || !authorizeResult.Forbidden || AccessTokenHandler.Presented(context.Request) is not null)
            return _default.HandleAsync(next, context, policy, authorizeResult);

        context.Response.Headers.WWWAuthenticate =
            $"Bearer error=\"insufficient_scope\", scope=\"{RegistryAuthorization.AdminScope}\", " +
            "error_description=\"Administering the registry needs a sign-in with the registry:admin scope.\"";
        return Results.Problem(
            statusCode: StatusCodes.Status403Forbidden,
            type: AdministrationProblemTypes.AdminScopeRequired,
            title: $"This sign-in cannot administer the registry. Sign in again with the {RegistryAuthorization.AdminScope} scope.").ExecuteAsync(context);
    }
}
