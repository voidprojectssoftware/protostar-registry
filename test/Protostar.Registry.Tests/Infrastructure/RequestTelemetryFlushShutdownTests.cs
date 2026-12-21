using System.Diagnostics;
using System.Runtime.ExceptionServices;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Trace;
using Protostar.Registry.ServiceDefaults;

namespace Protostar.Registry.Tests.Infrastructure;

/// <summary>
/// A host that flushes per request does so while it runs, and does nothing once it has stopped: a request that ends while the
/// host is being disposed, its own or another host's in the same process, is not failed by it (registry#294).
/// </summary>
/// <remarks>
/// The moment that matters is between a service provider refusing to resolve and its tracer provider being disposed. It is
/// held open, not raced for: <see cref="DuringDisposal"/> is the last singleton made, so it is the first disposed.
/// The hosts run on <see cref="DirectServer"/>, where what the end of a request throws reaches the test. ASP.NET Core's test
/// server has already completed the response by then, so its client sees the failure only sometimes.
/// </remarks>
[Collection(nameof(ProcessWideTelemetry))]
public sealed class RequestTelemetryFlushShutdownTests
{
    private const string Recorded = "always_on";
    private const string NotRecorded = "always_off";

    [Theory]
    [InlineData(Recorded)]
    [InlineData(NotRecorded)]
    public async Task A_running_host_flushes_once_for_each_request(string sampler)
    {
        var flushes = new FlushCounter();
        await using var host = await StartAsync(flushes, sampler);

        Assert.Equal(200, await RequestAsync(host, "/"));
        Assert.Equal(1, flushes.Count);
        Assert.Equal(200, await RequestAsync(host, "/"));
        Assert.Equal(2, flushes.Count);
    }

    [Fact]
    public async Task Another_hosts_request_that_ends_while_a_flushing_host_is_disposed_succeeds()
    {
        var flushes = new FlushCounter();
        await using var other = await StartAsync(flushes: null, Recorded);
        var stopping = await StartAsync(flushes, Recorded);

        int? status = null;
        var before = -1;
        await StopAndDisposeAsync(stopping, async () =>
        {
            before = flushes.Count;
            status = await RequestAsync(other, "/");
        });

        Assert.Equal(200, status);
        Assert.True(flushes.SpansSeen > 0, "The stopping host did not see the other host's request, so this proved nothing.");
        Assert.Equal(before, flushes.Count);
    }

    [Theory]
    [InlineData(Recorded)]
    [InlineData(NotRecorded)]
    public async Task A_hosts_own_request_that_ends_while_it_is_disposed_succeeds(string sampler)
    {
        var flushes = new FlushCounter();
        var host = await StartAsync(flushes, sampler);
        var gate = host.Services.GetRequiredService<Gate>();
        var request = RequestAsync(host, "/held");
        await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(20));

        int? status = null;
        var before = -1;
        await StopAndDisposeAsync(host, async () =>
        {
            before = flushes.Count;
            gate.Opened.SetResult();
            status = await request;
        });

        Assert.Equal(200, status);
        Assert.Equal(sampler == Recorded ? 1 : 0, flushes.SpansSeen);
        Assert.Equal(before, flushes.Count);
    }

    [Fact]
    public async Task A_flush_after_disposal_does_nothing()
    {
        var flushes = new FlushCounter();
        var host = await StartAsync(flushes, Recorded);
        var flush = host.Services.GetRequiredService<RequestTelemetryFlush>();
        await StopAndDisposeAsync(host, () => Task.CompletedTask);
        var before = flushes.Count;

        flush.Flush();

        Assert.Equal(before, flushes.Count);
    }

    /// <summary>Starts a host over ServiceDefaults' OpenTelemetry on a <see cref="DirectServer"/>; one with <paramref name="flushes"/> flushes at the end of each request.</summary>
    private static async Task<WebApplication> StartAsync(FlushCounter? flushes, string sampler)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Production, ApplicationName = typeof(RequestTelemetryFlushShutdownTests).Assembly.GetName().Name });
        builder.Services.AddSingleton<IServer, DirectServer>();
        builder.Logging.ClearProviders();
        builder.Configuration["OTEL_TRACES_SAMPLER"] = sampler;
        builder.Configuration[RequestTelemetryFlush.Setting] = flushes is null ? "false" : "true";
        builder.ConfigureOpenTelemetry();
        if (flushes is not null)
            builder.Services.ConfigureOpenTelemetryTracerProvider(tracing => tracing.AddProcessor(flushes));
        builder.Services.AddSingleton<Gate>();
        builder.Services.AddSingleton<DuringDisposal>();

        var app = builder.Build();
        app.MapGet("/", () => "ok");
        app.MapGet("/held", async (Gate gate) =>
        {
            gate.Entered.SetResult();
            await gate.Opened.Task;
            return "ok";
        });
        await app.StartAsync();
        return app;
    }

    /// <summary>Sends <paramref name="host"/> a request and returns its status once the request is over, its span and its completion callbacks included.</summary>
    private static Task<int> RequestAsync(WebApplication host, string path) => ((DirectServer)host.Services.GetRequiredService<IServer>()).RequestAsync(path);

    /// <summary>Stops and disposes <paramref name="host"/>, running <paramref name="act"/> once its service provider refuses to resolve and before its tracer provider is disposed.</summary>
    private static async Task StopAndDisposeAsync(WebApplication host, Func<Task> act)
    {
        var services = host.Services;
        ExceptionDispatchInfo? failure = null;
        services.GetRequiredService<DuringDisposal>().Act = async () =>
        {
            Assert.Throws<ObjectDisposedException>(() => services.GetService<TracerProvider>());
            // Kept until the disposal is over: thrown here it would end it, and leave this host's listeners to fail other tests.
            try
            {
                await act().WaitAsync(TimeSpan.FromSeconds(20));
            }
            catch (Exception exception)
            {
                failure = ExceptionDispatchInfo.Capture(exception);
            }
        };
        await host.StopAsync();
        await host.DisposeAsync();
        failure?.Throw();
    }

    private sealed class DuringDisposal : IAsyncDisposable
    {
        public Func<Task> Act { get; set; } = () => Task.CompletedTask;

        public async ValueTask DisposeAsync() => await Act();
    }

    private sealed class Gate
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Opened { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>A server that runs a request in the caller's own task, in the order Kestrel does: the pipeline, the completion callbacks, then the end of the request's span.</summary>
    private sealed class DirectServer : IServer
    {
        private Func<IFeatureCollection, Task>? _run;

        public IFeatureCollection Features { get; } = new FeatureCollection();

        public Task StartAsync<TContext>(IHttpApplication<TContext> application, CancellationToken cancellationToken) where TContext : notnull
        {
            _run = async features =>
            {
                var context = application.CreateContext(features);
                await application.ProcessRequestAsync(context);
                await ((Response)features.GetRequiredFeature<IHttpResponseFeature>()).CompleteAsync();
                application.DisposeContext(context, null);
            };
            return Task.CompletedTask;
        }

        public async Task<int> RequestAsync(string path)
        {
            var response = new Response();
            var features = new FeatureCollection();
            features.Set<IHttpRequestFeature>(new HttpRequestFeature { Method = "GET", Path = path });
            features.Set<IHttpResponseFeature>(response);
            features.Set<IHttpResponseBodyFeature>(new StreamResponseBodyFeature(Stream.Null));
            await _run!(features);
            return response.StatusCode;
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public void Dispose()
        {
        }

        private sealed class Response : HttpResponseFeature
        {
            private readonly Stack<Func<Task>> _completed = new();

            public override void OnCompleted(Func<object, Task> callback, object state) => _completed.Push(() => callback(state));

            public async Task CompleteAsync()
            {
                while (_completed.TryPop(out var callback))
                    await callback();
            }
        }
    }

    /// <summary>Counts the flushes of the tracer provider it is added to, and the spans that provider saw end.</summary>
    private sealed class FlushCounter : BaseProcessor<Activity>
    {
        private int _count;
        private int _spans;

        public int Count => Volatile.Read(ref _count);

        public int SpansSeen => Volatile.Read(ref _spans);

        public override void OnEnd(Activity data) => Interlocked.Increment(ref _spans);

        protected override bool OnForceFlush(int timeoutMilliseconds)
        {
            Interlocked.Increment(ref _count);
            return true;
        }
    }
}
