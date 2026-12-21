using System.Collections.Concurrent;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Protostar.Registry.Acceptance.Support;

/// <summary>An OTLP/HTTP endpoint on loopback that records each export it receives before answering, or never answers.</summary>
/// <remarks>
/// For the relay's inline mode (registry#252): what it records it records before it answers, so a scenario can tell whether the
/// registry answered its caller before or after the forward. The run's collector cannot show that, since it writes what it receives
/// later. One per scenario that asks for it, stopped when the scenario ends.
/// </remarks>
public sealed class RecordingOtlpEndpoint : IAsyncDisposable
{
    private readonly ConcurrentQueue<(string Signal, byte[] Body)> _received = new();
    private WebApplication? _app;

    /// <summary>The endpoint's base URL, to set as <c>OTEL_EXPORTER_OTLP_ENDPOINT</c>.</summary>
    public string Url { get; private set; } = "";

    /// <summary>Starts listening on a free loopback port.</summary>
    /// <param name="answers"><c>false</c> to hold every request until the caller gives up, as a collector that has stopped answering.</param>
    public async Task StartAsync(bool answers)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        app.MapPost("/v1/{signal}", async (string signal, HttpContext context) =>
        {
            using var buffer = new MemoryStream();
            await context.Request.Body.CopyToAsync(buffer, context.RequestAborted);
            _received.Enqueue((signal, buffer.ToArray()));
            if (!answers)
                await Task.Delay(Timeout.Infinite, context.RequestAborted);
            return Results.Ok();
        });
        await app.StartAsync();
        _app = app;
        Url = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
    }

    /// <summary>The signal of each export received so far, <c>traces</c>, <c>logs</c> or <c>metrics</c>, in alphabetical order.</summary>
    public IReadOnlyList<string> Signals => _received.Select(export => export.Signal).Order(StringComparer.Ordinal).ToList();

    /// <summary>How many received bodies hold <paramref name="bytes"/>, such as a span's raw trace id.</summary>
    /// <remarks>The registry's own exports arrive here too, so a scenario counts what holds its own ids rather than all it received.</remarks>
    public int CountHolding(ReadOnlySpan<byte> bytes)
    {
        var count = 0;
        foreach (var (_, body) in _received)
            if (body.AsSpan().IndexOf(bytes) >= 0)
                count++;
        return count;
    }

    /// <summary>Everything received as text: OTLP's strings are readable in it, whatever is around them.</summary>
    public string ReceivedText => string.Join('\n', _received.Select(export => Encoding.UTF8.GetString(export.Body)));

    public async ValueTask DisposeAsync()
    {
        if (_app is null)
            return;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await _app.StopAsync(stop.Token);
        await _app.DisposeAsync();
        _app = null;
    }
}
