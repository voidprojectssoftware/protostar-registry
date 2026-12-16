using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Protostar.Registry.Acceptance.Support;
using Reqnroll;
using Xunit;

namespace Protostar.Registry.Acceptance.Steps;

/// <summary>Steps for McpWrites.feature: an agent creating, editing and renaming skills, agents and memory over <c>/mcp</c>, read back over HTTP.</summary>
[Binding]
public sealed class McpWriteSteps
{
    private const string Problems = "https://protostar.dev/problems/";

    // A GitHub token's shape, assembled at run time so no string here looks like a real one to a scanner.
    private static readonly string Token = "gh" + "p_" + string.Concat(Enumerable.Repeat("Zx9Kq2Lm4N", 4))[..36];

    private readonly RegistryScenario _scenario;
    private readonly McpSteps _mcp;
    private readonly List<string> _seen = [];
    private CallToolResult? _last;
    private string? _before;
    private Guid _id;

    public McpWriteSteps(RegistryScenario scenario, McpSteps mcp)
    {
        _scenario = scenario;
        _mcp = mcp;
    }

    private McpClient Client => _mcp.Client;

    // ── skills ────────────────────────────────────────────────────────────────────

    [When("the agent creates the skill {string} saying {string}")]
    public Task WhenTheAgentCreatesASkill(string name, string text) =>
        CallAsync("create_skill", new() { ["name"] = name, ["files"] = new[] { new { path = "SKILL.md", text = Manifest(name, text) } } });

    [When("the agent creates the skill {string} with a notes.md whose second line is {string}")]
    public Task WhenTheAgentCreatesALeakySkill(string name, string line) =>
        CallAsync("create_skill", new()
        {
            ["name"] = name,
            ["files"] = new[] { new { path = "SKILL.md", text = Manifest(name, "Fine.") }, new { path = "notes.md", text = $"first line\n{line}\n" } },
        });

    [Then("list_skills lists {string} at version {int}")]
    public async Task ThenListSkillsLists(string name, int version)
    {
        var skill = Assert.Single((await OkAsync("list_skills", []))["skills"]!.AsArray())!;
        Assert.Equal((name, version), (skill["name"]!.GetValue<string>(), skill["version"]!.GetValue<int>()));
    }

    [Then("get_skill {string} reads {string} at version {int}")]
    public async Task ThenGetSkillReads(string name, string text, int version)
    {
        var skill = await OkAsync("get_skill", new() { ["name"] = name });
        Assert.Equal(version, skill["version"]!.GetValue<int>());
        Assert.Equal("SKILL.md", skill["path"]!.GetValue<string>());
        Assert.Contains(text, skill["content"]!.GetValue<string>());
    }

    [When("the agent edits the skill {string} on version {int}, replacing {string} with {string}")]
    public Task WhenTheAgentEditsASkill(string name, int version, string oldText, string newText) =>
        CallAsync("edit_skill", new() { ["name"] = name, ["base_version"] = version, ["edits"] = Edits(oldText, newText) });

    [When("the agent renames the skill {string} to {string}")]
    public Task WhenTheAgentRenamesASkill(string name, string newName) => CallAsync("rename_skill", new() { ["name"] = name, ["new_name"] = newName });

    [Then("{word}'s skill {string} over HTTP holds {string} at version {int}")]
    public async Task ThenTheSkillOverHttpHolds(string login, string name, string text, int version)
    {
        var skill = await _scenario.User(login).GetJsonAsync($"/v1/skills/{Uri.EscapeDataString(name)}/files");
        Assert.Equal(version, skill["version"]!.GetValue<int>());
        var manifest = skill["files"]!.AsArray().Single(f => f!["path"]!.GetValue<string>() == "SKILL.md")!;
        Assert.Contains(text, Encoding.UTF8.GetString(Convert.FromBase64String(manifest["content"]!.GetValue<string>())));
    }

    [Then("get_skill {string} is refused with problem {string}")]
    public async Task ThenGetSkillIsRefused(string name, string problem)
    {
        await CallAsync("get_skill", new() { ["name"] = name });
        ThenTheCallIsRefused(problem);
    }

    [Then("{word} has no skills over HTTP")]
    public async Task ThenNoSkills(string login) =>
        Assert.Empty((await _scenario.User(login).GetJsonAsync("/v1/skills?includeProjects=true"))["skills"]!.AsArray());

    [When("{word} pushes a new version of {string} over HTTP")]
    public async Task WhenAPushOverHttp(string login, string name) =>
        Assert.True((await _scenario.User(login).PushSkillAsync(name)).IsSuccessStatusCode);

    // ── agents ────────────────────────────────────────────────────────────────────

    [When("the agent creates the custom agent {string} saying {string}")]
    public Task WhenTheAgentCreatesAnAgent(string name, string text) =>
        CallAsync("create_agent", new() { ["content"] = $"---\nname: {name}\ndescription: An agent made over MCP.\n---\n{text}\n" });

    [Then("list_agents lists {string} at version {int}")]
    public async Task ThenListAgentsLists(string name, int version)
    {
        var agent = Assert.Single((await OkAsync("list_agents", []))["agents"]!.AsArray())!;
        Assert.Equal((name, version), (agent["name"]!.GetValue<string>(), agent["version"]!.GetValue<int>()));
    }

    [When("the agent edits the custom agent {string} on version {int}, replacing {string} with {string}")]
    public Task WhenTheAgentEditsAnAgent(string name, int version, string oldText, string newText) =>
        CallAsync("edit_agent", new() { ["name"] = name, ["base_version"] = version, ["edits"] = Edits(oldText, newText) });

    [When("the agent renames the custom agent {string} to {string}")]
    public Task WhenTheAgentRenamesAnAgent(string name, string newName) => CallAsync("rename_agent", new() { ["name"] = name, ["new_name"] = newName });

    [Then("get_agent {string} reads {string} at version {int}")]
    public async Task ThenGetAgentReads(string name, string text, int version)
    {
        var agent = await OkAsync("get_agent", new() { ["name"] = name });
        Assert.Equal(version, agent["version"]!.GetValue<int>());
        Assert.Contains(text, agent["content"]!.GetValue<string>());
    }

    [Then("{word}'s agent {string} over HTTP holds {string} at version {int}")]
    public async Task ThenTheAgentOverHttpHolds(string login, string name, string text, int version)
    {
        var agent = await _scenario.User(login).GetJsonAsync($"/v1/agents/{Uri.EscapeDataString(name)}/content");
        Assert.Equal(version, agent["version"]!.GetValue<int>());
        Assert.Contains(text, Encoding.UTF8.GetString(Convert.FromBase64String(agent["content"]!.GetValue<string>())));
    }

    // ── memory ────────────────────────────────────────────────────────────────────

    [Given("{word} has backed up memory {string} in the project {string} holding a GitHub token")]
    public async Task GivenMemoryWithAToken(string login, string path, string project) =>
        _mcp.ProjectId = await _scenario.User(login).PushMemoryAsync(
            RegistryUser.GitFolder($"/home/{login}/src/{project}", RegistryUser.NewCommit()), path, $"# Deploy\n\nUse the token {Token} to push.\nRotate it monthly.\n");

    [Given("{word}'s other machine has written {string} in {string} saying {string}")]
    public async Task GivenAnotherMachineWrote(string login, string path, string project, string text)
    {
        var user = _scenario.User(login);
        var machineId = await user.RegisterAnotherMachineAsync();
        var response = await user.Http.PutAsJsonAsync(
            $"/v1/memory/{_mcp.ProjectId}/files", new { machineId, path, content = Encoding.UTF8.GetBytes(text), baseVersion = 1 });
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
    }

    [When("the agent creates the memory file {string} in {string} saying {string}")]
    public Task WhenTheAgentCreatesMemory(string path, string project, string text) =>
        CallAsync("create_memory", new() { ["project"] = project, ["path"] = path, ["content"] = text });

    [When("the agent creates the memory file {string} in {word}'s project saying {string}")]
    public Task WhenTheAgentCreatesMemoryInAnothersProject(string path, string login, string text) =>
        CallAsync("create_memory", new() { ["project"] = _mcp.ProjectId.ToString(), ["path"] = path, ["content"] = text });

    [When("the agent edits the memory file {string} in {string} on version {int}, replacing {string} with {string}")]
    public Task WhenTheAgentEditsMemory(string path, string project, int version, string oldText, string newText) =>
        CallAsync("edit_memory", new() { ["project"] = project, ["path"] = path, ["base_version"] = version, ["edits"] = Edits(oldText, newText) });

    [Then("list_memory for {string} lists {string} and {string}")]
    public async Task ThenListMemoryLists(string project, string first, string second)
    {
        var listed = Assert.Single((await OkAsync("list_memory", new() { ["project"] = project }))["projects"]!.AsArray())!;
        Assert.Equal([first, second], listed["files"]!.AsArray().Select(f => f!["path"]!.GetValue<string>()));
        // Neither the push nor the MCP create said when its file was written, so each version was written when the registry stored it (registry#227).
        foreach (var version in listed["files"]!.AsArray().SelectMany(f => f!["versions"]!.AsArray()))
            Assert.Equal(version!["createdAt"]!.GetValue<DateTimeOffset>(), version["writtenAt"]!.GetValue<DateTimeOffset>());
    }

    [Then("get_memory for {string} reads {string} version {int} saying {string}")]
    public async Task ThenGetMemoryReadsVersion(string project, string path, int version, string text)
    {
        var file = Assert.Single((await OkAsync("get_memory", new() { ["project"] = project, ["path"] = path, ["version"] = version }))["files"]!.AsArray())!;
        Assert.Equal((version, text), (file["version"]!.GetValue<int>(), file["content"]!.GetValue<string>()));
    }

    [When("the agent notes the id list_memory gives {string} in {string}")]
    public async Task WhenTheAgentNotesTheId(string path, string project)
    {
        var listed = Assert.Single((await OkAsync("list_memory", new() { ["project"] = project }))["projects"]!.AsArray())!;
        _id = listed["files"]!.AsArray().Single(f => f!["path"]!.GetValue<string>() == path)!["id"]!.GetValue<Guid>();
    }

    [Then("get_memory by that id reads {string} at version {int} with that id")]
    public async Task ThenGetMemoryByIdReads(string path, int version)
    {
        var file = Assert.Single((await OkAsync("get_memory", new() { ["id"] = _id.ToString() }))["files"]!.AsArray())!;
        Assert.Equal((_id, path, version), (file["id"]!.GetValue<Guid>(), file["path"]!.GetValue<string>(), file["version"]!.GetValue<int>()));
    }

    [When("the agent edits the memory file by that id on version {int}, replacing {string} with {string}")]
    public Task WhenTheAgentEditsMemoryById(int version, string oldText, string newText) =>
        CallAsync("edit_memory", new() { ["id"] = _id.ToString(), ["base_version"] = version, ["edits"] = Edits(oldText, newText) });

    [Then("the answer carries an id")]
    public void ThenTheAnswerCarriesAnId()
    {
        Assert.True(_last!.IsError is not true, Text(_last));
        _id = RegistryMcp.Json(_last)["id"]!.GetValue<Guid>();
        Assert.NotEqual(Guid.Empty, _id);
    }

    [Then("list_skills gives {string} that id")]
    public async Task ThenListSkillsGivesTheId(string name)
    {
        var skill = (await OkAsync("list_skills", []))["skills"]!.AsArray().Single(s => s!["name"]!.GetValue<string>() == name)!;
        Assert.Equal(_id, skill["id"]!.GetValue<Guid>());
    }

    [Then("get_skill by that id reads {string} at version {int} with that id")]
    public async Task ThenGetSkillByIdReads(string name, int version)
    {
        var skill = await OkAsync("get_skill", new() { ["id"] = _id.ToString() });
        Assert.Equal((_id, name, version), (skill["id"]!.GetValue<Guid>(), skill["name"]!.GetValue<string>(), skill["version"]!.GetValue<int>()));
    }

    [When("the agent edits the skill by that id on version {int}, replacing {string} with {string}")]
    public Task WhenTheAgentEditsASkillById(int version, string oldText, string newText) =>
        CallAsync("edit_skill", new() { ["id"] = _id.ToString(), ["base_version"] = version, ["edits"] = Edits(oldText, newText) });

    [When("the agent renames the skill by that id to {string}")]
    public Task WhenTheAgentRenamesASkillById(string newName) => CallAsync("rename_skill", new() { ["id"] = _id.ToString(), ["new_name"] = newName });

    [When("the agent reads the skill by that id and the name {string} together")]
    public Task WhenTheAgentReadsASkillByIdAndName(string name) => CallAsync("get_skill", new() { ["id"] = _id.ToString(), ["name"] = name });

    [Then("list_agents gives {string} that id")]
    public async Task ThenListAgentsGivesTheId(string name)
    {
        var agent = (await OkAsync("list_agents", []))["agents"]!.AsArray().Single(a => a!["name"]!.GetValue<string>() == name)!;
        Assert.Equal(_id, agent["id"]!.GetValue<Guid>());
    }

    [Then("get_agent by that id reads {string} at version {int} with that id")]
    public async Task ThenGetAgentByIdReads(string name, int version)
    {
        var agent = await OkAsync("get_agent", new() { ["id"] = _id.ToString() });
        Assert.Equal((_id, name, version), (agent["id"]!.GetValue<Guid>(), agent["name"]!.GetValue<string>(), agent["version"]!.GetValue<int>()));
    }

    [When("the agent edits the custom agent by that id on version {int}, replacing {string} with {string}")]
    public Task WhenTheAgentEditsAnAgentById(int version, string oldText, string newText) =>
        CallAsync("edit_agent", new() { ["id"] = _id.ToString(), ["base_version"] = version, ["edits"] = Edits(oldText, newText) });

    [When("the agent renames the custom agent by that id to {string}")]
    public Task WhenTheAgentRenamesAnAgentById(string newName) => CallAsync("rename_agent", new() { ["id"] = _id.ToString(), ["new_name"] = newName });

    [When("the agent reads the custom agent by that id and the name {string} together")]
    public Task WhenTheAgentReadsAnAgentByIdAndName(string name) => CallAsync("get_agent", new() { ["id"] = _id.ToString(), ["name"] = name });

    [Then("the answer carries that id")]
    public void ThenTheAnswerCarriesTheId() => Assert.Equal(_id, RegistryMcp.Json(_last!)["id"]!.GetValue<Guid>());

    [When("the agent reads memory by that id and the project {string} together")]
    public Task WhenTheAgentReadsByIdAndProject(string project) =>
        CallAsync("get_memory", new() { ["id"] = _id.ToString(), ["project"] = project });

    [Then("get_memory for {string} shows {string} and never the token")]    [Then("get_memory for {string} shows {string} and never the token")]
    public async Task ThenGetMemoryShowsTheMarker(string project, string marker)
    {
        var content = Assert.Single((await OkAsync("get_memory", new() { ["project"] = project }))["files"]!.AsArray())!["content"]!.GetValue<string>();
        Assert.Contains(marker, content);
        Assert.DoesNotContain(Token, content);
    }

    [Then("{word}'s memory file {string} over HTTP holds {string} at version {int}")]
    public async Task ThenTheMemoryOverHttpHolds(string login, string path, string text, int version)
    {
        var (stored, current) = await StoredMemoryAsync(login, path);
        Assert.Equal((version, text), (current, stored));
    }

    [Then("{word}'s memory file {string} over HTTP holds the token and {string} at version {int}")]
    public async Task ThenTheMemoryOverHttpHoldsTheToken(string login, string path, string text, int version)
    {
        var (stored, current) = await StoredMemoryAsync(login, path);
        Assert.Equal(version, current);
        Assert.Contains($"Use the token {Token} to push.", stored);
        Assert.Contains(text, stored);
    }

    [Then("no tool result so far held the token")]
    public void ThenNoResultHeldTheToken()
    {
        Assert.NotEmpty(_seen);
        Assert.All(_seen, text => Assert.DoesNotContain(Token, text));
    }

    // ── refusals and other users ──────────────────────────────────────────────────

    [Then("the change is {string} at version {int}")]
    public void ThenTheChangeIs(string change, int version)
    {
        Assert.True(_last!.IsError is not true, Text(_last));
        var answer = RegistryMcp.Json(_last);
        Assert.Equal((change, version), (answer["change"]!.GetValue<string>(), answer["version"]!.GetValue<int>()));
    }

    [Then("the call is refused with problem {string}")]
    public void ThenTheCallIsRefused(string problem) => Assert.Equal(Problems + problem, McpSteps.Problem(_last!) ?? Text(_last!));

    [Then("the call is refused with problem {string} naming {string}")]
    public void ThenTheCallIsRefusedNaming(string problem, string text)
    {
        ThenTheCallIsRefused(problem);
        Assert.Contains(text, RegistryMcp.Json(_last!)["title"]!.GetValue<string>());
    }

    [Given("{word} has pushed the skill {string} and the agent {string}")]
    public async Task GivenASkillAndAnAgent(string login, string skill, string agent)
    {
        var user = _scenario.User(login);
        Assert.True((await user.PushSkillAsync(skill)).IsSuccessStatusCode);
        Assert.True((await user.PushAgentAsync(agent)).IsSuccessStatusCode);
        _before = await StateAsync(login);
    }

    [Then("every write tool called with real arguments is refused as read-only")]
    public async Task ThenEveryWriteIsRefused()
    {
        var project = _mcp.ProjectId.ToString();
        var calls = new Dictionary<string, Dictionary<string, object?>>
        {
            ["create_skill"] = new() { ["name"] = "new-skill", ["files"] = new[] { new { path = "SKILL.md", text = Manifest("new-skill", "x") } } },
            ["edit_skill"] = new() { ["name"] = "deploy-notes", ["base_version"] = 1, ["edits"] = Edits("acceptance", "changed") },
            ["rename_skill"] = new() { ["name"] = "deploy-notes", ["new_name"] = "renamed" },
            ["create_agent"] = new() { ["content"] = "---\nname: new-agent\ndescription: x\n---\nx\n" },
            ["edit_agent"] = new() { ["name"] = "reviewer", ["base_version"] = 1, ["edits"] = Edits("acceptance", "changed") },
            ["rename_agent"] = new() { ["name"] = "reviewer", ["new_name"] = "renamed" },
            ["create_memory"] = new() { ["project"] = project, ["path"] = "new.md", ["content"] = "x" },
            ["edit_memory"] = new() { ["project"] = project, ["path"] = "MEMORY.md", ["base_version"] = 1, ["edits"] = Edits("deploy", "release") },
        };
        foreach (var (tool, arguments) in calls)
        {
            await CallAsync(tool, arguments);
            Assert.Equal((tool, Problems + "read-only-access-token"), (tool, McpSteps.Problem(_last!)));
        }
    }

    [Then("{word}'s skills, agents and memory over HTTP are as they were")]
    public async Task ThenNothingChanged(string login) => Assert.Equal(_before, await StateAsync(login));

    [Then("list_skills, list_agents and list_memory list nothing")]
    public async Task ThenTheListsAreEmpty()
    {
        Assert.Empty((await OkAsync("list_skills", []))["skills"]!.AsArray());
        Assert.Empty((await OkAsync("list_agents", []))["agents"]!.AsArray());
        Assert.Empty((await OkAsync("list_memory", []))["projects"]!.AsArray());
    }

    // ── helpers ───────────────────────────────────────────────────────────────────

    private static string Manifest(string name, string text) => $"---\nname: {name}\ndescription: A skill made over MCP.\n---\n{text}\n";

    private static object[] Edits(string oldText, string newText) => [new Dictionary<string, string> { ["old_text"] = oldText, ["new_text"] = newText }];

    private async Task CallAsync(string tool, Dictionary<string, object?> arguments)
    {
        _last = await Client.CallToolAsync(tool, arguments);
        _seen.Add(Text(_last));
    }

    private async Task<JsonObject> OkAsync(string tool, Dictionary<string, object?> arguments)
    {
        await CallAsync(tool, arguments);
        Assert.True(_last!.IsError is not true, $"{tool} failed: {Text(_last)}");
        return RegistryMcp.Json(_last);
    }

    private static string Text(CallToolResult result) => string.Concat(result.Content.OfType<TextContentBlock>().Select(c => c.Text));

    private async Task<(string Stored, int Version)> StoredMemoryAsync(string login, string path)
    {
        var content = await _scenario.User(login).GetJsonAsync($"/v1/memory/{_mcp.ProjectId}/content?path={Uri.EscapeDataString(path)}");
        var file = Assert.Single(content["files"]!.AsArray())!;
        return (Encoding.UTF8.GetString(Convert.FromBase64String(file["content"]!.GetValue<string>())), file["version"]!.GetValue<int>());
    }

    // What the owner's HTTP API says they have: every skill and agent with its versions, and the project's memory.
    private async Task<string> StateAsync(string login)
    {
        var user = _scenario.User(login);
        return string.Join('\n',
            (await user.GetJsonAsync("/v1/skills?includeProjects=true")).ToJsonString(),
            (await user.GetJsonAsync("/v1/agents?includeProjects=true")).ToJsonString(),
            (await user.GetJsonAsync($"/v1/memory/{_mcp.ProjectId}")).ToJsonString());
    }
}
