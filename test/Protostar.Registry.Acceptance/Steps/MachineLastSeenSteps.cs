using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Protostar.Registry.Acceptance.Support;
using Reqnroll;
using Xunit;

namespace Protostar.Registry.Acceptance.Steps;

/// <summary>Steps for MachineLastSeen.feature: a rename leaves a machine's last-seen time alone, a backup moves it.</summary>
[Binding]
public sealed class MachineLastSeenSteps
{
    private readonly RegistryScenario _scenario;
    private Guid _laptop;
    private DateTimeOffset _lastSeen;

    public MachineLastSeenSteps(RegistryScenario scenario) => _scenario = scenario;

    [Given("alice has registered her laptop")]
    public async Task GivenAliceHasRegisteredHerLaptop()
    {
        _laptop = await _scenario.User("alice").EnsureMachineAsync();
        _lastSeen = (await LaptopAsync())["lastSeenAt"]!.GetValue<DateTimeOffset>();
    }

    [When("alice renames her laptop to {string} from another machine")]
    public async Task WhenAliceRenamesHerLaptop(string name)
    {
        // The CLI's `machines rename --machine` sends the same registration PUT for the machine it renames (cli#317).
        var response = await _scenario.User("alice").Http.PutAsJsonAsync($"/v1/machines/{_laptop}", new { name, operatingSystem = "linux" });
        Assert.True(response.IsSuccessStatusCode, $"Renaming the laptop answered {(int)response.StatusCode}.");
    }

    [Then("her laptop is named {string} and its last-seen time has not moved")]
    public async Task ThenHerLaptopIsNamedAndItsLastSeenTimeHasNotMoved(string name)
    {
        var laptop = await LaptopAsync();
        Assert.Equal(name, laptop["name"]!.GetValue<string>());
        Assert.Equal(_lastSeen, laptop["lastSeenAt"]!.GetValue<DateTimeOffset>());
    }

    [When("her laptop backs up a session")]
    public Task WhenHerLaptopBacksUpASession() => _scenario.User("alice").BackUpSessionAsync("deploy the registry");

    [Then("her laptop's last-seen time is later than before")]
    public async Task ThenHerLaptopsLastSeenTimeIsLaterThanBefore() =>
        Assert.True((await LaptopAsync())["lastSeenAt"]!.GetValue<DateTimeOffset>() > _lastSeen, "A backup did not move the laptop's last-seen time.");

    private async Task<JsonNode> LaptopAsync()
    {
        var machines = (await _scenario.User("alice").GetJsonAsync("/v1/machines")).AsArray();
        return Assert.Single(machines, m => m!["id"]!.GetValue<Guid>() == _laptop)!;
    }
}
