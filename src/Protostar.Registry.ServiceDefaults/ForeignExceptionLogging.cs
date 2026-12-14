using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Console;
using Microsoft.Extensions.Options;
using OpenTelemetry;
using OpenTelemetry.Logs;

namespace Protostar.Registry.ServiceDefaults;

/// <summary>Takes a library exception's message out of every OTLP log record before it is exported (ADR 0011).</summary>
/// <remarks>
/// <para>
/// The OTLP exporter writes a log record's exception as <c>exception.type</c>, <c>exception.message</c> and
/// <c>exception.stacktrace</c> (its <c>ToString()</c>, which starts with the message). For an exception that is not ours
/// this processor moves the exception into attributes itself, the full type name and
/// <see cref="ForeignExceptionMessages.Text"/>, and clears <see cref="LogRecord.Exception"/>, so the message never reaches
/// the exporter. This covers every log line with an exception: ours, EF's and ASP.NET Core's own "An unhandled exception
/// has occurred" at the request boundary.
/// </para>
/// <para>It must run before the exporter's processor, so it is added before <c>UseOtlpExporter</c>.</para>
/// </remarks>
public sealed class ForeignExceptionLogProcessor : BaseProcessor<LogRecord>
{
    /// <summary>Semantic convention <c>exception.type</c>.</summary>
    public const string ExceptionType = "exception.type";

    /// <summary>Semantic convention <c>exception.stacktrace</c>.</summary>
    public const string ExceptionStacktrace = "exception.stacktrace";

    public override void OnEnd(LogRecord data)
    {
        if (data.Exception is not { } exception || !ForeignExceptionMessages.HasForeign(exception))
            return;

        var attributes = new List<KeyValuePair<string, object?>>(data.Attributes ?? [])
        {
            new(ExceptionType, exception.GetType().FullName),
            new(ExceptionStacktrace, ForeignExceptionMessages.Text(exception)),
        };
        data.Attributes = attributes;
        data.Exception = null;
    }
}

/// <summary>The console logger, with each library exception's message taken out before it is written (ADR 0011).</summary>
/// <remarks>
/// <para>
/// Console lines reach the telemetry backend too (<c>docker logs</c>, shipped by Alloy to Loki), and both console formatters
/// write <c>exception.ToString()</c>, which starts with the message. This provider wraps the real
/// <see cref="ConsoleLoggerProvider"/> and hands it a <see cref="RedactedException"/> in place of any exception that is not
/// ours, whose <c>ToString()</c> is <see cref="ForeignExceptionMessages.Text"/>: type and stack, no message.
/// </para>
/// <para>
/// It carries the <c>Console</c> alias, so <c>Logging:Console:*</c> filter rules apply to it as to the provider it wraps,
/// and it passes the external scope provider through, so the trace and span ids still reach the JSON lines.
/// </para>
/// </remarks>
[ProviderAlias("Console")]
public sealed class RedactingConsoleLoggerProvider : ILoggerProvider, ISupportExternalScope
{
    private readonly ConsoleLoggerProvider _console;

    public RedactingConsoleLoggerProvider(IOptionsMonitor<ConsoleLoggerOptions> options, IEnumerable<ConsoleFormatter> formatters) =>
        _console = new ConsoleLoggerProvider(options, formatters);

    public ILogger CreateLogger(string categoryName) => new Logger(_console.CreateLogger(categoryName));

    public void SetScopeProvider(IExternalScopeProvider scopeProvider) => _console.SetScopeProvider(scopeProvider);

    public void Dispose() => _console.Dispose();

    private sealed class Logger : ILogger
    {
        private readonly ILogger _inner;

        public Logger(ILogger inner) => _inner = inner;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => _inner.BeginScope(state);

        public bool IsEnabled(LogLevel logLevel) => _inner.IsEnabled(logLevel);

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (exception is not null && ForeignExceptionMessages.HasForeign(exception))
            {
                var redacted = new RedactedException(exception);
                _inner.Log(logLevel, eventId, state, redacted, (s, _) => formatter(s, exception));
                return;
            }

            _inner.Log(logLevel, eventId, state, exception, formatter);
        }
    }
}

/// <summary>Stands in for an exception that is not ours on the console: its text is its types and stack traces, without messages.</summary>
/// <param name="original">The exception it stands in for.</param>
public sealed class RedactedException(Exception original) : Exception(original.GetType().FullName)
{
    /// <summary>The exception it stands in for.</summary>
    public Exception Original { get; } = original;

    public override string? StackTrace => Original.StackTrace;

    public override string ToString() => ForeignExceptionMessages.Text(Original);
}

/// <summary>Wires the console and OTLP log redaction and the console's format.</summary>
public static class ForeignExceptionLoggingExtensions
{
    /// <summary>Replaces the console provider with <see cref="RedactingConsoleLoggerProvider"/>.</summary>
    public static IServiceCollection RedactConsoleExceptions(this IServiceCollection services)
    {
        services.RemoveAll<ConsoleLoggerProvider>();
        for (var i = services.Count - 1; i >= 0; i--)
        {
            if (services[i].ServiceType == typeof(ILoggerProvider) && services[i].ImplementationType == typeof(ConsoleLoggerProvider))
                services.RemoveAt(i);
        }

        services.TryAddEnumerable(ServiceDescriptor.Singleton<ILoggerProvider, RedactingConsoleLoggerProvider>());
        return services;
    }
}
