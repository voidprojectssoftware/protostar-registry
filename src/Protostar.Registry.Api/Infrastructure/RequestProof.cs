using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Protostar.Registry.Api.Infrastructure;

/// <summary>Whether the request being served carries something this registry made: the only requests that may open a database connection on a registry with <c>SignIn__Key</c> (ADR 0017 section 8).</summary>
/// <remarks>
/// <para>
/// Proof is set where it is checked, never by a route: when the sign-in cookie opens (<c>OnValidatePrincipal</c>), when GitHub's answer to a
/// sealed state has been exchanged (<c>OnCreatingTicket</c>), when a tag made with the key proves an access token, invite, recovery code or
/// passkey handle (<see cref="Identity.ProofTags.Proves"/>), when the signature of a client's token validates, and when an authorization code
/// sent to <c>/connect/token</c> carries its tag or a refresh token decrypts (<see cref="Identity.TokenProof"/>).
/// </para>
/// <para>
/// <see cref="ProofGuardInterceptor"/> asks before every connection. Code outside a request (background work, the operator's commands, the
/// startup checks once the request that started them has ended) has no request and is not asked.
/// </para>
/// </remarks>
public static class RequestProof
{
    // HttpContextAccessor keeps the current request in a static AsyncLocal, so every instance sees the same one.
    private static readonly HttpContextAccessor Requests = new();

    /// <summary>The problem <c>type</c> of a request refused for opening a connection without proof.</summary>
    public const string ProblemType = "https://protostar.dev/problems/proof-required";

    /// <summary>The refusal's name on spans.</summary>
    public const string Slug = "proof-required";

    /// <summary>The problem's title.</summary>
    public const string Title =
        "This registry looks nothing up for a request that carries no sign-in, token or code it made. Sign in, or send a token.";

    /// <summary>Marks the current request, if there is one, as carrying proof.</summary>
    public static void Establish() => Establish(Requests.HttpContext);

    /// <summary>Marks <paramref name="request"/> as carrying proof.</summary>
    public static void Establish(HttpContext? request) => request?.Features.Set(Proven.Instance);

    /// <summary>Whether <paramref name="request"/> carries proof.</summary>
    public static bool IsProven(HttpContext request) => request.Features.Get<Proven>() is not null;

    /// <summary>Whether the guard refused a connection for <paramref name="request"/>.</summary>
    public static bool WasRefused(HttpContext request) => request.Features.Get<Refusal>() is not null;

    /// <summary>Refuses a connection for the current request unless it carries proof.</summary>
    /// <exception cref="ProofRequiredException">It does not.</exception>
    internal static void Demand()
    {
        if (Requests.HttpContext is not { } request || IsProven(request))
            return;
        request.Features.Set(Refusal.Instance);
        throw new ProofRequiredException();
    }

    private sealed class Proven
    {
        public static readonly Proven Instance = new();
    }

    private sealed class Refusal
    {
        public static readonly Refusal Instance = new();
    }
}

/// <summary>Thrown instead of opening a database connection for a request that carries no proof (<see cref="RequestProof"/>).</summary>
/// <remarks>Not a transient failure to EF Core, so its retry strategy does not ask again.</remarks>
public sealed class ProofRequiredException() : Exception(RequestProof.Title);

/// <summary>Asks <see cref="RequestProof"/> before EF Core opens a connection, sync or async.</summary>
/// <remarks>Added before <see cref="StartupGateInterceptor"/>, so a request without proof does not start the startup checks either.</remarks>
public sealed class ProofGuardInterceptor : DbConnectionInterceptor
{
    public override InterceptionResult ConnectionOpening(DbConnection connection, ConnectionEventData eventData, InterceptionResult result)
    {
        RequestProof.Demand();
        return result;
    }

    public override ValueTask<InterceptionResult> ConnectionOpeningAsync(
        DbConnection connection, ConnectionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
    {
        RequestProof.Demand();
        return ValueTask.FromResult(result);
    }
}

/// <summary>Puts the proof guard in a host with <c>SignIn__Key</c>, and turns its refusals into answers.</summary>
public static class ProofGuardRegistration
{
    /// <summary>Refuses every database connection a request without proof would open.</summary>
    /// <remarks>
    /// It stands where a connection opens, as <see cref="StartupGate"/> does, so an endpoint, a tool or a library (OpenIddict) that
    /// queries before anything proved the request is refused, and a route somebody forgets fails closed. Call it before
    /// <see cref="StartupGateRegistration.AddStartupGate"/>, so that it is asked first.
    /// </remarks>
    public static IServiceCollection AddProofGuard(this IServiceCollection services)
    {
        services.AddHttpContextAccessor();
        services.AddSingleton<ProofGuardInterceptor>();
        services.ConfigureDbContext<RegistryDbContext>((provider, options) => options.AddInterceptors(provider.GetRequiredService<ProofGuardInterceptor>()));
        return services;
    }

    /// <summary>Answers <c>401</c> to a request the guard refused, whatever became of the refusal on the way; does nothing without the guard.</summary>
    /// <remarks>Goes around everything after the origin secret.</remarks>
    public static IApplicationBuilder UseProofGuard(this WebApplication app) =>
        app.Services.GetService<ProofGuardInterceptor>() is null ? app : app.Use(async (context, next) =>
        {
            try
            {
                await next(context);
            }
            catch (Exception) when (RequestProof.WasRefused(context) && !context.Response.HasStarted)
            {
            }

            if (RequestProof.WasRefused(context) && !context.Response.HasStarted)
                await AnswerAsync(context);
        });

    /// <summary>Stops a request that was refused while it was being authenticated; does nothing without the guard.</summary>
    /// <remarks>Goes right after authentication, as <see cref="StartupGateRegistration.UseStartupGateAfterAuthentication"/> does, for a handler that takes a failure for a credential that is not valid.</remarks>
    public static IApplicationBuilder UseProofGuardAfterAuthentication(this WebApplication app) =>
        app.Services.GetService<ProofGuardInterceptor>() is null ? app : app.Use((context, next) =>
            RequestProof.WasRefused(context) ? AnswerAsync(context) : next(context));

    private static Task AnswerAsync(HttpContext context)
    {
        // A route that queries without proof is a defect: the operator should hear of it, and the client should not.
        var route = (context.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText ?? "no endpoint";
        context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(RequestProof)).ProofRequired(route);
        System.Diagnostics.Activity.Current?.Refused(RequestProof.Slug);
        context.Response.Clear();
        context.Response.Headers.WWWAuthenticate = "Bearer";
        return Results.Problem(statusCode: StatusCodes.Status401Unauthorized, type: RequestProof.ProblemType, title: RequestProof.Title).ExecuteAsync(context);
    }
}
