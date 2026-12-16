using System.Diagnostics;
using System.Net.Http.Headers;
using Microsoft.Extensions.Options;
using OpenTelemetry;
using Protostar.Registry.Api.Infrastructure;

namespace Protostar.Registry.Api.Telemetry;

/// <summary>Sends one relayed export to the registry's OTLP endpoint, untraced and bounded by <see cref="TelemetryRelayOptions.ForwardTimeout"/>.</summary>
/// <remarks>
/// <para>
/// The send makes no HTTP client span and sends no <c>traceparent</c>: instrumentation is suppressed around it, as the OTLP
/// exporter suppresses its own, and the handler propagates nothing. Its own <see cref="HttpClient"/>, not the factory's, so the
/// default resilience pipeline cannot retry an export (and send it twice) or hold it for longer than the timeout.
/// </para>
/// <para>
/// An export the endpoint refuses or does not answer is dropped, counted on <c>protostar.telemetry_relay.dropped</c> and logged as
/// a Warning; OTLP clients already retry what they were told to. The background forwarder (queue mode) and the relay service
/// (inline mode) both send through here.
/// </para>
/// </remarks>
public sealed class TelemetryRelayUpstream : IDisposable
{
    private readonly TelemetryRelay _relay;
    private readonly ILogger<TelemetryRelayUpstream> _logger;
    private readonly HttpClient _http;

    public TelemetryRelayUpstream(TelemetryRelay relay, IOptions<TelemetryRelayOptions> options, ILogger<TelemetryRelayUpstream> logger)
    {
        _relay = relay;
        _logger = logger;
        _http = new HttpClient(new SocketsHttpHandler
        {
            ActivityHeadersPropagator = DistributedContextPropagator.CreateNoOutputPropagator(),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        })
        {
            Timeout = options.Value.ForwardTimeout,
        };
    }

    /// <summary>Forwards <paramref name="export"/>: <c>null</c> when the endpoint took it, otherwise why it was dropped.</summary>
    /// <param name="export">The stamped export.</param>
    /// <param name="activity">The span a failed send is recorded on (the forwarder's pass), or <c>null</c>.</param>
    /// <param name="cancellationToken">Stops the send; a cancelled send is neither counted nor logged, and throws.</param>
    /// <returns><c>null</c>, <c>upstream-refused</c> or <c>upstream-failed</c>.</returns>
    public async Task<string?> ForwardAsync(TelemetryExport export, Activity? activity, CancellationToken cancellationToken)
    {
        if (_relay.UpstreamFor(export.Signal) is not { } upstream)
            return null;

        var signal = TelemetryRelay.SignalName(export.Signal);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, upstream) { Content = new ByteArrayContent(export.Body) };
            request.Content.Headers.ContentType = new MediaTypeHeaderValue(export.ContentType);
            foreach (var (name, value) in _relay.Headers)
                request.Headers.TryAddWithoutValidation(name, value);

            using var response = await SendAsync(request, cancellationToken);
            if (response.IsSuccessStatusCode)
                return null;

            TelemetryRelay.Dropped(export.Signal, "upstream-refused");
            _logger.ForwardRefused(signal, (int)response.StatusCode, export.Body.Length);
            return "upstream-refused";
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            TelemetryRelay.Dropped(export.Signal, "upstream-failed");
            _logger.ForwardFailed(signal, export.Body.Length, exception);
            return "upstream-failed";
        }
    }

    // Only the send is suppressed: the log lines and the span around it are the registry's own.
    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using var suppressed = SuppressInstrumentationScope.Begin();
        return await _http.SendAsync(request, cancellationToken);
    }

    public void Dispose() => _http.Dispose();
}

/// <summary>The telemetry relay's log lines, source-generated (ADR 0011): signals, statuses and sizes, never the payload.</summary>
internal static partial class TelemetryLog
{
    [LoggerMessage(Level = LogLevel.Warning, Message = "The OTLP endpoint refused relayed {Signal} with {StatusCode} ({Bytes} bytes); the export was dropped.")]
    public static partial void ForwardRefused(this ILogger logger, string signal, int statusCode, int bytes);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Relayed {Signal} did not reach the OTLP endpoint ({Bytes} bytes); the export was dropped.")]
    public static partial void ForwardFailed(this ILogger logger, string signal, int bytes, Exception exception);
}
