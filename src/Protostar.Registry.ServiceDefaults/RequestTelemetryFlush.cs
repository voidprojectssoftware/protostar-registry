using System.Diagnostics;
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OpenTelemetry;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace Protostar.Registry.ServiceDefaults;

/// <summary>Flushes the tracer, logger and meter providers at the end of each request, when <c>Telemetry:FlushEachRequest</c> is on (registry#253).</summary>
/// <remarks>
/// <para>
/// For a host that freezes between requests (AWS Lambda, ADR 0015): the batch exporters send every 5 seconds and the metric
/// reader every 60, so without a flush what a request recorded waits for the next thaw and is lost when the instance is
/// recycled. The flush goes to an OTLP endpoint on loopback (a forwarder in the Lambda image), which sends on, so it costs a
/// local round trip; a non-loopback <c>OTEL_EXPORTER_OTLP_ENDPOINT</c> with the setting on stops the host at startup.
/// </para>
/// <para>
/// It never delays a response: it runs once the response has completed. A request whose server span is recorded flushes
/// when that span ends (<see cref="ServerSpanFlushProcessor"/>), after the response, so the request's own root span goes in
/// the same flush; ASP.NET Core ends that span once the response has completed. A request
/// whose server span is not recorded (sampled out, or a health check) flushes in <c>OnCompleted</c>.
/// </para>
/// <para>
/// It flushes from the host's start until it has stopped, and does nothing after. .NET's activity listeners are process-wide,
/// so until the host's tracer provider is disposed its processor also sees the requests of any other host in the process, and
/// a request that outlasts the shutdown timeout ends while its own host is being disposed. A service provider refuses every
/// resolution from the moment its disposal begins, so a flush never resolves anything (registry#294).
/// What is left at shutdown is exported by the providers' own disposal.
/// </para>
/// </remarks>
public sealed class RequestTelemetryFlush
{
    /// <summary>The setting that turns it on: <c>Telemetry:FlushEachRequest</c> (<c>Telemetry__FlushEachRequest</c>), off by default.</summary>
    public const string Setting = "Telemetry:FlushEachRequest";

    /// <summary>How long each provider's flush may take, as a <see cref="TimeSpan"/>: <c>Telemetry:FlushTimeout</c>, 5 seconds by default.</summary>
    public const string TimeoutSetting = "Telemetry:FlushTimeout";

    private readonly int _timeoutMilliseconds;

    // Null before the host starts and once it has stopped.
    private volatile Providers? _providers;

    public RequestTelemetryFlush(IConfiguration configuration)
    {
        var timeout = TimeSpan.TryParse(configuration[TimeoutSetting], out var configured) && configured > TimeSpan.Zero ? configured : TimeSpan.FromSeconds(5);
        _timeoutMilliseconds = (int)Math.Min(int.MaxValue, timeout.TotalMilliseconds);
    }

    /// <summary>Whether <paramref name="configuration"/> turns the flush on.</summary>
    public static bool IsOn(IConfiguration configuration) =>
        bool.TryParse(configuration[Setting]?.Trim(), out var on) && on;

    /// <summary>Whether <paramref name="endpoint"/> is a URL on this machine: <c>localhost</c>, or a loopback address.</summary>
    public static bool IsLoopback(string? endpoint) =>
        Uri.TryCreate(endpoint?.Trim(), UriKind.Absolute, out var uri) &&
        (uri.IsLoopback || string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase) ||
         (IPAddress.TryParse(uri.Host.Trim('[', ']'), out var address) && IPAddress.IsLoopback(address)));

    /// <summary>Turns the flush on until the host has stopped.</summary>
    /// <remarks>The providers are resolved here, not in the constructor: the tracer provider holds the processor that holds this.</remarks>
    internal void Start(IServiceProvider services)
    {
        _providers = new Providers(services.GetService<TracerProvider>(), services.GetService<LoggerProvider>(), services.GetService<MeterProvider>());
        services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopped.Register(() => _providers = null);
    }

    /// <summary>Makes each provider export what it holds now, each bounded by <c>Telemetry:FlushTimeout</c>; does nothing once the host has stopped.</summary>
    /// <remarks>The library does not hold a metric export to the timeout: one that is not answered takes <c>OTEL_EXPORTER_OTLP_TIMEOUT</c>.</remarks>
    public void Flush()
    {
        if (_providers is not { } providers)
            return;
        providers.Tracer?.ForceFlush(_timeoutMilliseconds);
        providers.Logger?.ForceFlush(_timeoutMilliseconds);
        providers.Meter?.ForceFlush(_timeoutMilliseconds);
    }

    /// <summary>Whether a request's server span is recorded, so <see cref="ServerSpanFlushProcessor"/> flushes when it ends.</summary>
    internal static bool FlushesOnSpanEnd(HttpContext context) =>
        context.Features.Get<IHttpActivityFeature>()?.Activity is { IsAllDataRequested: true } activity && IsRequestSpan(activity);

    /// <summary>Whether <paramref name="activity"/> is a request's server span: ASP.NET Core's own, of kind Server.</summary>
    internal static bool IsRequestSpan(Activity activity) =>
        activity.Kind == ActivityKind.Server && activity.Source.Name == AspNetCoreSource;

    private const string AspNetCoreSource = "Microsoft.AspNetCore";

    private sealed record Providers(TracerProvider? Tracer, LoggerProvider? Logger, MeterProvider? Meter);
}

/// <summary>Flushes when a request's server span ends, which is after its response completed.</summary>
/// <remarks>Added after the exporters' processors, so the span is already in the batch it flushes.</remarks>
internal sealed class ServerSpanFlushProcessor : BaseProcessor<Activity>
{
    private readonly RequestTelemetryFlush _flush;

    public ServerSpanFlushProcessor(RequestTelemetryFlush flush) => _flush = flush;

    public override void OnEnd(Activity data)
    {
        if (RequestTelemetryFlush.IsRequestSpan(data))
            _flush.Flush();
    }
}

/// <summary>Turns the flush on as the host starts, and puts the <c>OnCompleted</c> flush first in the pipeline, for requests whose server span is not recorded.</summary>
internal sealed class RequestTelemetryFlushStartupFilter : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        var flush = app.ApplicationServices.GetRequiredService<RequestTelemetryFlush>();
        flush.Start(app.ApplicationServices);
        app.Use((context, nextMiddleware) =>
        {
            context.Response.OnCompleted(() =>
                RequestTelemetryFlush.FlushesOnSpanEnd(context) ? Task.CompletedTask : Task.Run(flush.Flush));
            return nextMiddleware(context);
        });
        next(app);
    };
}
