using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using Protostar.Registry.Acceptance.Support;
using Reqnroll;
using Xunit;

namespace Protostar.Registry.Acceptance.Steps;

/// <summary>Steps for DeletingMemory.feature: memory delete, keeping or erasing the versions, and what may bring a file back.</summary>
[Binding]
public sealed class DeletingMemorySteps
{
    private const string Laptop = "/home/alice/src/demo";
    private const string Spare = "/home/alice/spare/demo";

    private readonly RegistryScenario _scenario;
    private readonly string _rootCommit = RegistryUser.NewCommit();
    private Guid _projectId;
    private JsonObject? _deleted;
    private (HttpStatusCode Status, JsonObject Body) _refused;
    private JsonObject? _pushed;
    private JsonObject? _created;

    public DeletingMemorySteps(RegistryScenario scenario) => _scenario = scenario;

    private RegistryUser Alice => _scenario.User("alice");

    /// <summary>The project alice's laptop backed its memory up to, for steps that delete it another way (McpDeletes.feature).</summary>
    internal Guid ProjectId => _projectId;

    [Given("alice's laptop has backed up {string} reading {string}, then {string}")]
    public async Task GivenBackedUpTwoVersions(string path, string first, string second)
    {
        _projectId = await Alice.PushMemoryAsync(RegistryUser.GitFolder(Laptop, _rootCommit), path, first);
        await SendFromLaptopAsync(path, second, 1);
    }

    [When("alice deletes {string}")]
    [Given("alice has deleted {string}")]
    public Task WhenDeletes(string path) => DeleteAsync(path, allVersions: false);

    [When("alice erases every version of {string}")]
    [Given("alice has erased every version of {string}")]
    public Task WhenErases(string path) => DeleteAsync(path, allVersions: true);

    [When("bob deletes alice's {string}")]
    public async Task WhenBobDeletes(string path)
    {
        var response = await _scenario.User("bob").Http.DeleteAsync($"/v1/memory/{_projectId}/files?path={Uri.EscapeDataString(path)}");
        _refused = (response.StatusCode, (await response.Content.ReadFromJsonAsync<JsonObject>())!);
    }

    [When("her laptop sends {string} reading {string} again, from version {int}")]
    public Task WhenLaptopSends(string path, string text, int baseVersion) => SendFromLaptopAsync(path, text, baseVersion);

    [When("a machine of hers with no record of the file sends {string} reading {string}")]
    public async Task WhenAnotherMachineSends(string path, string text)
    {
        var machine = Guid.NewGuid();
        var registered = await Alice.Http.PutAsJsonAsync($"/v1/machines/{machine}", new { name = "alice-spare", operatingSystem = "linux" });
        Assert.True(registered.IsSuccessStatusCode, $"Registering the machine answered {(int)registered.StatusCode}");
        _pushed = await PushAsync(machine, RegistryUser.GitFolder(Spare, _rootCommit), path, text, null);
    }

    [When("alice creates {string} again, reading {string}")]
    public async Task WhenCreatesAgain(string path, string text)
    {
        var response = await Alice.WriteMemoryAsync(_projectId, path, text, baseVersion: null);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        _created = (await response.Content.ReadFromJsonAsync<JsonObject>())!;
    }

    [Then("the delete answers {string} with {int} versions")]
    public void ThenTheDeleteAnswers(string change, int versions) =>
        Assert.Equal((change, versions), (_deleted!["change"]!.GetValue<string>(), _deleted["versions"]!.GetValue<int>()));

    [Then("downloading her memory serves {string} at version {int} as deleted everywhere")]
    public Task ThenServedDeleted(string path, int version) => AssertServedAsync(path, version, deletedEverywhere: true);

    [Then("downloading her memory serves {string} at version {int}, present")]
    public Task ThenServedPresent(string path, int version) => AssertServedAsync(path, version, deletedEverywhere: false);

    [Then("version {int} of {string} still reads {string}")]
    public async Task ThenVersionStillReads(int version, string path, string text)
    {
        var file = Assert.Single((await Alice.GetJsonAsync($"/v1/memory/{_projectId}/content?path={Uri.EscapeDataString(path)}&version={version}"))["files"]!.AsArray())!;
        Assert.Equal(text, Encoding.UTF8.GetString(Convert.FromBase64String(file["content"]!.GetValue<string>())));
    }

    [Then("searching alice's memory for {string} finds nothing")]
    public async Task ThenSearchFindsNothing(string word) =>
        Assert.Empty((await Alice.GetJsonAsync($"/v1/search?q={Uri.EscapeDataString(word)}&kind=memory")).AsArray());

    [Then("no row of the database holds {string} or {string}")]
    public async Task ThenNoRowHolds(string first, string second)
    {
        Assert.Equal(0, await _scenario.CountRowsHoldingAsync(first));
        Assert.Equal(0, await _scenario.CountRowsHoldingAsync(second));
    }

    [Then("no row of the database holds {string}")]
    public async Task ThenNoRowHolds(string text) => Assert.Equal(0, await _scenario.CountRowsHoldingAsync(text));

    [Then("reading version {int} of {string} is refused as an unknown file")]
    public async Task ThenReadingIsRefused(int version, string path)
    {
        var response = await Alice.Http.GetAsync($"/v1/memory/{_projectId}/content?path={Uri.EscapeDataString(path)}&version={version}");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("https://protostar.dev/problems/unknown-memory-file", (await response.Content.ReadFromJsonAsync<JsonObject>())!["type"]!.GetValue<string>());
    }

    [Then("downloading her memory does not serve {string}")]
    public async Task ThenNotServed(string path) =>
        Assert.DoesNotContain((await Alice.GetJsonAsync($"/v1/memory/{_projectId}/content"))["files"]!.AsArray(), f => f!["path"]!.GetValue<string>() == path);

    [Then("the push answers {string} for {string}")]
    public void ThenThePushAnswers(string change, string path)
    {
        var file = Assert.Single(_pushed!["files"]!.AsArray(), f => f!["path"]!.GetValue<string>() == path)!;
        Assert.Equal(change, file["change"]!.GetValue<string>());
        Assert.Null(file["version"]);
    }

    [Then("the create is stored as version {int}")]
    public void ThenTheCreateIsStored(int version) => Assert.Equal(version, _created!["version"]!.GetValue<int>());

    [Then("bob's delete is refused as an unknown project")]
    public void ThenBobIsRefused() =>
        Assert.Equal((HttpStatusCode.NotFound, "https://protostar.dev/problems/unknown-project"), (_refused.Status, _refused.Body["type"]!.GetValue<string>()));

    private async Task DeleteAsync(string path, bool allVersions)
    {
        var response = await Alice.Http.DeleteAsync($"/v1/memory/{_projectId}/files?path={Uri.EscapeDataString(path)}{(allVersions ? "&allVersions=true" : "")}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        _deleted = (await response.Content.ReadFromJsonAsync<JsonObject>())!;
    }

    private async Task SendFromLaptopAsync(string path, string text, int baseVersion) =>
        _pushed = await PushAsync(await Alice.EnsureMachineAsync(), RegistryUser.GitFolder(Laptop, _rootCommit), path, text, baseVersion);

    private async Task<JsonObject> PushAsync(Guid machineId, JsonObject facts, string path, string text, int? baseVersion)
    {
        var response = await Alice.Http.PostAsJsonAsync("/v1/memory", new
        {
            machineId,
            project = facts,
            files = new[] { new { path, content = Encoding.UTF8.GetBytes(text), baseVersion } },
        });
        Assert.True(response.IsSuccessStatusCode, $"Pushing memory answered {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        return (await response.Content.ReadFromJsonAsync<JsonObject>())!;
    }

    private async Task AssertServedAsync(string path, int version, bool deletedEverywhere)
    {
        var file = Assert.Single((await Alice.GetJsonAsync($"/v1/memory/{_projectId}/content?path={Uri.EscapeDataString(path)}"))["files"]!.AsArray())!;
        Assert.Equal((version, deletedEverywhere), (file["version"]!.GetValue<int>(), file["deletedEverywhere"]!.GetValue<bool>()));
    }
}
