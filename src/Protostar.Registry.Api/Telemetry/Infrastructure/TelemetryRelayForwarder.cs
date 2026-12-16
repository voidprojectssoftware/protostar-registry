using Microsoft.Extensions.Options;
using Protostar.Registry.Api.Infrastructure;

namespace Protostar.Registry.Api.Telemetry;

/// <summary>Sends what the relay queued to the registry's OTLP endpoint, one export at a time, in the background (queue mode).</summary>
/// <remarks>
/// <para>
/// Each forward is a pass of its own (<c>TelemetryRelayForwarder.Pass</c>), a root span carrying the signal, the size and the outcome
/// only, never the payload. It is not the parent of the forwarded spans, which keep the trace and span ids their sender gave them.
/// The send itself is <see cref="TelemetryRelayUpstream"/>'s: untraced, bounded by <see cref="TelemetryRelayOptions.ForwardTimeout"/>,
/// and an export the endpoint refuses or does not answer is dropped and counted, since the relay already answered it <c>202</c>.
/// </para>
/// <para>
/// In inline mode (<see cref="TelemetryRelayMode.Inline"/>) nothing is queued and this does not run: the request forwards itself.
/// </para>
/// </remarks>
public sealed class TelemetryRelayForwarder : BackgroundService
{
    private readonly TelemetryRelay _relay;
    private readonly TelemetryRelayUpstream _upstream;
    private readonly TelemetryRelayMode _mode;

    public TelemetryRelayForwarder(TelemetryRelay relay, TelemetryRelayUpstream upstream, IOptions<TelemetryRelayOptions> options)
    {
        _relay = relay;
        _upstream = upstream;
        _mode = options.Value.Mode;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_relay.Offered || _mode != TelemetryRelayMode.Queue)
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
        activity.Resource(ProtostarAttributes.ResourceKinds.Telemetry).Signal(TelemetryRelay.SignalName(export.Signal)).Bytes(export.Body.Length);
        if (!_relay.Offers(export.Signal))
            return;

        var dropped = await _upstream.ForwardAsync(export, activity, stoppingToken);
        if (dropped is null)
            activity.Outcome(ProtostarOutcome.Ok);
        else if (dropped == "upstream-refused")
            activity.Refused(dropped);
    }
}
