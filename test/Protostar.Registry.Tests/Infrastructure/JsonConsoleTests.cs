using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Protostar.Registry.Tests.Infrastructure;

/// <summary>Outside Development the console writes JSON lines that carry the trace and span id of the span they were written in (registry#172).</summary>
[Collection(nameof(ConsoleOutput))]
public sealed class JsonConsoleTests
{
    [Fact]
    public void A_production_console_line_is_JSON_with_the_trace_and_span_id()
    {
        using var source = new ActivitySource("json-console-test");
        using var listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == source.Name,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
        };
        ActivitySource.AddActivityListener(listener);

        var output = new StringWriter();
        var original = Console.Out;
        Console.SetOut(output);
        string traceId;
        string spanId;
        try
        {
            var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = Environments.Production });
            builder.Configuration["OTEL_SDK_DISABLED"] = "true";
            builder.ConfigureConsoleLogging();
            using (var host = builder.Build())
            {
                using var activity = source.StartActivity("request")!;
                traceId = activity.TraceId.ToHexString();
                spanId = activity.SpanId.ToHexString();
                host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("test")
                    .Log(LogLevel.Warning, new EventId(1, "Probe"), "probe line", null, (s, _) => s);
            }
        }
        finally
        {
            Console.SetOut(original);
        }

        var line = Assert.Single(output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries), l => l.Contains("probe line", StringComparison.Ordinal));
        using var json = JsonDocument.Parse(line);
        var scopes = json.RootElement.GetProperty("Scopes").EnumerateArray().ToList();
        Assert.Contains(scopes, s => s.TryGetProperty("TraceId", out var t) && t.GetString() == traceId);
        Assert.Contains(scopes, s => s.TryGetProperty("SpanId", out var t) && t.GetString() == spanId);
    }
}

/// <summary>Tests that swap <see cref="Console.Out"/> run one at a time.</summary>
[CollectionDefinition(nameof(ConsoleOutput), DisableParallelization = true)]
public sealed class ConsoleOutput;
