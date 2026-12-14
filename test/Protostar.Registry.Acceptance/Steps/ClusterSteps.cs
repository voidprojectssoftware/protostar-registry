using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Protostar.Registry.Acceptance.Support;
using Reqnroll;
using Xunit;

namespace Protostar.Registry.Acceptance.Steps;

/// <summary>Steps for Clusters.feature. Items are written as the CLI takes them: <c>name</c> or <c>kind:name</c>.</summary>
[Binding]
public sealed class ClusterSteps
{
    private readonly RegistryScenario _scenario;
    private readonly string _rootCommit = RegistryUser.NewCommit();
    private string[] _moreSkills = [];
    private HttpStatusCode _status;
    private JsonNode _answer = new JsonObject();
    private JsonObject? _fullClone;
    private HttpStatusCode[] _statuses = [];

    public ClusterSteps(RegistryScenario scenario) => _scenario = scenario;

    private RegistryUser Alice => _scenario.User("alice");

    /// <summary>The body of the last cluster request that changed members: what it did, or its problem.</summary>
    internal JsonNode Answer => _answer;

    private JsonObject FullClone => _fullClone ?? throw new InvalidOperationException("alice has no full clone in this scenario.");

    private JsonObject Repository => RegistryUser.GitFolder("/home/alice/src/demo", _rootCommit);

    [Given("alice has the skill {string}, the agent {string} and the project {string}")]
    public async Task GivenItems(string skill, string agent, string project)
    {
        await CreatedAsync(Alice.PushSkillAsync(skill));
        await CreatedAsync(Alice.PushAgentAsync(agent));
        await Alice.PushMemoryAsync(Repository, "MEMORY.md", "# Notes\n");
        Assert.Equal(project, (await Alice.GetJsonAsync("/v1/memory"))[0]!["projectName"]!.GetValue<string>());
    }

    [Given("alice also has an agent {string}")]
    public Task GivenAlsoAnAgent(string name) => CreatedAsync(Alice.PushAgentAsync(name));

    [Given("alice also has another project from {string}")]
    public async Task GivenAnotherProject(string origin)
    {
        await Alice.PushMemoryAsync(RegistryUser.GitFolder("/home/alice/src/other", RegistryUser.NewCommit()), "MEMORY.md", "# Other\n");
        Assert.Equal([origin, origin], (await Alice.GetJsonAsync("/v1/memory")).AsArray().Select(p => p!["projectOrigin"]!.GetValue<string>()));
    }

    [Given("alice's project has the skill {string}")]
    public Task GivenAProjectSkill(string name) => CreatedAsync(Alice.PushSkillAsync(name, project: Repository));

    [Given("alice has a session in a shallow clone of {string}")]
    public Task GivenASessionInAShallowClone(string repo)
    {
        var facts = Clone("/home/alice/shallow", repo);
        facts["shallow"] = true;
        facts.Remove("rootCommit");
        facts.Remove("roots");
        return BackUpSessionAsync(facts);
    }

    [When("alice backs up a session in a full clone of {string}")]
    public Task WhenASessionInAFullClone(string repo) => BackUpSessionAsync(_fullClone = Clone("/home/alice/full", repo));

    [Given("alice has a session in a full clone of {string} that has no remote yet")]
    public Task GivenASessionInAFullCloneWithNoRemote(string repo)
    {
        _fullClone = Clone("/home/alice/full", repo);
        var facts = (JsonObject)_fullClone.DeepClone();
        facts["remotes"] = new JsonArray();
        return BackUpSessionAsync(facts);
    }

    [When("alice backs up a session in that full clone, now with its remote")]
    public Task WhenTheFullCloneHasItsRemote() => BackUpSessionAsync(FullClone);

    [Then("the cluster {string} holds one project")]
    public async Task ThenHoldsOneProject(string name) =>
        Assert.Single((await Alice.GetJsonAsync($"/v1/clusters/{name}"))["projects"]!.AsArray());

    [Then("the project in {string} is the one the full clone belongs to")]
    public async Task ThenTheProjectIsTheFullClones(string name)
    {
        var resolved = await Alice.Http.PostAsJsonAsync("/v1/projects/resolve", new { machineId = await Alice.EnsureMachineAsync(), facts = FullClone });
        var projectId = (await resolved.Content.ReadFromJsonAsync<JsonNode>())!["projectId"]!.GetValue<Guid>();
        var member = Assert.Single((await Alice.GetJsonAsync($"/v1/clusters/{name}"))["projects"]!.AsArray());
        Assert.Equal(projectId, member!["id"]!.GetValue<Guid>());
    }

    [Given("alice has {int} more skills")]
    public async Task GivenMoreSkills(int count)
    {
        _moreSkills = Enumerable.Range(1, count).Select(i => $"more-{i}").ToArray();
        foreach (var name in _moreSkills)
            await CreatedAsync(Alice.PushSkillAsync(name));
    }

    [Given("{word} has created the cluster {string}")]
    [When("{word} creates the cluster {string}")]
    public async Task Create(string login, string name) =>
        await CreatedAsync(_scenario.User(login).Http.PostAsJsonAsync("/v1/clusters", new { name }));

    [Given("{word} adds {string} to {string}")]
    [When("{word} adds {string} to {string}")]
    public Task Add(string login, string items, string cluster) => ChangeAsync(_scenario.User(login), $"/v1/clusters/{cluster}/members", Items(items));

    [When("{word} removes {string} from {string}")]
    public Task Remove(string login, string items, string cluster) => ChangeAsync(_scenario.User(login), $"/v1/clusters/{cluster}/members/remove", Items(items));

    [When("alice adds the first offered project to {string} by its id")]
    public Task AddOffered(string cluster) =>
        ChangeAsync(Alice, $"/v1/clusters/{cluster}/members", [new { kind = "project", name = _answer["candidates"]![0]!["id"]!.GetValue<string>() }]);

    [When("alice deletes the cluster {string}")]
    public async Task Delete(string name) => Assert.Equal(HttpStatusCode.NoContent, (await Alice.Http.DeleteAsync($"/v1/clusters/{name}")).StatusCode);

    [When("alice renames the cluster {string} to {string}")]
    public async Task Rename(string name, string newName) => Assert.Equal(HttpStatusCode.OK, (await RenameAsync("clusters", name, newName)).StatusCode);

    [When("alice renames the skill {string} to {string}")]
    public async Task RenameSkill(string name, string newName) => Assert.Equal(HttpStatusCode.OK, (await RenameAsync("skills", name, newName)).StatusCode);

    [When("^alice deletes the (skill|agent) \"(.*)\"$")]
    public async Task DeleteItem(string kind, string name) =>
        Assert.Equal(HttpStatusCode.NoContent, (await Alice.Http.DeleteAsync($"/v1/{kind}s/{name}")).StatusCode);

    [Given("alice has the configurations {string} and {string}")]
    public async Task GivenConfigurations(string first, string second)
    {
        foreach (var (name, model) in new[] { (first, "opus"), (second, "sonnet") })
            await CreatedAsync(Alice.Http.PostAsJsonAsync("/v1/configurations", new { name, baseVersion = 0, document = MachineSnapshotSteps.Document(model) }));
    }

    [When("alice renames the configuration {string} to {string}")]
    public async Task RenameConfiguration(string name, string newName) =>
        Assert.Equal(HttpStatusCode.OK, (await RenameAsync("configurations", name, newName)).StatusCode);

    [When("alice deletes the configuration {string}")]
    public async Task DeleteConfiguration(string name) =>
        Assert.Equal(HttpStatusCode.NoContent, (await Alice.Http.DeleteAsync($"/v1/configurations/{name}")).StatusCode);

    [When("two machines add the configurations {string} and {string} to {string} at the same time, {int} times over")]
    public async Task AddConfigurationsAtTheSameTime(string first, string second, string cluster, int rounds)
    {
        var statuses = new List<HttpStatusCode>();
        for (var round = 0; round < rounds; round++)
        {
            statuses.AddRange(await Task.WhenAll(
                ConfigurationStatusAsync($"/v1/clusters/{cluster}/members", first),
                ConfigurationStatusAsync($"/v1/clusters/{cluster}/members", second)));
            var carried = (await Alice.GetJsonAsync($"/v1/clusters/{cluster}"))["configurations"]!.AsArray();
            Assert.Single(carried);
            await ConfigurationStatusAsync($"/v1/clusters/{cluster}/members/remove", carried[0]!["name"]!.GetValue<string>());
        }

        _statuses = [.. statuses];
    }

    [Then("each time one request succeeded and the other was refused with 409")]
    public void ThenOneWonEachTime() =>
        Assert.All(_statuses.Chunk(2), pair => Assert.Equal([HttpStatusCode.OK, HttpStatusCode.Conflict], pair.Order()));

    [Then("the refusal names the configuration {string} the cluster carries")]
    public void ThenTheRefusalNamesTheCarried(string name) => Assert.Equal(name, _answer["configuration"]!["name"]!.GetValue<string>());

    [When("alice pushes a new skill {string} and a new agent {string}")]
    public async Task PushAgain(string skill, string agent)
    {
        await CreatedAsync(Alice.PushSkillAsync(skill));
        await CreatedAsync(Alice.PushAgentAsync(agent));
    }

    [When("two machines add those skills to {string} at the same time, in opposite orders, {int} times over")]
    public async Task AddAtTheSameTime(string cluster, int rounds)
    {
        var statuses = new List<HttpStatusCode>();
        for (var round = 0; round < rounds; round++)
        {
            statuses.AddRange(await Task.WhenAll(
                StatusAsync($"/v1/clusters/{cluster}/members", _moreSkills),
                StatusAsync($"/v1/clusters/{cluster}/members", _moreSkills.Reverse())));
            if (round < rounds - 1)
            {
                statuses.AddRange(await Task.WhenAll(
                    StatusAsync($"/v1/clusters/{cluster}/members/remove", _moreSkills),
                    StatusAsync($"/v1/clusters/{cluster}/members/remove", _moreSkills.Reverse())));
            }
        }

        _statuses = [.. statuses];
    }

    [When("{int} machines each add one of those skills to {string} at the same time")]
    public async Task EachAddsOne(int machines, string cluster) =>
        _statuses = await Task.WhenAll(_moreSkills.Take(machines).Select(s => StatusAsync($"/v1/clusters/{cluster}/members", [s])));

    [Then("every request succeeded")]
    public void ThenEverySucceeded() => Assert.All(_statuses, s => Assert.Equal(HttpStatusCode.OK, s));

    [Then("the cluster {string} holds those skills")]
    public Task ThenHoldsThoseSkills(string cluster) => ThenHolds(cluster, string.Join(", ", _moreSkills.Select(s => $"skill:{s}")));

    [Given("the cluster {string} holds {string}")]
    [Then("the cluster {string} holds {string}")]
    public async Task ThenHolds(string name, string items)
    {
        var shown = await Alice.GetJsonAsync($"/v1/clusters/{name}");
        Assert.Equal(items, Members(shown));
        var listed = (await Alice.GetJsonAsync("/v1/clusters")).AsArray().Single(c => c!["name"]!.GetValue<string>() == name)!;
        Assert.Equal(shown.ToJsonString(), listed.ToJsonString());
    }

    [Then("alice has no cluster {string}")]
    public async Task ThenNoCluster(string name) =>
        await RefusedAsync(Alice.Http.GetAsync($"/v1/clusters/{name}"), HttpStatusCode.NotFound, "unknown-cluster");

    [Then("alice still has the skill {string}, the agent {string} and the project")]
    public async Task ThenStillHas(string skill, string agent)
    {
        Assert.Equal(skill, Assert.Single((await Alice.GetJsonAsync("/v1/skills"))["skills"]!.AsArray())!["name"]!.GetValue<string>());
        Assert.Equal(agent, Assert.Single((await Alice.GetJsonAsync("/v1/agents"))["agents"]!.AsArray())!["name"]!.GetValue<string>());
        Assert.Single((await Alice.GetJsonAsync("/v1/memory")).AsArray());
    }

    [Then("nothing changed, and {string} is reported")]
    public void ThenNothingChanged(string item)
    {
        Assert.Equal(HttpStatusCode.OK, _status);
        Assert.Empty(_answer["changed"]!.AsArray());
        Assert.Equal(item, Written(Assert.Single(_answer["unchanged"]!.AsArray())!));
    }

    [Then("the request is refused with {int} as {string}, offering {string}")]
    public void ThenRefused(int status, string type, string candidates)
    {
        Assert.Equal(status, (int)_status);
        Assert.Equal($"https://protostar.dev/problems/{type}", _answer["type"]!.GetValue<string>());
        Assert.Equal(candidates, string.Join(", ", _answer["candidates"]!.AsArray().Select(c => Written(c!))));
    }

    [Then("the offered names are unique")]
    public void ThenUnique() => Assert.All(_answer["candidates"]!.AsArray(), c => Assert.True(c!["nameIsUnique"]!.GetValue<bool>()));

    [Then("alice creating the cluster {string} is refused with {int}")]
    public async Task ThenCreatingIsRefused(string name, int status) =>
        Assert.Equal(status, (int)(await Alice.Http.PostAsJsonAsync("/v1/clusters", new { name })).StatusCode);

    [Then("alice renaming the cluster {string} to {string} is refused with {int}")]
    public async Task ThenRenamingIsRefused(string name, string newName, int status) =>
        Assert.Equal(status, (int)(await RenameAsync("clusters", name, newName)).StatusCode);

    [Then("{word} has no clusters")]
    public async Task ThenNoClusters(string login) => Assert.Empty((await _scenario.User(login).GetJsonAsync("/v1/clusters")).AsArray());

    [Then("{word} gets 404 from every request that names the cluster {string}")]
    public async Task ThenEveryRequestIsMissing(string login, string name)
    {
        var (http, path) = (_scenario.User(login).Http, $"/v1/clusters/{name}");
        var items = new { items = new[] { new { name = "notes" } } };
        await RefusedAsync(http.GetAsync(path), HttpStatusCode.NotFound, "unknown-cluster");
        await RefusedAsync(http.PostAsJsonAsync($"{path}/rename", new { newName = "mine" }), HttpStatusCode.NotFound, "unknown-cluster");
        await RefusedAsync(http.PostAsJsonAsync($"{path}/members", items), HttpStatusCode.NotFound, "unknown-cluster");
        await RefusedAsync(http.PostAsJsonAsync($"{path}/members/remove", items), HttpStatusCode.NotFound, "unknown-cluster");
        await RefusedAsync(http.DeleteAsync(path), HttpStatusCode.NotFound, "unknown-cluster");
    }

    private async Task ChangeAsync(RegistryUser user, string path, IEnumerable<object> items)
    {
        var response = await user.Http.PostAsJsonAsync(path, new { items });
        (_status, _answer) = (response.StatusCode, (await response.Content.ReadFromJsonAsync<JsonNode>())!);
    }

    private static JsonObject Clone(string folder, string repo)
    {
        var facts = RegistryUser.GitFolder(folder, RegistryUser.NewCommit());
        facts["remotes"]![0]!["url"] = $"https://{repo}.git";
        return facts;
    }

    private Task BackUpSessionAsync(JsonObject project)
    {
        var key = Guid.NewGuid().ToString();
        return Alice.BackUpTranscriptAsync(key, RegistryUser.Jsonl(Alice.PromptLine(key, "hello")), project: project);
    }

    private async Task<HttpStatusCode> StatusAsync(string path, IEnumerable<string> skills) =>
        (await Alice.Http.PostAsJsonAsync(path, new { items = skills.Select(name => new { kind = "skill", name }) })).StatusCode;

    private async Task<HttpStatusCode> ConfigurationStatusAsync(string path, string name) =>
        (await Alice.Http.PostAsJsonAsync(path, new { items = new[] { new { kind = "configuration", name } } })).StatusCode;

    private Task<HttpResponseMessage> RenameAsync(string resource, string name, string newName) =>
        Alice.Http.PostAsJsonAsync($"/v1/{resource}/{name}/rename", new { newName });

    private static async Task CreatedAsync(Task<HttpResponseMessage> request) => Assert.Equal(HttpStatusCode.Created, (await request).StatusCode);

    private static async Task RefusedAsync(Task<HttpResponseMessage> request, HttpStatusCode status, string type)
    {
        var response = await request;
        Assert.Equal(status, response.StatusCode);
        Assert.Equal($"https://protostar.dev/problems/{type}", (await response.Content.ReadFromJsonAsync<JsonNode>())!["type"]!.GetValue<string>());
    }

    private static IEnumerable<object> Items(string items) =>
        items.Split(", ", StringSplitOptions.RemoveEmptyEntries).Select(item => item.Split(':', 2) is [var kind, var name]
            ? (object)new { kind, name }
            : new { name = item });

    private static string Members(JsonNode cluster) =>
        string.Join(", ", new[] { "skill", "agent", "project", "configuration" }.SelectMany(kind =>
            cluster[$"{kind}s"]!.AsArray().Select(m => $"{kind}:{m!["name"]!.GetValue<string>()}")));

    private static string Written(JsonNode item) =>
        (item["kind"] is { } kind ? $"{kind.GetValue<string>()}:" : "") + item["name"]!.GetValue<string>();
}
