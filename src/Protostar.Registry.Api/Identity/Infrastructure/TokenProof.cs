using System.Buffers.Text;
using System.Text;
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
/// A client's access token is a JWT the registry signed: once its signature validates, in the server (<c>/connect/userinfo</c>) or in
/// validation (the API, <c>/mcp</c>), the sign-in it came from may be looked up.
/// </para>
/// <para>
/// <c>/connect/token</c> looks up the client before it reads the code or refresh token it was sent, so <see cref="Handler"/> reads that first.
/// A refresh token is a JWT the registry signed and encrypted, and has to decrypt. An authorization code is not: OpenIddict makes it a reference
/// to a row, which it would look up whatever it was sent. So the registry adds a tag to every code it makes (<see cref="ProofKind.AuthorizationCode"/>)
/// and takes it off again before OpenIddict looks the code up. Either one that does not prove is answered <c>invalid_grant</c>.
/// </para>
/// <para>A browser at <c>/connect/authorize</c> without a sign-in is sent to sign in before the client is looked up (<see cref="UseSignInBeforeClientLookup"/>).</para>
/// </remarks>
public static class TokenProof
{
    // 16 bytes in base64url without padding.
    private const int CodeTagLength = 22;

    /// <summary>Adds the handlers to OpenIddict's server and validation.</summary>
    public static void AddTokenProof(this OpenIddictBuilder openIddict) => openIddict
        .AddServer(server => server
            .AddEventHandler(Handler.Descriptor)
            .AddEventHandler(TagCode.Descriptor)
            .AddEventHandler(UntagCode.Descriptor)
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

    /// <summary>Reads the browser's sign-in before OpenIddict looks up the client at <c>/connect/authorize</c> and <c>/connect/logout</c>, and sends a browser that is not signed in from <c>/connect/authorize</c> to sign in; does nothing without <c>SignIn__Key</c>.</summary>
    /// <remarks>
    /// <para>
    /// OpenIddict handles both requests as authentication starts, before the cookie is read, and looks up the client first. Read here, the
    /// cookie is the request's proof, so a signed-in browser goes on as before.
    /// </para>
    /// <para>
    /// <b>Cost:</b> a client that is not registered, or names a redirect address it may not use, is told so after the sign-in, not before. The
    /// sign-in comes back to the same request, which is then checked as before. A browser that is not signed in and asks <c>/connect/logout</c>
    /// to send it to a client's address is refused (<c>proof-required</c>): it has nothing to sign out of, and the address cannot be checked.
    /// Goes after the forwarded headers and before authentication.
    /// </para>
    /// </remarks>
    public static IApplicationBuilder UseSignInBeforeClientLookup(this WebApplication app) =>
        !app.Services.GetRequiredService<ProofTags>().Required ? app : app.Use(async (context, next) =>
        {
            var path = context.Request.Path;
            if (Is(path, "/connect/authorize") || Is(path, "/connect/logout"))
            {
                var signedIn = (await context.AuthenticateAsync(CookieAuthenticationDefaults.AuthenticationScheme)).Succeeded;
                if (!signedIn && Is(path, "/connect/authorize"))
                {
                    await AuthEndpoints.SignInFirst(context, context.RequestServices.GetRequiredService<AuthProviders>()).ExecuteAsync(context);
                    return;
                }
            }

            await next(context);
        });

    // As OpenIddict matches an endpoint: the path without case, with or without a trailing slash.
    private static bool Is(PathString path, string endpoint) =>
        path.StartsWithSegments(endpoint, StringComparison.OrdinalIgnoreCase, out var rest) && (!rest.HasValue || rest == "/");

    /// <summary>The reference OpenIddict made, when <paramref name="code"/> ends in a tag this registry made for it; otherwise <c>null</c>.</summary>
    private static string? Untagged(string code, ProofTags tags)
    {
        if (code.Length <= CodeTagLength)
            return null;
        var reference = code[..^CodeTagLength];
        var encoded = code.AsSpan(code.Length - CodeTagLength);
        if (!Base64Url.IsValid(encoded, out var length) || length != ProofKind.AuthorizationCode.TagLength || !Ascii.IsValid(reference))
            return null;
        return tags.Proves(ProofKind.AuthorizationCode, Encoding.ASCII.GetBytes(reference), Base64Url.DecodeFromChars(encoded)) ? reference : null;
    }

    /// <summary>Checks the code or refresh token a token request brings before anything is looked up, and refuses one that does not prove.</summary>
    public sealed class Handler : IOpenIddictServerHandler<OpenIddictServerEvents.ValidateTokenRequestContext>
    {
        /// <summary>First of the token request's checks: <c>ValidateAuthentication</c>, after it, looks up the client.</summary>
        public static OpenIddictServerHandlerDescriptor Descriptor { get; } =
            OpenIddictServerHandlerDescriptor.CreateBuilder<OpenIddictServerEvents.ValidateTokenRequestContext>()
                .UseSingletonHandler<Handler>()
                .SetOrder(int.MinValue + 100_000)
                .SetType(OpenIddictServerHandlerType.Custom)
                .Build();

        private readonly IOptionsMonitor<OpenIddictServerOptions> _options;
        private readonly ProofTags _tags;

        public Handler(IOptionsMonitor<OpenIddictServerOptions> options, ProofTags tags) => (_options, _tags) = (options, tags);

        public async ValueTask HandleAsync(OpenIddictServerEvents.ValidateTokenRequestContext context)
        {
            // A missing one is OpenIddict's to refuse, and it looks nothing up to do so.
            if (context.Request.IsAuthorizationCodeGrantType() && context.Request.Code is { Length: > 0 } code)
            {
                if (Untagged(code, _tags) is null)
                    context.Reject(error: Errors.InvalidGrant, description: "The specified authorization code is invalid.");
            }
            else if (context.Request.IsRefreshTokenGrantType() && context.Request.RefreshToken is { Length: > 0 } refreshToken)
            {
                if (await OpensAsync(refreshToken))
                    RequestProof.Establish();
                else
                    context.Reject(error: Errors.InvalidGrant, description: "The specified refresh token is invalid.");
            }
        }

        // A refresh token here is a JWT signed with the registry's signing key and encrypted with its encryption key; an access token or an
        // identity token is signed only. Whether it has expired or was used is OpenIddict's to say afterwards.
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

    /// <summary>Adds a tag to each authorization code OpenIddict makes, after it has stored the code under its reference.</summary>
    public sealed class TagCode : IOpenIddictServerHandler<OpenIddictServerEvents.GenerateTokenContext>
    {
        public static OpenIddictServerHandlerDescriptor Descriptor { get; } =
            OpenIddictServerHandlerDescriptor.CreateBuilder<OpenIddictServerEvents.GenerateTokenContext>()
                .UseSingletonHandler<TagCode>()
                .SetOrder(OpenIddictServerHandlers.Protection.AttachTokenPayload.Descriptor.Order + 1_000)
                .SetType(OpenIddictServerHandlerType.Custom)
                .Build();

        private readonly ProofTags _tags;

        public TagCode(ProofTags tags) => _tags = tags;

        public ValueTask HandleAsync(OpenIddictServerEvents.GenerateTokenContext context)
        {
            if (context.TokenType == TokenTypeIdentifiers.Private.AuthorizationCode && context.IsReferenceToken && context.Token is { Length: > 0 } reference)
                context.Token = reference + Base64Url.EncodeToString(_tags.Make(ProofKind.AuthorizationCode, Encoding.ASCII.GetBytes(reference)));
            return default;
        }
    }

    /// <summary>Takes the tag off an authorization code before OpenIddict looks it up by its reference, and refuses any other token that is not a JWT.</summary>
    /// <remarks>
    /// OpenIddict looks up a token that is not a JWT as a reference. This registry makes no reference tokens but codes, so anything else of that
    /// shape, such as a made-up token at <c>/connect/userinfo</c>, is refused here without the lookup.
    /// </remarks>
    public sealed class UntagCode : IOpenIddictServerHandler<OpenIddictServerEvents.ValidateTokenContext>
    {
        public static OpenIddictServerHandlerDescriptor Descriptor { get; } =
            OpenIddictServerHandlerDescriptor.CreateBuilder<OpenIddictServerEvents.ValidateTokenContext>()
                .UseSingletonHandler<UntagCode>()
                .SetOrder(OpenIddictServerHandlers.Protection.ValidateReferenceTokenIdentifier.Descriptor.Order - 500)
                .SetType(OpenIddictServerHandlerType.Custom)
                .Build();

        private readonly ProofTags _tags;

        public UntagCode(ProofTags tags) => _tags = tags;

        public ValueTask HandleAsync(OpenIddictServerEvents.ValidateTokenContext context)
        {
            if (context.Token is not { } code)
                return default;
            if (context.ValidTokenTypes.Count != 1 || !context.ValidTokenTypes.Contains(TokenTypeIdentifiers.Private.AuthorizationCode))
            {
                if (!code.Contains('.'))
                    context.Reject(error: Errors.InvalidToken, description: "The specified token is invalid.");
                return default;
            }

            if (Untagged(code, _tags) is { } reference)
                context.Token = reference;
            else
                context.Reject(error: Errors.InvalidGrant, description: "The specified authorization code is invalid.");
            return default;
        }
    }
}
