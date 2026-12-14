using System.Text;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;

namespace Protostar.Registry.Acceptance.Support;

/// <summary>The OpenTelemetry Collector the telemetry scenarios export to: OTLP over HTTP in, OTLP JSON lines to a file out (ADR 0011).</summary>
/// <remarks>
/// <para>
/// A real collector rather than the SDK's in-memory exporter, because the claim includes the exporter's configuration
/// and the wire format: what the registry sends is what an operator's collector receives. The image is pinned by
/// digest, so a moved tag cannot change what the suite proves.
/// </para>
/// <para>
/// No batch processor, so a span is in the file as soon as the registry exports it, and the file exporter flushes every
/// 100 ms. Metrics are received and dropped (<c>nop</c>), so the registry's metric exports are answered and never fill the
/// file. The image is built from scratch: no shell, no <c>cat</c>, no <c>/tmp</c>, and the collector runs as user 10001.
/// So the output file is copied in empty and writable before the start, and read back through Docker's archive API
/// (<see cref="IContainer.ReadFileAsync"/>), which needs neither.
/// </para>
/// </remarks>
public static class TelemetryCollector
{
    /// <summary>The image: <c>otel/opentelemetry-collector-contrib:0.141.0</c>, by its digest.</summary>
    public const string Image =
        "otel/opentelemetry-collector-contrib@sha256:b14234c4bc1b7364629af272e564913bb57bdc9736d45b8b6db5ab3417dc75f9";

    private const int OtlpHttpPort = 4318;
    private const string OutputPath = "/telemetry/telemetry.jsonl";
    private const string ConfigPath = "/etc/otelcol-contrib/config.yaml";
    private const uint CollectorUser = 10001;

    private static readonly string Config = $"""
        receivers:
          otlp:
            protocols:
              http:
                endpoint: 0.0.0.0:{OtlpHttpPort}
        exporters:
          file:
            path: {OutputPath}
            format: json
            flush_interval: 100ms
          nop:
        service:
          pipelines:
            traces:
              receivers: [otlp]
              exporters: [file]
            logs:
              receivers: [otlp]
              exporters: [file]
            metrics:
              receivers: [otlp]
              exporters: [nop]
        """;

    /// <summary>The collector's container, labelled <paramref name="label"/>, not yet started.</summary>
    public static IContainer Build(string label) =>
        new ContainerBuilder(Image)
            .WithLabel(label, "collector")
            .WithResourceMapping(Encoding.UTF8.GetBytes(Config), ConfigPath, fileMode: Unix.FileMode644)
            .WithResourceMapping([], OutputPath, CollectorUser, CollectorUser, Unix.FileMode644)
            .WithPortBinding(OtlpHttpPort, assignRandomHostPort: true)
            // The receiver answers any path once it listens; a 404 for GET / is its answer.
            .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(r => r
                .ForPort(OtlpHttpPort).ForPath("/").ForStatusCodeMatching(status => (int)status < 500)))
            .Build();

    /// <summary>The OTLP/HTTP base URL the host exports to; the exporter appends <c>/v1/traces</c> and <c>/v1/logs</c>.</summary>
    public static string Url(IContainer collector) =>
        $"http://{collector.Hostname}:{collector.GetMappedPublicPort(OtlpHttpPort)}";

    /// <summary>The whole output file as text.</summary>
    public static async Task<string> ReadAsync(IContainer collector) =>
        Encoding.UTF8.GetString(await collector.ReadFileAsync(OutputPath));
}
