using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using Protostar.Registry.Acceptance.Support;
using Reqnroll;
using Xunit;

namespace Protostar.Registry.Acceptance.Steps;

/// <summary>Steps for LinkingMemory.feature: a link moves the folder's memory files, merging a path the target has (registry#160).</summary>
[Binding]
public sealed class LinkingMemorySteps
{
    private readonly RegistryScenario _scenario;
    // One repository: every checkout of it in these scenarios resolves to the same project.
    private readonly string _rootCommit = RegistryUser.NewCommit();
    private readonly Dictionary<string, Guid> _machines = new(StringComparer.Ordinal);
    // The project each machine's folder was filed under by its first push, and the id each push answered there for each path.
    private readonly Dictionary<(string Machine, string Folder), Guid> _projects = [];
    private readonly Dictionary<(Guid Project, string Path), Guid> _ids = [];
    private JsonObject? _linked;
    private JsonObject? _pushed;

    public LinkingMemorySteps(RegistryScenario scenario) => _scenario = scenario;

    private RegistryUser Alice => _scenario.User("alice");

    private Guid DesktopProject => _projects.Single(p => p.Key.Machine == "desktop").Value;

    private Guid LaptopProject => _projects.Single(p => p.Key.Machine == "laptop").Value;

    [Given("alice's {word} has backed up {string} reading {string} and {string} reading {string} from the folder {string}")]
    public async Task GivenTwoFilesFromFolder(string machine, string path, string text, string otherPath, string otherText, string folder) =>
        await PushAsync(machine, RegistryUser.PlainFolder(folder), folder, (path, text, null, null), (otherPath, otherText, null, null));

    [Given("alice's {word} has backed up {string} reading {string} from the folder {string}")]
    public async Task GivenOneFileFromFolder(string machine, string path, string text, string folder) =>
        await PushAsync(machine, RegistryUser.PlainFolder(folder), folder, (path, text, null, null));

    [Given("alice's {word} has backed up {string} reading {string} from the checkout {string}")]
    public async Task GivenOneFileFromCheckout(string machine, string path, string text, string checkout) =>
        await PushAsync(machine, RegistryUser.GitFolder(checkout, _rootCommit), checkout, (path, text, null, null));

    [Given("alice's {word} has backed up {string} reading {string} and {string} reading {string} from the checkout {string}")]
    public async Task GivenTwoFilesFromCheckout(string machine, string path, string text, string otherPath, string otherText, string checkout) =>
        await PushAsync(machine, RegistryUser.GitFolder(checkout, _rootCommit), checkout, (path, text, null, null), (otherPath, otherText, null, null));

    [When("alice links the laptop's folder {string} to the desktop's project")]
    [Given("alice has linked the laptop's folder {string} to the desktop's project")]
    public Task WhenLinksToDesktop(string folder) => LinkAsync(RegistryUser.PlainFolder(folder), DesktopProject);

    [When("alice links the laptop's folder {string} to the project of the desktop's folder {string}")]
    public Task WhenLinksCheckout(string checkout, string desktopFolder) =>
        LinkAsync(RegistryUser.GitFolder(checkout, _rootCommit), _projects[("desktop", desktopFolder)]);

    [When("alice unlinks the laptop's folder {string}")]
    public async Task WhenUnlinks(string folder)
    {
        var response = await Alice.Http.PostAsJsonAsync("/v1/projects/unlink", new { machineId = await MachineAsync("laptop"), facts = RegistryUser.PlainFolder(folder) });
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        _linked = (await response.Content.ReadFromJsonAsync<JsonObject>())!;
    }

    [Then("the link answers {string} as moved and {string} as merged")]
    public void ThenTheLinkAnswers(string moved, string merged)
    {
        var movedFile = Assert.Single(_linked!["movedMemory"]!.AsArray())!;
        Assert.Equal((moved, _ids[(LaptopProject, moved)]), (movedFile["path"]!.GetValue<string>(), movedFile["id"]!.GetValue<Guid>()));
        var mergedFile = Assert.Single(_linked["mergedMemory"]!.AsArray())!;
        Assert.Equal((merged, _ids[(DesktopProject, merged)]), (mergedFile["path"]!.GetValue<string>(), mergedFile["id"]!.GetValue<Guid>()));
    }

    [Then("the link answers {string} as moved and nothing as merged")]
    public void ThenTheLinkAnswersMovedOnly(string moved)
    {
        Assert.Equal(moved, Assert.Single(_linked!["movedMemory"]!.AsArray())!["path"]!.GetValue<string>());
        Assert.Empty(_linked["mergedMemory"]!.AsArray());
    }

    [Then("the unlink answers no memory moved")]
    public void ThenTheUnlinkMovedNothing()
    {
        Assert.Equal("unlinked", _linked!["outcome"]!.GetValue<string>());
        Assert.Empty(_linked["movedMemory"]!.AsArray());
        Assert.Empty(_linked["mergedMemory"]!.AsArray());
    }

    [Then("the desktop's project lists {string}, {string} and {string}")]
    public async Task ThenTheDesktopProjectLists(string first, string second, string third) =>
        Assert.Equal([first, second, third], await PathsAsync(DesktopProject));

    [Then("the repo's project still lists {string}")]
    public async Task ThenTheRepoStillLists(string path) =>
        Assert.Contains(path, await PathsAsync(_projects[("desktop", "/home/alice/src/demo")]));

    [Then("the laptop's project has no memory left")]
    public async Task ThenTheLaptopProjectIsEmpty() => Assert.Empty(await PathsAsync(LaptopProject));

    [Then("{string} kept its id, which reads it under the desktop's project")]
    public async Task ThenKeptItsId(string path)
    {
        var id = _ids[(LaptopProject, path)];
        var file = await Alice.GetJsonAsync($"/v1/memories/{id}");
        Assert.Equal((id, DesktopProject, path), (file["id"]!.GetValue<Guid>(), file["projectId"]!.GetValue<Guid>(), file["path"]!.GetValue<string>()));
    }

    [Then("the laptop's {string} id reads the desktop's {string}, which has {int} versions")]
    public async Task ThenTheAbsorbedIdReads(string path, string desktopPath, int versions)
    {
        var file = await Alice.GetJsonAsync($"/v1/memories/{_ids[(LaptopProject, path)]}");
        Assert.Equal((_ids[(DesktopProject, desktopPath)], DesktopProject), (file["id"]!.GetValue<Guid>(), file["projectId"]!.GetValue<Guid>()));
        Assert.Equal(versions, file["versions"]!.AsArray().Count);
    }

    [Then("the desktop's project's {string} copies are the desktop's at version {int} and the laptop's at version {int}")]
    public async Task ThenTheCopiesAre(string path, int desktop, int laptop)
    {
        var file = await Alice.GetJsonAsync($"/v1/memories/{_ids[(DesktopProject, path)]}");
        var copies = file["copies"]!.AsArray().ToDictionary(c => c!["machineId"]!.GetValue<Guid>(), c => c!["version"]!.GetValue<int>());
        Assert.Equal(desktop, copies[_machines["desktop"]]);
        Assert.Equal(laptop, copies[_machines["laptop"]]);
    }

    [When("alice's laptop backs up {string} reading {string} on base {int} of its old {string} from the folder {string}")]
    public async Task WhenPushesWithOldBase(string path, string text, int baseVersion, string oldPath, string folder) =>
        await PushAsync("laptop", RegistryUser.PlainFolder(folder), folder, (path, text, baseVersion, _ids[(LaptopProject, oldPath)]));

    [Then("the push is filed under the desktop's project as version {int} of {string}, with no base")]
    public async Task ThenFiledUnderDesktopWithNoBase(int version, string path)
    {
        Assert.Equal(DesktopProject, _pushed!["projectId"]!.GetValue<Guid>());
        var outcome = Assert.Single(_pushed["files"]!.AsArray())!;
        Assert.Equal((path, "versioned", version), (outcome["path"]!.GetValue<string>(), outcome["change"]!.GetValue<string>(), outcome["version"]!.GetValue<int>()));
        var content = (await Alice.GetJsonAsync($"/v1/memory/{DesktopProject}/content"))["files"]!.AsArray().Single(f => f!["path"]!.GetValue<string>() == path)!;
        var history = content["history"]!.AsArray().Single(h => h!["version"]!.GetValue<int>() == version)!;
        Assert.Null(history["base"]);
    }

    private async Task<List<string>> PathsAsync(Guid project) =>
        [.. (await Alice.GetJsonAsync($"/v1/memories?projectId={project}"))["files"]!.AsArray().Select(f => f!["path"]!.GetValue<string>()).Order(StringComparer.Ordinal)];

    private async Task LinkAsync(JsonObject facts, Guid project)
    {
        var response = await Alice.Http.PostAsJsonAsync("/v1/projects/link", new { machineId = await MachineAsync("laptop"), facts, project = project.ToString() });
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        _linked = (await response.Content.ReadFromJsonAsync<JsonObject>())!;
    }

    private async Task<Guid> MachineAsync(string name)
    {
        if (!_machines.TryGetValue(name, out var id))
            _machines[name] = id = _machines.Count == 0 ? await Alice.EnsureMachineAsync() : await Alice.RegisterAnotherMachineAsync();
        return id;
    }

    private async Task PushAsync(string machine, JsonObject facts, string folder, params (string Path, string Text, int? BaseVersion, Guid? Id)[] files)
    {
        var response = await Alice.Http.PostAsJsonAsync("/v1/memory", new
        {
            machineId = await MachineAsync(machine),
            project = facts,
            files = files.Select(f => new { path = f.Path, content = Encoding.UTF8.GetBytes(f.Text), baseVersion = f.BaseVersion, id = f.Id }).ToArray(),
        });
        Assert.True(response.IsSuccessStatusCode, $"Pushing memory answered {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        _pushed = (await response.Content.ReadFromJsonAsync<JsonObject>())!;
        var project = _pushed["projectId"]!.GetValue<Guid>();
        _projects.TryAdd((machine, folder), project);
        foreach (var outcome in _pushed["files"]!.AsArray())
            _ids.TryAdd((project, outcome!["path"]!.GetValue<string>()), outcome["id"]!.GetValue<Guid>());
    }
}
