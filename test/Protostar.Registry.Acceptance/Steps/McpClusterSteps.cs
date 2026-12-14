using System.Net.Http.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Protostar.Registry.Acceptance.Support;
using Reqnroll;
using Xunit;

namespace Protostar.Registry.Acceptance.Steps;

/// <summary>Steps for McpClusters.feature: an agent managing clusters and linking folders over <c>/mcp</c>, read back over HTTP.</summary>
/// <remarks>Items are written as the CLI takes them: <c>name</c> or <c>kind:name</c>.</remarks>
[Binding]
public sealed class McpClusterSteps
{
    private const string Problems = "https://protostar.dev/problems/";

    private readonly RegistryScenario _scenario;
    private readonly McpSteps _mcp;
    private readonly ClusterSteps _clusters;
    private readonly Dictionary<string, JsonObject> _folders = [];
    private CallToolResult? _last;
    private string? _before;

    public McpClusterSteps(RegistryScenario scenario, McpSteps mcp, ClusterSteps clusters)
    {
        _scenario = scenario;
        _mcp = mcp;
        _clusters = clusters;
    }

    private McpClient Client => _mcp.Client;

    private RegistryUser Alice => _scenario.User("alice");

    // ── clusters ──────────────────────────────────────────────────────────────────

    [When("the agent calls create_cluster {string}")]
    public Task WhenCreate(string name) => CallAsync("create_cluster", new() { ["name"] = name });

    [When("the agent adds {string} to {string}")]
    public Task WhenAdd(string items, string cluster) => CallAsync("add_to_cluster", new() { ["cluster"] = cluster, ["items"] = Items(items) });

    [When("the agent removes {string} from {string}")]
    public Task WhenRemove(string items, string cluster) => CallAsync("remove_from_cluster", new() { ["cluster"] = cluster, ["items"] = Items(items) });

    [When("the agent renames the cluster {string} to {string}")]
    public Task WhenRename(string name, string newName) => CallAsync("rename_cluster", new() { ["name"] = name, ["new_name"] = newName });

    [Then("the agent changed {string}")]
    public void ThenChanged(string items)
    {
        var answer = Ok();
        Assert.Equal(items, string.Join(", ", answer["changed"]!.AsArray().Select(i => Written(i!))));
        Assert.Empty(answer["unchanged"]!.AsArray());
    }

    [Then("the agent changed nothing, and {string} is reported unchanged")]
    public void ThenUnchanged(string item)
    {
        var answer = Ok();
        Assert.Empty(answer["changed"]!.AsArray());
        Assert.Equal(item, Written(Assert.Single(answer["unchanged"]!.AsArray())!));
    }

    [Then("get_cluster {string} lists {string} with the ids the HTTP API gives them")]
    public async Task ThenGetClusterLists(string name, string items)
    {
        var cluster = await OkAsync("get_cluster", new() { ["name"] = name });
        Assert.Equal(items, Members(cluster));
        Assert.Equal((await Alice.GetJsonAsync($"/v1/clusters/{name}")).ToJsonString(), cluster.ToJsonString());
    }

    [Then("list_clusters lists {string} as the HTTP API does")]
    public async Task ThenListClusters(string name)
    {
        var listed = (await OkAsync("list_clusters", []))["clusters"]!.AsArray();
        Assert.Contains(name, listed.Select(c => c!["name"]!.GetValue<string>()));
        Assert.Equal((await Alice.GetJsonAsync("/v1/clusters")).ToJsonString(), listed.ToJsonString());
    }

    [Then("get_cluster {string} is refused with problem {string}")]
    public async Task ThenGetClusterRefused(string name, string problem)
    {
        await CallAsync("get_cluster", new() { ["name"] = name });
        ThenRefused(problem);
    }

    [Then("the agent is refused with problem {string}")]
    public void ThenRefused(string problem) => Assert.Equal(Problems + problem, McpSteps.Problem(_last!) ?? Text(_last!));

    [Then("the agent is refused with problem {string} offering {string}")]
    public void ThenRefusedOffering(string problem, string candidates)
    {
        ThenRefused(problem);
        Assert.Equal(candidates, string.Join(", ", RegistryMcp.Json(_last!)["candidates"]!.AsArray().Select(c => Written(c!))));
    }

    [Then("the agent's refusal names the same item and candidates, with the same ids")]
    public void ThenSameRefusal()
    {
        var (agent, http) = (RegistryMcp.Json(_last!), _clusters.Answer);
        Assert.Equal(http["type"]!.GetValue<string>(), agent["type"]!.GetValue<string>());
        Assert.Equal(Written(http["item"]!), Written(agent["item"]!));
        Assert.Equal(http["candidates"]!.ToJsonString(), agent["candidates"]!.ToJsonString());
    }

    [Then("the agent's refusal names the configuration {string} the cluster carries")]
    public void ThenRefusalNamesCarried(string name) => Assert.Equal(name, RegistryMcp.Json(_last!)["configuration"]!["name"]!.GetValue<string>());

    // ── projects and machines ─────────────────────────────────────────────────────

    [Given("alice has backed up a session in the repo folder {string} and one in the plain folder {string}")]
    public async Task GivenTwoFolders(string repo, string plain)
    {
        var git = RegistryUser.GitFolder(repo, RegistryUser.NewCommit());
        git["remotes"]![0]!["url"] = $"https://github.com/example/{repo.Split('/')[^1]}.git";
        _folders[repo] = git;
        _folders[plain] = RegistryUser.PlainFolder(plain);
        foreach (var (folder, facts) in _folders)
        {
            var key = Guid.NewGuid().ToString();
            facts["sessionKey"] = key;
            await Alice.BackUpTranscriptAsync(key, RegistryUser.Jsonl(Alice.PromptLine(key, $"work in {folder}")), project: Facts(folder));
        }
    }

    [Then("list_machines lists {string}")]
    public async Task ThenListMachines(string name)
    {
        var machines = (await OkAsync("list_machines", []))["machines"]!.AsArray();
        var machine = machines.Single(m => m!["name"]!.GetValue<string>() == name)!;
        Assert.Equal(await Alice.EnsureMachineAsync(), machine["id"]!.GetValue<Guid>());
        var http = (await Alice.GetJsonAsync("/v1/machines")).AsArray();
        Assert.Equal(http.ToJsonString(), machines.ToJsonString());
    }

    [Then(@"^list_projects lists the folder ""(.*)"" on ""(.*)"" in the project ""(.*)"", (linked|not linked)$")]
    public async Task ThenListProjects(string folder, string machine, string project, string linked)
    {
        var projects = (await OkAsync("list_projects", []))["projects"]!.AsArray();
        var holding = projects.Where(p => p!["folders"]!.AsArray().Any(f => f!["folder"]!.GetValue<string>() == folder)).ToList();
        var listed = Assert.Single(holding)!;
        Assert.Equal(project, listed["name"]!.GetValue<string>());
        var entry = listed["folders"]!.AsArray().Single(f => f!["folder"]!.GetValue<string>() == folder)!;
        Assert.Equal((machine, linked == "linked"), (entry["machine"]!.GetValue<string>(), entry["linked"]!.GetValue<bool>()));
    }

    [When("the agent links the folder {string} on {string} to {string}")]
    public Task WhenLink(string folder, string machine, string project) =>
        CallAsync("link_project", new() { ["machine"] = machine, ["folder"] = folder, ["project"] = project });

    [When("the agent unlinks the folder {string} on {string}")]
    public Task WhenUnlink(string folder, string machine) => CallAsync("unlink_project", new() { ["machine"] = machine, ["folder"] = folder });

    [Then("the agent's link outcome is {string} to {string}")]
    public void ThenOutcome(string outcome, string project)
    {
        var answer = Ok();
        Assert.Equal((outcome, project), (answer["outcome"]!.GetValue<string>(), answer["project"]!["name"]!.GetValue<string>()));
    }

    [Then("over HTTP the folder {string} resolves to {string} by {string}")]
    public async Task ThenResolves(string folder, string project, string by)
    {
        var resolved = await ResolveAsync(folder);
        Assert.Equal((project, by), (resolved["name"]!.GetValue<string>(), resolved["recognisedBy"]!.GetValue<string>()));
    }

    [Then("over HTTP the session in {string} is filed under {string}")]
    public async Task ThenSessionFiled(string folder, string project)
    {
        var key = _folders[folder]["sessionKey"]!.GetValue<string>();
        var session = (await Alice.GetJsonAsync("/v1/transcripts")).AsArray().Single(t => t!["key"]!.GetValue<string>() == key)!;
        Assert.Equal(project, session["project"]!.GetValue<string>());
    }

    [Then("the agent is refused with problem {string} offering the folders {string}")]
    public void ThenRefusedOfferingFolders(string problem, string folders)
    {
        ThenRefused(problem);
        Assert.Equal(folders, string.Join(", ", RegistryMcp.Json(_last!)["folders"]!.AsArray().Select(f => f!["folder"]!.GetValue<string>())));
    }

    [When("the agent links alice's folder {string} by her machine's id to alice's project")]
    public async Task WhenLinkAlicesFolder(string folder)
    {
        var project = (await ResolveAsync(_folders.Keys.First()))["projectId"]!.GetValue<string>();
        await CallAsync("link_project", new() { ["machine"] = (await Alice.EnsureMachineAsync()).ToString(), ["folder"] = folder, ["project"] = project });
    }

    [When("the agent unlinks alice's folder {string} by her machine's id")]
    public async Task WhenUnlinkAlicesFolder(string folder) =>
        await CallAsync("unlink_project", new() { ["machine"] = (await Alice.EnsureMachineAsync()).ToString(), ["folder"] = folder });

    // ── read-only tokens and other users ──────────────────────────────────────────

    [Given("alice's clusters and projects over HTTP are noted")]
    public async Task GivenNoted() => _before = await StateAsync();

    [Then("alice's clusters and projects over HTTP are as they were")]
    public async Task ThenAsTheyWere() => Assert.Equal(_before, await StateAsync());

    [Then("every cluster and project write tool called with real arguments is refused as read-only")]
    public async Task ThenEveryWriteRefused()
    {
        var machine = (await Alice.EnsureMachineAsync()).ToString();
        var calls = new Dictionary<string, Dictionary<string, object?>>
        {
            ["create_cluster"] = new() { ["name"] = "containers" },
            ["rename_cluster"] = new() { ["name"] = "laptop", ["new_name"] = "travel" },
            ["add_to_cluster"] = new() { ["cluster"] = "laptop", ["items"] = Items("reviewer") },
            ["remove_from_cluster"] = new() { ["cluster"] = "laptop", ["items"] = Items("notes") },
            ["link_project"] = new() { ["machine"] = machine, ["folder"] = "/home/alice/scratch", ["project"] = "github.com/example/tools" },
            ["unlink_project"] = new() { ["machine"] = machine, ["folder"] = "/home/alice/src/tools" },
            ["rename_project"] = new() { ["project"] = "tools", ["name"] = "renamed-tools" },
        };
        foreach (var (tool, arguments) in calls)
        {
            await CallAsync(tool, arguments);
            Assert.Equal((tool, Problems + "read-only-access-token"), (tool, McpSteps.Problem(_last!)));
        }
    }

    [Then("list_clusters, list_projects and list_machines still answer")]
    public async Task ThenReadsAnswer()
    {
        Assert.NotEmpty((await OkAsync("list_clusters", []))["clusters"]!.AsArray());
        Assert.NotEmpty((await OkAsync("list_projects", []))["projects"]!.AsArray());
        Assert.NotEmpty((await OkAsync("list_machines", []))["machines"]!.AsArray());
    }

    [Then("list_clusters and list_projects list nothing, and list_machines lists none of alice's machines")]
    public async Task ThenNothingOfAlices()
    {
        Assert.Empty((await OkAsync("list_clusters", []))["clusters"]!.AsArray());
        Assert.Empty((await OkAsync("list_projects", []))["projects"]!.AsArray());
        var alices = await Alice.EnsureMachineAsync();
        Assert.DoesNotContain(alices, (await OkAsync("list_machines", []))["machines"]!.AsArray().Select(m => m!["id"]!.GetValue<Guid>()));
    }

    // ── helpers ───────────────────────────────────────────────────────────────────

    private JsonObject Facts(string folder)
    {
        var facts = (JsonObject)_folders[folder].DeepClone();
        facts.Remove("sessionKey");
        return facts;
    }

    private async Task<JsonNode> ResolveAsync(string folder)
    {
        var response = await Alice.Http.PostAsJsonAsync("/v1/projects/resolve", new { machineId = await Alice.EnsureMachineAsync(), facts = Facts(folder) });
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<JsonNode>())!;
    }

    // What alice's HTTP API says: her clusters, which project each of her folders resolves to, and where her sessions are filed.
    private async Task<string> StateAsync()
    {
        var parts = new List<string> { (await Alice.GetJsonAsync("/v1/clusters")).ToJsonString() };
        foreach (var folder in _folders.Keys.Order(StringComparer.Ordinal))
            parts.Add((await ResolveAsync(folder)).ToJsonString());
        parts.Add(string.Join(',', (await Alice.GetJsonAsync("/v1/transcripts")).AsArray()
            .Select(t => $"{t!["key"]}={t["projectId"]}").Order(StringComparer.Ordinal)));
        return string.Join('\n', parts);
    }

    private static object[] Items(string items) =>
        [.. items.Split(", ", StringSplitOptions.RemoveEmptyEntries).Select(item => item.Split(':', 2) is [var kind, var name]
            ? new Dictionary<string, string> { ["name"] = name, ["kind"] = kind }
            : new Dictionary<string, string> { ["name"] = item })];

    private static string Members(JsonNode cluster) =>
        string.Join(", ", new[] { "skill", "agent", "project", "configuration" }.SelectMany(kind =>
            cluster[$"{kind}s"]!.AsArray().Select(m => $"{kind}:{m!["name"]!.GetValue<string>()}")));

    // An item as the CLI writes it; a kind left out is absent from a tool result and null in the HTTP API's problem.
    private static string Written(JsonNode item) =>
        (item["kind"] is { } kind ? $"{kind.GetValue<string>()}:" : "") + item["name"]!.GetValue<string>();

    private async Task CallAsync(string tool, Dictionary<string, object?> arguments) => _last = await Client.CallToolAsync(tool, arguments);

    private JsonObject Ok()
    {
        Assert.True(_last!.IsError is not true, Text(_last));
        return RegistryMcp.Json(_last);
    }

    private async Task<JsonObject> OkAsync(string tool, Dictionary<string, object?> arguments)
    {
        await CallAsync(tool, arguments);
        Assert.True(_last!.IsError is not true, $"{tool} failed: {Text(_last)}");
        return RegistryMcp.Json(_last);
    }

    private static string Text(CallToolResult result) => string.Concat(result.Content.OfType<TextContentBlock>().Select(c => c.Text));
}
