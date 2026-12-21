using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Runtime.CompilerServices;
using System.Text;
using Protostar.Registry.ServiceDefaults;

namespace Protostar.Registry.Api.Infrastructure;

/// <summary>The registry's own spans: one per application service method, domain event handler and background pass (ADR 0011).</summary>
/// <remarks>
/// <para>
/// Every public method of an application service that an endpoint or MCP tool calls starts with
/// <c>using var activity = ProtostarTelemetry.StartService&lt;TheService&gt;();</c> and tags what it acted on and how it
/// ended through the extension methods here (<see cref="Resource"/>, <see cref="Owner"/>, <see cref="Outcome"/>,
/// <see cref="Refused"/>). Those are the only places the registry sets a tag, so every key is a
/// <see cref="ProtostarAttributes"/> constant or a semantic convention; <c>TelemetryArchitectureTests</c> holds both rules.
/// </para>
/// <para>
/// The returned <see cref="Activity"/> is <c>null</c> when nothing listens (the <c>Testing</c> host, a host with tracing
/// off), so every helper takes a nullable receiver and does nothing then.
/// </para>
/// </remarks>
public static class ProtostarTelemetry
{
    /// <summary>The source's name: the API assembly's, which ServiceDefaults registers as <c>builder.Environment.ApplicationName</c>.</summary>
    public const string SourceName = "Protostar.Registry.Api";

    /// <summary>The registry's one <see cref="ActivitySource"/>.</summary>
    public static readonly ActivitySource Source = new(SourceName, ApiInfo.Version);

    /// <summary>The registry's one <see cref="System.Diagnostics.Metrics.Meter"/>, under the source's name, which ServiceDefaults adds to the metrics it exports.</summary>
    public static readonly Meter Meter = new(SourceName, ApiInfo.Version);

    // Span names, one per (type, method), built once: the hot path allocates no string.
    private static readonly ConcurrentDictionary<(Type, string), string> Names = new();

    // Exceptions already recorded as an event on some span, so a failure that leaves several spans is recorded once.
    private static readonly ConditionalWeakTable<Exception, object> Recorded = new();

    /// <summary>Starts the span of an application service method, named <c>{TService}.{method without Async}</c>, kind Internal.</summary>
    /// <remarks>Takes no name on purpose: a resource's name or id never goes in a span name, only in its attributes.</remarks>
    /// <typeparam name="TService">The application service.</typeparam>
    /// <param name="method">The calling method, filled in by the compiler.</param>
    /// <returns>The started span, or <c>null</c> when nothing listens.</returns>
    public static Activity? StartService<TService>([CallerMemberName] string method = "") =>
        Source.StartActivity(Name(typeof(TService), method), ActivityKind.Internal);

    /// <summary>Starts the span of a domain event handler, named <c>{THandler}.Handle</c>; it nests under the span that saved the event.</summary>
    /// <typeparam name="THandler">The handler.</typeparam>
    /// <returns>The started span, or <c>null</c> when nothing listens.</returns>
    public static Activity? StartHandler<THandler>() =>
        Source.StartActivity(Name(typeof(THandler), "Handle"), ActivityKind.Internal);

    /// <summary>Starts one pass of a background service, named <c>{TService}.Pass</c>, as the root of a trace of its own.</summary>
    /// <typeparam name="TService">The hosted service.</typeparam>
    /// <returns>The started span, or <c>null</c> when nothing listens.</returns>
    public static Activity? StartPass<TService>()
    {
        // A pass runs on a timer, not for a request: it never continues whatever span happens to be current.
        Activity.Current = null;
        return Source.StartActivity(Name(typeof(TService), "Pass"), ActivityKind.Internal, parentContext: default);
    }

    /// <summary>Starts the span of an operator command, named <c>Command.{command}</c>, as the root of the command's trace.</summary>
    /// <param name="command">The command's name, one of the fixed set Program takes, never an argument as typed.</param>
    /// <returns>The started span, or <c>null</c> when nothing listens.</returns>
    public static Activity? StartCommand(string command) =>
        Source.StartActivity("Command." + command, ActivityKind.Internal);

    /// <summary>Records the resource a span acted on: its kind, and whichever of id, name and version are known.</summary>
    /// <param name="activity">The span, or <c>null</c>.</param>
    /// <param name="kind">One of <see cref="ProtostarAttributes.ResourceKinds"/>.</param>
    /// <param name="id">The resource's id, when known.</param>
    /// <param name="name">The resource's name or relative path as the user named it, when one resource is acted on.</param>
    /// <param name="version">The version pushed or read, when there is one.</param>
    public static Activity? Resource(this Activity? activity, string kind, Guid? id = null, string? name = null, int? version = null)
    {
        if (activity is null)
            return null;
        activity.SetTag(ProtostarAttributes.ResourceKind, kind);
        if (id is { } knownId && knownId != Guid.Empty)
            activity.SetTag(ProtostarAttributes.ResourceId, knownId.ToString());
        if (!string.IsNullOrEmpty(name))
            activity.SetTag(ProtostarAttributes.ResourceName, name);
        if (version is { } knownVersion)
            activity.SetTag(ProtostarAttributes.ResourceVersion, knownVersion);
        return activity;
    }

    /// <summary>Records the resource's id once it is known (a create, a lookup by name).</summary>
    public static Activity? ResourceId(this Activity? activity, Guid? id)
    {
        if (id is { } knownId && knownId != Guid.Empty)
            activity?.SetTag(ProtostarAttributes.ResourceId, knownId.ToString());
        return activity;
    }

    /// <summary>Records the resource's name once it is known (a name read from a manifest).</summary>
    public static Activity? ResourceName(this Activity? activity, string? name)
    {
        if (!string.IsNullOrEmpty(name))
            activity?.SetTag(ProtostarAttributes.ResourceName, name);
        return activity;
    }

    /// <summary>Records the version pushed or read once it is known.</summary>
    public static Activity? ResourceVersion(this Activity? activity, int? version)
    {
        if (version is { } known)
            activity?.SetTag(ProtostarAttributes.ResourceVersion, known);
        return activity;
    }

    /// <summary>Records the user the action is for.</summary>
    public static Activity? Owner(this Activity? activity, Guid ownerId)
    {
        activity?.SetTag(ProtostarAttributes.OwnerId, ownerId.ToString());
        return activity;
    }

    /// <summary>Records the caller: the user and, when its credential names one, the machine.</summary>
    public static Activity? Caller(this Activity? activity, Identity.RegistryCaller caller)
    {
        if (activity is null)
            return null;
        activity.SetTag(ProtostarAttributes.OwnerId, caller.UserId.ToString());
        if (caller.MachineId is { } machine)
            activity.SetTag(ProtostarAttributes.MachineId, machine.ToString());
        return activity;
    }

    /// <summary>Records the project a project-scoped action acts in, when there is one.</summary>
    public static Activity? Project(this Activity? activity, Guid? projectId)
    {
        if (projectId is { } known && known != Guid.Empty)
            activity?.SetTag(ProtostarAttributes.ProjectId, known.ToString());
        return activity;
    }

    /// <summary>Records the machine the action came from or acts on, when there is one.</summary>
    public static Activity? Machine(this Activity? activity, Guid? machineId)
    {
        if (machineId is { } known && known != Guid.Empty)
            activity?.SetTag(ProtostarAttributes.MachineId, known.ToString());
        return activity;
    }

    /// <summary>Records which OTLP signal the telemetry relay carried, <c>traces</c> or <c>logs</c>.</summary>
    public static Activity? Signal(this Activity? activity, string signal)
    {
        activity?.SetTag(ProtostarAttributes.TelemetrySignal, signal);
        return activity;
    }

    /// <summary>Records how many items a batch, list or search held.</summary>
    public static Activity? Items(this Activity? activity, int count)
    {
        activity?.SetTag(ProtostarAttributes.ItemCount, count);
        return activity;
    }

    /// <summary>Records how many bytes an upload or read carried.</summary>
    public static Activity? Bytes(this Activity? activity, long bytes)
    {
        activity?.SetTag(ProtostarAttributes.Bytes, bytes);
        return activity;
    }

    /// <summary>Records how the operation ended, one of <see cref="ProtostarOutcome"/>. The status stays Unset.</summary>
    public static Activity? Outcome(this Activity? activity, string outcome)
    {
        activity?.SetTag(ProtostarAttributes.Outcome, outcome);
        return activity;
    }

    /// <summary>Records a command's exit code and outcome. Any code but 0 is status Error, as the convention for <c>process.exit.code</c> says.</summary>
    public static Activity? ExitCode(this Activity? activity, int exitCode)
    {
        activity?.SetTag(ProtostarAttributes.ProcessExitCode, exitCode);
        if (exitCode != 0)
            activity?.SetStatus(ActivityStatusCode.Error);
        return activity.Outcome(exitCode == 0 ? ProtostarOutcome.Ok : ProtostarOutcome.Failed);
    }

    /// <summary>Records a refusal: <c>protostar.outcome=refused</c> and the refusal's slug. A refusal is not an error, so the status stays Unset.</summary>
    /// <param name="activity">The span, or <c>null</c>.</param>
    /// <param name="refusal">A low-cardinality kebab-case slug (<c>stale-version</c>, <c>name-taken</c>), never a message.</param>
    public static Activity? Refused(this Activity? activity, string refusal)
    {
        if (activity is null)
            return null;
        activity.SetTag(ProtostarAttributes.Outcome, ProtostarOutcome.Refused);
        activity.SetTag(ProtostarAttributes.Refusal, refusal);
        return activity;
    }

    /// <summary>Records a refusal named by an error enum's member, as its kebab-case slug (<c>StaleVersion</c> is <c>stale-version</c>).</summary>
    public static Activity? Refused<TError>(this Activity? activity, TError error) where TError : struct, Enum =>
        activity.Refused(Slug(error.ToString()));

    /// <summary>Marks a span failed: status Error, <c>error.type</c>, and the exception as an <c>exception</c> event once.</summary>
    /// <remarks>
    /// <para>
    /// Call it from a <c>catch</c> that rethrows. The exception is recorded as an event on the first span that records it and
    /// only marks the status of the spans it leaves after that, so a failure deep in a nested call is one event.
    /// </para>
    /// <para>
    /// The exception's message is recorded (as <c>exception.message</c>, in <c>exception.stacktrace</c> and as the status
    /// description) only when its type is in a <c>Protostar.*</c> namespace, whose messages we write and review. A library's
    /// message (YamlDotNet, Npgsql, the AWS SDK) can quote the input it choked on, so it is never recorded: the event carries
    /// the type and stack trace alone.
    /// </para>
    /// </remarks>
    /// <param name="activity">The span, or <c>null</c>.</param>
    /// <param name="exception">The failure.</param>
    public static void RecordFailure(Activity? activity, Exception exception)
    {
        if (activity is null)
            return;

        var ours = IsOurs(exception);
        activity.SetStatus(ActivityStatusCode.Error, ours ? exception.Message : null);
        activity.SetTag(ProtostarAttributes.ErrorType, exception.GetType().FullName);
        activity.SetTag(ProtostarAttributes.Outcome, ProtostarOutcome.Failed);

        if (Recorded.TryGetValue(exception, out _))
            return;
        Recorded.AddOrUpdate(exception, Marker);

        if (!ForeignExceptionMessages.HasForeign(exception))
        {
            activity.AddException(exception);
            return;
        }

        // Activity.AddException adds exception.message and an exception.stacktrace made of ToString(), which starts with
        // the message, unless the tags already carry them: give it both, without the message.
        // (An exception of ours with a library exception inside keeps its own message.)
        var message = ours ? exception.Message : null;
        var tags = new TagList
        {
            { ProtostarAttributes.ExceptionMessage, message },
            { ProtostarAttributes.ExceptionStacktrace, StackTraceWithoutMessages(exception) },
        };
        activity.AddException(exception, tags);
    }

    private static readonly object Marker = new();

    private static bool IsOurs(Exception exception) => ForeignExceptionMessages.IsOurs(exception);

    // The exception's type and stack, then each inner exception's, as ToString() lays them out but with no message.
    private static string StackTraceWithoutMessages(Exception exception) => ForeignExceptionMessages.Text(exception);

    private static string Name(Type type, string method) =>
        Names.GetOrAdd((type, method), static key =>
        {
            var typeName = key.Item1.Name;
            var tick = typeName.IndexOf('`');
            if (tick >= 0)
                typeName = typeName[..tick];
            var methodName = key.Item2.EndsWith("Async", StringComparison.Ordinal) ? key.Item2[..^"Async".Length] : key.Item2;
            return typeName + "." + methodName;
        });

    /// <summary>A PascalCase name as a kebab-case slug: <c>StaleVersion</c> is <c>stale-version</c>.</summary>
    public static string Slug(string pascal)
    {
        var slug = new StringBuilder(pascal.Length + 4);
        for (var i = 0; i < pascal.Length; i++)
        {
            var c = pascal[i];
            if (char.IsUpper(c))
            {
                if (i > 0)
                    slug.Append('-');
                slug.Append(char.ToLowerInvariant(c));
            }
            else
                slug.Append(c);
        }

        return slug.ToString();
    }
}
