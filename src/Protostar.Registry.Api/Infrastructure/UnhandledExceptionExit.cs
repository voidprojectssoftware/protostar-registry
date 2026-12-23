namespace Protostar.Registry.Api.Infrastructure;

/// <summary>Ends the process with <see cref="ExitCode"/> when an exception nothing catches reaches the runtime, such as one that stops startup (registry#330).</summary>
/// <remarks>
/// <para>
/// Left to itself the runtime prints the exception and aborts with SIGABRT: exit code 134, or 139 in the registry's image,
/// where <c>dotnet</c> is PID 1, which ignores SIGABRT and so ends on SIGSEGV. Both read as a crash in native code. With
/// this, a registry that could not start says so with <see cref="ExitCode"/>, 70, in a container or out of one, whatever
/// starts it (Docker, ECS, Kubernetes, the Lambda Web Adapter).
/// </para>
/// <para>
/// The exception is not swallowed: its message and stack trace reach standard error as the one line the runtime would have
/// written, <c>Unhandled exception. </c> and the exception. The handler only replaces the abort that follows. Refusals the
/// registry logs itself (an unknown <c>Database:Migrate</c>, a newer schema) return their own codes and never get here.
/// </para>
/// </remarks>
public static class UnhandledExceptionExit
{
    /// <summary>The exit code: the registry stopped on an exception nothing handled, at startup or later.</summary>
    /// <remarks>
    /// 70 is EX_SOFTWARE in sysexits.h. Not 1, which the registry's own refusals and commands use for a failure they
    /// explain (an unknown <c>Database:Migrate</c>, a sweep that stopped early), so an operator, and the tests, can still
    /// tell those from an exception. Below 128, so it never reads as a signal.
    /// </remarks>
    public const int ExitCode = 70;

    private static int _installed;

    /// <summary>Installs the handler, once per process: the tests start Program many times in one.</summary>
    public static void Install()
    {
        if (Interlocked.Exchange(ref _installed, 1) == 0)
            AppDomain.CurrentDomain.UnhandledException += (_, e) => Exit(e.ExceptionObject);
    }

    private static void Exit(object exception)
    {
        // The runtime's own wording, so what reads the log finds the same line it did before.
        Console.Error.WriteLine($"Unhandled exception. {exception}");
        Console.Error.Flush();
        Environment.Exit(ExitCode);
    }
}
