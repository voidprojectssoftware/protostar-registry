using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace Protostar.Registry.Tests.Infrastructure;

/// <summary>
/// The standard OTLP variables reach the exporters, and <c>OTEL_{SIGNAL}_EXPORTER=none</c> turns one signal off (registry#174):
/// a host built with ServiceDefaults exports to a local listener, which records the paths it was sent.
/// </summary>
/// <remarks>
/// Not run beside other tests: the host's OpenTelemetry providers subscribe to process-wide listeners, which a test that
/// asserts nobody listens (<see cref="ProtostarTelemetryTests"/>) must not see.
/// </remarks>
[Collection(nameof(ProcessWideTelemetry))]
public sealed class OtlpExportTests
{
    [Fact]
    public async Task With_an_endpoint_and_http_protobuf_every_signal_goes_to_its_path()
    {
        var paths = await ExportOnceAsync(new Dictionary<string, string?>());

        Assert.Contains("/v1/traces", paths);
        Assert.Contains("/v1/logs", paths);
        Assert.Contains("/v1/metrics", paths);
    }

    [Fact]
    public async Task OTEL_LOGS_EXPORTER_and_OTEL_METRICS_EXPORTER_none_leave_only_traces()
    {
        var paths = await ExportOnceAsync(new Dictionary<string, string?>
        {
            ["OTEL_LOGS_EXPORTER"] = "none",
            ["OTEL_METRICS_EXPORTER"] = "NONE ",
        });

        Assert.Equal(["/v1/traces"], paths.Distinct());
    }

    [Fact]
    public async Task OTEL_TRACES_EXPORTER_none_keeps_logs_and_metrics()
    {
        var paths = await ExportOnceAsync(new Dictionary<string, string?> { ["OTEL_TRACES_EXPORTER"] = "none" });

        Assert.DoesNotContain("/v1/traces", paths);
        Assert.Contains("/v1/logs", paths);
    }

    [Fact]
    public async Task OTEL_TRACES_SAMPLER_reaches_the_tracer()
    {
        var paths = await ExportOnceAsync(new Dictionary<string, string?> { ["OTEL_TRACES_SAMPLER"] = "always_off" });

        Assert.DoesNotContain("/v1/traces", paths);
        Assert.Contains("/v1/logs", paths);
    }

    [Theory]
    [InlineData(null, null, false)]
    [InlineData("http://collector:4318", null, true)]
    [InlineData("http://collector:4318", "otlp", true)]
    [InlineData("http://collector:4318", "none", false)]
    [InlineData("  ", null, false)]
    public void A_signal_exports_only_with_an_endpoint_and_not_none(string? endpoint, string? exporter, bool exports)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OTEL_EXPORTER_OTLP_ENDPOINT"] = endpoint,
            ["OTEL_LOGS_EXPORTER"] = exporter,
        }).Build();

        Assert.Equal(exports, Extensions.Exports(configuration, "LOGS"));
    }

    /// <summary>Builds a Production host over ServiceDefaults' OpenTelemetry with <paramref name="settings"/>, writes one span, one log line and one metric, flushes, and returns the request paths the listener received.</summary>
    private static async Task<IReadOnlyList<string>> ExportOnceAsync(Dictionary<string, string?> settings)
    {
        var port = FreePort();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        var paths = new ConcurrentQueue<string>();
        using var stop = new CancellationTokenSource();
        var serving = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                HttpListenerContext context;
                try
                {
                    context = await listener.GetContextAsync();
                }
                catch (Exception) when (stop.IsCancellationRequested)
                {
                    return;
                }

                paths.Enqueue(context.Request.Url!.AbsolutePath);
                context.Response.StatusCode = 200;
                context.Response.Close();
            }
        });

        const string application = "otlp-export-test";
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            EnvironmentName = Environments.Production,
            ApplicationName = application,
        });
        builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"] = $"http://127.0.0.1:{port}";
        builder.Configuration["OTEL_EXPORTER_OTLP_PROTOCOL"] = "http/protobuf";
        foreach (var (key, value) in settings)
            builder.Configuration[key] = value;
        builder.ConfigureOpenTelemetry();

        using (var host = builder.Build())
        {
            await host.StartAsync();
            using (var source = new ActivitySource(application))
            using (source.StartActivity("probe"))
                host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("probe").LogWarning("probe line");

            host.Services.GetService<TracerProvider>()?.ForceFlush(5000);
            host.Services.GetService<LoggerProvider>()?.ForceFlush(5000);
            host.Services.GetService<MeterProvider>()?.ForceFlush(5000);
            await host.StopAsync();
        }

        stop.Cancel();
        listener.Stop();
        await serving;
        return paths.ToArray();
    }

    private static int FreePort()
    {
        using var socket = new TcpListener(IPAddress.Loopback, 0);
        socket.Start();
        return ((IPEndPoint)socket.LocalEndpoint).Port;
    }
}

/// <summary>Tests that add process-wide activity listeners, or assert there are none, run one at a time and alone.</summary>
/// <remarks>Before this, <c>ProtostarTelemetryTests.Nothing_happens_when_nobody_listens</c> failed about one run in ten while <c>TracedBlobStoreTests</c> listened in parallel.</remarks>
[CollectionDefinition(nameof(ProcessWideTelemetry), DisableParallelization = true)]
public sealed class ProcessWideTelemetry;
