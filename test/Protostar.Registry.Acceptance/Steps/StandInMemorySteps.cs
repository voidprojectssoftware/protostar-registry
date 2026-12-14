using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using Protostar.Registry.Acceptance.Support;
using Reqnroll;
using Xunit;

namespace Protostar.Registry.Acceptance.Steps;

/// <summary>Steps for StandInMemory.feature: memory filed by its harness folder alone, and moved once the folder is placed (ADR 0008).</summary>
[Binding]
public sealed class StandInMemorySteps
{
    private const string Harness = "claude-code";

    private readonly RegistryScenario _scenario;
    // One repository: every checkout of it in these scenarios resolves to the same project.
    private readonly string _rootCommit = RegistryUser.NewCommit();
    private readonly Dictionary<string, Guid> _machines = new(StringComparer.Ordinal);
    // The version each machine last synced of each path, sent as the base of its next push, as the CLI does.
    private readonly Dictionary<(string Machine, string Path), int> _synced = [];
    private (HttpStatusCode Status, JsonObject Body) _pushed;
    private Guid? _standIn;
    private Guid? _repo;
    // The id each push answered for each path, by the project it was filed under (ADR 0009).
    private readonly Dictionary<(Guid Project, string Path), Guid> _ids = [];

    public StandInMemorySteps(RegistryScenario scenario) => _scenario = scenario;

    private RegistryUser Alice => _scenario.User("alice");

    [When("alice's {word} backs up {string} reading {string} from the harness folder {string} alone")]
    [Given("alice's {word} has backed up {string} reading {string} from the harness folder {string} alone")]
    public async Task WhenBacksUpByHarnessFolder(string machine, string path, string text, string folder)
    {
        await PushAsync(machine, path, text, facts: null, folder);
        _standIn ??= ProjectId;
    }

    [Given("alice's {word} has backed up {string} reading {string}, then {string}, from the harness folder {string} alone")]
    public async Task GivenTwoVersionsByHarnessFolder(string machine, string path, string first, string second, string folder)
    {
        await WhenBacksUpByHarnessFolder(machine, path, first, folder);
        await WhenBacksUpByHarnessFolder(machine, path, second, folder);
    }

    [Given("alice's {word} has backed up {string} reading {string}, then {string}, from the checkout {string}")]
    public async Task GivenTwoVersionsFromCheckout(string machine, string path, string first, string second, string checkout)
    {
        await PushAsync(machine, path, first, RegistryUser.GitFolder(checkout, _rootCommit), null);
        await PushAsync(machine, path, second, RegistryUser.GitFolder(checkout, _rootCommit), null);
        _repo = ProjectId;
    }

    [When("alice's {word} backs up {string} reading {string} from the checkout {string} in the harness folder {string}")]
    public async Task WhenPlaces(string machine, string path, string text, string checkout, string folder)
    {
        await PushAsync(machine, path, text, RegistryUser.GitFolder(checkout, _rootCommit), folder);
        _repo = ProjectId;
    }

    [When("alice's laptop backs up {string} with neither facts nor a harness folder")]
    public async Task WhenPushesNeither(string path)
    {
        var machineId = await MachineAsync("laptop");
        var response = await Alice.Http.PostAsJsonAsync("/v1/memory", new { machineId, files = new[] { new { path, content = "x"u8.ToArray() } } });
        _pushed = (response.StatusCode, (await response.Content.ReadFromJsonAsync<JsonObject>())!);
    }

    [When("alice's laptop backs up {string} from the harness folder {string} alone")]
    public Task WhenPushesBadFolder(string path, string folder) => PushAsync("laptop", path, "x", null, folder, expectSuccess: false);

    [Then("the push is filed under a project named {string}")]
    public void ThenFiledUnderNamed(string name) => Assert.Equal(name, _pushed.Body["projectName"]!.GetValue<string>());

    [Then("the push is filed under the same stand-in")]
    public void ThenSameStandIn() => Assert.Equal(_standIn, ProjectId);

    [Then("the push is filed under another project named {string}")]
    public void ThenAnotherProject(string name)
    {
        Assert.NotEqual(_standIn, ProjectId);
        ThenFiledUnderNamed(name);
    }

    [Then("alice's memory lists that project with {int} file(s), marked as a stand-in")]
    public Task ThenListedStandIn(int files) => AssertListedAsync(ProjectId, files, standIn: true);

    [Then("alice's memory lists the repo's project with {int} file(s), not marked as a stand-in")]
    public Task ThenListedRepo(int files) => AssertListedAsync(_repo!.Value, files, standIn: false);

    private async Task AssertListedAsync(Guid projectId, int files, bool standIn)
    {
        var project = (await Alice.GetJsonAsync("/v1/memory")).AsArray().Single(p => p!["projectId"]!.GetValue<Guid>() == projectId)!;
        Assert.Equal((files, standIn), (project["files"]!.GetValue<int>(), project["standIn"]!.GetValue<bool>()));
    }

    [Then("the {word}'s copy of {string} there is filed by {string} at version {int}")]
    public async Task ThenCopyFiledBy(string machine, string path, string folder, int version)
    {
        var file = (await Alice.GetJsonAsync($"/v1/memory/{ProjectId}"))["files"]!.AsArray().Single(f => f!["path"]!.GetValue<string>() == path)!;
        var machineId = _machines[machine];
        var copy = Assert.Single(file["copies"]!.AsArray(), c => c!["machineId"]!.GetValue<Guid>() == machineId)!;
        Assert.Equal((folder, version), (copy["folder"]!.GetValue<string>(), copy["version"]!.GetValue<int>()));
    }

    [Then("the push answers {string} at version {int} for {string}")]
    public void ThenAnswers(string change, int version, string path)
    {
        var file = _pushed.Body["files"]!.AsArray().Single(f => f!["path"]!.GetValue<string>() == path)!;
        Assert.Equal((change, version), (file["change"]!.GetValue<string>(), file["version"]!.GetValue<int>()));
    }

    [Then("the stand-in is gone")]
    public async Task ThenStandInGone()
    {
        Assert.NotEqual(_standIn, _repo);
        Assert.DoesNotContain((await Alice.GetJsonAsync("/v1/memory")).AsArray(), p => p!["projectId"]!.GetValue<Guid>() == _standIn);
        Assert.Equal(HttpStatusCode.NotFound, (await Alice.Http.GetAsync($"/v1/memory/{_standIn}")).StatusCode);
    }

    [Then("the repo's {string} has {int} versions and its {string} has {int}")]
    public async Task ThenRepoHas(string first, int firstVersions, string second, int secondVersions)
    {
        var files = (await Alice.GetJsonAsync($"/v1/memory/{_repo}"))["files"]!.AsArray();
        int Versions(string path) => files.Single(f => f!["path"]!.GetValue<string>() == path)!["versions"]!.AsArray().Count;
        Assert.Equal((firstVersions, secondVersions), (Versions(first), Versions(second)));
    }

    [Then("the repo's {string} reads, by version")]
    public async Task ThenRepoReads(string path, DataTable expected)
    {
        var files = (await Alice.GetJsonAsync($"/v1/memory/{_repo}"))["files"]!.AsArray();
        Assert.Equal(expected.RowCount, files.Single(f => f!["path"]!.GetValue<string>() == path)!["versions"]!.AsArray().Count);
        foreach (var row in expected.Rows)
        {
            var version = int.Parse(row["version"]);
            var file = Assert.Single((await Alice.GetJsonAsync($"/v1/memory/{_repo}/content?path={Uri.EscapeDataString(path)}&version={version}"))["files"]!.AsArray())!;
            Assert.Equal(row["text"], Encoding.UTF8.GetString(Convert.FromBase64String(file["content"]!.GetValue<string>())));
            var recorded = file["history"]!.AsArray().Single(h => h!["version"]!.GetValue<int>() == version)!["base"];
            Assert.Equal(row["base"].Length == 0 ? null : int.Parse(row["base"]), recorded?.GetValue<int>());
        }
    }

    [Then("downloading the repo's memory serves {string} at version {int}, the copy changed last")]
    public async Task ThenServes(string path, int version)
    {
        var file = Assert.Single((await Alice.GetJsonAsync($"/v1/memory/{_repo}/content?path={Uri.EscapeDataString(path)}"))["files"]!.AsArray())!;
        Assert.Equal((version, false), (file["version"]!.GetValue<int>(), file["deletedEverywhere"]!.GetValue<bool>()));
    }

    [Then("searching alice's memory for {string} finds {string} under the repo's project")]
    public async Task ThenSearchFinds(string word, string path)
    {
        var hit = Assert.Single((await Alice.GetJsonAsync($"/v1/search?q={Uri.EscapeDataString(word)}&kind=memory")).AsArray())!;
        Assert.Equal((path, _repo), (hit["path"]!.GetValue<string>(), hit["projectId"]!.GetValue<Guid>()));
    }

    [Then("the stand-in's {string} kept its id, which reads it under the repo's project")]
    public async Task ThenKeptItsId(string path)
    {
        var id = _ids[(_standIn!.Value, path)];
        var file = await Alice.GetJsonAsync($"/v1/memory/files/{id}");
        Assert.Equal((id, _repo!.Value, path), (file["id"]!.GetValue<Guid>(), file["projectId"]!.GetValue<Guid>(), file["path"]!.GetValue<string>()));
        var listed = (await Alice.GetJsonAsync($"/v1/memory/{_repo}"))["files"]!.AsArray().Single(f => f!["path"]!.GetValue<string>() == path)!;
        Assert.Equal(id, listed["id"]!.GetValue<Guid>());
    }

    [Then("the stand-in's {string} id reads the repo's {string}, which answers with its own id")]
    public async Task ThenAbsorbedIdReadsTheSurvivor(string path, string repoPath)
    {
        var (absorbed, survivor) = (_ids[(_standIn!.Value, path)], _ids[(_repo!.Value, repoPath)]);
        Assert.NotEqual(absorbed, survivor);
        var file = await Alice.GetJsonAsync($"/v1/memory/files/{absorbed}?content=true");
        Assert.Equal((survivor, _repo.Value, repoPath), (file["id"]!.GetValue<Guid>(), file["projectId"]!.GetValue<Guid>(), file["path"]!.GetValue<string>()));
        Assert.Equal(3, file["versions"]!.AsArray().Count);
        Assert.Equal(survivor, file["content"]!["id"]!.GetValue<Guid>());
    }

    [Then("writing to the stand-in's {string} id on version {int} versions the repo's {string}")]
    public async Task ThenWritingToAbsorbedId(string path, int version, string repoPath)
    {
        var response = await Alice.Http.PutAsJsonAsync(
            $"/v1/memory/files/{_ids[(_standIn!.Value, path)]}",
            new { machineId = await MachineAsync("laptop"), content = Encoding.UTF8.GetBytes("written by the old id"), baseVersion = version });
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        var written = (await response.Content.ReadFromJsonAsync<JsonObject>())!;
        Assert.Equal(
            ("versioned", version + 1, _ids[(_repo!.Value, repoPath)], _repo.Value, repoPath),
            (written["change"]!.GetValue<string>(), written["version"]!.GetValue<int>(), written["id"]!.GetValue<Guid>(),
                written["projectId"]!.GetValue<Guid>(), written["path"]!.GetValue<string>()));
    }

    [Then("the push is refused as invalid")]
    public void ThenRefused() => Assert.Equal(HttpStatusCode.BadRequest, _pushed.Status);

    private Guid ProjectId => _pushed.Body["projectId"]!.GetValue<Guid>();

    private async Task<Guid> MachineAsync(string name)
    {
        if (!_machines.TryGetValue(name, out var id))
            _machines[name] = id = _machines.Count == 0 ? await Alice.EnsureMachineAsync() : await Alice.RegisterAnotherMachineAsync();
        return id;
    }

    private async Task PushAsync(string machine, string path, string text, JsonObject? facts, string? harnessFolder, bool expectSuccess = true)
    {
        var machineId = await MachineAsync(machine);
        int? baseVersion = _synced.TryGetValue((machine, path), out var synced) ? synced : null;
        var response = await Alice.Http.PostAsJsonAsync("/v1/memory", new
        {
            machineId,
            project = facts,
            harnessFolder = harnessFolder is null ? null : new { harness = Harness, name = harnessFolder },
            files = new[] { new { path, content = Encoding.UTF8.GetBytes(text), baseVersion } },
        });
        _pushed = (response.StatusCode, (await response.Content.ReadFromJsonAsync<JsonObject>())!);
        if (!expectSuccess)
            return;
        Assert.True(response.IsSuccessStatusCode, $"Pushing memory answered {(int)response.StatusCode}: {_pushed.Body.ToJsonString()}");
        _synced[(machine, path)] = _pushed.Body["files"]![0]!["version"]!.GetValue<int>();
        _ids[(ProjectId, path)] = _pushed.Body["files"]![0]!["id"]!.GetValue<Guid>();
    }
}
