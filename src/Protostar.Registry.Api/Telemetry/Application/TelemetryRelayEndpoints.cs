using System.Globalization;
using System.Security.Claims;
using Protostar.Registry.Api.Identity;
using Protostar.Registry.Api.Infrastructure;
using Protostar.Registry.Api.Mcp;
using Protostar.Registry.Api.Sessions;
using Protostar.Registry.Api.Skills;

namespace Protostar.Registry.Api.Telemetry;

/// <summary>The OTLP relay (registry#175): a signed-in client's traces and logs, forwarded to the registry's own collector.</summary>
public static class TelemetryRelayEndpoints
{
    /// <summary>The base URL an OTLP/HTTP exporter is given; it appends <c>/v1/traces</c> and <c>/v1/logs</c>.</summary>
    public const string BasePath = "/v1/telemetry";

    private const string Description =
        """
        Accepts an OTLP/HTTP export request (`application/x-protobuf`, or `application/json`, optionally `Content-Encoding: gzip`) and
        forwards it to the registry's own OpenTelemetry collector, so a client with no route to a collector sends through the registry it is
        signed in to. Any signed-in caller may send, read-only access tokens included. Point an OTLP exporter at `{registry}/v1/telemetry`
        with the bearer token in its headers.

        The registry stamps every resource with `protostar.owner.id` (the caller's user) and `protostar.machine.id` (the access token's
        machine, or the one `Protostar-Machine` names when it is one of the caller's registered machines), replacing whatever the request
        carried under those keys. Spans and log records pass through unchanged, with their own trace and span ids.

        `202` as soon as the export is queued, or, on a registry that forwards inline, once it was forwarded or given up on. `404` when this registry does not relay the signal (it has no OTLP/HTTP endpoint, or does
        not export that signal itself; `/v1/meta` then lists no `otlp-relay`). `413` past the size limit, as sent or uncompressed; `429`
        past the caller's rate, with `Retry-After`; `415` for another media type or encoding; `400` for a body that is not an export
        request, or an unknown machine; `503` with `Retry-After` when the relay's queue is full and the export was dropped.
        """;

    public static void MapTelemetryRelayEndpoints(this WebApplication app)
    {
        Map(app, OtlpSignal.Traces, "RelayTraces", "Relay OTLP traces to the registry's collector");
        Map(app, OtlpSignal.Logs, "RelayLogs", "Relay OTLP logs to the registry's collector");
    }

    private static void Map(WebApplication app, OtlpSignal signal, string name, string summary) =>
        app.MapPost($"{BasePath}/v1/{TelemetryRelay.SignalName(signal)}",
                (HttpRequest request, ClaimsPrincipal user, TelemetryRelayService service, CancellationToken cancellationToken) =>
                    RelayAsync(signal, request, user, service, cancellationToken))
            .RequireAuthorization(SkillEndpoints.Policy)
            .DisableAntiforgery()
            .AllowReadOnlyTokens()
            .WithTags(ApiTags.Telemetry)
            .WithName(name)
            .WithSummary(summary)
            .WithDescription(Description)
            .Produces(StatusCodes.Status202Accepted)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status413PayloadTooLarge)
            .ProducesProblem(StatusCodes.Status415UnsupportedMediaType)
            .ProducesProblem(StatusCodes.Status429TooManyRequests)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

    private static async Task<IResult> RelayAsync(
        OtlpSignal signal, HttpRequest request, ClaimsPrincipal user, TelemetryRelayService service, CancellationToken cancellationToken)
    {
        if (RegistryCaller.From(user) is not { } caller)
            return Results.Unauthorized();

        var machine = request.Headers[McpMachine.Header];
        var result = await service.AcceptAsync(caller, new TelemetryRelayRequest(
            signal,
            request.ContentType,
            request.Headers.ContentEncoding.Count == 0 ? null : request.Headers.ContentEncoding.ToString(),
            request.ContentLength,
            machine.Count switch { 0 => null, 1 => machine[0], _ => "" },
            request.Body), cancellationToken);

        if (result.RetryAfter is { } retryAfter)
            request.HttpContext.Response.Headers.RetryAfter = Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds)).ToString(CultureInfo.InvariantCulture);

        return result.Failure switch
        {
            // An empty protobuf body is an empty ExportServiceResponse; JSON clients parse "{}".
            TelemetryRelayFailure.None => Results.Text(result.ContentType == "application/json" ? "{}" : "", result.ContentType, statusCode: StatusCodes.Status202Accepted),
            TelemetryRelayFailure.NotOffered => Problem(StatusCodes.Status404NotFound, result, TelemetryProblemTypes.RelayOff),
            TelemetryRelayFailure.NotAllowed => Problem(StatusCodes.Status403Forbidden, result, TelemetryProblemTypes.NotAllowed),
            TelemetryRelayFailure.RateLimited => Problem(StatusCodes.Status429TooManyRequests, result, TelemetryProblemTypes.RateLimited),
            TelemetryRelayFailure.UnsupportedFormat => Problem(StatusCodes.Status415UnsupportedMediaType, result, TelemetryProblemTypes.UnsupportedFormat),
            TelemetryRelayFailure.TooLarge => Problem(StatusCodes.Status413PayloadTooLarge, result, TelemetryProblemTypes.TooLarge),
            TelemetryRelayFailure.UnknownMachine => Problem(StatusCodes.Status400BadRequest, result, SessionProblemTypes.UnknownMachine),
            TelemetryRelayFailure.QueueFull => Problem(StatusCodes.Status503ServiceUnavailable, result, TelemetryProblemTypes.QueueFull),
            _ => Problem(StatusCodes.Status400BadRequest, result, TelemetryProblemTypes.Invalid),
        };
    }

    private static IResult Problem(int status, TelemetryRelayResult result, string type) =>
        Results.Problem(statusCode: status, title: result.Message, type: type);
}

/// <summary>Problem <c>type</c> URIs the OTLP relay answers with.</summary>
public static class TelemetryProblemTypes
{
    /// <summary>This registry does not relay the signal: no OTLP/HTTP endpoint, or it does not export that signal (status <c>404</c>).</summary>
    public const string RelayOff = "https://protostar.dev/problems/telemetry-relay-off";

    /// <summary>This caller may not send telemetry through the relay (status <c>403</c>).</summary>
    public const string NotAllowed = "https://protostar.dev/problems/telemetry-not-allowed";

    /// <summary>The caller sent more requests this minute than the relay takes; <c>Retry-After</c> says when to send again (status <c>429</c>).</summary>
    public const string RateLimited = "https://protostar.dev/problems/telemetry-rate-limited";

    /// <summary>The body was not <c>application/x-protobuf</c> or <c>application/json</c>, or was encoded other than gzip (status <c>415</c>).</summary>
    public const string UnsupportedFormat = "https://protostar.dev/problems/telemetry-unsupported-format";

    /// <summary>The request was larger than the relay takes, as sent or uncompressed (status <c>413</c>).</summary>
    public const string TooLarge = "https://protostar.dev/problems/telemetry-too-large";

    /// <summary>The body was not an OTLP export request of the signal, or not valid gzip (status <c>400</c>).</summary>
    public const string Invalid = "https://protostar.dev/problems/invalid-telemetry";

    /// <summary>The relay's queue was full and the export was dropped; <c>Retry-After</c> says when to send again (status <c>503</c>).</summary>
    public const string QueueFull = "https://protostar.dev/problems/telemetry-queue-full";
}
