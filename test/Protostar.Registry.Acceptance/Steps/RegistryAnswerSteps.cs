using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Protostar.Registry.Acceptance.Support;
using Reqnroll;
using Xunit;

namespace Protostar.Registry.Acceptance.Steps;

/// <summary>Steps for RegistryAnswers.feature (registry#133): memory base relations, the project rule, limits, the memory template and cluster coverage.</summary>
[Binding]
public sealed class RegistryAnswerSteps
{
    private const string Problems = "https://protostar.dev/problems/";

    private readonly RegistryScenario _scenario;
    private readonly McpSteps _mcp;
    private readonly Dictionary<string, Guid> _projects = [];
    private readonly Dictionary<string, JsonObject> _folders = [];
    private readonly Dictionary<string, List<string>> _sessions = [];
    private readonly Dictionary<(string Kind, string Project), Guid> _items = [];
    private HttpResponseMessage? _response;
    private JsonNode? _body;

    public RegistryAnswerSteps(RegistryScenario scenario, McpSteps mcp)
    {
        _scenario = scenario;
        _mcp = mcp;
    }

    private RegistryUser Alice => _scenario.User("alice");

    private McpClient Client => _mcp.Client;

    private JsonObject Folder(string project) =>
        _folders.TryGetValue(project, out var folder) ? folder : _folders[project] = RegistryUser.PlainFolder($"/home/alice/src/{project}");

    private static async Task<JsonNode> ReadAsync(HttpResponseMessage response) =>
        JsonNode.Parse(await response.Content.ReadAsStringAsync()) ?? new JsonObject();

    // ---- memory base relations ----

    [Given("alice has backed up the memory file {string} as {string} in the folder {string}")]
    public async Task GivenAMemoryFile(string path, string content, string project) =>
        _projects[project] = await Alice.PushMemoryAsync(Folder(project), path, content);

    [Given("alice has edited {string} in {string} to {string} from version {int}")]
    public async Task GivenAnEdit(string path, string project, string content, int baseVersion)
    {
        var response = await Alice.WriteMemoryAsync(_projects[project], path, content, baseVersion);
        Assert.True(response.IsSuccessStatusCode, $"The edit answered {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
    }

    [Given("alice's machine has pushed {string} in {string} as {string} from version {int}")]
    public async Task GivenAPushFromABase(string path, string project, string content, int baseVersion)
    {
        var response = await Alice.Http.PostAsJsonAsync("/v1/memory", new
        {
            machineId = await Alice.EnsureMachineAsync(),
            project = Folder(project),
            files = new[] { new { path, content = Encoding.UTF8.GetBytes(content), baseVersion } },
        });
        Assert.True(response.IsSuccessStatusCode, $"The push answered {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
    }

    [When("alice asks how {string} in {string} stands from these bases")]
    public async Task WhenAliceAsksTheRelations(string path, string project, DataTable table)
    {
        _ = path;
        var files = table.Rows.Select(r => new { path = r["path"], baseVersion = int.Parse(r["baseVersion"]) }).ToArray();
        _response = await Alice.Http.PostAsJsonAsync("/v1/memories/relations", new { projectId = _projects[project], files });
        _body = await ReadAsync(_response);
        Assert.True(_response.StatusCode == HttpStatusCode.OK, $"Relations answered {(int)_response.StatusCode}: {_body}");
    }

    [Then("the relations are, in order")]
    public void ThenTheRelationsAre(DataTable table)
    {
        var files = _body!["files"]!.AsArray();
        Assert.Equal(
            table.Rows.Select(r => (r["path"], r["relation"], r["currentVersion"])).ToList(),
            files.Select(f => (f!["path"]!.GetValue<string>(), f["relation"]!.GetValue<string>(), f["currentVersion"]?.GetValue<int>().ToString() ?? "")).ToList());
    }

    [Then("every answer about {string} carries the file's id")]
    public async Task ThenEveryAnswerCarriesTheId(string path)
    {
        var listed = await Alice.GetJsonAsync($"/v1/memories?projectId={_body!["projectId"]!.GetValue<Guid>()}");
        var id = listed["files"]!.AsArray().Single(f => f!["path"]!.GetValue<string>() == path)!["id"]!.GetValue<Guid>();
        Assert.All(_body!["files"]!.AsArray().Where(f => f!["path"]!.GetValue<string>() == path), f => Assert.Equal(id, f!["id"]!.GetValue<Guid>()));
        Assert.All(_body!["files"]!.AsArray().Where(f => f!["path"]!.GetValue<string>() != path), f => Assert.Null(f!["id"]));
    }

    [When("alice deletes the memory file {string} in {string} for every machine")]
    public async Task WhenAliceDeletes(string path, string project)
    {
        var response = await Alice.Http.DeleteAsync($"/v1/memory/{_projects[project]}/files?path={Uri.EscapeDataString(path)}");
        Assert.True(response.IsSuccessStatusCode, $"The delete answered {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
    }

    [When("alice asks how {string} in {string} stands from version {int} synced as another file")]
    public async Task WhenAliceAsksAsAnotherFile(string path, string project, int baseVersion)
    {
        _response = await Alice.Http.PostAsJsonAsync("/v1/memories/relations", new
        {
            projectId = _projects[project], files = new[] { new { path, baseVersion, id = Guid.NewGuid() } },
        });
        _body = await ReadAsync(_response);
        Assert.True(_response.StatusCode == HttpStatusCode.OK, $"Relations answered {(int)_response.StatusCode}: {_body}");
    }

    [Then("the one relation is {string} at version {int}, deleted everywhere")]
    public void ThenTheOneRelationIs(string relation, int version)
    {
        var answer = Assert.Single(_body!["files"]!.AsArray())!;
        Assert.Equal((relation, version, true), (
            answer["relation"]!.GetValue<string>(), answer["currentVersion"]!.GetValue<int>(), answer["deletedEverywhere"]!.GetValue<bool>()));
    }

    [When("bob asks how {string} stands in alice's project {string}")]
    public async Task WhenBobAsks(string path, string project)
    {
        _response = await _scenario.User("bob").Http.PostAsJsonAsync("/v1/memories/relations", new
        {
            projectId = _projects[project], files = new[] { new { path, baseVersion = 1 } },
        });
        _body = await ReadAsync(_response);
    }

    [Then("the relations request is refused with {int} {string}")]
    public void ThenTheRelationsRequestIsRefused(int status, string type)
    {
        Assert.Equal(status, (int)_response!.StatusCode);
        Assert.Equal(Problems + type, _body!["type"]!.GetValue<string>());
    }

    // ---- the project rule ----

    [Given("alice has projects {string}, {string} and {string}, with memory in {string} and {string} and sessions in all three")]
    public async Task GivenProjects(string first, string second, string third, string withMemory, string alsoWithMemory)
    {
        foreach (var project in new[] { first, second, third })
        {
            var key = Guid.NewGuid().ToString();
            await Alice.BackUpTranscriptAsync(key, Encoding.UTF8.GetBytes(Alice.PromptLine(key, $"work on {project}").ToJsonString() + "\n"), project: Folder(project));
            (_sessions.TryGetValue(project, out var keys) ? keys : _sessions[project] = []).Add(key);
        }

        foreach (var project in new[] { withMemory, alsoWithMemory })
            await Alice.PushMemoryAsync(Folder(project), "MEMORY.md", $"about {project}");

        foreach (var listed in (await Alice.GetJsonAsync("/v1/projects")).AsArray())
            _projects[listed!["name"]!.GetValue<string>()] = listed["id"]!.GetValue<Guid>();
        Assert.True(new[] { first, second, third }.All(_projects.ContainsKey), $"Projects are {string.Join(", ", _projects.Keys)}.");
    }

    private async Task<HttpResponseMessage> LookUpAsync(string project, bool withMemory = false) =>
        await Alice.Http.PostAsJsonAsync("/v1/projects/lookup", withMemory ? new { project, withMemory = (bool?)true } : new { project, withMemory = (bool?)null });

    private async Task ThenFindsAsync(string text, string project)
    {
        var response = await LookUpAsync(text);
        var body = await ReadAsync(response);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"Lookup answered {(int)response.StatusCode}: {body}");
        Assert.Equal((_projects[project], project), (body["id"]!.GetValue<Guid>(), body["name"]!.GetValue<string>()));
    }

    [Then("looking up {string} finds the project {string}")]
    public Task ThenLookingUpFinds(string text, string project) => ThenFindsAsync(text, project);

    [Then("looking up the id of {string} finds the project {string}")]
    public Task ThenLookingUpTheIdFinds(string named, string project) => ThenFindsAsync(_projects[named].ToString(), project);

    [Then("looking up {string} is refused with {int} {string} and the candidates {string}")]
    public Task ThenLookingUpIsRefused(string text, int status, string type, string candidates) => RefusedAsync(text, false, status, type, candidates);

    [Then("looking up {string} among projects with memory is refused with {int} {string} and the candidates {string}")]
    public Task ThenLookingUpWithMemoryIsRefused(string text, int status, string type, string candidates) => RefusedAsync(text, true, status, type, candidates);

    private async Task RefusedAsync(string text, bool withMemory, int status, string type, string candidates)
    {
        var response = await LookUpAsync(text, withMemory);
        var body = await ReadAsync(response);
        Assert.True((int)response.StatusCode == status, $"Lookup answered {(int)response.StatusCode}: {body}");
        Assert.Equal(Problems + type, body["type"]!.GetValue<string>());
        AssertCandidates(candidates, body["candidates"]!.AsArray(), ordered: type == "unknown-project");
    }

    // Each candidate is {id, name, origin}; an ambiguous match lists them in no promised order, an unknown one by name.
    private void AssertCandidates(string expected, JsonArray candidates, bool ordered)
    {
        var names = expected.Split(", ").ToList();
        var got = candidates.Select(c => c!["name"]!.GetValue<string>()).ToList();
        Assert.Equal<IEnumerable<string>>(ordered ? names : names.Order(StringComparer.Ordinal), ordered ? got : got.Order(StringComparer.Ordinal));
        Assert.All(candidates, c =>
        {
            Assert.Equal(_projects[c!["name"]!.GetValue<string>()], c["id"]!.GetValue<Guid>());
            Assert.Equal(c["name"]!.GetValue<string>(), c["origin"]!.GetValue<string>()); // a folder outside git is seen as its last segment
        });
    }

    [Then("looking up {string} is refused with {int}")]
    public async Task ThenLookingUpIsRefusedWith(string text, int status) => Assert.Equal(status, (int)(await LookUpAsync(text)).StatusCode);

    [Then("the tool {string} with project {string} refuses with {string} and the candidates {string}")]
    public async Task ThenTheToolRefuses(string tool, string project, string type, string candidates)
    {
        var arguments = new Dictionary<string, object?> { ["project"] = project };
        if (tool == "search")
            arguments["query"] = "work";
        var result = await Client.CallToolAsync(tool, arguments);
        var body = RegistryMcp.Json(result);
        Assert.True(result.IsError == true, $"{tool} answered {body}");
        Assert.Equal(Problems + type, body["type"]!.GetValue<string>());
        AssertCandidates(candidates, body["candidates"]!.AsArray(), ordered: false);
    }

    [Then("the tool {string} with project {string} lists only the sessions of {string}")]
    public async Task ThenTheToolLists(string tool, string project, string owner)
    {
        var result = await Client.CallToolAsync(tool, new Dictionary<string, object?> { ["project"] = project });
        var body = RegistryMcp.Json(result);
        Assert.True(result.IsError != true, $"{tool} answered {body}");
        Assert.Equal(_sessions[owner].Order(), body["sessions"]!.AsArray().Select(s => s!["key"]!.GetValue<string>()).Order());
    }

    [When("alice lists her sessions over HTTP with the project filter {string}")]
    public async Task WhenAliceListsSessions(string project) =>
        _body = await Alice.GetJsonAsync($"/v1/transcripts?project={Uri.EscapeDataString(project)}");

    [Then("the list holds the sessions of {string}")]
    public void ThenTheListHolds(string projects) =>
        Assert.Equal(
            projects.Split(", ").SelectMany(p => _sessions[p]).Order(),
            _body!.AsArray().Select(s => s!["key"]!.GetValue<string>()).Order());

    // ---- a skill or agent lookup's project ----

    [Given("alice has pushed a skill and an agent named {string} in each of {string}")]
    public async Task GivenASkillAndAnAgentInEach(string name, string projects)
    {
        foreach (var project in projects.Split(", "))
        {
            var skill = await Alice.PushSkillAsync(name, baseVersion: 0, project: Folder(project));
            var agent = await Alice.PushAgentAsync(name, baseVersion: 0, project: Folder(project));
            foreach (var (kind, response) in new[] { ("skill", skill), ("agent", agent) })
            {
                var body = await ReadAsync(response);
                Assert.True(response.StatusCode == HttpStatusCode.Created, $"The {kind} push answered {(int)response.StatusCode}: {body}");
                Assert.Equal(_projects[project], body["projectId"]!.GetValue<Guid>());
                _items[(kind, project)] = body[$"{kind}Id"]!.GetValue<Guid>();
            }
        }
    }

    private async Task<(HttpResponseMessage Response, JsonNode Body)> LookUpItemAsync(string kind, string name, string project)
    {
        var response = await Alice.Http.GetAsync($"/v1/{kind}s/lookup?name={Uri.EscapeDataString(name)}&project={Uri.EscapeDataString(project)}");
        return (response, await ReadAsync(response));
    }

    private async Task ThenTheItemIsFoundAsync(string kind, string name, string text, string project)
    {
        var (response, body) = await LookUpItemAsync(kind, name, text);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"The {kind} lookup answered {(int)response.StatusCode}: {body}");
        Assert.Equal((_items[(kind, project)], _projects[project], project), (
            body["id"]!.GetValue<Guid>(), body["projectId"]!.GetValue<Guid>(), body["projectName"]!.GetValue<string>()));
    }

    [Then("looking up the {word} {string} in the project {string} finds the one of {string}")]
    public Task ThenTheLookupFinds(string kind, string name, string text, string project) => ThenTheItemIsFoundAsync(kind, name, text, project);

    [Then("looking up the {word} {string} in the id of {string} finds the one of {string}")]
    public Task ThenTheLookupByIdFinds(string kind, string name, string named, string project) =>
        ThenTheItemIsFoundAsync(kind, name, _projects[named].ToString(), project);

    [Then("looking up the {word} {string} in the project {string} is refused with {int} {string} and the candidates {string}")]
    public async Task ThenTheLookupIsRefusedWithCandidates(string kind, string name, string text, int status, string type, string candidates)
    {
        var (response, body) = await LookUpItemAsync(kind, name, text);
        Assert.True((int)response.StatusCode == status, $"The {kind} lookup answered {(int)response.StatusCode}: {body}");
        Assert.Equal(Problems + type, body["type"]!.GetValue<string>());
        AssertCandidates(candidates, body["candidates"]!.AsArray(), ordered: type == "unknown-project");
    }

    [Then("looking up the {word} {string} in the project {string} is refused with {int} {string}")]
    public async Task ThenTheLookupIsRefused(string kind, string name, string text, int status, string type)
    {
        var (response, body) = await LookUpItemAsync(kind, name, text);
        Assert.True((int)response.StatusCode == status, $"The {kind} lookup answered {(int)response.StatusCode}: {body}");
        Assert.Equal(Problems + type, body["type"]!.GetValue<string>());
    }

    private async Task<(CallToolResult Result, JsonNode Body)> CallForItemAsync(string tool, string name, string project)
    {
        var result = await Client.CallToolAsync(tool, new Dictionary<string, object?> { ["name"] = name, ["project"] = project });
        return (result, RegistryMcp.Json(result));
    }

    [Then("the tool {string} for {string} in the project {string} reads the one of {string}")]
    public async Task ThenTheToolReads(string tool, string name, string text, string project)
    {
        var (result, body) = await CallForItemAsync(tool, name, text);
        Assert.True(result.IsError != true, $"{tool} answered {body}");
        var kind = tool.EndsWith("_skill", StringComparison.Ordinal) ? "skill" : "agent";
        Assert.Equal((_items[(kind, project)], _projects[project]), (body["id"]!.GetValue<Guid>(), body["projectId"]!.GetValue<Guid>()));
    }

    [Then("the tool {string} for {string} in the project {string} refuses with {string} and the candidates {string}")]
    public async Task ThenTheToolRefusesTheProject(string tool, string name, string text, string type, string candidates)
    {
        var (result, body) = await CallForItemAsync(tool, name, text);
        Assert.True(result.IsError == true, $"{tool} answered {body}");
        Assert.Equal(Problems + type, body["type"]!.GetValue<string>());
        AssertCandidates(candidates, body["candidates"]!.AsArray(), ordered: type == "unknown-project");
    }

    // ---- the memory template ----

    [When("alice asks for a new memory note's template at {string}")]
    public async Task WhenAliceAsksForTheTemplate(string path)
    {
        _response = await Alice.Http.GetAsync($"/v1/memories/template?path={Uri.EscapeDataString(path)}");
        _body = await ReadAsync(_response);
        Assert.True(_response.StatusCode == HttpStatusCode.OK, $"Template answered {(int)_response.StatusCode}: {_body}");
    }

    [Then("the memory template is {string} with the text {string}")]
    public void ThenTheTemplateIs(string path, string text) =>
        Assert.Equal((path, text), (_body!["path"]!.GetValue<string>(), _body["text"]!.GetValue<string>()));

    [Then("the tool get_memory_template answers the same for {string}")]
    public async Task ThenTheToolsTemplateIsTheSame(string path)
    {
        var result = await Client.CallToolAsync("get_memory_template", new Dictionary<string, object?> { ["path"] = path });
        Assert.True(result.IsError != true);
        Assert.True(JsonNode.DeepEquals(_body, RegistryMcp.Json(result)), $"HTTP {_body}, MCP {RegistryMcp.Json(result)}");
    }

    [Then("a new memory note's template at {string} is refused over HTTP and MCP")]
    public async Task ThenABadTemplateIsRefused(string path)
    {
        Assert.Equal(HttpStatusCode.BadRequest, (await Alice.Http.GetAsync($"/v1/memories/template?path={Uri.EscapeDataString(path)}")).StatusCode);
        Assert.True((await Client.CallToolAsync("get_memory_template", new Dictionary<string, object?> { ["path"] = path })).IsError == true);
    }

    // ---- cluster coverage ----

    [Given("alice has pushed the personal skill {string} and the personal skill {string}")]
    public async Task GivenPersonalSkills(string first, string second)
    {
        foreach (var name in new[] { first, second })
            Assert.Equal(HttpStatusCode.Created, (await Alice.PushSkillAsync(name, baseVersion: 0)).StatusCode);
    }

    [Given("alice has pushed the skill {string} and the agent {string} in the project {string}")]
    public async Task GivenProjectSkillAndAgent(string skill, string agent, string project)
    {
        await PushProjectSkillAsync(skill, project);
        var response = await Alice.PushAgentAsync(agent, baseVersion: 0, project: Folder(project));
        Assert.True(response.StatusCode == HttpStatusCode.Created, $"Agent push answered {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
    }

    [Given("alice has pushed the skill {string} in the project {string}")]
    public Task GivenProjectSkill(string skill, string project) => PushProjectSkillAsync(skill, project);

    private async Task PushProjectSkillAsync(string skill, string project)
    {
        var response = await Alice.PushSkillAsync(skill, baseVersion: 0, project: Folder(project));
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.Created, $"Skill push answered {(int)response.StatusCode}: {body}");
        _projects[project] = JsonNode.Parse(body)!["projectId"]!.GetValue<Guid>();
    }

    [Given("alice has a cluster {string} holding the skill {string} and the project {string}")]
    public async Task GivenACluster(string cluster, string skill, string project)
    {
        Assert.Equal(HttpStatusCode.Created, (await Alice.Http.PostAsJsonAsync("/v1/clusters", new { name = cluster })).StatusCode);
        var added = await Alice.Http.PostAsJsonAsync($"/v1/clusters/{cluster}/members", new
        {
            items = new[] { new { name = skill, kind = "skill" }, new { name = _projects[project].ToString(), kind = "project" } },
        });
        Assert.True(added.IsSuccessStatusCode, $"Adding answered {(int)added.StatusCode}: {await added.Content.ReadAsStringAsync()}");
    }

    [When("alice asks what the cluster {string} covers")]
    public async Task WhenAliceAsksTheCoverage(string cluster) => _body = await Alice.GetJsonAsync($"/v1/clusters/{cluster}/coverage");

    private static string Describe(JsonNode item) =>
        item["project"] is { } project
            ? $"{item["name"]!.GetValue<string>()} of {project.GetValue<string>()} via {item["via"]!.GetValue<string>()}"
            : $"{item["name"]!.GetValue<string>()} via {item["via"]!.GetValue<string>()}";

    [Then("the coverage lists the skills {string}")]
    public void ThenTheCoverageListsSkills(string skills) =>
        Assert.Equal(skills.Split(", "), _body!["skills"]!.AsArray().Select(s => Describe(s!)));

    [Then("the coverage lists the agents {string}")]
    public void ThenTheCoverageListsAgents(string agents) =>
        Assert.Equal(agents.Split(", "), _body!["agents"]!.AsArray().Select(a => Describe(a!)));

    [Then("the coverage lists the projects {string} and no configuration")]
    public void ThenTheCoverageListsProjects(string projects)
    {
        Assert.Equal(projects.Split(", "), _body!["projects"]!.AsArray().Select(p => p!["name"]!.GetValue<string>()));
        Assert.Equal(_projects[projects], _body!["projects"]![0]!["id"]!.GetValue<Guid>());
        Assert.Null(_body!["configuration"]);
    }

    [Then("every covered item carries its id")]
    public async Task ThenEveryCoveredItemCarriesItsId()
    {
        var skills = (await Alice.GetJsonAsync("/v1/skills?includeProjects=true"))["skills"]!.AsArray()
            .Select(s => (s!["name"]!.GetValue<string>(), s["projectId"]?.GetValue<Guid>(), s["id"]!.GetValue<Guid>())).ToList();
        Assert.All(_body!["skills"]!.AsArray(), s => Assert.Contains((s!["name"]!.GetValue<string>(), s["projectId"]?.GetValue<Guid>(), s["id"]!.GetValue<Guid>()), skills));
        Assert.All(_body!["agents"]!.AsArray(), a => Assert.NotEqual(Guid.Empty, a!["id"]!.GetValue<Guid>()));
        Assert.Equal(_body!["id"]!.GetValue<Guid>(), (await Alice.GetJsonAsync("/v1/clusters/work"))["id"]!.GetValue<Guid>());
    }

    [Then("the tool {string} answers the same coverage for {string}")]
    public async Task ThenTheToolAnswersTheSameCoverage(string tool, string cluster)
    {
        var result = await Client.CallToolAsync(tool, new Dictionary<string, object?> { ["name"] = cluster });
        Assert.True(result.IsError != true, RegistryMcp.Json(result).ToJsonString());
        // A tool leaves absent values out where HTTP writes null; otherwise the two answers are the same.
        Assert.True(JsonNode.DeepEquals(WithoutNulls(_body!), RegistryMcp.Json(result)), $"HTTP {_body}, MCP {RegistryMcp.Json(result)}");
    }

    private static JsonNode WithoutNulls(JsonNode node) => node switch
    {
        JsonObject o => new JsonObject(o.Where(p => p.Value is not null).Select(p => KeyValuePair.Create(p.Key, (JsonNode?)WithoutNulls(p.Value!)))),
        JsonArray a => new JsonArray([.. a.Select(i => i is null ? null : WithoutNulls(i))]),
        _ => node.DeepClone(),
    };

    [Then("the coverage of the cluster {string} is refused with {int} {string}")]
    public async Task ThenTheCoverageIsRefused(string cluster, int status, string type)
    {
        var response = await Alice.Http.GetAsync($"/v1/clusters/{cluster}/coverage");
        var body = await ReadAsync(response);
        Assert.Equal(status, (int)response.StatusCode);
        Assert.Equal(Problems + type, body["type"]!.GetValue<string>());
        var tool = await Client.CallToolAsync("get_cluster_coverage", new Dictionary<string, object?> { ["name"] = cluster });
        Assert.True(tool.IsError == true);
        Assert.Equal(Problems + type, RegistryMcp.Json(tool)["type"]!.GetValue<string>());
    }
}
