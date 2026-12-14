using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Console;
using Microsoft.Extensions.Options;
using OpenTelemetry;
using OpenTelemetry.Logs;
using Protostar.Registry.Api.Infrastructure;
using Protostar.Registry.Api.Projects;
using Protostar.Registry.ServiceDefaults;

namespace Protostar.Registry.Tests.Infrastructure;

/// <summary>Log records carry ids, never content, and never a library exception's message (ADR 0011, registry#172).</summary>
public sealed class ContentFreeLogTests
{
    private const string RemoteWithCredentials = "https://someone:canary-token@example.com/org/repo.git";

    [Fact]
    public void A_domain_event_is_logged_as_its_type_and_ids_only()
    {
        var ownerId = Guid.NewGuid();
        var projectId = Guid.NewGuid();

        var described = LoggingDomainEventHandler<ProjectRemoteAttached>.DescribeIds(new ProjectRemoteAttached(ownerId, projectId, RemoteWithCredentials));

        Assert.Equal($"OwnerId={ownerId}, ProjectId={projectId}", described);
    }

    [Fact]
    public void An_exported_log_record_keeps_a_library_exception_type_and_stack_but_not_its_message()
    {
        var exported = new List<(Exception? Exception, Dictionary<string, object?> Attributes)>();
        using (var factory = LoggerFactory.Create(logging => logging.AddOpenTelemetry(otel =>
               {
                   otel.AddProcessor(new ForeignExceptionLogProcessor());
                   otel.AddProcessor(new SimpleLogRecordExportProcessor(new Capture(exported)));
               })))
        {
            factory.CreateLogger("test").LogError(Thrown(new InvalidOperationException("canary-library-message")), "It failed");
        }

        var (exception, attributes) = Assert.Single(exported);
        Assert.Null(exception);
        Assert.Equal(typeof(InvalidOperationException).FullName, attributes[ForeignExceptionLogProcessor.ExceptionType]);
        var stack = Assert.IsType<string>(attributes[ForeignExceptionLogProcessor.ExceptionStacktrace]);
        Assert.Contains(nameof(Thrown), stack, StringComparison.Ordinal);
        Assert.DoesNotContain(attributes.Values, v => v is string text && text.Contains("canary", StringComparison.Ordinal));
    }

    [Fact]
    public void An_exported_log_record_keeps_our_exception_whole()
    {
        var exported = new List<(Exception? Exception, Dictionary<string, object?> Attributes)>();
        var ours = Thrown(new Protostar.Registry.Api.Skills.SkillNameTakenException("code-review"));
        using (var factory = LoggerFactory.Create(logging => logging.AddOpenTelemetry(otel =>
               {
                   otel.AddProcessor(new ForeignExceptionLogProcessor());
                   otel.AddProcessor(new SimpleLogRecordExportProcessor(new Capture(exported)));
               })))
        {
            factory.CreateLogger("test").LogError(ours, "It failed");
        }

        Assert.Same(ours, Assert.Single(exported).Exception);
    }

    [Fact]
    public void A_console_line_has_a_library_exception_type_and_stack_but_not_its_message()
    {
        var formatter = new Capturing();
        using var provider = new RedactingConsoleLoggerProvider(
            new StaticOptions<ConsoleLoggerOptions>(new ConsoleLoggerOptions { FormatterName = formatter.Name }), [formatter]);

        provider.CreateLogger("test").Log(LogLevel.Error, default, "It failed", Thrown(new InvalidOperationException("canary-library-message")), (s, _) => s);

        var text = Assert.Single(formatter.Exceptions);
        Assert.StartsWith(typeof(InvalidOperationException).FullName!, text, StringComparison.Ordinal);
        Assert.Contains(nameof(Thrown), text, StringComparison.Ordinal);
        Assert.DoesNotContain("canary", text, StringComparison.Ordinal);
    }

    private static Exception Thrown(Exception exception)
    {
        try
        {
            throw exception;
        }
        catch (Exception caught)
        {
            return caught;
        }
    }

    private sealed class Capture(List<(Exception?, Dictionary<string, object?>)> exported) : BaseExporter<LogRecord>
    {
        public override ExportResult Export(in Batch<LogRecord> batch)
        {
            foreach (var record in batch)
                exported.Add((record.Exception, (record.Attributes ?? []).ToDictionary(a => a.Key, a => a.Value)));
            return ExportResult.Success;
        }
    }

    private sealed class Capturing() : ConsoleFormatter("capturing")
    {
        public List<string> Exceptions { get; } = [];

        public override void Write<TState>(in LogEntry<TState> logEntry, Microsoft.Extensions.Logging.IExternalScopeProvider? scopeProvider, TextWriter textWriter)
        {
            if (logEntry.Exception is { } exception)
                Exceptions.Add(exception.ToString());
        }
    }

    private sealed class StaticOptions<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue => value;

        public T Get(string? name) => value;

        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }
}
