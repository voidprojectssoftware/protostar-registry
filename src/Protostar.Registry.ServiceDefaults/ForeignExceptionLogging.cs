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
        var foreign = data.Exception is { } thrown && ForeignExceptionMessages.HasForeign(thrown) ? thrown : null;
        var heldInAttributes = data.Attributes?.Any(a => a.Value is Exception held && ForeignExceptionMessages.HasForeign(held)) == true;
        if (foreign is null && !heldInAttributes)
            return;

        // The library's own text around the exception: EF writes the exception's ToString() into its message (#193).
        if (data.FormattedMessage is { } formatted && foreign is not null)
            data.FormattedMessage = ForeignExceptionMessages.Redact(formatted, foreign);
        if (data.Body is { } body && foreign is not null)
            data.Body = ForeignExceptionMessages.Redact(body, foreign);

        var attributes = (data.Attributes ?? [])
            .Select(a => new KeyValuePair<string, object?>(a.Key, ForeignExceptionMessages.RedactValue(a.Value, foreign)))
            .ToList();
        if (foreign is not null)
        {
            attributes.Add(new(ExceptionType, foreign.GetType().FullName));
            attributes.Add(new(ExceptionStacktrace, ForeignExceptionMessages.Text(foreign)));
            data.Exception = null;
        }

        data.Attributes = attributes;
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
            var foreign = exception is not null && ForeignExceptionMessages.HasForeign(exception) ? exception : null;
            var properties = state as IReadOnlyList<KeyValuePair<string, object?>>;
            var heldInState = properties?.Any(p => p.Value is Exception held && ForeignExceptionMessages.HasForeign(held)) == true;
            if (foreign is null && !heldInState)
            {
                _inner.Log(logLevel, eventId, state, exception, formatter);
                return;
            }

            // The JSON formatter writes the state too (its ToString() and each property), so the library's text around the
            // exception, such as EF's message holding the exception's ToString(), is redacted there as in the line (#193).
            var message = formatter(state, exception);
            var redacted = new RedactedState(
                foreign is null ? message : ForeignExceptionMessages.Redact(message, foreign),
                properties?.Select(p => new KeyValuePair<string, object?>(p.Key, ForeignExceptionMessages.RedactValue(p.Value, foreign))).ToList() ?? []);
            _inner.Log(logLevel, eventId, redacted, foreign is null ? exception : new RedactedException(foreign), static (s, _) => s.Message);
        }
    }

    /// <summary>A log state with library messages taken out: the line's message and the original state's properties.</summary>
    private sealed class RedactedState(string message, IReadOnlyList<KeyValuePair<string, object?>> properties) : IReadOnlyList<KeyValuePair<string, object?>>
    {
        public string Message { get; } = message;

        public KeyValuePair<string, object?> this[int index] => properties[index];

        public int Count => properties.Count;

        public IEnumerator<KeyValuePair<string, object?>> GetEnumerator() => properties.GetEnumerator();

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();

        public override string ToString() => Message;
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
