using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Protostar.Registry.Acceptance.Support;
using Reqnroll;
using Xunit;

namespace Protostar.Registry.Acceptance.Steps;

/// <summary>Steps for Provenance.feature: where each version came from (ADR 0012).</summary>
[Binding]
public sealed class ProvenanceSteps
{
    private const string Header = "Protostar-Provenance";

    private readonly RegistryScenario _scenario;
    private Guid? _memoryProject;
    private string? _sessionKey;

    public ProvenanceSteps(RegistryScenario scenario) => _scenario = scenario;

    private RegistryUser Alice => _scenario.User("alice");

    [Given("alice's client reports {string}")]
    public void GivenAlicesClientReports(string header)
    {
        Alice.Http.DefaultRequestHeaders.Remove(Header);
        Assert.True(Alice.Http.DefaultRequestHeaders.TryAddWithoutValidation(Header, header));
    }

    [Given("alice has pushed the skill {string} from her laptop")]
    [When("alice pushes the skill {string} from her laptop")]
    public async Task WhenAlicePushesTheSkill(string name) =>
        await AssertCreatedAsync(Alice.PushSkillAsync(name, machineId: await Alice.EnsureMachineAsync()));

    [When("alice pushes the agent {string} from her laptop")]
    public async Task WhenAlicePushesTheAgent(string name) =>
        await AssertCreatedAsync(Alice.PushAgentAsync(name, machineId: await Alice.EnsureMachineAsync()));

    [When("alice's laptop registers again as {string} running {string}")]
    public async Task WhenAlicesLaptopRegistersAgain(string name, string operatingSystem)
    {
        var response = await Alice.Http.PutAsJsonAsync($"/v1/machines/{await Alice.EnsureMachineAsync()}", new { name, operatingSystem });
        Assert.True(response.IsSuccessStatusCode, $"Registering again answered {(int)response.StatusCode}.");
    }

    [When("alice pushes a memory file, her settings snapshot and a session from her laptop")]
    public async Task WhenAlicePushesMemorySnapshotAndSession()
    {
        _memoryProject = await Alice.PushMemoryAsync(RegistryUser.GitFolder("/home/alice/src/demo", RegistryUser.NewCommit()), "MEMORY.md", "index");
        await AssertCreatedAsync(Alice.PushSnapshotAsync(MachineSnapshotSteps.Document("opus")));
        _sessionKey = await Alice.BackUpSessionAsync("where did this come from?");
    }

    [Then("version {int} of the skill {string} came from")]
    public async Task ThenVersionOfTheSkillCameFrom(int version, string name, Table expected)
    {
        var provenance = await SkillVersionProvenanceAsync(name, version);
        var row = Assert.Single(expected.Rows);
        foreach (var header in expected.Header)
            Assert.Equal(row[header], provenance[header]?.GetValue<string>());
        Assert.Equal(await Alice.EnsureMachineAsync(), provenance["machineId"]!.GetValue<Guid>());
    }

    [Then("version {int} of the skill {string} came from {string} running {string}")]
    public async Task ThenVersionOfTheSkillCameFromMachine(int version, string name, string machine, string operatingSystem) =>
        AssertMachine(await SkillVersionProvenanceAsync(name, version), machine, operatingSystem);

    [Then("version {int} of the agent {string} came from {string} running {string}")]
    public async Task ThenVersionOfTheAgentCameFromMachine(int version, string name, string machine, string operatingSystem) =>
        AssertMachine(await VersionProvenanceAsync($"/v1/agents/{name}/versions", version), machine, operatingSystem);

    [Then("version {int} of the skill {string} has no CLI version, harness or source")]
    public async Task ThenVersionHasNoBuild(int version, string name)
    {
        var provenance = await SkillVersionProvenanceAsync(name, version);
        foreach (var field in new[] { "operatingSystemVersion", "architecture", "cliVersion", "harness", "harnessVersion", "source" })
            Assert.Null(provenance[field]);
    }

    [Then("the skill list says the current version of {string} came from {string} running {string}")]
    public async Task ThenTheSkillListSays(string name, string machine, string operatingSystem)
    {
        var skills = (await Alice.GetJsonAsync("/v1/skills"))["skills"]!.AsArray();
        var skill = Assert.Single(skills, s => s!["name"]!.GetValue<string>() == name)!;
        AssertMachine(skill["provenance"]!.AsObject(), machine, operatingSystem);
    }

    [Then("the memory file's version {int} came from {string} running {string} {string} with CLI {string}")]
    public async Task ThenTheMemoryVersionCameFrom(int version, string machine, string operatingSystem, string release, string cli)
    {
        var files = (await Alice.GetJsonAsync($"/v1/memory/{_memoryProject}"))["files"]!.AsArray();
        var versions = Assert.Single(files)!["versions"]!.AsArray();
        var found = Assert.Single(versions, v => v!["version"]!.GetValue<int>() == version)!;
        AssertBuild(found["provenance"]!.AsObject(), machine, operatingSystem, release, cli);
    }

    [Then("her settings snapshot's current version came from {string} running {string} {string} with CLI {string}")]
    public async Task ThenTheSnapshotCameFrom(string machine, string operatingSystem, string release, string cli)
    {
        var snapshot = Assert.Single((await Alice.GetJsonAsync("/v1/snapshots"))["snapshots"]!.AsArray())!;
        var provenance = snapshot["provenance"]!.AsObject();
        AssertBuild(provenance, machine, operatingSystem, release, cli);
        Assert.Equal(RegistryUser.Harness, provenance["harness"]!.GetValue<string>());
    }

    [Then("reading her settings snapshot's version 1 says it came from {string} running {string} {string} with CLI {string}")]
    public async Task ThenTheSnapshotVersionReadCameFrom(string machine, string operatingSystem, string release, string cli)
    {
        var snapshot = Assert.Single((await Alice.GetJsonAsync("/v1/snapshots"))["snapshots"]!.AsArray())!;
        var read = await Alice.GetJsonAsync($"/v1/snapshots/{snapshot["id"]!.GetValue<Guid>()}?version=1");
        AssertBuild(read["content"]!["provenance"]!.AsObject(), machine, operatingSystem, release, cli);
        var old = await Alice.GetJsonAsync($"/v1/snapshots/{snapshot["machineId"]!.GetValue<Guid>()}/content?version=1");
        AssertBuild(old["provenance"]!.AsObject(), machine, operatingSystem, release, cli);
    }

    [Then("the session came from {string} running {string} {string} with CLI {string}")]
    public async Task ThenTheSessionCameFrom(string machine, string operatingSystem, string release, string cli) =>
        AssertBuild(await SessionProvenanceAsync(), machine, operatingSystem, release, cli);

    [Then("the session's provenance has no source, since its path is its own")]
    public async Task ThenTheSessionHasNoSource()
    {
        var provenance = await SessionProvenanceAsync();
        Assert.Null(provenance["source"]);
        Assert.Equal(RegistryUser.Harness, provenance["harness"]!.GetValue<string>());
    }

    [Then("searching for {string} finds the memory file from {string} running {string} {string} with CLI {string}")]
    public Task ThenSearchFindsTheMemory(string query, string machine, string operatingSystem, string release, string cli) =>
        AssertHitAsync(query, "memory", machine, operatingSystem, release, cli);

    [Then("searching for {string} finds the session from {string} running {string} {string} with CLI {string}")]
    public Task ThenSearchFindsTheSession(string query, string machine, string operatingSystem, string release, string cli) =>
        AssertHitAsync(query, "session", machine, operatingSystem, release, cli);

    private async Task AssertHitAsync(string query, string kind, string machine, string operatingSystem, string release, string cli)
    {
        var hits = (await Alice.GetJsonAsync($"/v1/search?q={Uri.EscapeDataString(query)}&kind={kind}")).AsArray();
        AssertBuild(Assert.Single(hits)!["provenance"]!.AsObject(), machine, operatingSystem, release, cli);
    }

    private async Task<JsonObject> SessionProvenanceAsync() =>
        (await Alice.GetJsonAsync($"/v1/transcripts/{RegistryUser.Harness}/{_sessionKey}"))["transcript"]!["provenance"]!.AsObject();

    private Task<JsonObject> SkillVersionProvenanceAsync(string name, int version) => VersionProvenanceAsync($"/v1/skills/{name}/versions", version);

    private async Task<JsonObject> VersionProvenanceAsync(string path, int version)
    {
        var versions = (await Alice.GetJsonAsync(path))["versions"]!.AsArray();
        var entry = Assert.Single(versions, v => v!["change"]!.GetValue<string>() is "created" or "edited" && v["version"]!.GetValue<int>() == version)!;
        return entry["provenance"]!.AsObject();
    }

    private static void AssertMachine(JsonObject provenance, string machine, string operatingSystem) =>
        Assert.Equal((machine, operatingSystem), (provenance["machineName"]?.GetValue<string>(), provenance["operatingSystem"]?.GetValue<string>()));

    private static void AssertBuild(JsonObject provenance, string machine, string operatingSystem, string release, string cli)
    {
        AssertMachine(provenance, machine, operatingSystem);
        Assert.Equal((release, cli), (provenance["operatingSystemVersion"]?.GetValue<string>(), provenance["cliVersion"]?.GetValue<string>()));
    }

    private static async Task AssertCreatedAsync(Task<HttpResponseMessage> request)
    {
        var response = await request;
        Assert.True(response.StatusCode is HttpStatusCode.Created or HttpStatusCode.OK,
            $"The push answered {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
    }
}
