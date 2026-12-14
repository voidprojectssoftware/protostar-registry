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
