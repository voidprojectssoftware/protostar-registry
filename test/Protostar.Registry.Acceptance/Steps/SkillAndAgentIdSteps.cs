using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Protostar.Registry.Acceptance.Support;
using Reqnroll;
using Xunit;

namespace Protostar.Registry.Acceptance.Steps;

/// <summary>Steps for SkillAndAgentIds.feature: a skill's or custom agent's own id in every answer, and the routes that take it (ADR 0009).</summary>
/// <remarks>Each step names its kind, <c>skill</c> or <c>agent</c>, so one scenario outline covers both: their routes have the same shape.</remarks>
[Binding]
public sealed class SkillAndAgentIdSteps
{
    private const string Problems = "https://protostar.dev/problems/";

    private readonly RegistryScenario _scenario;
    private Guid _id;
    private Guid _repositoryProject;
    private string? _idShapedName;
    private JsonObject? _pushed;
    private JsonObject? _renamed;

    public SkillAndAgentIdSteps(RegistryScenario scenario) => _scenario = scenario;

    private RegistryUser Alice => _scenario.User("alice");

    [When("alice pushes the {word} {string} and notes its id")]
    [Given("alice has pushed the {word} {string} and noted its id")]
    public async Task WhenAlicePushes(string kind, string name) => await PushAndNoteAsync(kind, name, project: null);

    [Given("alice has the {word} {string} in the project of the folder {string} and noted its id")]
    public async Task GivenAProjectItem(string kind, string name, string folder) =>
        await PushAndNoteAsync(kind, name, RegistryUser.PlainFolder(folder));

    [Then("the list and the download give the {word} {string} that id")]
    public async Task ThenTheListAndDownloadGiveTheId(string kind, string name)
    {
        Assert.Equal(_id, _pushed![Kind(kind).PushId]!.GetValue<Guid>());
        var listed = (await Alice.GetJsonAsync($"{Kind(kind).Route}?includeProjects=true"))[Kind(kind).List]!.AsArray()
            .Single(i => i!["name"]!.GetValue<string>() == name)!;
        var downloaded = await Alice.GetJsonAsync($"{Kind(kind).Route}/{name}/{Kind(kind).Download}");
        Assert.Equal(_id, listed["id"]!.GetValue<Guid>());
        Assert.Equal(_id, downloaded["id"]!.GetValue<Guid>());
    }

    [Then("reading that {word} id answers {string} at version {int} without its content")]
    public async Task ThenReadingAnswersWithoutContent(string kind, string name, int version)
    {
        var item = await Alice.GetJsonAsync($"{Kind(kind).Route}/{_id}");
        Assert.Equal((_id, name, version), (item["id"]!.GetValue<Guid>(), item["name"]!.GetValue<string>(), item["version"]!.GetValue<int>()));
        Assert.Null(item["content"]);
    }

    [Then("reading that {word} id with its content answers {string} at version {int} with that id")]
    public async Task ThenReadingWithContent(string kind, string name, int version)
    {
        var content = (await Alice.GetJsonAsync($"{Kind(kind).Route}/{_id}?content=true"))["content"]!;
        Assert.Equal((_id, name, version), (content["id"]!.GetValue<Guid>(), content["name"]!.GetValue<string>(), content["version"]!.GetValue<int>()));
        Assert.Equal(version, (await Alice.GetJsonAsync($"{Kind(kind).Route}/{_id}?version={version}"))["content"]!["version"]!.GetValue<int>());
    }

    [Then("reading that {word} id answers {string}")]
    public async Task ThenReadingAnswers(string kind, string name) =>
        Assert.Equal((_id, name), await IdAndNameAsync(Alice, kind));

    [When("alice renames the {word} {string} to {string} by its name")]
    public async Task WhenAliceRenamesByName(string kind, string name, string newName) =>
        _renamed = await OkAsync(Alice.Http.PostAsJsonAsync($"{Kind(kind).Route}/{name}/rename", new { newName }));

    [When("alice renames that {word} id to {string}")]
    public async Task WhenAliceRenamesById(string kind, string newName) =>
        _renamed = await OkAsync(Alice.Http.PostAsJsonAsync($"{Kind(kind).Route}/{_id}/rename", new { newName }));

    [Then("the rename answers {string} to {string} with that id")]
    public void ThenTheRenameAnswers(string oldName, string name) =>
        Assert.Equal((oldName, name, _id), (_renamed!["oldName"]!.GetValue<string>(), _renamed["name"]!.GetValue<string>(), _renamed["id"]!.GetValue<Guid>()));

    [Given("alice has a repository project for ids")]
    public async Task GivenARepositoryProject()
    {
        var pushed = await OkAsync(Alice.PushSkillAsync("repo-anchor", baseVersion: 0, project: RegistryUser.GitFolder("/home/alice/src/widget", RegistryUser.NewCommit())));
        _repositoryProject = pushed["projectId"]!.GetValue<Guid>();
    }

    [When("alice links the folder {string} to that repository project")]
    public async Task WhenAliceLinks(string folder) =>
        await OkAsync(Alice.Http.PostAsJsonAsync("/v1/projects/link", new
        {
            machineId = await Alice.EnsureMachineAsync(),
            facts = RegistryUser.PlainFolder(folder),
            project = _repositoryProject.ToString(),
        }));

    [When("alice unlinks the folder {string} again")]
    public async Task WhenAliceUnlinks(string folder) =>
        await OkAsync(Alice.Http.PostAsJsonAsync("/v1/projects/unlink", new { machineId = await Alice.EnsureMachineAsync(), facts = RegistryUser.PlainFolder(folder) }));

    [Then("reading that {word} id answers {string} in the repository project")]
    public async Task ThenInTheRepositoryProject(string kind, string name)
    {
        var item = await Alice.GetJsonAsync($"{Kind(kind).Route}/{_id}");
        Assert.Equal((_id, name, (Guid?)_repositoryProject), (item["id"]!.GetValue<Guid>(), item["name"]!.GetValue<string>(), item["projectId"]?.GetValue<Guid>()));
    }

    [Then("reading that {word} id answers {string} outside the repository project")]
    public async Task ThenOutsideTheRepositoryProject(string kind, string name)
    {
        var item = await Alice.GetJsonAsync($"{Kind(kind).Route}/{_id}");
        Assert.Equal((_id, name), (item["id"]!.GetValue<Guid>(), item["name"]!.GetValue<string>()));
        Assert.NotNull(item["projectId"]);
        Assert.NotEqual(_repositoryProject, item["projectId"]!.GetValue<Guid>());
    }

    [Then("the delete preview of that {word} id names {string} and that id")]
    public async Task ThenThePreviewNamesIt(string kind, string name)
    {
        var preview = await Alice.GetJsonAsync($"{Kind(kind).Route}/{_id}/delete-preview");
        Assert.Equal((name, name, _id), (preview["name"]!.GetValue<string>(), preview["confirm"]!.GetValue<string>(), preview["id"]!.GetValue<Guid>()));
    }

    [When("alice deletes that {word} id")]
    public async Task WhenAliceDeletesById(string kind) =>
        Assert.Equal(HttpStatusCode.NoContent, (await Alice.Http.DeleteAsync($"{Kind(kind).Route}/{_id}")).StatusCode);

    [Then("reading that {word} id is refused as unknown")]
    [Then("alice reading that {word} id is refused as unknown")]
    public Task ThenReadingIsRefused(string kind) => AssertUnknownAsync(Alice, kind);

    [Then("bob reading that {word} id is refused as unknown")]
    public Task ThenBobReadingIsRefused(string kind) => AssertUnknownAsync(_scenario.User("bob"), kind);

    [Then("bob renaming that {word} id is refused as not found")]
    public async Task ThenBobRenamingIsRefused(string kind) =>
        Assert.Equal(HttpStatusCode.NotFound, (await _scenario.User("bob").Http.PostAsJsonAsync($"{Kind(kind).Route}/{_id}/rename", new { newName = "taken" })).StatusCode);

    [Then("bob deleting that {word} id is refused as not found")]
    public async Task ThenBobDeletingIsRefused(string kind) =>
        Assert.Equal(HttpStatusCode.NotFound, (await _scenario.User("bob").Http.DeleteAsync($"{Kind(kind).Route}/{_id}")).StatusCode);

    [When("alice pushes a new {word} {string} from no version")]
    public async Task WhenAlicePushesANewOne(string kind, string name) => _pushed = await OkAsync(PushAsync(kind, name, null));

    [Then("the new {word} {string} has an id other than that id")]
    public async Task ThenTheNewOneHasAnotherId(string kind, string name)
    {
        var id = _pushed!["id"]!.GetValue<Guid>();
        Assert.NotEqual(_id, id);
        Assert.Equal((id, name), (await IdAndNameAsync(Alice, kind, id)));
    }

    [Given("alice has pushed a {word} whose name looks like an id")]
    [When("alice pushes a {word} whose name looks like an id again")]
    public async Task GivenAnIdShapedName(string kind)
    {
        _idShapedName = Guid.NewGuid().ToString();
        await OkAsync(PushAsync(kind, _idShapedName, null));
    }

    [When("alice renames that {word} by its name to {string}")]
    public async Task WhenAliceRenamesTheIdShapedName(string kind, string newName) =>
        await OkAsync(Alice.Http.PostAsJsonAsync($"{Kind(kind).Route}/{_idShapedName}/rename", new { newName }));

    [When("alice deletes that {word} by its name")]
    public async Task WhenAliceDeletesTheIdShapedName(string kind) =>
        Assert.Equal(HttpStatusCode.NoContent, (await Alice.Http.DeleteAsync($"{Kind(kind).Route}/{_idShapedName}")).StatusCode);

    [Then("alice has the {word} {string}")]
    public async Task ThenAliceHas(string kind, string name) => Assert.Contains(name, await NamesAsync(kind));

    [Then("alice has only the {word} {string}")]
    public async Task ThenAliceHasOnly(string kind, string name) => Assert.Equal([name], await NamesAsync(kind));

    private async Task PushAndNoteAsync(string kind, string name, JsonObject? project)
    {
        _pushed = await OkAsync(PushAsync(kind, name, project));
        _id = _pushed["id"]!.GetValue<Guid>();
        Assert.NotEqual(Guid.Empty, _id);
    }

    private Task<HttpResponseMessage> PushAsync(string kind, string name, JsonObject? project) => kind switch
    {
        "skill" => Alice.PushSkillAsync(name, baseVersion: 0, project: project),
        _ => Alice.PushAgentAsync(name, baseVersion: 0, project: project),
    };

    private async Task<List<string>> NamesAsync(string kind) =>
        [.. (await Alice.GetJsonAsync(Kind(kind).Route))[Kind(kind).List]!.AsArray().Select(i => i!["name"]!.GetValue<string>())];

    private async Task<(Guid, string)> IdAndNameAsync(RegistryUser user, string kind, Guid? id = null)
    {
        var item = await user.GetJsonAsync($"{Kind(kind).Route}/{id ?? _id}");
        return (item["id"]!.GetValue<Guid>(), item["name"]!.GetValue<string>());
    }

    private async Task AssertUnknownAsync(RegistryUser user, string kind)
    {
        var response = await user.Http.GetAsync($"{Kind(kind).Route}/{_id}");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        var problem = (await response.Content.ReadFromJsonAsync<JsonObject>())!;
        Assert.Equal(Problems + Kind(kind).Unknown, problem["type"]!.GetValue<string>());
    }

    private static async Task<JsonObject> OkAsync(Task<HttpResponseMessage> request)
    {
        var response = await request;
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode}: {body}");
        return JsonNode.Parse(body)!.AsObject();
    }

    private static (string Route, string List, string Download, string PushId, string Unknown) Kind(string kind) => kind switch
    {
        "skill" => ("/v1/skills", "skills", "files", "skillId", "unknown-skill"),
        "agent" => ("/v1/agents", "agents", "content", "agentId", "unknown-agent"),
        _ => throw new ArgumentException($"No kind '{kind}'.", nameof(kind)),
    };
}
