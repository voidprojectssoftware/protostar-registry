using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Protostar.Registry.Acceptance.Support;
using Protostar.Registry.Api.Infrastructure;
using Protostar.Registry.Api.Sessions;
using Reqnroll;
using Xunit;

namespace Protostar.Registry.Acceptance.Steps;

/// <summary>Steps for DeletingSessions.feature: alice deletes a session, then every client path tries to bring it back.</summary>
[Binding]
public sealed class DeletingSessionSteps
{
    private const string DeletedProblem = "https://protostar.dev/problems/deleted-transcript";

    private readonly RegistryScenario _scenario;
    private readonly Dictionary<string, string> _sessions = new(StringComparer.Ordinal);
    private string? _subagentKey;
    private HashSet<string>? _keptBlobs;
    private HttpResponseMessage? _deleted;

    public DeletingSessionSteps(RegistryScenario scenario) => _scenario = scenario;

    private RegistryUser Alice => _scenario.User("alice");

    private string Session(string topic) => _sessions[topic];

    /// <summary>The key of the session about <paramref name="topic"/>, for steps that delete it another way (McpDeletes.feature).</summary>
    internal string Key(string topic) => Session(topic);

    internal string SubagentKey => _subagentKey ?? throw new InvalidOperationException("alice has not backed up a subagent.");

    [Given("alice has backed up a session about {string} that she keeps")]
    public async Task GivenAKeptSession(string topic)
    {
        _sessions[topic] = await Alice.BackUpSessionAsync($"Tell me about the {topic} galaxy.");
        _keptBlobs = await ChunkBlobsAsync();
        Assert.NotEmpty(_keptBlobs);
    }

    [Given("alice has backed up a session about {string} with a subagent")]
    public async Task GivenASessionWithASubagent(string topic)
    {
        var key = await Alice.BackUpSessionAsync($"Look into the {topic} survey.");
        _sessions[topic] = key;
        _subagentKey = $"{key}.agent-1";
        await Alice.BackUpTranscriptAsync(_subagentKey, Encoding.UTF8.GetBytes(Alice.PromptLine(key, $"Search the {topic} archive.").ToJsonString() + "\n"), parentKey: key);
        Assert.Single((await Alice.GetJsonAsync("/v1/transcripts?kind=Subagent")).AsArray());
    }

    [When("alice deletes the {string} session")]
    public async Task WhenAliceDeletes(string topic) =>
        _deleted = await Alice.Http.DeleteAsync($"/v1/transcripts/{RegistryUser.Harness}/{Session(topic)}");

    [Given("alice has deleted the {string} session")]
    public async Task GivenAliceHasDeleted(string topic)
    {
        await WhenAliceDeletes(topic);
        Assert.Equal(HttpStatusCode.NoContent, _deleted!.StatusCode);
    }

    [When("alice deletes the subagent of the {string} session")]
    public async Task WhenAliceDeletesTheSubagent(string topic) =>
        _deleted = await Alice.Http.DeleteAsync($"/v1/transcripts/{RegistryUser.Harness}/{SubagentKey}");

    [When("bob deletes alice's {string} session")]
    public async Task WhenBobDeletes(string topic) =>
        _deleted = await _scenario.User("bob").Http.DeleteAsync($"/v1/transcripts/{RegistryUser.Harness}/{Session(topic)}");

    [Then("the delete is answered {int}")]
    public void ThenTheDeleteIsAnswered(int status) => Assert.Equal(status, (int)_deleted!.StatusCode);

    [Then("alice's session list holds only the {string} session")]
    public async Task ThenTheListHoldsOnly(string topic) =>
        Assert.Equal([Session(topic)], (await Alice.GetJsonAsync("/v1/transcripts")).AsArray().Select(t => t!["key"]!.GetValue<string>()));

    [Then("alice's subagent list is empty")]
    public async Task ThenTheSubagentListIsEmpty() =>
        Assert.Empty((await Alice.GetJsonAsync("/v1/transcripts?kind=Subagent")).AsArray());

    [Then("reading the {string} session is refused with {int}")]
    public async Task ThenReadingIsRefused(string topic, int status)
    {
        Assert.Equal(status, (int)(await Alice.Http.GetAsync($"/v1/transcripts/{RegistryUser.Harness}/{Session(topic)}")).StatusCode);
        Assert.Equal(status, (int)(await Alice.Http.GetAsync($"/v1/transcripts/{RegistryUser.Harness}/{Session(topic)}/content")).StatusCode);
        Assert.Equal(status, (int)(await Alice.Http.GetAsync($"/v1/transcripts/{RegistryUser.Harness}/{SubagentKey}")).StatusCode);
    }

    [Then("alice's search for {string} finds nothing")]
    public async Task ThenTheSearchFindsNothing(string query) =>
        Assert.Empty((await Alice.GetJsonAsync($"/v1/search?q={Uri.EscapeDataString(query)}")).AsArray());

    [Then("the object store holds only the {string} session's content")]
    public async Task ThenTheStoreHoldsOnlyTheKeptContent(string topic) =>
        Assert.Equal(_keptBlobs!.Order(StringComparer.Ordinal), (await ChunkBlobsAsync()).Order(StringComparer.Ordinal));

    [Then("alice can still read the {string} session")]
    public async Task ThenAliceCanStillRead(string topic)
    {
        var response = await Alice.Http.GetAsync($"/v1/transcripts/{RegistryUser.Harness}/{Session(topic)}/content");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains(topic, await response.Content.ReadAsStringAsync());
    }

    [Then("registering the {string} session again is refused as deleted")]
    public async Task ThenRegisteringIsRefused(string topic) =>
        await AssertDeletedAsync(Alice.Http.PutAsJsonAsync($"/v1/transcripts/{RegistryUser.Harness}/{Session(topic)}", new
        {
            kind = "session",
            machineId = await Alice.EnsureMachineAsync(),
            sourcePath = $"/home/alice/.claude/projects/demo/{Session(topic)}.jsonl",
        }));

    [Then("registering a subagent of the {string} session is refused as deleted")]
    public async Task ThenRegisteringASubagentIsRefused(string topic) =>
        await AssertDeletedAsync(Alice.Http.PutAsJsonAsync($"/v1/transcripts/{RegistryUser.Harness}/{Session(topic)}.agent-2", new
        {
            kind = "subagent",
            parentKey = Session(topic),
            machineId = await Alice.EnsureMachineAsync(),
            sourcePath = $"/home/alice/.claude/projects/demo/{Session(topic)}/subagents/agent-2.jsonl",
        }));

    [Then("appending to the {string} session is refused as deleted")]
    public async Task ThenAppendingIsRefused(string topic) =>
        await AssertDeletedAsync(Alice.AppendPromptAsync(Session(topic), "One more thing.", 1, 0));

    [Then("looking up the {string} session and its subagent answers both deleted")]
    public async Task ThenLookingUpAnswersDeleted(string topic)
    {
        var answers = await LookUpAsync(new { harness = RegistryUser.Harness, key = Session(topic), parentKey = (string?)null },
            new { harness = RegistryUser.Harness, key = SubagentKey, parentKey = (string?)Session(topic) });
        Assert.All(answers, a =>
        {
            Assert.False(a!["known"]!.GetValue<bool>());
            Assert.True(a["deleted"]!.GetValue<bool>());
        });
    }

    [Then("looking up the {string} session answers it known and not deleted")]
    public async Task ThenLookingUpAnswersKnown(string topic)
    {
        var answer = Assert.Single(await LookUpAsync(new { harness = RegistryUser.Harness, key = Session(topic), parentKey = (string?)null }))!;
        Assert.True(answer["known"]!.GetValue<bool>());
        Assert.False(answer["deleted"]!.GetValue<bool>());
    }

    private async Task<JsonArray> LookUpAsync(params object[] transcripts)
    {
        var response = await Alice.Http.PostAsJsonAsync("/v1/transcripts/lookup", new { transcripts });
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<JsonArray>())!;
    }

    private static async Task AssertDeletedAsync(Task<HttpResponseMessage> request)
    {
        var response = await request;
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.Gone, $"Expected 410, got {(int)response.StatusCode}: {body}");
        Assert.Equal(DeletedProblem, JsonNode.Parse(body)!["type"]!.GetValue<string>());
    }

    // Every chunk blob in this scenario's bucket. The bucket is the scenario's own, so it holds alice's and nothing else.
    private async Task<HashSet<string>> ChunkBlobsAsync()
    {
        await using var scope = _scenario.Factory.Services.CreateAsyncScope();
        var blobs = scope.ServiceProvider.GetRequiredService<IBlobStore>();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        await foreach (var page in blobs.ListAsync(TranscriptChunk.BlobKeyPrefix, CancellationToken.None))
            keys.UnionWith(page.Select(b => b.Key));
        return keys;
    }
}
