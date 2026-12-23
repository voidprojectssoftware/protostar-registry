using System.Text.RegularExpressions;
using Protostar.Registry.Acceptance.Support;
using Reqnroll;
using Xunit;

namespace Protostar.Registry.Acceptance.Steps;

/// <summary>Steps for StartupFailure.feature: the exit code and log of a registry that cannot start (registry#330).</summary>
[Binding]
[Scope(Feature = "A registry that cannot start says so with its exit code")]
public sealed class StartupFailureSteps(RegistryScenario scenario)
{
    private CommandRun? _run;

    private CommandRun Run => _run ?? throw new InvalidOperationException("The registry has not been started.");

    private string Output => Run.Output + Run.Error;

    /// <remarks>
    /// With <c>Startup:Checks</c> set to <c>first-use</c>, nothing before the host starts opens the database or the object
    /// store, so a setting the host validates as it starts fails there, and this scenario needs neither to exist.
    /// </remarks>
    [When("the registry is started as a process with {string} set to {string}")]
    public async Task WhenStartedWith(string setting, string value) =>
        _run = await scenario.RunCommandLineAsync([], new Dictionary<string, string> { ["Startup:Checks"] = "first-use", [setting] = value });

    [Then("the process exits {int}")]
    public void ThenItExits(int code) => Assert.True(Run.ExitCode == code, $"It exited {Run.ExitCode}:\n{Output}");

    [Then("its output says {string}")]
    public void ThenItSays(string message) => Assert.Contains(message, Output);

    [Then("its output says once {string}")]
    public void ThenItSaysOnce(string message) =>
        Assert.True(Regex.Count(Output, Regex.Escape(message)) == 1, $"Expected once: {message}\n{Output}");

    [Then("its output says once {string}, with the stack trace after it")]
    public void ThenItSaysOnceWithTheStack(string message)
    {
        ThenItSaysOnce(message);
        var after = Output[(Output.IndexOf(message, StringComparison.Ordinal) + message.Length)..];
        Assert.Matches(@"\n\s+at Protostar\.Registry\.Api\.|\n\s+at Microsoft\.Extensions\.", after);
    }

    [Then("it says nothing of an unhandled exception")]
    public void ThenNoUnhandledException() => Assert.DoesNotContain("Unhandled exception", Output);
}
