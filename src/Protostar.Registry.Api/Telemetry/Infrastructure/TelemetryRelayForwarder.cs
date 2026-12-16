using System.Diagnostics;
using System.Net.Http.Headers;
using Microsoft.Extensions.Options;
using OpenTelemetry;
using Protostar.Registry.Api.Infrastructure;

namespace Protostar.Registry.Api.Telemetry;

/// <summary>Sends what the relay queued to the registry's OTLP endpoint, one export at a time, in the background.</summary>
/// <remarks>
/// <para>
/// Each forward is a pass of its own (<c>TelemetryRelayForwarder.Pass</c>), a root span carrying the signal, the size and the outcome
/// only, never the payload. It is not the parent of the forwarded spans, which keep the trace and span ids their sender gave them.
/// </para>
/// <para>
/// The forward itself makes no HTTP client span and sends no <c>traceparent</c>: instrumentation is suppressed around it, as the
/// OTLP exporter suppresses its own, and the handler propagates nothing. Its own <see cref="HttpClient"/>, not the factory's, so the
/// default resilience pipeline cannot retry an export (and send it twice) or hold the queue for longer than
/// <see cref="TelemetryRelayOptions.ForwardTimeout"/>. An export the endpoint refuses or does not answer is dropped and counted;
/// OTLP clients already retry what they were told to, and the relay answered this one <c>202</c>.
/// </para>
/// </remarks>
public sealed class TelemetryRelayForwarder : BackgroundService
{
    private readonly TelemetryRelay _relay;
    private readonly ILogger<TelemetryRelayForwarder> _logger;
    private readonly HttpClient _http;

    public TelemetryRelayForwarder(TelemetryRelay relay, IOptions<TelemetryRelayOptions> options, ILogger<TelemetryRelayForwarder> logger)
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

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_relay.Offered)
            return;

        try
        {
            await foreach (var export in _relay.Queue.ReadAllAsync(stoppingToken))
                await ForwardAsync(export, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Stopping: what is still queued is dropped with the process.
        }
    }

    private async Task ForwardAsync(TelemetryExport export, CancellationToken stoppingToken)
    {
        using var activity = ProtostarTelemetry.StartPass<TelemetryRelayForwarder>();
        var signal = TelemetryRelay.SignalName(export.Signal);
        activity.Resource(ProtostarAttributes.ResourceKinds.Telemetry).Signal(signal).Bytes(export.Body.Length);
        if (_relay.UpstreamFor(export.Signal) is not { } upstream)
            return;

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, upstream) { Content = new ByteArrayContent(export.Body) };
            request.Content.Headers.ContentType = new MediaTypeHeaderValue(export.ContentType);
            foreach (var (name, value) in _relay.Headers)
                request.Headers.TryAddWithoutValidation(name, value);

            using var response = await SendAsync(request, stoppingToken);
            if (response.IsSuccessStatusCode)
            {
                activity.Outcome(ProtostarOutcome.Ok);
                return;
            }

            activity.Refused("upstream-refused");
            TelemetryRelay.Dropped(export.Signal, "upstream-refused");
            _logger.ForwardRefused(signal, (int)response.StatusCode, export.Body.Length);
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException && !stoppingToken.IsCancellationRequested)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            TelemetryRelay.Dropped(export.Signal, "upstream-failed");
            _logger.ForwardFailed(signal, export.Body.Length, exception);
        }
    }

    // Only the send is suppressed: the log lines and the pass span around it are the registry's own.
    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken stoppingToken)
    {
        using var suppressed = SuppressInstrumentationScope.Begin();
        return await _http.SendAsync(request, stoppingToken);
    }

    public override void Dispose()
    {
        _http.Dispose();
        base.Dispose();
    }
}

/// <summary>The telemetry relay's log lines, source-generated (ADR 0011): signals, statuses and sizes, never the payload.</summary>
internal static partial class TelemetryLog
{
    [LoggerMessage(Level = LogLevel.Warning, Message = "The OTLP endpoint refused relayed {Signal} with {StatusCode} ({Bytes} bytes); the export was dropped.")]
    public static partial void ForwardRefused(this ILogger logger, string signal, int statusCode, int bytes);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Relayed {Signal} did not reach the OTLP endpoint ({Bytes} bytes); the export was dropped.")]
    public static partial void ForwardFailed(this ILogger logger, string signal, int bytes, Exception exception);
}
