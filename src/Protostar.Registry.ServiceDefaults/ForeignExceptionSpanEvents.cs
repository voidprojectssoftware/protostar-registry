using System.Diagnostics;

namespace Protostar.Registry.ServiceDefaults;

/// <summary>Takes a library exception's message out of every <c>exception</c> span event, whoever records it (ADR 0011).</summary>
/// <remarks>
/// <para>
/// <see cref="Activity.AddException"/> writes <c>exception.message</c> and an <c>exception.stacktrace</c> made of
/// <see cref="Exception.ToString"/>, which starts with the message, unless the tags it is given already carry them. Our
/// own spans go through <c>ProtostarTelemetry.RecordFailure</c>, which gives it both without a library message, but the
/// libraries record their own: the runtime's <c>System.Net.Http</c> client spans (the AWS SDK's calls to the object
/// store: "Name or service not known (objectstore:9000)") and Npgsql's command spans (the database's error text) call
/// <see cref="Activity.AddException"/> themselves (#193).
/// </para>
/// <para>
/// An event cannot be changed once it is on the span, so this hooks in before: an <see cref="ActivityListener"/> on every
/// source whose <see cref="ActivityListener.ExceptionRecorder"/> runs inside <see cref="Activity.AddException"/>, before the
/// defaults are added. For an exception that is or holds a library's it sets <c>exception.message</c> to <c>null</c>
/// (the exporter drops a null attribute) unless the exception itself is ours, and <c>exception.stacktrace</c> to
/// <see cref="ForeignExceptionMessages.Text"/>. It takes part in no sampling decision (no <c>Sample</c> callback), so it
/// creates no span and changes none.
/// </para>
/// <para>
/// The listener is process-wide, as <see cref="ActivitySource"/> listeners are, and installed once: every host in the
/// process gets the same rule.
/// </para>
/// </remarks>
public static class ForeignExceptionSpanEvents
{
    /// <summary>Semantic convention <c>exception.message</c>.</summary>
    public const string ExceptionMessage = "exception.message";

    /// <summary>Semantic convention <c>exception.stacktrace</c>.</summary>
    public const string ExceptionStacktrace = "exception.stacktrace";

    private static readonly Lazy<ActivityListener> Listener = new(() =>
    {
        var listener = new ActivityListener
        {
            ShouldListenTo = static _ => true,
            ExceptionRecorder = Redact,
        };
        ActivitySource.AddActivityListener(listener);
        return listener;
    });

    /// <summary>Installs the listener, once per process.</summary>
    public static void Install() => _ = Listener.Value;

    /// <summary>The tags an <c>exception</c> event for <paramref name="exception"/> gets: no library message in <c>exception.message</c> or <c>exception.stacktrace</c>.</summary>
    /// <remarks>The <see cref="ActivityListener.ExceptionRecorder"/> callback; public so its rule can be tested without a listener.</remarks>
    public static void Redact(Activity activity, Exception exception, ref TagList tags)
    {
        if (!ForeignExceptionMessages.HasForeign(exception))
            return;

        Set(ref tags, ExceptionMessage, ForeignExceptionMessages.IsOurs(exception) ? exception.Message : null);
        Set(ref tags, ExceptionStacktrace, ForeignExceptionMessages.Text(exception));
    }

    private static void Set(ref TagList tags, string key, object? value)
    {
        for (var i = 0; i < tags.Count; i++)
        {
            if (tags[i].Key == key)
            {
                tags[i] = new KeyValuePair<string, object?>(key, value);
                return;
            }
        }

        tags.Add(key, value);
    }
}
