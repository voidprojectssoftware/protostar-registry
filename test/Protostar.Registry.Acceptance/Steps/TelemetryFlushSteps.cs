using System.Diagnostics;
using System.Net;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Protostar.Registry.Acceptance.Support;
using Reqnroll;
using Xunit;

namespace Protostar.Registry.Acceptance.Steps;

/// <summary>Steps for <c>TelemetryFlush.feature</c>: a streamed response from a host that flushes per request, read back from the collector unflushed.</summary>
/// <remarks>
/// The streamed response comes from a test-only route the scenario adds to the host (<see cref="StreamedResponse"/>), which
/// sends its first bytes and then waits for the scenario to let it finish, so the scenario can see the first bytes arrive
/// while the response is still open.
/// </remarks>
[Binding]
public sealed class TelemetryFlushSteps
{
    private const string StreamPath = "/acceptance/streamed";
    private const string FirstPart = "first part\n";

    private readonly RegistryScenario _scenario;
    private ActivityTraceId _traceId;
    private bool _firstBytesWhileOpen;
    private HttpStatusCode _status;

    public TelemetryFlushSteps(RegistryScenario scenario) => _scenario = scenario;

    [Given("a running registry that flushes its telemetry at the end of each request, with batches held for {int} minutes")]
    public Task GivenAFlushingRegistry(int minutes)
    {
        var held = TimeSpan.FromMinutes(minutes).TotalMilliseconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return _scenario.StartAsync(
            services: services =>
            {
                services.AddSingleton<StreamedResponse>();
                services.AddSingleton<IStartupFilter, StreamedResponseStartupFilter>();
            },
            settings: new Dictionary<string, string>
            {
                ["OTEL_EXPORTER_OTLP_ENDPOINT"] = RegistryInfrastructure.CollectorUrl,
                ["OTEL_EXPORTER_OTLP_PROTOCOL"] = "http/protobuf",
                // As Telemetry.feature's hosts: features run in parallel and every host's providers see the process's spans, so
                // this host exports copies of theirs. The instance id keeps this scenario to its own host's copies (CollectedTelemetry).
                ["OTEL_RESOURCE_ATTRIBUTES"] = CollectedTelemetry.InstanceSettings("deployment.environment.name=acceptance"),
                ["OTEL_BSP_SCHEDULE_DELAY"] = held,
                ["OTEL_BLRP_SCHEDULE_DELAY"] = held,
                ["OTEL_METRIC_EXPORT_INTERVAL"] = held,
                ["Telemetry:FlushEachRequest"] = "true",
            },
            kestrel: true);
    }

    [When("a client reads the first bytes of a streamed response under a trace of its own, and only then lets it finish")]
    public async Task WhenAClientReadsAStreamedResponse()
    {
        // Sent from inside a span of the client's own, as the CLI sends: the HttpClient span under it carries the traceparent, and the
        // span's trace id is what the scenario selects by. (A traceparent header set by hand would be replaced by that span's.)
        using var caller = new Activity("client");
        caller.SetParentId(ActivityTraceId.CreateRandom(), ActivitySpanId.CreateRandom(), ActivityTraceFlags.Recorded);
        caller.Start();
        _traceId = caller.TraceId;
        var gate = _scenario.Factory.Services.GetRequiredService<StreamedResponse>();
        using var http = _scenario.CreateAnonymousClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, StreamPath);

        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        _status = response.StatusCode;
        await using var body = await response.Content.ReadAsStreamAsync();

        // The response cannot finish before the gate opens below, so reading the first part here means it arrived while open.
        using var bounded = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var first = new byte[Encoding.UTF8.GetByteCount(FirstPart)];
        await body.ReadExactlyAsync(first, bounded.Token);
        _firstBytesWhileOpen = Encoding.UTF8.GetString(first) == FirstPart && !gate.Released;

        gate.Release();
        await body.CopyToAsync(Stream.Null, bounded.Token);
    }

    [Then("the first bytes arrived while the response was still open")]
    public void ThenTheFirstBytesArrivedWhileOpen() => Assert.True(_firstBytesWhileOpen, "The first bytes did not arrive before the response was let finish.");

    [Then("the response finished with {int}")]
    public void ThenTheResponseFinished(int status) => Assert.Equal(status, (int)_status);

    [Then("without being flushed by the scenario, the collector holds that request's server span and its log record")]
    public async Task ThenTheCollectorHoldsTheRequestUnflushed()
    {
        var collected = await CollectedTelemetry.WaitForAsync(_scenario.Factory.Services,
            c => c.Trace(_traceId).Any(s => s.Kind == "Server") && c.LogsOf(_traceId).Any(l => l.Body == StreamedResponse.LogLine),
            flush: false);
        Assert.Contains(collected.Trace(_traceId), s => s.Kind == "Server");
        Assert.Contains(collected.LogsOf(_traceId), l => l.Body == StreamedResponse.LogLine);
    }

    /// <summary>The test-only streamed route's gate: it sends its first part, logs a line, and waits until <see cref="Release"/>.</summary>
    public sealed class StreamedResponse
    {
        /// <summary>The Warning the route logs inside the request, so the suite's level keeps it.</summary>
        public const string LogLine = "Streamed the first part of an acceptance response.";

        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool Released => _released.Task.IsCompleted;

        public void Release() => _released.TrySetResult();

        public Task WaitAsync(CancellationToken cancellationToken) => _released.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
    }

    // Maps the streamed route in front of the API's pipeline, behind the registry's own startup filters (the flush among them).
    private sealed class StreamedResponseStartupFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Map(StreamPath, branch => branch.Run(async context =>
            {
                var gate = context.RequestServices.GetRequiredService<StreamedResponse>();
                var logger = context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Protostar.Registry.Acceptance.Streamed");
                context.Response.ContentType = "text/plain";
                await context.Response.WriteAsync(FirstPart, context.RequestAborted);
                await context.Response.Body.FlushAsync(context.RequestAborted);
                logger.LogWarning(StreamedResponse.LogLine);
                await gate.WaitAsync(context.RequestAborted);
                await context.Response.WriteAsync("last part\n", context.RequestAborted);
            }));
            next(app);
        };
    }
}
