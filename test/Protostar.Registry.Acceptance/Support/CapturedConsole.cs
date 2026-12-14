using System.Text;

namespace Protostar.Registry.Acceptance.Support;

/// <summary>Everything this test process writes to standard output from the moment <see cref="Install"/> first runs, still passed through to the real output.</summary>
/// <remarks>
/// <para>
/// The telemetry scenarios check the console as well as the export, because <c>docker logs</c> reaches the backend too
/// (Alloy ships it to Loki). The registry's console logger is the real one ServiceDefaults registers
/// (<c>RedactingConsoleLoggerProvider</c> over the JSON formatter, as in production), so what it writes is read here from
/// <see cref="Console.Out"/> itself rather than from a test provider. Installed before the host starts, so the console
/// logger writes through it whenever it takes the writer.
/// </para>
/// <para>
/// Standard output is the process's, so other features' hosts running in parallel write here too: a scenario selects its
/// lines by its trace id, or looks for a value only it produced.
/// </para>
/// </remarks>
public static class CapturedConsole
{
    private static readonly object Gate = new();
    private static StringBuilder? _text;

    /// <summary>Starts capturing, once per process.</summary>
    public static void Install()
    {
        lock (Gate)
        {
            if (_text is not null)
                return;
            _text = new StringBuilder();
            Console.SetOut(new Tee(Console.Out));
        }
    }

    /// <summary>Every line captured so far.</summary>
    public static IReadOnlyList<string> Lines
    {
        get
        {
            lock (Gate)
                return (_text?.ToString() ?? string.Empty).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        }
    }

    private static void Append(string? value)
    {
        lock (Gate)
            _text!.Append(value);
    }

    private sealed class Tee(TextWriter inner) : TextWriter
    {
        public override Encoding Encoding => inner.Encoding;

        public override void Write(char value)
        {
            Append(value.ToString());
            inner.Write(value);
        }

        public override void Write(string? value)
        {
            Append(value);
            inner.Write(value);
        }

        public override void Write(char[] buffer, int index, int count)
        {
            Append(new string(buffer, index, count));
            inner.Write(buffer, index, count);
        }

        public override void Flush() => inner.Flush();
    }
}
