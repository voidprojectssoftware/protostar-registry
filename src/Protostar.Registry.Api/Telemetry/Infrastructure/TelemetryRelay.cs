using System.Diagnostics.Metrics;
using System.Threading.Channels;
using System.Threading.RateLimiting;
using Microsoft.Extensions.Options;
using Protostar.Registry.Api.Identity;
using Protostar.Registry.Api.Infrastructure;

namespace Protostar.Registry.Api.Telemetry;

/// <summary>The OTLP signals the relay carries.</summary>
public enum OtlpSignal
{
    /// <summary>Spans, at <c>/v1/telemetry/v1/traces</c>.</summary>
    Traces,

    /// <summary>Log records, at <c>/v1/telemetry/v1/logs</c>.</summary>
    Logs,
}

/// <summary>One export the relay accepted and has yet to forward: the signal, the stamped bytes and their content type.</summary>
/// <param name="Signal">The signal.</param>
/// <param name="ContentType"><c>application/x-protobuf</c> or <c>application/json</c>.</param>
/// <param name="Body">The export request, uncompressed, with the caller's resource attributes stamped.</param>
public sealed record TelemetryExport(OtlpSignal Signal, string ContentType, byte[] Body);

/// <summary>When the relay forwards an export it accepted: <c>TelemetryRelay:Mode</c>.</summary>
public enum TelemetryRelayMode
{
    /// <summary>The default: the request queues the export and is answered at once; a background forwarder sends it.</summary>
    Queue,

    /// <summary>The request forwards the export itself and is answered after, for a host that freezes between requests (AWS Lambda, ADR 0015).</summary>
    Inline,
}

/// <summary>The settings of the telemetry relay (registry#175), section <c>TelemetryRelay</c>.</summary>
public sealed class TelemetryRelayOptions
{
    public const string Section = "TelemetryRelay";

    /// <summary>When an accepted export is forwarded: <c>queue</c> (the default) or <c>inline</c> (registry#252).</summary>
    /// <remarks>
    /// Inline holds the request for the forward, at most <see cref="ForwardTimeout"/>, and answers with the same statuses as queue
    /// mode: <c>202</c> once the export was forwarded, or dropped and counted because the endpoint refused it or did not answer.
    /// <see cref="QueueCapacity"/> does not apply, so inline never answers <c>503</c>.
    /// </remarks>
    public TelemetryRelayMode Mode { get; set; } = TelemetryRelayMode.Queue;

    /// <summary>Whether the relay is offered when the registry has an OTLP/HTTP endpoint; <c>false</c> turns it off.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>The largest request, in bytes, as sent and again once uncompressed: 1 MiB by default. A larger one is answered <c>413</c>.</summary>
    public int MaxRequestBytes { get; set; } = 1024 * 1024;

    /// <summary>How many requests one caller (an access token, or a signed-in user) may send a minute; more are answered <c>429</c>.</summary>
    public int RequestsPerMinute { get; set; } = 600;

    /// <summary>How many accepted exports may wait to be forwarded; while it is full, more are answered <c>503</c> and dropped.</summary>
    public int QueueCapacity { get; set; } = 64;

    /// <summary>How long one forward to the endpoint may take before it is given up and dropped.</summary>
    public TimeSpan ForwardTimeout { get; set; } = TimeSpan.FromSeconds(10);
}

/// <summary>The relay's state shared by every request: where it forwards, the per-caller rate limit, and the bounded queue the forwarder drains.</summary>
/// <remarks>
/// <para>
/// The relay forwards to the registry's own collector, <c>OTEL_EXPORTER_OTLP_ENDPOINT</c>, over OTLP/HTTP: it is offered only when
/// <c>OTEL_EXPORTER_OTLP_PROTOCOL</c> is <c>http/protobuf</c> or <c>http/json</c> (unset is the .NET default, <c>grpc</c>, an endpoint
/// that takes no HTTP), and each signal only while the registry exports that signal itself (<c>OTEL_TRACES_EXPORTER</c> and
/// <c>OTEL_LOGS_EXPORTER</c> not <c>none</c>), since an operator who turned a signal off has a backend that does not take it. A signal
/// path is <c>/v1/traces</c> or <c>/v1/logs</c> after the endpoint, and <c>OTEL_EXPORTER_OTLP_HEADERS</c> go with every forward.
/// </para>
/// <para>
/// In queue mode a slow or absent collector never holds a request: the endpoint only queues, the queue is bounded, and a full queue
/// drops what arrives (counted on <c>protostar.telemetry_relay.dropped</c>) instead of waiting. In inline mode the request forwards
/// and so waits for the collector, at most <see cref="TelemetryRelayOptions.ForwardTimeout"/>.
/// </para>
/// <para>
/// The per-caller rate limit is held in memory, so it is per instance: on AWS Lambda, where an instance serves one request at a
/// time and many run at once, it does not bound a caller, and the function's reserved concurrency is the real cap (ADR 0015).
/// </para>
/// </remarks>
public sealed class TelemetryRelay : IDisposable
{
    private const string EndpointVariable = "OTEL_EXPORTER_OTLP_ENDPOINT";
    private const string ProtocolVariable = "OTEL_EXPORTER_OTLP_PROTOCOL";
    private const string HeadersVariable = "OTEL_EXPORTER_OTLP_HEADERS";

    private static readonly Counter<long> Drops = ProtostarTelemetry.Meter.CreateCounter<long>(
        "protostar.telemetry_relay.dropped", unit: "{export}", description: "Exports the telemetry relay accepted or was sent and did not forward.");

    private readonly Uri? _traces;
    private readonly Uri? _logs;
    private readonly Channel<TelemetryExport> _queue;
    private readonly PartitionedRateLimiter<Guid> _limiter;

    public TelemetryRelay(IConfiguration configuration, IOptions<TelemetryRelayOptions> options)
    {
        var settings = options.Value;
        var http = configuration[ProtocolVariable]?.Trim().ToLowerInvariant() is "http/protobuf" or "http/json";
        if (settings.Enabled && http && Uri.TryCreate(configuration[EndpointVariable]?.Trim(), UriKind.Absolute, out var endpoint) &&
            endpoint.Scheme is "http" or "https")
        {
            var root = endpoint.AbsoluteUri.TrimEnd('/');
            if (Microsoft.Extensions.Hosting.Extensions.Exports(configuration, "TRACES"))
                _traces = new Uri(root + "/v1/traces");
            if (Microsoft.Extensions.Hosting.Extensions.Exports(configuration, "LOGS"))
                _logs = new Uri(root + "/v1/logs");
        }

        Headers = ParseHeaders(configuration[HeadersVariable]);
        Mode = settings.Mode;
        MaxRequestBytes = settings.MaxRequestBytes;
        _queue = Channel.CreateBounded<TelemetryExport>(new BoundedChannelOptions(settings.QueueCapacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
        });
        _limiter = PartitionedRateLimiter.Create<Guid, Guid>(caller => RateLimitPartition.GetFixedWindowLimiter(caller, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = settings.RequestsPerMinute,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0,
            AutoReplenishment = true,
        }));
    }

    /// <summary>Whether the relay carries any signal, so <c>/v1/meta</c> lists <c>otlp-relay</c>.</summary>
    public bool Offered => _traces is not null || _logs is not null;

    /// <summary>When an accepted export is forwarded.</summary>
    public TelemetryRelayMode Mode { get; }

    /// <summary>The largest request, as sent and uncompressed.</summary>
    public int MaxRequestBytes { get; }

    /// <summary>The headers every forward carries, from <c>OTEL_EXPORTER_OTLP_HEADERS</c>.</summary>
    public IReadOnlyList<KeyValuePair<string, string>> Headers { get; }

    /// <summary>What the forwarder reads.</summary>
    public ChannelReader<TelemetryExport> Queue => _queue.Reader;

    /// <summary>Whether <paramref name="signal"/> is relayed.</summary>
    public bool Offers(OtlpSignal signal) => UpstreamFor(signal) is not null;

    /// <summary>Where <paramref name="signal"/> is forwarded, or <c>null</c> when it is not relayed.</summary>
    public Uri? UpstreamFor(OtlpSignal signal) => signal == OtlpSignal.Traces ? _traces : _logs;

    /// <summary>Takes one request from <paramref name="caller"/>'s allowance for this minute.</summary>
    /// <param name="caller">The caller: its access token's allowance, or its user's for a signed-in client.</param>
    /// <param name="retryAfter">When the allowance is spent, how long until it is renewed, when known.</param>
    public bool TryAcquire(RegistryCaller caller, out TimeSpan? retryAfter)
    {
        using var lease = _limiter.AttemptAcquire(caller.AccessTokenId ?? caller.UserId);
        retryAfter = !lease.IsAcquired && lease.TryGetMetadata(MetadataName.RetryAfter, out var after) ? after : null;
        return lease.IsAcquired;
    }

    /// <summary>Queues <paramref name="export"/> for forwarding without waiting; <c>false</c>, counted as a drop, when the queue is full.</summary>
    public bool TryEnqueue(TelemetryExport export)
    {
        if (_queue.Writer.TryWrite(export))
            return true;
        Dropped(export.Signal, "queue-full");
        return false;
    }

    /// <summary>Counts an export that will not reach the collector.</summary>
    /// <param name="signal">The signal.</param>
    /// <param name="reason"><c>queue-full</c>, <c>upstream-refused</c> or <c>upstream-failed</c>.</param>
    public static void Dropped(OtlpSignal signal, string reason) =>
        Drops.Add(1,
            new KeyValuePair<string, object?>(ProtostarAttributes.TelemetrySignal, SignalName(signal)),
            new KeyValuePair<string, object?>(ProtostarAttributes.TelemetryDropReason, reason));

    /// <summary>The signal's name in paths and attributes: <c>traces</c> or <c>logs</c>.</summary>
    public static string SignalName(OtlpSignal signal) => signal == OtlpSignal.Traces ? "traces" : "logs";

    public void Dispose()
    {
        _queue.Writer.TryComplete();
        _limiter.Dispose();
    }

    // key=value pairs separated by commas, values percent-encoded, as the OTLP exporter specification has it.
    private static List<KeyValuePair<string, string>> ParseHeaders(string? value)
    {
        var headers = new List<KeyValuePair<string, string>>();
        if (string.IsNullOrWhiteSpace(value))
            return headers;
        foreach (var pair in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var equals = pair.IndexOf('=');
            if (equals <= 0)
                continue;
            headers.Add(new(pair[..equals].Trim(), Uri.UnescapeDataString(pair[(equals + 1)..].Trim())));
        }

        return headers;
    }
}
