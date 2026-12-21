using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using OpenIddict.Abstractions;
using OpenIddict.Server;
using OpenIddict.Validation;
using Protostar.Registry.Api.Infrastructure;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Protostar.Registry.Api.Identity;

/// <summary>Where OpenIddict's requests get their proof, on a registry with <c>SignIn__Key</c> (ADR 0017 section 8).</summary>
/// <remarks>
/// <para>
/// A client's token is a JWT the registry signed: once its signature validates, in the server (<c>/connect/userinfo</c>) or in validation (the API,
/// <c>/mcp</c>), the sign-in it came from may be looked up. A code or refresh token is also encrypted: <c>/connect/token</c> looks up the client
/// before it reads either, so <see cref="Handler"/> decrypts it first and answers <c>invalid_grant</c> to one that does not decrypt.
/// </para>
/// <para>A browser at <c>/connect/authorize</c> without a sign-in is sent to sign in before the client is looked up (<see cref="UseSignInBeforeClientLookup"/>).</para>
/// </remarks>
public static class TokenProof
{
    /// <summary>Adds the handlers to OpenIddict's server and validation.</summary>
    public static void AddTokenProof(this OpenIddictBuilder openIddict) => openIddict
        .AddServer(server => server
            .AddEventHandler(Handler.Descriptor)
            .AddEventHandler(OpenIddictServerHandlerDescriptor.CreateBuilder<OpenIddictServerEvents.ValidateTokenContext>()
                .UseInlineHandler(_ =>
                {
                    RequestProof.Establish();
                    return default;
                })
                .SetOrder(OpenIddictServerHandlers.Protection.ValidateIdentityModelToken.Descriptor.Order + 1)
                .SetType(OpenIddictServerHandlerType.Custom)
                .Build()))
        .AddValidation(validation => validation
            .AddEventHandler(OpenIddictValidationHandlerDescriptor.CreateBuilder<OpenIddictValidationEvents.ValidateTokenContext>()
                .UseInlineHandler(_ =>
                {
                    RequestProof.Establish();
                    return default;
                })
                .SetOrder(OpenIddictValidationHandlers.Protection.ValidateIdentityModelToken.Descriptor.Order + 1)
                .SetType(OpenIddictValidationHandlerType.Custom)
                .Build()));

    /// <summary>Sends a browser that is not signed in from <c>/connect/authorize</c> to sign in, before OpenIddict looks up the client; does nothing without <c>SignIn__Key</c>.</summary>
    /// <remarks>
    /// <b>Cost:</b> a client that is not registered, or names a redirect address it may not use, is told so after the sign-in, not before. The
    /// sign-in comes back to the same request, which is then checked as before. Goes after the forwarded headers and before authentication.
    /// </remarks>
    public static IApplicationBuilder UseSignInBeforeClientLookup(this WebApplication app) =>
        !app.Services.GetRequiredService<ProofTags>().Required ? app : app.Use(async (context, next) =>
        {
            if (IsAuthorize(context.Request.Path) &&
                !(await context.AuthenticateAsync(CookieAuthenticationDefaults.AuthenticationScheme)).Succeeded)
            {
                await AuthEndpoints.SignInFirst(context, context.RequestServices.GetRequiredService<AuthProviders>()).ExecuteAsync(context);
                return;
            }

            await next(context);
        });

    // As OpenIddict matches it: the path without case, with or without a trailing slash.
    private static bool IsAuthorize(PathString path) =>
        path.StartsWithSegments("/connect/authorize", StringComparison.OrdinalIgnoreCase, out var rest) && (!rest.HasValue || rest == "/");

    /// <summary>Opens the code or refresh token a token request brings before anything is looked up, and refuses one that does not open.</summary>
    public sealed class Handler : IOpenIddictServerHandler<OpenIddictServerEvents.ValidateTokenRequestContext>
    {
        /// <summary>First of the token request's checks: those after it look up the client.</summary>
        public static OpenIddictServerHandlerDescriptor Descriptor { get; } =
            OpenIddictServerHandlerDescriptor.CreateBuilder<OpenIddictServerEvents.ValidateTokenRequestContext>()
                .UseSingletonHandler<Handler>()
                .SetOrder(int.MinValue + 100_000)
                .SetType(OpenIddictServerHandlerType.Custom)
                .Build();

        private readonly IOptionsMonitor<OpenIddictServerOptions> _options;

        public Handler(IOptionsMonitor<OpenIddictServerOptions> options) => _options = options;

        public async ValueTask HandleAsync(OpenIddictServerEvents.ValidateTokenRequestContext context)
        {
            var (token, what) = context.Request.IsAuthorizationCodeGrantType() ? (context.Request.Code, "authorization code")
                : context.Request.IsRefreshTokenGrantType() ? (context.Request.RefreshToken, "refresh token")
                : (null, null);
            // A missing one is OpenIddict's to refuse, and it looks nothing up to do so.
            if (string.IsNullOrEmpty(token))
                return;

            if (await OpensAsync(token))
            {
                RequestProof.Establish();
                return;
            }

            context.Reject(error: Errors.InvalidGrant, description: $"The specified {what} is invalid.");
        }

        // This registry makes only self-contained codes and refresh tokens: a JWT signed with its signing key and encrypted with its
        // encryption key. Nothing else is: an access token or an identity token is signed only. Whether it has expired or was used is
        // OpenIddict's to say afterwards.
        private async Task<bool> OpensAsync(string token)
        {
            var options = _options.CurrentValue;
            if (token.Count(c => c == '.') != 4 || !options.JsonWebTokenHandler.CanReadToken(token))
                return false;
            var result = await options.JsonWebTokenHandler.ValidateTokenAsync(token, new TokenValidationParameters
            {
                IssuerSigningKeys = options.SigningCredentials.Select(credentials => credentials.Key),
                TokenDecryptionKeys = options.EncryptionCredentials.Select(credentials => credentials.Key),
                RequireSignedTokens = true,
                ValidateIssuer = false,
                ValidateAudience = false,
                ValidateLifetime = false,
            });
            return result.IsValid;
        }
    }
}
