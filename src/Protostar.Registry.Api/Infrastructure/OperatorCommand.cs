using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Hosting;
using OpenTelemetry.Exporter;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace Protostar.Registry.Api.Infrastructure;

/// <summary>Runs an operator command (<c>migrate</c>, <c>compact-sessions</c>) in one trace and exports its telemetry before the process ends (registry#288).</summary>
/// <remarks>
/// <para>
/// A command never starts the host, whose OpenTelemetry service is what makes the tracer and the meter, and it ends sooner than
/// the batch exporters send. So this makes the two providers itself, which starts no hosted service and no server, and flushes
/// them and the logger when the command returns, throws, or is told to stop with SIGTERM.
/// </para>
/// <para>
/// The exit code is the command's own, and an exception still ends the process as it did. The three providers are flushed at once,
/// each once, on threads the process does not wait for: a metric export takes as long as the collector lets it, whatever
/// timeout its flush is given, so only not waiting bounds it.
/// </para>
/// <para>Without an endpoint to export to, it only calls the command.</para>
/// </remarks>
public static class OperatorCommand
{
    /// <summary>How long the flush at the end may take, for all signals together, as a <see cref="TimeSpan"/>: <c>Telemetry:CommandFlushTimeout</c>, 3 seconds by default.</summary>
    /// <remarks>Not <c>Telemetry:FlushTimeout</c>, which a host on AWS Lambda sets too low for a new process's first connection.</remarks>
    public const string FlushTimeoutSetting = "Telemetry:CommandFlushTimeout";

    private static readonly TimeSpan DefaultFlushTimeout = TimeSpan.FromSeconds(3);

    /// <summary>Makes the exporters of a command's host send each export once, instead of retrying it as every other client of the registry does.</summary>
    /// <remarks>The first retry comes about two seconds after a failure, so with it an endpoint that refuses connections would cost a command the whole flush timeout.</remarks>
    public static void ExportWithoutRetries(IServiceCollection services) =>
        services.ConfigureAll<OtlpExporterOptions>(options =>
            options.HttpClientFactory = () => new HttpClient { Timeout = TimeSpan.FromMilliseconds(options.TimeoutMilliseconds) });

    /// <summary>Runs <paramref name="command"/> and returns its exit code.</summary>
    /// <param name="services">The services of a host that was built and not started.</param>
    /// <param name="name">The command's name, one of the fixed set Program takes: it names the span.</param>
    /// <param name="command">The command, returning its exit code.</param>
    public static async Task<int> RunAsync(IServiceProvider services, string name, Func<Task<int>> command)
    {
        var configuration = services.GetRequiredService<IConfiguration>();
        if (!Extensions.ExportsAnything(configuration))
            return await command();

        // Asking for a provider makes it, and it listens from then on.
        var tracer = services.GetService<TracerProvider>();
        var meter = services.GetService<MeterProvider>();
        var logger = services.GetService<LoggerProvider>();
        var timeout = FlushTimeout(configuration);

        using var activity = ProtostarTelemetry.StartCommand(name);

        // Not cancelled, so once this returns the signal does what it would have done without it.
        using var terminated = PosixSignalRegistration.Create(PosixSignal.SIGTERM, _ =>
        {
            activity?.SetStatus(ActivityStatusCode.Error, "SIGTERM");
            activity.Outcome(ProtostarOutcome.Failed);
            activity?.Stop();
            FlushAsync().Wait();
        });

        try
        {
            var exitCode = await command();
            activity.ExitCode(exitCode);
            return exitCode;
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(OperatorCommand).FullName!).CommandFailed(exception, name);
            throw;
        }
        finally
        {
            // Before the flush, so the command's own span is in it.
            activity?.Stop();
            await FlushAsync();
        }

        Task FlushAsync()
        {
            var milliseconds = (int)timeout.TotalMilliseconds;
            var flushed = Task.WhenAll(
                Task.Run(() => tracer?.ForceFlush(milliseconds)),
                Task.Run(() => logger?.ForceFlush(milliseconds)),
                Task.Run(() => meter?.ForceFlush(milliseconds)));
            return Task.WhenAny(flushed, Task.Delay(timeout));
        }
    }

    /// <summary>The configured <see cref="FlushTimeoutSetting"/>, or the default when it is unset, not a time, not positive or over a day.</summary>
    internal static TimeSpan FlushTimeout(IConfiguration configuration) =>
        TimeSpan.TryParse(configuration[FlushTimeoutSetting], System.Globalization.CultureInfo.InvariantCulture, out var configured)
        && configured > TimeSpan.Zero && configured <= TimeSpan.FromDays(1)
            ? configured
            : DefaultFlushTimeout;
}
