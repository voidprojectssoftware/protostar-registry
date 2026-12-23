using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using Protostar.Registry.Acceptance.Support;
using Reqnroll;
using Xunit;

namespace Protostar.Registry.Acceptance.Steps;

/// <summary>Steps for MemoryRaces.feature: one memory request held at a point in the database while another is answered (registry#341).</summary>
[Binding]
public sealed class MemoryRaceSteps
{
    private readonly RegistryScenario _scenario;
    private readonly Dictionary<string, (string Commit, Guid ProjectId)> _folders = new(StringComparer.Ordinal);
    private Task<HttpResponseMessage>? _held;
    private (HttpStatusCode Status, JsonObject Body)? _heldAnswer;
    private Guid? _desktop;

    public MemoryRaceSteps(RegistryScenario scenario) => _scenario = scenario;

    private RegistryUser Alice => _scenario.User("alice");

    private CommandGate Commands => _scenario.Factory.Commands;

    [Given("alice's laptop has backed up {string} reading {string} in {string}")]
    public async Task GivenBackedUp(string path, string text, string folder)
    {
        var commit = RegistryUser.NewCommit();
        var projectId = await Alice.PushMemoryAsync(RegistryUser.GitFolder(folder, commit), path, text);
        _folders[folder] = (commit, projectId);
    }

    [Given("alice's laptop has backed up {string} reading {string} from the harness folder {string}, which nobody has placed")]
    public async Task GivenBackedUpFromHarnessFolder(string path, string text, string harnessFolder)
    {
        var response = await PushAsync(await Alice.EnsureMachineAsync(), null, path, text, harnessFolder);
        Assert.True(response.IsSuccessStatusCode, $"Pushing from the harness folder answered {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
    }

    // Placing the folder replaces its stand-in, whose save inserts the stand-in's copy; the push's own save then updates a copy to
    // refile it, which is the save held here.
    [When("her laptop's push of {string} reading {string} in {string}, placing the harness folder {string}, is held just before it refiles a copy")]
    public async Task WhenPlacingPushHeld(string path, string text, string folder, string harnessFolder)
    {
        var laptop = await Alice.EnsureMachineAsync();
        await HoldAsync(sql => sql.Contains("UPDATE \"MemoryFileCopies\"", StringComparison.Ordinal), () => PushAsync(laptop, folder, path, text, harnessFolder));
    }

    [When("her desktop's push of {string} reading {string} in {string} is held between reading the note and its versions")]
    public async Task WhenDesktopPushHeld(string path, string text, string folder)
    {
        var desktop = await DesktopAsync();
        await HoldAsync(CommandGate.BetweenFileAndVersions, () => PushAsync(desktop, folder, path, text));
    }

    [When("her desktop's record of pulling {string} at version {int} into {string} is held just before it saves")]
    public async Task WhenDesktopPullHeld(string path, int version, string folder)
    {
        var desktop = await DesktopAsync();
        await HoldAsync(CommandGate.BeforeMemorySave, () => Alice.Http.PostAsJsonAsync($"/v1/memory/{_folders[folder].ProjectId}/pulled", new
        {
            machineId = desktop,
            project = RegistryUser.GitFolder(folder, _folders[folder].Commit),
            files = new[] { new { path, version } },
        }));
    }

    [When("alice's erase of every version of {string} in {string} is held just before it saves")]
    public Task WhenEraseHeld(string path, string folder) => HoldAsync(CommandGate.BeforeMemorySave, () => EraseAsync(path, folder));

    [When("alice's merge of {string} in {string} into the project of {string} is held just before it saves")]
    public async Task WhenMergeHeld(string path, string from, string to)
    {
        var id = await FileIdAsync(from, path);
        await HoldAsync(CommandGate.BeforeMemorySave, () => Alice.Http.PostAsJsonAsync(
            $"/v1/memories/{id}/move", new { project = _folders[to].ProjectId.ToString(), merge = true }));
    }

    [When("alice's erase of every version of {string} in {string} is answered meanwhile")]
    public Task WhenEraseAnswered(string path, string folder) => AnsweredAsync(EraseAsync(path, folder));

    [When("alice's edit of {string} in {string} from version {int} to read {string} is answered meanwhile")]
    public Task WhenEditAnswered(string path, string folder, int baseVersion, string text) =>
        AnsweredAsync(Alice.WriteMemoryAsync(_folders[folder].ProjectId, path, text, baseVersion));

    [When("her laptop's push of {string} reading {string} in {string} is answered meanwhile")]
    public async Task WhenLaptopPushAnswered(string path, string text, string folder) =>
        await AnsweredAsync(PushAsync(await Alice.EnsureMachineAsync(), folder, path, text));

    [When("the held request goes on")]
    public async Task WhenTheHeldRequestGoesOn()
    {
        Commands.Release();
        var answer = await _held!.WaitAsync(TimeSpan.FromSeconds(60));
        _heldAnswer = (answer.StatusCode, (await answer.Content.ReadFromJsonAsync<JsonObject>())!);
    }

    [Then("the held push answers {string} for {string}")]
    [Then("the held record answers {string} for {string}")]
    public void ThenTheHeldAnswersFor(string change, string path)
    {
        var (status, body) = _heldAnswer!.Value;
        Assert.True(status == HttpStatusCode.OK, $"The held request answered {(int)status}: {body.ToJsonString()}");
        var file = Assert.Single(body["files"]!.AsArray(), f => f!["path"]!.GetValue<string>() == path)!;
        Assert.Equal(change, file["change"]!.GetValue<string>());
    }

    [Then("the held erase answers {string} with {int} versions")]
    public void ThenTheHeldEraseAnswers(string change, int versions)
    {
        var (status, body) = _heldAnswer!.Value;
        Assert.True(status == HttpStatusCode.OK, $"The held erase answered {(int)status}: {body.ToJsonString()}");
        Assert.Equal((change, versions), (body["change"]!.GetValue<string>(), body["versions"]!.GetValue<int>()));
    }

    [Then("the held merge is answered {int}")]
    public void ThenTheHeldMergeIsAnswered(int status)
    {
        var (actual, body) = _heldAnswer!.Value;
        Assert.True((int)actual == status, $"The held merge answered {(int)actual}: {body.ToJsonString()}");
    }

    [Then("{string} in {string} is at version {int} reading {string}")]
    public async Task ThenIsAtVersion(string path, string folder, int version, string text)
    {
        var file = await ContentAsync(folder, path, null);
        Assert.Equal((version, text), (file["version"]!.GetValue<int>(), Read(file)));
    }

    [Then("{string} in {string} has a version reading {string}")]
    public async Task ThenHasAVersionReading(string path, string folder, string text)
    {
        var current = await ContentAsync(folder, path, null);
        var texts = new List<string>();
        foreach (var version in current["history"]!.AsArray().Select(h => h!["version"]!.GetValue<int>()))
            texts.Add(Read(await ContentAsync(folder, path, version)));
        Assert.Contains(text, texts);
    }

    private async Task HoldAsync(Func<string, bool> at, Func<Task<HttpResponseMessage>> send)
    {
        var held = Commands.HoldNext(at);
        _held = send();
        if (await Task.WhenAny(held, _held).WaitAsync(TimeSpan.FromSeconds(30)) != held)
        {
            var early = await _held;
            Assert.Fail($"The request was answered {(int)early.StatusCode} without reaching the held point: {await early.Content.ReadAsStringAsync()}");
        }
    }

    private static async Task AnsweredAsync(Task<HttpResponseMessage> sending)
    {
        var response = await sending.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"The request meanwhile answered {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
    }

    private Task<HttpResponseMessage> EraseAsync(string path, string folder) =>
        Alice.Http.DeleteAsync($"/v1/memory/{_folders[folder].ProjectId}/files?path={Uri.EscapeDataString(path)}&allVersions=true");

    private Task<HttpResponseMessage> PushAsync(Guid machineId, string? folder, string path, string text, string? harnessFolder = null) =>
        Alice.Http.PostAsJsonAsync("/v1/memory", new
        {
            machineId,
            project = folder is null ? null : RegistryUser.GitFolder(folder, _folders[folder].Commit),
            harnessFolder = harnessFolder is null ? null : new { harness = RegistryUser.Harness, name = harnessFolder },
            files = new[] { new { path, content = Encoding.UTF8.GetBytes(text) } },
        });

    private async Task<Guid> DesktopAsync()
    {
        if (_desktop is { } known)
            return known;
        var machine = Guid.NewGuid();
        var registered = await Alice.Http.PutAsJsonAsync($"/v1/machines/{machine}", new { name = "alice-desktop", operatingSystem = "linux" });
        Assert.True(registered.IsSuccessStatusCode, $"Registering the desktop answered {(int)registered.StatusCode}");
        _desktop = machine;
        return machine;
    }

    private async Task<Guid> FileIdAsync(string folder, string path) =>
        (await ContentAsync(folder, path, null))["id"]!.GetValue<Guid>();

    private async Task<JsonNode> ContentAsync(string folder, string path, int? version)
    {
        var query = $"/v1/memory/{_folders[folder].ProjectId}/content?path={Uri.EscapeDataString(path)}{(version is { } v ? $"&version={v}" : "")}";
        return Assert.Single((await Alice.GetJsonAsync(query))["files"]!.AsArray())!;
    }

    private static string Read(JsonNode file) => Encoding.UTF8.GetString(Convert.FromBase64String(file["content"]!.GetValue<string>()));
}
