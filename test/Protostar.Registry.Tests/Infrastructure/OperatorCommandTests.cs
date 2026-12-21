using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Protostar.Registry.Api.Infrastructure;

namespace Protostar.Registry.Tests.Infrastructure;

/// <summary>What decides whether and how long an operator command flushes its telemetry; that it does is <c>CommandTelemetry.feature</c>'s.</summary>
public sealed class OperatorCommandTests
{
    [Theory]
    [InlineData(null, 3)]
    [InlineData("00:00:10", 10)]
    [InlineData("00:00:00", 3)]
    [InlineData("-00:00:01", 3)]
    [InlineData("soon", 3)]
    // TimeSpan reads a bare number as days.
    [InlineData("5", 3)]
    public void The_flush_timeout_is_the_setting_or_three_seconds(string? setting, int seconds) =>
        Assert.Equal(TimeSpan.FromSeconds(seconds), OperatorCommand.FlushTimeout(Configuration((OperatorCommand.FlushTimeoutSetting, setting))));

    [Theory]
    [InlineData(null, "false", "none", false)]
    [InlineData("http://collector:4318", "true", "otlp", false)]
    [InlineData("http://collector:4318", "false", "none", false)]
    [InlineData("http://collector:4318", "false", "otlp", true)]
    public void Something_is_exported_only_with_an_endpoint_a_signal_and_the_SDK_on(string? endpoint, string disabled, string metrics, bool exports) =>
        Assert.Equal(exports, Extensions.ExportsAnything(Configuration(
            ("OTEL_EXPORTER_OTLP_ENDPOINT", endpoint), ("OTEL_SDK_DISABLED", disabled),
            ("OTEL_TRACES_EXPORTER", "none"), ("OTEL_LOGS_EXPORTER", "none"), ("OTEL_METRICS_EXPORTER", metrics))));

    private static IConfiguration Configuration(params (string Key, string? Value)[] settings) =>
        new ConfigurationBuilder().AddInMemoryCollection(settings.Select(s => KeyValuePair.Create(s.Key, s.Value))).Build();
}
