using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Protostar.Registry.ServiceDefaults;

namespace Protostar.Registry.Tests.Infrastructure;

/// <summary>
/// <c>Telemetry:FlushEachRequest</c> (registry#253) is off unless set to <c>true</c>, and flushes only to a collector on loopback:
/// with any other endpoint the host refuses to start. That it flushes, and after the response, is <c>TelemetryFlush.feature</c>'s.
/// </summary>
/// <remarks>Beside <see cref="OtlpExportTests"/>: configuring OpenTelemetry installs process-wide listeners.</remarks>
[Collection(nameof(ProcessWideTelemetry))]
public sealed class RequestTelemetryFlushTests
{
    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("false", false)]
    [InlineData("yes", false)]
    [InlineData("true", true)]
    [InlineData(" True ", true)]
    public void It_is_on_only_when_set_to_true(string? value, bool on) =>
        Assert.Equal(on, RequestTelemetryFlush.IsOn(Configuration(new() { [RequestTelemetryFlush.Setting] = value })));

    [Theory]
    [InlineData("http://localhost:4318", true)]
    [InlineData("http://LOCALHOST:4317", true)]
    [InlineData("http://127.0.0.1:4318", true)]
    [InlineData("http://127.0.0.42:4318", true)]
    [InlineData("http://[::1]:4318", true)]
    [InlineData("https://collector.example.com:4318", false)]
    [InlineData("http://10.0.0.5:4318", false)]
    [InlineData("http://localhost.example.com:4318", false)]
    [InlineData("not a url", false)]
    [InlineData(null, false)]
    public void An_endpoint_is_loopback_only_on_this_machine(string? endpoint, bool loopback) =>
        Assert.Equal(loopback, RequestTelemetryFlush.IsLoopback(endpoint));

    [Fact]
    public void With_a_collector_off_this_machine_the_host_refuses_to_start()
    {
        var builder = Builder(new() { ["OTEL_EXPORTER_OTLP_ENDPOINT"] = "https://collector.example.com:4318", [RequestTelemetryFlush.Setting] = "true" });

        var refusal = Assert.Throws<InvalidOperationException>(() => builder.ConfigureOpenTelemetry());
        Assert.Contains(RequestTelemetryFlush.Setting, refusal.Message);
    }

    [Theory]
    [InlineData("http://127.0.0.1:4318", "true")]
    [InlineData("https://collector.example.com:4318", "false")]
    [InlineData("https://collector.example.com:4318", null)]
    public void Otherwise_the_host_builds(string endpoint, string? flush)
    {
        var builder = Builder(new() { ["OTEL_EXPORTER_OTLP_ENDPOINT"] = endpoint, [RequestTelemetryFlush.Setting] = flush });
        builder.ConfigureOpenTelemetry();
        using var host = builder.Build();
    }

    private static IConfiguration Configuration(Dictionary<string, string?> settings) =>
        new ConfigurationBuilder().AddInMemoryCollection(settings).Build();

    private static HostApplicationBuilder Builder(Dictionary<string, string?> settings)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = Environments.Production, ApplicationName = "flush-test" });
        foreach (var (key, value) in settings)
            builder.Configuration[key] = value;
        return builder;
    }
}
