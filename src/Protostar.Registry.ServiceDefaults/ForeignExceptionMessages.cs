using System.Text;

namespace Protostar.Registry.ServiceDefaults;

/// <summary>Which exception messages telemetry may carry: ours, never a library's (ADR 0011, "Status and errors").</summary>
/// <remarks>
/// A library's message (YamlDotNet, Npgsql, the AWS SDK, ASP.NET Core) can quote the input it choked on, so spans, OTLP log
/// records and console lines carry such an exception's type and stack trace only. An exception whose type is in a
/// <c>Protostar.*</c> namespace keeps its message: we write and review those.
/// </remarks>
public static class ForeignExceptionMessages
{
    /// <summary>Whether the exception's type is ours (in a <c>Protostar.*</c> namespace), so its message may be recorded.</summary>
    public static bool IsOurs(Exception exception) =>
        exception.GetType().Namespace?.StartsWith("Protostar.", StringComparison.Ordinal) == true;

    /// <summary>Whether the exception or any exception inside it is not ours, so its text needs <see cref="Text"/>.</summary>
    public static bool HasForeign(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (!IsOurs(current))
                return true;
        }

        return false;
    }

    /// <summary>The shortest library message <see cref="Redact"/> looks for in other text; shorter ones are left, as too short to quote input and too likely to match ordinary words.</summary>
    public const int ShortestRedactedMessage = 8;

    /// <summary><paramref name="text"/> with every trace of a library message from <paramref name="exception"/> taken out: the exception's text swapped for <see cref="Text"/>, then any message left swapped for its exception's type name.</summary>
    /// <remarks>
    /// <para>
    /// For text a library wrote around the exception, not the exception itself. EF Core's "An exception occurred in the
    /// database while saving changes" puts the exception's <see cref="Exception.ToString"/> into its message, which starts
    /// with Npgsql's message; Polly's resilience events put the exception's message into their <c>Result</c>. Each
    /// exception in the chain that is or holds a library's has its whole <see cref="Exception.ToString"/> replaced by
    /// <see cref="Text"/> first, so the line still reads as type and stack. Then each library exception's message, and each
    /// string in its <see cref="Exception.Data"/> (Npgsql puts <c>MessageText</c> there), is replaced by its full type name
    /// wherever it is still found, when it is at least <see cref="ShortestRedactedMessage"/> characters.
    /// </para>
    /// <para>Text with no such message is returned unchanged.</para>
    /// </remarks>
    public static string Redact(string text, Exception exception)
    {
        if (string.IsNullOrEmpty(text) || !HasForeign(exception))
            return text;

        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (HasForeign(current) && current.ToString() is { Length: > 0 } whole)
                text = text.Replace(whole, Text(current), StringComparison.Ordinal);
        }

        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (IsOurs(current))
                continue;
            var type = current.GetType().FullName ?? current.GetType().Name;
            foreach (var quoted in Quotable(current))
                text = text.Replace(quoted, type, StringComparison.Ordinal);
        }

        return text;
    }

    private static IEnumerable<string> Quotable(Exception exception)
    {
        if (exception.Message.Length >= ShortestRedactedMessage)
            yield return exception.Message;
        foreach (var value in exception.Data.Values)
        {
            if (value is string { Length: >= ShortestRedactedMessage } text)
                yield return text;
        }
    }

    /// <summary>A log value with any library message taken out: a library exception becomes its <see cref="Text"/>, a string is <see cref="Redact"/>ed against <paramref name="exception"/>.</summary>
    /// <param name="value">A log record's attribute or a log state's property value.</param>
    /// <param name="exception">The record's exception, or <c>null</c>.</param>
    public static object? RedactValue(object? value, Exception? exception) => value switch
    {
        Exception inner when HasForeign(inner) => Text(inner),
        string text when exception is not null => Redact(text, exception),
        _ => value,
    };

    /// <summary>The exception as <see cref="Exception.ToString"/> lays it out, with the message of every exception that is not ours left out.</summary>
    /// <remarks>Each exception's full type name and stack trace, then its inner exception's after <c> ---&gt; </c>; a message only where <see cref="IsOurs"/>.</remarks>
    public static string Text(Exception exception)
    {
        var text = new StringBuilder();
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current != exception)
                text.Append(" ---> ");
            text.Append(current.GetType().FullName).AppendLine(IsOurs(current) ? ": " + current.Message : string.Empty);
            if (current.StackTrace is { } stack)
                text.AppendLine(stack);
        }

        return text.ToString();
    }
}
