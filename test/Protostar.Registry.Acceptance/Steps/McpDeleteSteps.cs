using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Protostar.Registry.Acceptance.Support;
using Reqnroll;
using Xunit;

namespace Protostar.Registry.Acceptance.Steps;

/// <summary>Steps for McpDeletes.feature: an agent previewing and deleting one item over <c>/mcp</c>, read back over HTTP.</summary>
/// <remarks>Sessions and memory files come from the steps of DeletingSessions.feature and DeletingMemory.feature, which this reads them from.</remarks>
[Binding]
public sealed class McpDeleteSteps
{
    private const string Problems = "https://protostar.dev/problems/";

    private readonly RegistryScenario _scenario;
    private readonly McpSteps _mcp;
    private readonly DeletingSessionSteps _sessions;
    private readonly DeletingMemorySteps _memory;
    private CallToolResult? _last;

    public McpDeleteSteps(RegistryScenario scenario, McpSteps mcp, DeletingSessionSteps sessions, DeletingMemorySteps memory)
    {
        _scenario = scenario;
        _mcp = mcp;
        _sessions = sessions;
        _memory = memory;
    }

    private McpClient Client => _mcp.Client;

    private RegistryUser Alice => _scenario.User("alice");

    private JsonObject Answer
    {
        get
        {
            Assert.True(_last!.IsError is not true, $"The call failed: {RegistryMcp.Json(_last)}");
            return RegistryMcp.Json(_last);
        }
    }

    // ── given ─────────────────────────────────────────────────────────────────────

    [Given("alice has pushed the skill {string} again")]
    public async Task GivenPushedAgain(string name) => Assert.Equal(HttpStatusCode.Created, (await Alice.PushSkillAsync(name)).StatusCode);

    // ── previews ──────────────────────────────────────────────────────────────────

    [When("the agent previews deleting the skill {string}")]
    public Task WhenPreviewSkill(string name) => CallAsync("preview_delete_skill", new() { ["name"] = name });

    [When("the agent previews deleting the {string} session by the start of its id")]
    public Task WhenPreviewSession(string topic) => CallAsync("preview_delete_session", new() { ["id"] = _sessions.Key(topic)[..8] });

    [When("the agent previews deleting the memory file {string}")]
    public Task WhenPreviewMemory(string path) => CallAsync("preview_delete_memory", new() { ["project"] = _memory.ProjectId.ToString(), ["path"] = path });

    [When("the agent previews erasing every version of the memory file {string}")]
    public Task WhenPreviewErase(string path) =>
        CallAsync("preview_delete_memory", new() { ["project"] = _memory.ProjectId.ToString(), ["path"] = path, ["all_versions"] = true });

    [When("the agent previews deleting the cluster {string}")]
    public Task WhenPreviewCluster(string name) => CallAsync("preview_delete_cluster", new() { ["name"] = name });

    [Then("the preview says {int} versions go, it leaves {string}, and confirm is {string}")]
    public void ThenSkillPreview(int versions, string cluster, string confirm)
    {
        var preview = Answer;
        Assert.Equal(versions, preview["versions"]!.GetValue<int>());
        Assert.Equal([cluster], preview["clusters"]!.AsArray().Select(c => c!.GetValue<string>()));
        Assert.True(preview["nameStaysReserved"]!.GetValue<bool>());
        Assert.Equal(confirm, preview["confirm"]!.GetValue<string>());
        Assert.Contains("cannot be undone", preview["goes"]!.GetValue<string>());
        Assert.Contains("not deleted", preview["stays"]!.GetValue<string>());
    }

    [Then("the preview's confirm is {string}")]
    public void ThenConfirmIs(string confirm) => Assert.Equal(confirm, Answer["confirm"]!.GetValue<string>());

    [Then("the session preview names its title {string}, its machine, {int} subagent and its size, and confirm is its whole key")]
    public async Task ThenSessionPreview(string title, int subagents)
    {
        var preview = Answer;
        var key = _sessions.Key("andromeda");
        var session = await Alice.GetJsonAsync($"/v1/transcripts/{RegistryUser.Harness}/{key}");
        Assert.Equal(title, preview["title"]!.GetValue<string>());
        Assert.Equal(session["transcript"]!["machineId"]!.GetValue<Guid>(), preview["machineId"]!.GetValue<Guid>());
        Assert.False(string.IsNullOrEmpty(preview["machineName"]?.GetValue<string>()));
        Assert.Equal(subagents, preview["subagents"]!.GetValue<int>());
        var size = session["transcript"]!["length"]!.GetValue<long>() + session["subagents"]!.AsArray().Sum(s => s!["length"]!.GetValue<long>());
        Assert.Equal(size, preview["bytes"]!.GetValue<long>());
        Assert.Equal((key, key), (preview["confirm"]!.GetValue<string>(), preview["key"]!.GetValue<string>()));
        Assert.Equal(session["transcript"]!["id"]!.GetValue<Guid>(), preview["id"]!.GetValue<Guid>());
        Assert.NotNull(preview["startedAt"]);
    }

    [Then("the preview is what the HTTP API's preview of the skill {string} answers")]
    public async Task ThenSameAsHttpSkill(string name) =>
        Assert.Equal(Facts(await Alice.GetJsonAsync($"/v1/skills/{name}/delete-preview")), Facts(Answer));

    [Then("the preview is what the HTTP API's preview of the {string} session answers")]
    public async Task ThenSameAsHttpSession(string topic) =>
        Assert.Equal(
            Facts(await Alice.GetJsonAsync($"/v1/transcripts/{RegistryUser.Harness}/{_sessions.Key(topic)}/delete-preview")),
            Facts(Answer));

    [Then("the memory preview's outcome is {string} with {int} versions, and confirm is {string}")]
    public async Task ThenMemoryPreview(string outcome, int versions, string confirm)
    {
        var preview = Answer;
        Assert.Equal(outcome, preview["outcome"]!.GetValue<string>());
        Assert.Equal(versions, preview["versions"]!.GetValue<int>());
        Assert.Equal(confirm, preview["confirm"]!.GetValue<string>());
        Assert.NotEmpty(preview["copies"]!.AsArray());
        var allVersions = outcome == "erased" ? "true" : "false";
        var http = await Alice.GetJsonAsync($"/v1/memory/{_memory.ProjectId}/files/delete-preview?path={Uri.EscapeDataString(confirm)}&allVersions={allVersions}");
        Assert.Equal(Facts(http), Facts(preview));
    }

    [Then("the cluster preview lists {string} staying, and confirm is {string}")]
    public async Task ThenClusterPreview(string members, string confirm)
    {
        var preview = Answer;
        Assert.Equal(members, string.Join(", ", preview["members"]!.AsArray().Select(m => $"{m!["kind"]!.GetValue<string>()}:{m["name"]!.GetValue<string>()}")));
        Assert.Equal(confirm, preview["confirm"]!.GetValue<string>());
        Assert.Equal(Facts(await Alice.GetJsonAsync($"/v1/clusters/{confirm}/delete-preview")), Facts(preview));
    }

    // ── deletes ───────────────────────────────────────────────────────────────────

    [When("the agent deletes the skill {string} confirming {string}")]
    public Task WhenDeleteSkill(string name, string confirm) => CallAsync("delete_skill", new() { ["name"] = name, ["confirm"] = confirm });

    [When("the agent previews deleting the skill {string} by its id")]
    public async Task WhenPreviewSkillById(string name) => await CallAsync("preview_delete_skill", new() { ["id"] = (await SkillIdAsync(name)).ToString() });

    [When("the agent deletes the skill {string} by its id confirming {string}")]
    public async Task WhenDeleteSkillById(string name, string confirm) =>
        await CallAsync("delete_skill", new() { ["id"] = (await SkillIdAsync(name)).ToString(), ["confirm"] = confirm });

    [Then("the preview carries the skill {string}'s id")]
    public async Task ThenThePreviewCarriesTheId(string name) => Assert.Equal(await SkillIdAsync(name), Answer["id"]!.GetValue<Guid>());

    private async Task<Guid> SkillIdAsync(string name)
    {
        _skillIds.TryGetValue(name, out var id);
        if (id == Guid.Empty)
            _skillIds[name] = id = (await Alice.GetJsonAsync("/v1/skills")).AsObject()["skills"]!.AsArray()
                .Single(s => s!["name"]!.GetValue<string>() == name)!["id"]!.GetValue<Guid>();
        return id;
    }

    [When("the agent deletes the custom agent {string} confirming {string}")]
    public Task WhenDeleteAgent(string name, string confirm) => CallAsync("delete_agent", new() { ["name"] = name, ["confirm"] = confirm });

    [When("the agent deletes the {string} session confirming the start of its id")]
    public Task WhenDeleteSessionByPrefix(string topic)
    {
        var key = _sessions.Key(topic);
        return CallAsync("delete_session", new() { ["id"] = key, ["confirm"] = key[..^1] });
    }

    [When("the agent deletes the {string} session confirming its whole key")]
    public Task WhenDeleteSession(string topic)
    {
        var key = _sessions.Key(topic);
        return CallAsync("delete_session", new() { ["id"] = key[..8], ["confirm"] = key });
    }

    [When("the agent deletes the subagent of the {string} session confirming its whole key")]
    public Task WhenDeleteSubagent(string topic) =>
        CallAsync("delete_session", new() { ["id"] = _sessions.SubagentKey, ["confirm"] = _sessions.SubagentKey });

    [When("the agent deletes the memory file {string} confirming {string}")]
    public Task WhenDeleteMemory(string path, string confirm) =>
        CallAsync("delete_memory", new() { ["project"] = _memory.ProjectId.ToString(), ["path"] = path, ["confirm"] = confirm });

    [When("the agent erases every version of the memory file {string} confirming {string}")]
    public Task WhenEraseMemory(string path, string confirm) =>
        CallAsync("delete_memory", new() { ["project"] = _memory.ProjectId.ToString(), ["path"] = path, ["confirm"] = confirm, ["all_versions"] = true });

    [When("the agent deletes the cluster {string} confirming {string}")]
    public Task WhenDeleteCluster(string name, string confirm) => CallAsync("delete_cluster", new() { ["name"] = name, ["confirm"] = confirm });

    [Then("the agent answers deleted")]
    public void ThenDeleted() => Assert.True(Answer["deleted"]!.GetValue<bool>());

    [Then("the agent answers deleted, with {int} version(s) gone")]
    public void ThenDeletedVersions(int versions)
    {
        ThenDeleted();
        Assert.Equal(versions, Answer["versions"]!.GetValue<int>());
    }

    [Then("the agent answers deleted, with {int} subagent(s) gone")]
    public void ThenDeletedSubagents(int subagents)
    {
        ThenDeleted();
        Assert.Equal(subagents, Answer["subagents"]!.GetValue<int>());
    }

    [Then("the agent answers deleted, with outcome {string}")]
    public void ThenDeletedOutcome(string outcome)
    {
        ThenDeleted();
        Assert.Equal(outcome, Answer["outcome"]!.GetValue<string>());
    }

    [Then("the agent's call is refused with problem {string}")]
    public void ThenRefused(string problem) => Assert.Equal(Problems + problem, McpSteps.Problem(_last!) ?? RegistryMcp.Json(_last!).ToJsonString());

    // ── read back over HTTP ───────────────────────────────────────────────────────

    [Then("alice still has the skill {string} over HTTP")]
    public async Task ThenStillHasSkill(string name) =>
        Assert.Equal(HttpStatusCode.OK, (await Alice.Http.GetAsync($"/v1/skills/{name}/files")).StatusCode);

    [Then("alice has no skill {string} over HTTP, and lists it as deleted")]
    public async Task ThenNoSkill(string name)
    {
        Assert.Equal(HttpStatusCode.NotFound, (await Alice.Http.GetAsync($"/v1/skills/{name}/files")).StatusCode);
        var removed = (await Alice.GetJsonAsync("/v1/skills"))["removed"]!.AsArray();
        Assert.Contains(removed, r => r!["name"]!.GetValue<string>() == name && r["renamedTo"] is null);
    }

    [Then("pushing a copy of the skill {string} over HTTP is refused with problem {string}")]
    public async Task ThenSkillPushRefused(string name, string problem) => await AssertRefusedAsync(Alice.PushSkillAsync(name, baseVersion: 1), problem);

    [Then("pushing a copy of the agent {string} over HTTP is refused with problem {string}")]
    public async Task ThenAgentPushRefused(string name, string problem) => await AssertRefusedAsync(Alice.PushAgentAsync(name, baseVersion: 1), problem);

    private static async Task AssertRefusedAsync(Task<HttpResponseMessage> pushing, string problem)
    {
        var response = await pushing;
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal(Problems + problem, (await response.Content.ReadFromJsonAsync<JsonObject>())!["type"]!.GetValue<string>());
    }

    // A preview's facts as JSON with every absent value left out: tool results omit nulls, and the HTTP API writes them.
    private static string Facts(JsonNode node) => Without(node.DeepClone())!.ToJsonString();

    private static JsonNode? Without(JsonNode? node)
    {
        if (node is JsonObject record)
        {
            foreach (var name in record.Where(p => p.Value is null).Select(p => p.Key).ToList())
                record.Remove(name);
            foreach (var (_, value) in record)
                Without(value);
        }
        else if (node is JsonArray items)
        {
            foreach (var item in items)
                Without(item);
        }

        return node;
    }

    private readonly Dictionary<string, Guid> _skillIds = [];

    private async Task CallAsync(string tool, Dictionary<string, object?> arguments) => _last = await Client.CallToolAsync(tool, arguments);
}
