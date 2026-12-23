using OpenIddict.Server;
using OpenIddict.Validation;
using static OpenIddict.Server.OpenIddictServerEvents;
using ValidationChallenge = OpenIddict.Validation.OpenIddictValidationEvents.ProcessChallengeContext;

namespace Protostar.Registry.Api.Identity;

/// <summary>Logs each refusal OpenIddict answers, in the registry's own words, since its own request logs ship at Warning (#337).</summary>
/// <remarks>
/// <para>
/// OpenIddict's dispatchers log every request and response at Information with their parameters, and redact only some of them: a
/// token request's PKCE <c>code_verifier</c> went out in clear. <c>appsettings.json</c> raises <c>OpenIddict.Server</c> and
/// <c>OpenIddict.Validation</c> to Warning, which drops those lines, and with them the lines that said a request was refused. An
/// <c>invalid_grant</c> at <c>/connect/token</c> is how a sign-out shows itself, so this writes one line per refusal instead: the
/// endpoint, the client, the grant type, and the error OpenIddict or the registry answered. Never a parameter's value.
/// </para>
/// <para>
/// The error, its description and its URI are the server's own text (OpenIddict's describe the rule and name a parameter at most, and
/// its URI names the rule's ID), not anything the request sent.
/// </para>
/// </remarks>
public static class OpenIddictRefusals
{
    /// <summary>Adds the handlers to OpenIddict's server and validation.</summary>
    public static OpenIddictBuilder AddRefusalLog(this OpenIddictBuilder openIddict) => openIddict
        .AddServer(server => server
            .AddEventHandler(Server<ApplyAuthorizationResponseContext>.Descriptor)
            .AddEventHandler(Server<ApplyTokenResponseContext>.Descriptor)
            .AddEventHandler(Server<ApplyUserInfoResponseContext>.Descriptor)
            .AddEventHandler(Server<ApplyEndSessionResponseContext>.Descriptor))
        .AddValidation(validation => validation.AddEventHandler(Validation.Descriptor));

    /// <summary>Logs a server response that carries an error, before the response is written.</summary>
    public sealed class Server<TContext> : IOpenIddictServerHandler<TContext> where TContext : OpenIddictServerEvents.BaseRequestContext
    {
        public static OpenIddictServerHandlerDescriptor Descriptor { get; } =
            OpenIddictServerHandlerDescriptor.CreateBuilder<TContext>()
                .UseSingletonHandler<Server<TContext>>()
                .SetOrder(int.MinValue + 100_000)
                .SetType(OpenIddictServerHandlerType.Custom)
                .Build();

        private readonly ILogger _logger;

        public Server(ILoggerFactory loggers) => _logger = loggers.CreateLogger(typeof(OpenIddictRefusals).FullName!);

        public ValueTask HandleAsync(TContext context)
        {
            if (context.Transaction.Response is { Error: { Length: > 0 } error } response)
            {
                var request = context.Transaction.Request;
                _logger.OpenIddictRefused(context.EndpointType.ToString(), request?.ClientId, request?.GrantType, error, response.ErrorDescription, response.ErrorUri);
            }

            return default;
        }
    }

    /// <summary>Logs a challenge OpenIddict's validation answers for the API or <c>/mcp</c>, once its error is attached.</summary>
    public sealed class Validation : IOpenIddictValidationHandler<ValidationChallenge>
    {
        public static OpenIddictValidationHandlerDescriptor Descriptor { get; } =
            OpenIddictValidationHandlerDescriptor.CreateBuilder<ValidationChallenge>()
                .UseSingletonHandler<Validation>()
                .SetOrder(OpenIddictValidationHandlers.AttachDefaultChallengeError.Descriptor.Order + 1)
                .SetType(OpenIddictValidationHandlerType.Custom)
                .Build();

        private readonly ILogger _logger;

        public Validation(ILoggerFactory loggers) => _logger = loggers.CreateLogger(typeof(OpenIddictRefusals).FullName!);

        public ValueTask HandleAsync(ValidationChallenge context)
        {
            if (context.Response.Error is { Length: > 0 } error)
                _logger.OpenIddictRefused("Validation", null, null, error, context.Response.ErrorDescription, context.Response.ErrorUri);
            return default;
        }
    }
}
