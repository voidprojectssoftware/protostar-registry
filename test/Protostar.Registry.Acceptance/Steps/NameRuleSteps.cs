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

/// <summary>Steps for NamesRenamesAndTemplates.feature (registry#181): rename name lines, the one name rule, and create templates.</summary>
[Binding]
public sealed class NameRuleSteps
{
    private const string Problems = "https://protostar.dev/problems/";

    private readonly RegistryScenario _scenario;
    private readonly McpSteps _mcp;
    private readonly Dictionary<string, JsonObject> _folders = [];
    private readonly Dictionary<string, Guid> _projects = [];
    private HttpResponseMessage? _response;
    private JsonObject? _body;
    private JsonNode? _httpCandidates;
    private CallToolResult? _tool;

    public NameRuleSteps(RegistryScenario scenario, McpSteps mcp)
    {
        _scenario = scenario;
        _mcp = mcp;
    }

    private RegistryUser Alice => _scenario.User("alice");

    private McpClient Client => _mcp.Client;

    private static string Plural(string kind) => kind switch
    {
        "skill" => "skills",
        "agent" => "agents",
        _ => throw new ArgumentException($"Unknown kind '{kind}'.", nameof(kind)),
    };

    // The scope flag that means the global skill or the personal agent.
    private static string Unscoped(string kind) => kind == "skill" ? "global" : "personal";

    [Given("alice has pushed a {word} named {string}")]
    public Task GivenAnItem(string kind, string name) => PushAsync(kind, name, null);

    [Given("alice has pushed a {word} named {string} in the project {string}")]
    public Task GivenAProjectItem(string kind, string name, string project) => PushAsync(kind, name, project);

    private async Task PushAsync(string kind, string name, string? project)
    {
        JsonObject? folder = null;
        if (project is not null && !_folders.TryGetValue(project, out folder))
            _folders[project] = folder = RegistryUser.GitFolder($"/home/alice/src/{project}", RegistryUser.NewCommit());
        var response = kind == "skill"
            ? await Alice.PushSkillAsync(name, baseVersion: 0, project: folder)
            : await Alice.PushAgentAsync(name, baseVersion: 0, project: folder);
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.Created, $"Push answered {(int)response.StatusCode}: {body}");
        if (project is not null)
            _projects[project] = JsonNode.Parse(body)!["projectId"]!.GetValue<Guid>();
    }

    [When("alice renames the {word} {string} to {string} over HTTP, asking to rewrite the name")]
    public Task WhenAliceRenamesRewriting(string kind, string name, string newName) =>
        RenameAsync(kind, name, new { newName, rewriteName = true });

    [When("alice renames the {word} {string} to {string} over HTTP")]
    [Given("alice has renamed the {word} {string} to {string} over HTTP")]
    public Task WhenAliceRenames(string kind, string name, string newName) => RenameAsync(kind, name, new { newName });

    private async Task RenameAsync(string kind, string name, object body)
    {
        _response = await Alice.Http.PostAsJsonAsync($"/v1/{Plural(kind)}/{Uri.EscapeDataString(name)}/rename", body);
        var text = await _response.Content.ReadAsStringAsync();
        Assert.True(_response.StatusCode == HttpStatusCode.OK, $"Rename answered {(int)_response.StatusCode}: {text}");
        _body = JsonNode.Parse(text)!.AsObject();
    }

    [Then("the rename answers version {int} with the name rewritten")]
    public void ThenTheRenameAnswersRewritten(int version) =>
        Assert.Equal((version, true), (_body!["version"]!.GetValue<int>(), _body["nameRewritten"]!.GetValue<bool>()));

    [Then("the rename answers exactly {string}")]
    public void ThenTheRenameAnswersExactly(string fields) =>
        Assert.Equal(fields.Split(", "), _body!.Select(p => p.Key).ToArray());

    [Then("alice's {word} {string} at version {int} says {string}")]
    public async Task ThenTheVersionSays(string kind, string name, int version, string text) =>
        Assert.Contains(text, await StoredTextAsync(kind, name, version));

    [Then("alice's {word} {string} has no version {int}")]
    public async Task ThenThereIsNoVersion(string kind, string name, int version)
    {
        var path = kind == "skill" ? "files" : "content";
        var response = await Alice.Http.GetAsync($"/v1/{Plural(kind)}/{Uri.EscapeDataString(name)}/{path}?version={version}");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    // The stored text of a version: a skill's SKILL.md, or an agent's file.
    private async Task<string> StoredTextAsync(string kind, string name, int version)
    {
        if (kind == "skill")
        {
            var skill = await Alice.GetJsonAsync($"/v1/skills/{Uri.EscapeDataString(name)}/files?version={version}");
            var manifest = skill["files"]!.AsArray().Single(f => f!["path"]!.GetValue<string>() == "SKILL.md")!;
            return Encoding.UTF8.GetString(Convert.FromBase64String(manifest["content"]!.GetValue<string>()));
        }

        var agent = await Alice.GetJsonAsync($"/v1/agents/{Uri.EscapeDataString(name)}/content?version={version}");
        return Encoding.UTF8.GetString(Convert.FromBase64String(agent["content"]!.GetValue<string>()));
    }

    [When("the agent renames the {word} {string} to {string} through the tool")]
    public async Task WhenTheAgentRenames(string kind, string name, string newName) =>
        _tool = await Client.CallToolAsync($"rename_{kind}", new Dictionary<string, object?> { ["name"] = name, ["new_name"] = newName });

    [Then("the rename tool answers {string} at version {int}")]
    public void ThenTheRenameToolAnswers(string change, int version)
    {
        var answer = RegistryMcp.Json(_tool!);
        Assert.True(_tool!.IsError != true, answer.ToJsonString());
        Assert.Equal((change, version), (answer["change"]!.GetValue<string>(), answer["version"]!.GetValue<int>()));
    }

    [When("alice looks up the {word} {string} over HTTP in the unscoped scope and the project {string}")]
    public Task WhenAliceLooksUpInBoth(string kind, string name, string project) =>
        LookupAsync(kind, $"name={Uri.EscapeDataString(name)}&{Unscoped(kind)}=true&project={_projects[project]}");

    [When("alice looks up the {word} {string} over HTTP in the unscoped scope")]
    public Task WhenAliceLooksUpUnscoped(string kind, string name) =>
        LookupAsync(kind, $"name={Uri.EscapeDataString(name)}&{Unscoped(kind)}=true");

    private async Task LookupAsync(string kind, string query)
    {
        _response = await Alice.Http.GetAsync($"/v1/{Plural(kind)}/lookup?{query}");
        _body = JsonNode.Parse(await _response.Content.ReadAsStringAsync())!.AsObject();
    }

    [Then("the lookup is refused with {int} {string} and both {word}s as candidates, each with its id")]
    public async Task ThenTheLookupIsAmbiguous(int status, string problem, string kind)
    {
        AssertRefusal(status, problem);
        var listed = await ListedAsync(kind);
        var candidates = _body!["candidates"]!.AsArray();
        Assert.Equal(2, candidates.Count);
        foreach (var candidate in candidates)
        {
            var id = candidate!["id"]!.GetValue<Guid>();
            Assert.Contains(id, listed);
            Assert.Equal(["id", "name", "projectId", "project", "version"], candidate.AsObject().Select(p => p.Key).ToArray());
        }

        Assert.Equal([null, _projects["widget"]], candidates.Select(c => c!["projectId"]?.GetValue<Guid>()).OrderBy(p => p.HasValue).ToArray());
        _httpCandidates = _body["candidates"]!.DeepClone();
    }

    [Then("the lookup finds the {word} of the project {string}")]
    public void ThenTheLookupFinds(string kind, string project)
    {
        Assert.Equal(HttpStatusCode.OK, _response!.StatusCode);
        Assert.Equal(_projects[project], _body!["projectId"]!.GetValue<Guid>());
        Assert.NotEqual(Guid.Empty, _body["id"]!.GetValue<Guid>());
    }

    [Then("the lookup is refused with {int} {string} and the {word} of the project {string} as the candidate")]
    public void ThenTheLookupIsNotFound(int status, string problem, string kind, string project)
    {
        AssertRefusal(status, problem);
        var candidate = Assert.Single(_body!["candidates"]!.AsArray())!;
        Assert.Equal(_projects[project], candidate["projectId"]!.GetValue<Guid>());
        _httpCandidates = _body["candidates"]!.DeepClone();
    }

    private void AssertRefusal(int status, string problem)
    {
        Assert.True((int)_response!.StatusCode == status, $"Expected {status}, got {(int)_response.StatusCode}: {_body}");
        Assert.Equal(Problems + problem, _body!["type"]!.GetValue<string>());
    }

    private async Task<IReadOnlyList<Guid>> ListedAsync(string kind)
    {
        var list = await Alice.GetJsonAsync($"/v1/{Plural(kind)}?includeProjects=true");
        return [.. list[Plural(kind)]!.AsArray().Select(i => i!["id"]!.GetValue<Guid>())];
    }

    [When("the agent reads the {word} {string} by name alone")]
    public async Task WhenTheAgentReadsByName(string kind, string name) =>
        _tool = await Client.CallToolAsync($"get_{kind}", new Dictionary<string, object?> { ["name"] = name });

    [When("the agent reads the unscoped {word} {string}")]
    public async Task WhenTheAgentReadsUnscoped(string kind, string name) =>
        _tool = await Client.CallToolAsync($"get_{kind}", new Dictionary<string, object?> { ["name"] = name, [Unscoped(kind)] = true });

    [Then("the tool refuses with {string} and the same candidates as HTTP")]
    public void ThenTheToolRefusesWithTheSameCandidates(string problem)
    {
        Assert.True(_tool!.IsError);
        var refusal = RegistryMcp.Json(_tool);
        Assert.Equal(Problems + problem, refusal["type"]!.GetValue<string>());
        Assert.Equal(_httpCandidates!.ToJsonString(), refusal["candidates"]!.ToJsonString());
    }

    [When("alice asks for the {word} template for {string}")]
    public async Task WhenAliceAsksForTheTemplate(string kind, string name)
    {
        _response = await Alice.Http.GetAsync($"/v1/{Plural(kind)}/template?name={Uri.EscapeDataString(name)}");
        var text = await _response.Content.ReadAsStringAsync();
        Assert.True(_response.StatusCode == HttpStatusCode.OK, $"Template answered {(int)_response.StatusCode}: {text}");
        _body = JsonNode.Parse(text)!.AsObject();
    }

    [Then("the {word} template is {string}")]
    public void ThenTheTemplateIs(string kind, string expected) =>
        Assert.Equal(Unescaped(expected), TemplateText(kind, _body!));

    // The feature writes line breaks as \n.
    private static string Unescaped(string text) => text.Replace("\\n", "\n");

    private static string TemplateText(string kind, JsonObject template) => kind == "skill"
        ? Assert.Single(template["files"]!.AsArray()) is { } file && file["path"]!.GetValue<string>() == "SKILL.md"
            ? file["text"]!.GetValue<string>()
            : throw new InvalidOperationException("A skill template is SKILL.md alone.")
        : template["content"]!.GetValue<string>();

    [Then("the tool's {word} template for {string} is the same")]
    public async Task ThenTheToolsTemplateIsTheSame(string kind, string name)
    {
        var result = await Client.CallToolAsync($"get_{kind}_template", new Dictionary<string, object?> { ["name"] = name });
        Assert.True(result.IsError != true);
        var answer = RegistryMcp.Json(result);
        Assert.Equal((_body!["name"]!.GetValue<string>(), TemplateText(kind, _body)), (answer["name"]!.GetValue<string>(), TemplateText(kind, answer)));
    }

    [Then("a {word} template for {string} is refused over HTTP and MCP")]
    public async Task ThenTheTemplateIsRefused(string kind, string name)
    {
        var response = await Alice.Http.GetAsync($"/v1/{Plural(kind)}/template?name={Uri.EscapeDataString(name)}");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var result = await Client.CallToolAsync($"get_{kind}_template", new Dictionary<string, object?> { ["name"] = name });
        Assert.True(result.IsError);
        Assert.Equal(Problems + "invalid-argument", RegistryMcp.Json(result)["type"]!.GetValue<string>());
    }
}
