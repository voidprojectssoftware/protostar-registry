using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using Protostar.Registry.Acceptance.Support;
using Reqnroll;
using Xunit;

namespace Protostar.Registry.Acceptance.Steps;

/// <summary>Steps for MovingMemory.feature: one memory file moved to another project by its id (registry#161).</summary>
[Binding]
public sealed class MovingMemorySteps
{
    private readonly RegistryScenario _scenario;
    private readonly Dictionary<string, Guid> _machines = new(StringComparer.Ordinal);
    // The project each folder's push was filed under, and the id each push answered for each folder and path.
    private readonly Dictionary<string, Guid> _projects = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Folder, string Path), Guid> _ids = [];
    private Guid _moved;
    private (HttpStatusCode Status, JsonObject Body) _answer;

    public MovingMemorySteps(RegistryScenario scenario) => _scenario = scenario;

    private RegistryUser Alice => _scenario.User("alice");

    [Given("alice's {word} keeps memory {string} reading {string} and {string} reading {string} in the folder {string}")]
    public Task GivenTwoFiles(string machine, string path, string text, string otherPath, string otherText, string folder) =>
        PushAsync(machine, folder, (path, text), (otherPath, otherText));

    [Given("alice's {word} then keeps memory {string} reading {string} in the folder {string}")]
    public Task GivenOneFile(string machine, string path, string text, string folder) => PushAsync(machine, folder, (path, text));

    [When("alice moves {string} of {string} to the project of {string}")]
    public Task WhenMoves(string path, string from, string to) => MoveAsync(_ids[(from, path)], _projects[to].ToString(), null, false);

    [When("alice moves {string} of {string} to the project of {string} with merge")]
    public Task WhenMovesWithMerge(string path, string from, string to) => MoveAsync(_ids[(from, path)], _projects[to].ToString(), null, true);

    [When("alice moves {string} of {string} to the project of {string} as {string}")]
    public Task WhenMovesAs(string path, string from, string to, string newPath) => MoveAsync(_ids[(from, path)], _projects[to].ToString(), newPath, false);

    [When("alice moves {string} of {string} to the project {string}")]
    public Task WhenMovesToNamed(string path, string from, string project) => MoveAsync(_ids[(from, path)], project, null, false);

    [When("alice moves a new id to the project of {string}")]
    public Task WhenMovesANewId(string to) => MoveAsync(Guid.NewGuid(), _projects[to].ToString(), null, false);

    [Then("the move answers the same id, from {string} at {string}, not merged")]
    public void ThenSameId(string from, string path)
    {
        Assert.Equal(HttpStatusCode.OK, _answer.Status);
        var body = _answer.Body;
        Assert.Equal((_moved, false), (body["id"]!.GetValue<Guid>(), body["merged"]!.GetValue<bool>()));
        Assert.Equal((_projects[from], path), (body["from"]!["projectId"]!.GetValue<Guid>(), body["from"]!["path"]!.GetValue<string>()));
    }

    [Then("the move answers the id of the {string} of {string}, merged")]
    public void ThenMerged(string path, string folder)
    {
        Assert.Equal(HttpStatusCode.OK, _answer.Status);
        Assert.Equal((_ids[(folder, path)], true), (_answer.Body["id"]!.GetValue<Guid>(), _answer.Body["merged"]!.GetValue<bool>()));
    }

    [Then("that id reads {string} under the project of {string}, at version {int} with no copies")]
    public async Task ThenThatIdReads(string path, string folder, int version)
    {
        var file = await Alice.GetJsonAsync($"/v1/memories/{_moved}");
        Assert.Equal((_moved, _projects[folder], path), (file["id"]!.GetValue<Guid>(), file["projectId"]!.GetValue<Guid>(), file["path"]!.GetValue<string>()));
        Assert.Equal(version, Assert.Single(file["versions"]!.AsArray())!["version"]!.GetValue<int>());
        Assert.Empty(file["copies"]!.AsArray());
    }

    [Then("the moved id reads the {string} of {string}, which has {int} versions")]
    public async Task ThenTheMovedIdReadsTheSurvivor(string path, string folder, int versions)
    {
        var file = await Alice.GetJsonAsync($"/v1/memories/{_moved}");
        Assert.Equal((_ids[(folder, path)], _projects[folder]), (file["id"]!.GetValue<Guid>(), file["projectId"]!.GetValue<Guid>()));
        Assert.Equal(versions, file["versions"]!.AsArray().Count);
    }

    [Then("downloading the project of {string} serves only {string}")]
    public async Task ThenServesOnly(string folder, string path) =>
        Assert.Equal(path, Assert.Single(await DownloadAsync(folder))!["path"]!.GetValue<string>());

    [Then("downloading the project of {string} serves {string} reading {string} as current")]
    [Then("downloading the project of {string} serves {string} reading {string} as current, the copy changed last")]
    public async Task ThenServes(string folder, string path, string text)
    {
        var file = (await DownloadAsync(folder)).Single(f => f!["path"]!.GetValue<string>() == path)!;
        Assert.Equal(text, Encoding.UTF8.GetString(Convert.FromBase64String(file["content"]!.GetValue<string>())));
        Assert.True(file["current"]!.GetValue<bool>());
        Assert.False(file["deletedEverywhere"]!.GetValue<bool>());
    }

    [When("alice's {word} records a pull of {string} at version {int} into {string}")]
    public async Task WhenRecordsAPull(string machine, string path, int version, string folder)
    {
        var response = await Alice.Http.PostAsJsonAsync($"/v1/memory/{_projects[folder]}/pulled", new
        {
            machineId = await MachineAsync(machine), project = RegistryUser.PlainFolder(folder), files = new[] { new { path, version } },
        });
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
    }

    [Then("that id reads {string} with the desktop's copy at version {int}")]
    public async Task ThenThatIdHasTheDesktopsCopy(string path, int version)
    {
        var file = await Alice.GetJsonAsync($"/v1/memories/{_moved}");
        Assert.Equal(path, file["path"]!.GetValue<string>());
        var copy = Assert.Single(file["copies"]!.AsArray())!;
        Assert.Equal((_machines["desktop"], version), (copy["machineId"]!.GetValue<Guid>(), copy["version"]!.GetValue<int>()));
    }

    [Then("the move is refused as {string}, naming the {string} of {string}")]
    public void ThenRefusedNaming(string problem, string path, string folder)
    {
        ThenRefused(problem);
        Assert.Equal(_ids[(folder, path)], _answer.Body["id"]!.GetValue<Guid>());
    }

    [Then("the move is refused as {string}")]
    public void ThenRefused(string problem)
    {
        Assert.Equal(problem is "memory-path-taken" ? HttpStatusCode.Conflict : HttpStatusCode.NotFound, _answer.Status);
        Assert.Equal($"https://protostar.dev/problems/{problem}", _answer.Body["type"]!.GetValue<string>());
    }

    private async Task<JsonArray> DownloadAsync(string folder) =>
        (await Alice.GetJsonAsync($"/v1/memory/{_projects[folder]}/content"))["files"]!.AsArray();

    private async Task MoveAsync(Guid id, string project, string? path, bool merge)
    {
        _moved = id;
        var response = await Alice.Http.PostAsJsonAsync($"/v1/memories/{id}/move", new { project, path, merge });
        _answer = (response.StatusCode, (await response.Content.ReadFromJsonAsync<JsonObject>())!);
    }

    private async Task<Guid> MachineAsync(string name)
    {
        if (!_machines.TryGetValue(name, out var id))
            _machines[name] = id = _machines.Count == 0 ? await Alice.EnsureMachineAsync() : await Alice.RegisterAnotherMachineAsync();
        return id;
    }

    private async Task PushAsync(string machine, string folder, params (string Path, string Text)[] files)
    {
        var response = await Alice.Http.PostAsJsonAsync("/v1/memory", new
        {
            machineId = await MachineAsync(machine),
            project = RegistryUser.PlainFolder(folder),
            files = files.Select(f => new { path = f.Path, content = Encoding.UTF8.GetBytes(f.Text) }).ToArray(),
        });
        Assert.True(response.IsSuccessStatusCode, $"Pushing memory answered {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        var pushed = (await response.Content.ReadFromJsonAsync<JsonObject>())!;
        _projects[folder] = pushed["projectId"]!.GetValue<Guid>();
        foreach (var outcome in pushed["files"]!.AsArray())
            _ids[(folder, outcome!["path"]!.GetValue<string>())] = outcome["id"]!.GetValue<Guid>();
    }
}
