using Reqnroll;

namespace Protostar.Registry.Acceptance.Support;

/// <summary>Starts the shared containers before the first feature and removes them after the last.</summary>
/// <remarks>
/// Before the first feature rather than at the start of the run, because Reqnroll runs its test-run hooks for every
/// test class in the assembly, the plain xUnit object store contract classes included. Those need no shared
/// container, and run on Windows, where there is no Docker for these Linux images (CI job filesystem-contract-windows).
/// </remarks>
[Binding]
public static class TestRunHooks
{
    [BeforeFeature]
    public static Task StartContainersAsync() => RegistryInfrastructure.StartAsync();

    [AfterTestRun]
    public static Task StopContainersAsync() => RegistryInfrastructure.StopAsync();
}

/// <summary>Stops each scenario's registry and drops its database, pass or fail.</summary>
[Binding]
public sealed class ScenarioHooks
{
    private readonly RegistryScenario _scenario;

    public ScenarioHooks(RegistryScenario scenario) => _scenario = scenario;

    [AfterScenario]
    public async Task DisposeRegistryAsync()
    {
        await _scenario.DisposeAsync();
        // A query warning the registry caught and logged fails the scenario too (QueryWarningsThrow): an append's compaction check, for
        // one, logs its failure and goes on, so the request that ran the query succeeds.
        if (_scenario.CaughtQueryWarnings() is [var first, ..] caught)
            throw new InvalidOperationException($"The registry caught {caught.Count} EF Core query warning(s) turned into exceptions. The first: {first}", first.Exception);
    }
}
