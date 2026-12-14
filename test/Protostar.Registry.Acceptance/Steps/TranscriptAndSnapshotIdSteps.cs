using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using Protostar.Registry.Acceptance.Support;
using Reqnroll;
using Xunit;

namespace Protostar.Registry.Acceptance.Steps;

/// <summary>Steps for TranscriptAndSnapshotIds.feature: a transcript's and a snapshot's own id in every answer, and the routes that take it (ADR 0009).</summary>
[Binding]
public sealed class TranscriptAndSnapshotIdSteps
{
    private const string Problems = "https://protostar.dev/problems/";
    private const string Harness = RegistryUser.Harness;

    private readonly RegistryScenario _scenario;
    private string _key = "";
    private Guid _id;
    private Guid _subagentId;
    private Guid _otherMachine;
    private Guid _repositoryProject;
    private JsonObject? _registered;
    private HttpResponseMessage? _deleted;

    public TranscriptAndSnapshotIdSteps(RegistryScenario scenario) => _scenario = scenario;

    private RegistryUser Alice => _scenario.User("alice");

    // ── transcripts ───────────────────────────────────────────────────────────────

    [When("alice backs up a session and notes the id its registration gives")]
    [Given("alice has backed up a session and noted its id")]
    public async Task WhenAliceBacksUpASession() => await BackUpAsync(project: null);

    [Given("alice has backed up a session from the folder {string} and noted its id")]
    public async Task GivenASessionFromAFolder(string folder) => await BackUpAsync(RegistryUser.PlainFolder(folder));

    [Then("the list, a lookup, the detail and the append give the session that id")]
    public async Task ThenEveryAnswerGivesTheId()
    {
        var listed = (await Alice.GetJsonAsync("/v1/transcripts")).AsArray().Single(t => t!["key"]!.GetValue<string>() == _key)!;
        Assert.Equal(_id, listed["id"]!.GetValue<Guid>());
        var detail = await Alice.GetJsonAsync($"/v1/transcripts/{Harness}/{_key}");
        Assert.Equal(_id, detail["transcript"]!["id"]!.GetValue<Guid>());

        var lookup = await Alice.Http.PostAsJsonAsync("/v1/transcripts/lookup", new { transcripts = new[] { new { harness = Harness, key = _key } } });
        var found = Assert.Single((await lookup.Content.ReadFromJsonAsync<JsonArray>())!)!;
        Assert.Equal(_id, found["id"]!.GetValue<Guid>());

        var appended = await Alice.AppendPromptAsync(_key, "and one more thing", _registered!["revision"]!.GetValue<int>(), await LengthAsync());
        Assert.True(appended.IsSuccessStatusCode, await appended.Content.ReadAsStringAsync());
        Assert.Equal(_id, (await appended.Content.ReadFromJsonAsync<JsonObject>())!["id"]!.GetValue<Guid>());
    }

    [Then("the id routes read the session, its content, its skills and its agents")]
    public async Task ThenTheIdRoutesRead()
    {
        var detail = await Alice.GetJsonAsync($"/v1/transcripts/{_id}");
        Assert.Equal((_id, _key), (detail["transcript"]!["id"]!.GetValue<Guid>(), detail["transcript"]!["key"]!.GetValue<string>()));
        Assert.Contains("hello by id", await Alice.Http.GetStringAsync($"/v1/transcripts/{_id}/content"));
        Assert.Equal(_id, (await Alice.GetJsonAsync($"/v1/transcripts/{_id}/skills"))["id"]!.GetValue<Guid>());
        Assert.Equal(_id, (await Alice.GetJsonAsync($"/v1/transcripts/{_id}/agents"))["id"]!.GetValue<Guid>());
    }

    [When("alice's other machine registers the same session")]
    public async Task WhenAnotherMachineRegisters()
    {
        _otherMachine = await Alice.RegisterAnotherMachineAsync();
        var registered = await Alice.Http.PutAsJsonAsync($"/v1/transcripts/{Harness}/{_key}", new
        {
            kind = "session",
            machineId = _otherMachine,
            sourcePath = $"/home/alice/.claude/projects/elsewhere/{_key}.jsonl",
        });
        Assert.True(registered.IsSuccessStatusCode, await registered.Content.ReadAsStringAsync());
        Assert.Equal(_id, (await registered.Content.ReadFromJsonAsync<JsonObject>())!["id"]!.GetValue<Guid>());
    }

    [Then("reading the session by its id names alice's other machine")]
    public async Task ThenTheSessionNamesTheOtherMachine()
    {
        var transcript = (await Alice.GetJsonAsync($"/v1/transcripts/{_id}"))["transcript"]!;
        Assert.Equal((_id, _otherMachine), (transcript["id"]!.GetValue<Guid>(), transcript["machineId"]!.GetValue<Guid>()));
    }

    [Given("alice has a repository project for sessions")]
    public async Task GivenARepositoryProject()
    {
        var pushed = await Alice.PushSkillAsync("repo-anchor", baseVersion: 0, project: RegistryUser.GitFolder("/home/alice/src/widget", RegistryUser.NewCommit()));
        Assert.True(pushed.IsSuccessStatusCode, await pushed.Content.ReadAsStringAsync());
        _repositoryProject = (await pushed.Content.ReadFromJsonAsync<JsonObject>())!["projectId"]!.GetValue<Guid>();
    }

    [When("alice links the folder {string} to the repository project for sessions")]
    public async Task WhenAliceLinks(string folder)
    {
        var linked = await Alice.Http.PostAsJsonAsync("/v1/projects/link", new
        {
            machineId = await Alice.EnsureMachineAsync(),
            facts = RegistryUser.PlainFolder(folder),
            project = _repositoryProject.ToString(),
        });
        Assert.True(linked.IsSuccessStatusCode, await linked.Content.ReadAsStringAsync());
    }

    [Then("reading the session by its id names the repository project")]
    public async Task ThenTheSessionIsInTheRepositoryProject()
    {
        var transcript = (await Alice.GetJsonAsync($"/v1/transcripts/{_id}"))["transcript"]!;
        Assert.Equal((_id, _repositoryProject), (transcript["id"]!.GetValue<Guid>(), transcript["projectId"]!.GetValue<Guid>()));
    }

    [Given("alice has backed up a session with a subagent and noted both ids")]
    public async Task GivenASessionWithASubagent()
    {
        await BackUpAsync(project: null);
        var subagentKey = $"{_key}.agent-1";
        await Alice.BackUpTranscriptAsync(subagentKey, Encoding.UTF8.GetBytes(Alice.PromptLine(subagentKey, "sub work").ToJsonString() + "\n"), parentKey: _key);
        var detail = await Alice.GetJsonAsync($"/v1/transcripts/{_id}");
        _subagentId = Assert.Single(detail["subagents"]!.AsArray())!["id"]!.GetValue<Guid>();
        Assert.NotEqual(_id, _subagentId);
    }

    [Then("the delete preview of the session by its id names its key, that id and {int} subagent")]
    public async Task ThenThePreviewNamesIt(int subagents)
    {
        var preview = await Alice.GetJsonAsync($"/v1/transcripts/{_id}/delete-preview");
        Assert.Equal(
            (_key, _key, _id, subagents),
            (preview["id"]!.GetValue<string>(), preview["confirm"]!.GetValue<string>(), preview["registryId"]!.GetValue<Guid>(), preview["subagents"]!.GetValue<int>()));
    }

    [When("alice deletes the subagent by its id")]
    public async Task WhenAliceDeletesTheSubagent() => _deleted = await Alice.Http.DeleteAsync($"/v1/transcripts/{_subagentId}");

    [When("alice deletes the session by its id")]
    public async Task WhenAliceDeletesTheSession() => _deleted = await Alice.Http.DeleteAsync($"/v1/transcripts/{_id}");

    [Then("the delete is refused with {int}")]
    [Then("the delete answers {int}")]
    public void ThenTheDeleteAnswers(int status) => Assert.Equal(status, (int)_deleted!.StatusCode);

    [Then("reading the session by its id is refused as an unknown transcript")]
    public Task ThenUnknown() => AssertProblemAsync(Alice.Http.GetAsync($"/v1/transcripts/{_id}"), "unknown-transcript");

    [Then("bob reading the session by its id is refused as an unknown transcript")]
    public Task ThenBobReadingIsUnknown() => AssertProblemAsync(_scenario.User("bob").Http.GetAsync($"/v1/transcripts/{_id}"), "unknown-transcript");

    [Then("bob deleting the session by its id is refused as an unknown transcript")]
    public async Task ThenBobDeletingIsUnknown()
    {
        await AssertProblemAsync(_scenario.User("bob").Http.DeleteAsync($"/v1/transcripts/{_id}"), "unknown-transcript");
        Assert.Equal(_id, (await Alice.GetJsonAsync($"/v1/transcripts/{_id}"))["transcript"]!["id"]!.GetValue<Guid>());
    }

    [Then("a lookup answers the session deleted")]
    public async Task ThenALookupAnswersDeleted()
    {
        var lookup = await Alice.Http.PostAsJsonAsync("/v1/transcripts/lookup", new { transcripts = new[] { new { harness = Harness, key = _key } } });
        var found = Assert.Single((await lookup.Content.ReadFromJsonAsync<JsonArray>())!)!;
        Assert.Equal((false, true), (found["known"]!.GetValue<bool>(), found["deleted"]!.GetValue<bool>()));
        Assert.Null(found["id"]);
    }

    // ── snapshots ─────────────────────────────────────────────────────────────────

    [When("alice pushes her machine's snapshot and notes its id")]
    [Given("alice has pushed her machine's snapshot and noted its id")]
    public async Task WhenAlicePushesASnapshot() => _id = await PushSnapshotAsync();

    [Then("the list and the read give the snapshot that id, which is not the machine's")]
    public async Task ThenTheListAndReadGiveTheId()
    {
        var machine = await Alice.EnsureMachineAsync();
        Assert.NotEqual(machine, _id);
        var listed = Assert.Single((await Alice.GetJsonAsync("/v1/snapshots"))["snapshots"]!.AsArray())!;
        Assert.Equal((_id, machine), (listed["id"]!.GetValue<Guid>(), listed["machineId"]!.GetValue<Guid>()));
        Assert.Equal(_id, (await Alice.GetJsonAsync($"/v1/snapshots/{machine}/content"))["id"]!.GetValue<Guid>());
    }

    [Then("reading the snapshot by its id answers version 1, and with its content the document")]
    public async Task ThenReadingTheSnapshotById()
    {
        var snapshot = await Alice.GetJsonAsync($"/v1/snapshots/{_id}");
        Assert.Equal((_id, 1), (snapshot["id"]!.GetValue<Guid>(), snapshot["version"]!.GetValue<int>()));
        Assert.Null(snapshot["content"]);
        var content = (await Alice.GetJsonAsync($"/v1/snapshots/{_id}?content=true"))["content"]!;
        Assert.Equal(_id, content["id"]!.GetValue<Guid>());
        Assert.Equal(Harness, content["document"]!["harness"]!.GetValue<string>());
    }

    [When("alice deletes the snapshot by its id")]
    public async Task WhenAliceDeletesTheSnapshot() =>
        Assert.Equal(HttpStatusCode.NoContent, (await Alice.Http.DeleteAsync($"/v1/snapshots/{_id}")).StatusCode);

    [When("alice deletes the snapshot by her machine's id")]
    public async Task WhenAliceDeletesByMachine() => _deleted = await Alice.Http.DeleteAsync($"/v1/snapshots/{await Alice.EnsureMachineAsync()}");

    [Then("reading the snapshot by its id is refused as an unknown snapshot")]
    public Task ThenTheSnapshotIsUnknown() => AssertProblemAsync(Alice.Http.GetAsync($"/v1/snapshots/{_id}"), "unknown-snapshot");

    [When("alice pushes her machine's snapshot again")]
    public async Task WhenAlicePushesAgain() => _subagentId = await PushSnapshotAsync();

    [Then("the new snapshot has an id other than that id")]
    public async Task ThenTheNewSnapshotHasAnotherId()
    {
        Assert.NotEqual(_id, _subagentId);
        Assert.Equal(_subagentId, (await Alice.GetJsonAsync($"/v1/snapshots/{_subagentId}"))["id"]!.GetValue<Guid>());
    }

    // ── helpers ───────────────────────────────────────────────────────────────────

    private async Task BackUpAsync(JsonObject? project)
    {
        _key = Guid.NewGuid().ToString();
        var machineId = await Alice.EnsureMachineAsync();
        var registered = await Alice.Http.PutAsJsonAsync($"/v1/transcripts/{Harness}/{_key}", new
        {
            kind = "session",
            machineId,
            sourcePath = $"/home/alice/.claude/projects/demo/{_key}.jsonl",
            project,
        });
        Assert.True(registered.IsSuccessStatusCode, await registered.Content.ReadAsStringAsync());
        _registered = (await registered.Content.ReadFromJsonAsync<JsonObject>())!;
        _id = _registered["id"]!.GetValue<Guid>();
        Assert.NotEqual(Guid.Empty, _id);

        var appended = await Alice.AppendPromptAsync(_key, "hello by id", _registered["revision"]!.GetValue<int>(), _registered["length"]!.GetValue<long>());
        Assert.True(appended.IsSuccessStatusCode, await appended.Content.ReadAsStringAsync());
    }

    private async Task<long> LengthAsync() =>
        (await Alice.GetJsonAsync($"/v1/transcripts/{_id}"))["transcript"]!["length"]!.GetValue<long>();

    private async Task<Guid> PushSnapshotAsync()
    {
        var pushed = await Alice.PushSnapshotAsync(MachineSnapshotSteps.Document("opus"));
        Assert.True(pushed.IsSuccessStatusCode, await pushed.Content.ReadAsStringAsync());
        return (await pushed.Content.ReadFromJsonAsync<JsonObject>())!["id"]!.GetValue<Guid>();
    }

    private static async Task AssertProblemAsync(Task<HttpResponseMessage> request, string problem)
    {
        var response = await request;
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(Problems + problem, (await response.Content.ReadFromJsonAsync<JsonObject>())!["type"]!.GetValue<string>());
    }
}
