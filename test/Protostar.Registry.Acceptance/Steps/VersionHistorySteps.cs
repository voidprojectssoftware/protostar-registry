using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Protostar.Registry.Acceptance.Support;
using Reqnroll;
using Xunit;

namespace Protostar.Registry.Acceptance.Steps;

/// <summary>Steps for VersionHistory.feature: listing a skill's or agent's versions.</summary>
[Binding]
public sealed class VersionHistorySteps
{
    private readonly RegistryScenario _scenario;
    private HttpResponseMessage? _response;
    private JsonObject? _history;
    private Guid? _projectId;
    private Guid? _noted;

    public VersionHistorySteps(RegistryScenario scenario) => _scenario = scenario;

    private RegistryUser Alice => _scenario.User("alice");

    private JsonObject History => _history ?? throw new InvalidOperationException("No history has been listed in this scenario.");

    [Given("alice has pushed the skill {string} from her laptop, then edited it from her laptop")]
    public async Task GivenAliceHasPushedTheSkillFromHerLaptop(string name)
    {
        var machine = await Alice.EnsureMachineAsync();
        await AssertStatusAsync(Alice.PushSkillAsync(name, baseVersion: 0, machineId: machine), HttpStatusCode.Created);
        await AssertStatusAsync(Alice.PushSkillAsync(name, baseVersion: 1, machineId: machine), HttpStatusCode.Created);
    }

    [Given("alice has pushed a new version of the skill {string} based on version {int}")]
    public Task GivenAliceHasPushedANewVersion(string name, int baseVersion) =>
        AssertStatusAsync(Alice.PushSkillAsync(name, baseVersion), HttpStatusCode.Created);

    [Given("alice has pushed the skill {string} in the project of a folder")]
    public async Task GivenAliceHasPushedTheSkillInAProject(string name)
    {
        var pushed = await AssertStatusAsync(
            Alice.PushSkillAsync(name, baseVersion: 0, project: RegistryUser.GitFolder("/home/alice/src/demo", RegistryUser.NewCommit())),
            HttpStatusCode.Created);
        _projectId = pushed["projectId"]!.GetValue<Guid>();
    }

    [Given("alice has noted the id of the skill {string}")]
    public async Task GivenAliceHasNotedTheSkillId(string name)
    {
        var skills = (await Alice.GetJsonAsync("/v1/skills"))["skills"]!.AsArray();
        _noted = skills.Single(s => s!["name"]!.GetValue<string>() == name)!["id"]!.GetValue<Guid>();
    }

    [Given("alice has created the agent {string} from her laptop on ubuntu 22.04")]
    public async Task GivenAliceHasCreatedTheAgentFromHerLaptop(string name)
    {
        var machine = await Alice.EnsureMachineAsync();
        await WithUbuntuAsync(() => AssertStatusAsync(Alice.PushAgentAsync(name, baseVersion: 0, machineId: machine), HttpStatusCode.Created));
    }

    // As the CLI renames (registry#181): the registry stores the next version with the file's name line set, from this machine.
    [Given("alice has renamed the agent {string} to {string} from her laptop on ubuntu 22.04, setting its name line")]
    public async Task GivenAliceHasRenamedTheAgentFromHerLaptop(string name, string newName)
    {
        var machineId = await Alice.EnsureMachineAsync();
        var renamed = await WithUbuntuAsync(() => AssertStatusAsync(
            Alice.Http.PostAsJsonAsync($"/v1/agents/{name}/rename", new { newName, rewriteName = true, machineId }), HttpStatusCode.OK));
        Assert.True(renamed["nameRewritten"]!.GetValue<bool>());
    }

    [Given("alice has renamed the skill {string} to {string}, setting its name line")]
    public async Task GivenAliceHasRenamedTheSkillSettingItsNameLine(string name, string newName)
    {
        var renamed = await AssertStatusAsync(Alice.Http.PostAsJsonAsync($"/v1/skills/{name}/rename", new { newName, rewriteName = true }), HttpStatusCode.OK);
        Assert.True(renamed["nameRewritten"]!.GetValue<bool>());
    }

    [When("alice deletes the agent {string}")]
    public async Task WhenAliceDeletesTheAgent(string name) =>
        Assert.Equal(HttpStatusCode.NoContent, (await Alice.Http.DeleteAsync($"/v1/agents/{name}")).StatusCode);

    [When("{word} lists the versions of the skill {string}")]
    public Task WhenListsTheSkillVersions(string login, string name) => ListAsync(login, $"/v1/skills/{name}/versions");

    [When("alice lists the versions of the skill {string} in that project")]
    public Task WhenListsTheSkillVersionsInThatProject(string name) => ListAsync("alice", $"/v1/skills/{name}/versions?projectId={_projectId}");

    [When("{word} lists the versions of the agent {string}")]
    public Task WhenListsTheAgentVersions(string login, string name) => ListAsync(login, $"/v1/agents/{name}/versions");

    [Then("the history answers {int}")]
    public void ThenTheHistoryAnswers(int status) => Assert.Equal(status, (int)_response!.StatusCode);

    [Then("the history is not deleted and reads")]
    public void ThenTheHistoryIsNotDeletedAndReads(Table expected) => AssertHistory(deleted: false, expected);

    [Then("the history is deleted and reads")]
    public void ThenTheHistoryIsDeletedAndReads(Table expected) => AssertHistory(deleted: true, expected);

    [Then("the history names the skill by the id it had")]
    public void ThenTheHistoryNamesTheSkillByItsId() =>
        Assert.Equal(_noted ?? throw new InvalidOperationException("No id was noted in this scenario."), History["id"]!.GetValue<Guid>());

    [Then("the history says when it was deleted")]
    public void ThenTheHistorySaysWhenItWasDeleted() => Assert.NotNull(History["deletedAt"]);

    [Then("every version in the history says it came from ubuntu 22.04")]
    public void ThenEveryVersionSaysUbuntu() =>
        Assert.All(Versions(), v => Assert.Equal(("linux", "ubuntu 22.04"), (
            v["provenance"]!["operatingSystem"]!.GetValue<string>(), v["provenance"]!["operatingSystemVersion"]!.GetValue<string>())));

    [Then("every version in the history has a push time and a content hash")]
    public void ThenEveryVersionHasATimeAndHash()
    {
        foreach (var entry in Versions())
        {
            Assert.NotNull(entry["at"]);
            Assert.Matches("^[0-9A-F]{64}$", entry["contentHash"]!.GetValue<string>());
        }
    }

    [Then("alice can download each listed version of the skill {string} by its number")]
    public Task ThenAliceCanDownloadEachSkillVersion(string name) => DownloadEachAsync(v => $"/v1/skills/{name}/files?version={v}");

    [Then("alice can download each listed version of the agent {string} by its number")]
    public Task ThenAliceCanDownloadEachAgentVersion(string name) => DownloadEachAsync(v => $"/v1/agents/{name}/content?version={v}");

    private async Task ListAsync(string login, string path)
    {
        _response = await _scenario.User(login).Http.GetAsync(path);
        var body = await _response.Content.ReadAsStringAsync();
        _history = _response.IsSuccessStatusCode ? JsonNode.Parse(body)!.AsObject() : null;
    }

    private List<JsonNode> Versions() => History["versions"]!.AsArray().Select(v => v!).ToList();

    private void AssertHistory(bool deleted, Table expected)
    {
        Assert.Equal(deleted, History["deleted"]!.GetValue<bool>());
        var want = expected.Rows.Select(r => string.Join(" | ", r["change"], r["version"], r["from"], r["to"], r["machine"], r["content"], r["events"])).ToList();
        var got = Versions().Select(v => string.Join(" | ",
            v["change"]!.GetValue<string>(),
            v["version"]!.GetValue<int>(),
            v["from"]?.GetValue<string>() ?? "",
            v["to"]?.GetValue<string>() ?? "",
            v["machine"]?["name"]?.GetValue<string>() ?? "",
            v["contentAvailable"]!.GetValue<bool>() ? "yes" : "no",
            Events(v))).ToList();
        Assert.Equal(want, got);
    }

    // A version's events as the tables write them: "renamed alpha->beta", "deleted", joined by "; ". Each must say when.
    private static string Events(JsonNode version) => string.Join("; ", version["events"]!.AsArray().Select(e =>
    {
        Assert.NotNull(e!["at"]);
        return e["change"]!.GetValue<string>() == "renamed"
            ? $"renamed {e["from"]!.GetValue<string>()}->{e["to"]!.GetValue<string>()}"
            : e["change"]!.GetValue<string>();
    }));

    private async Task<T> WithUbuntuAsync<T>(Func<Task<T>> request)
    {
        Alice.Http.DefaultRequestHeaders.TryAddWithoutValidation("Protostar-Provenance", "os=linux; os-version=ubuntu%2022.04; cli=0.40.0");
        try
        {
            return await request();
        }
        finally
        {
            Alice.Http.DefaultRequestHeaders.Remove("Protostar-Provenance");
        }
    }

    private async Task DownloadEachAsync(Func<int, string> path)
    {
        foreach (var entry in Versions())
        {
            var number = entry["version"]!.GetValue<int>();
            var version = await AssertStatusAsync(Alice.Http.GetAsync(path(number)), HttpStatusCode.OK);
            Assert.Equal(number, version["version"]!.GetValue<int>());
            Assert.Equal(entry["contentHash"]!.GetValue<string>(), version["contentHash"]!.GetValue<string>());
        }
    }

    private static async Task<JsonObject> AssertStatusAsync(Task<HttpResponseMessage> request, HttpStatusCode expected)
    {
        var response = await request;
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == expected, $"Expected {(int)expected}, got {(int)response.StatusCode}: {body}");
        return JsonNode.Parse(body)!.AsObject();
    }
}
