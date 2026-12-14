using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Protostar.Registry.Acceptance.Support;
using Reqnroll;
using Xunit;

namespace Protostar.Registry.Acceptance.Steps;

/// <summary>Steps for SyncState.feature: copies described to <c>POST /v1/sync-state</c> and the registry's answers.</summary>
/// <remarks>
/// Content is named by a label and hashed here as a client would, without asking the registry: an agent over its file's
/// bytes, a one-file skill over <c>SKILL.md\n&lt;UPPERCASE hex sha256&gt;\n</c>.
/// </remarks>
[Binding]
public sealed class SyncStateSteps
{
    private readonly RegistryScenario _scenario;
    private readonly Dictionary<string, Guid> _firstProject = new(StringComparer.Ordinal);
    private HttpResponseMessage? _response;
    private JsonObject? _body;

    public SyncStateSteps(RegistryScenario scenario) => _scenario = scenario;

    private JsonNode Answer => Assert.Single(Answers);

    private JsonArray Answers
    {
        get
        {
            Assert.True(_response!.StatusCode == HttpStatusCode.OK, $"Expected 200, got {(int)_response.StatusCode}: {_body}");
            return _body!["items"]!.AsArray();
        }
    }

    /// <summary>The file a label stands for.</summary>
    public static string Content(string name, string label) => $"---\nname: {name}\ndescription: d\n---\n{label}\n";

    /// <summary>The registry's content hash of <paramref name="content"/> as a <paramref name="kind"/>.</summary>
    public static string Hash(string kind, string content)
    {
        var bytes = Encoding.UTF8.GetBytes(content);
        if (kind == "agent")
            return Convert.ToHexString(SHA256.HashData(bytes));
        var listing = $"SKILL.md\n{Convert.ToHexString(SHA256.HashData(bytes))}\n";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(listing)));
    }

    [Given("{word} has pushed the {word} {string} with content {string} based on version {int}")]
    public async Task GivenPushed(string login, string kind, string name, string label, int baseVersion) =>
        await AssertPushedAsync(await PushAsync(_scenario.User(login), kind, name, label, baseVersion, project: null));

    [Given("{word} has pushed the {word} {string} with content {string} in the project of the folder {string}")]
    public async Task GivenPushedInProject(string login, string kind, string name, string label, string folder)
    {
        var body = await AssertPushedAsync(await PushAsync(_scenario.User(login), kind, name, label, 0, RegistryUser.PlainFolder(folder)));
        _firstProject.TryAdd(login, body["projectId"]!.GetValue<Guid>());
    }

    [When("alice asks the sync state of the {word} {string} synced at version {int} with content {string}")]
    public Task WhenAsks(string kind, string name, int baseVersion, string label) =>
        AskAsync("alice", Copy(kind, name, null, baseVersion, Content(name, label)));

    [When("alice asks the sync state of the agent {string} synced at version {int} with content {string} named {string}")]
    public Task WhenAsksNamed(string name, int baseVersion, string label, string writtenAs) =>
        AskAsync("alice", Copy("agent", name, null, baseVersion, Content(writtenAs, label)));

    [When("alice asks the sync state of the {word} {string} in the folder's first project synced at version {int} with content {string}")]
    public Task WhenAsksInProject(string kind, string name, int baseVersion, string label) =>
        AskAsync("alice", Copy(kind, name, _firstProject["alice"], baseVersion, Content(name, label)));

    [When("alice asks the sync state of the skill {string} in the folder's first project synced at version {int} with content {string} from a folder in the project of the skill {string}")]
    public async Task WhenAsksLeftBehind(string name, int baseVersion, string label, string folderSkill)
    {
        var copy = Copy("skill", name, _firstProject["alice"], baseVersion, Content(name, label));
        copy["folderProjectId"] = await ProjectOfSkillAsync("alice", folderSkill);
        await AskAsync("alice", copy);
    }

    [When("alice asks the sync state of bob's skill {string} in his project synced at version {int} with content {string}")]
    public Task WhenAsksForBobs(string name, int baseVersion, string label) =>
        AskAsync("alice", Copy("skill", name, _firstProject["bob"], baseVersion, Content(name, label)));

    [When("alice asks the sync state of these copies")]
    public Task WhenAsksMany(DataTable copies) =>
        AskAsync("alice", copies.Rows.Select(r => Copy(r["kind"], r["name"], null, int.Parse(r["base"]), Content(r["name"], r["content"]))).ToArray());

    [When("alice asks the sync state of a copy with no content hash")]
    public Task WhenAsksMalformed() => AskAsync("alice", new JsonObject { ["kind"] = "skill", ["name"] = "tidy", ["baseVersion"] = 1 });

    [Then("the answer's state is {string}")]
    public void ThenState(string state) => Assert.Equal(state, Answer["state"]!.GetValue<string>());

    [Then("the answer's current version is {int}")]
    public void ThenCurrentVersion(int version) => Assert.Equal(version, Answer["current"]!["version"]!.GetValue<int>());

    [Then("the answer's last version is {int}")]
    public void ThenLastVersion(int version) => Assert.Equal(version, Answer["lastVersion"]!.GetValue<int>());

    [Then("the answer's renamed-to is {string}")]
    public void ThenRenamedTo(string name) => Assert.Equal(name, Answer["renamedTo"]?.GetValue<string>() ?? "");

    [Then("the answer's copy-of version is {int}")]
    public void ThenCopyOf(int version) => Assert.Equal(version, Answer["copyOfVersion"]!.GetValue<int>());

    [Then("the answer says the copy is not edited")]
    public void ThenNotEdited() => Assert.False(Answer["edited"]!.GetValue<bool>());

    [Then("the answer names no current item")]
    public void ThenNoCurrent() => Assert.Null(Answer["current"]);

    [Then("the answer's moved-to project is the project of the skill {string}")]
    public async Task ThenMovedTo(string skill)
    {
        var project = await ProjectOfSkillAsync("alice", skill);
        Assert.Equal(project, Answer["movedTo"]!["id"]!.GetValue<Guid>());
        Assert.Equal(project, Answer["current"]!["projectId"]!.GetValue<Guid>());
    }

    [Then("the answer's left-behind fate is {string}")]
    public void ThenLeftBehind(string fate) => Assert.Equal(fate, Answer["leftBehind"]!.GetValue<string>());

    [Then("the answers are, in order")]
    public void ThenAnswersInOrder(DataTable expected)
    {
        var answers = Answers;
        Assert.Equal(expected.RowCount, answers.Count);
        for (var i = 0; i < answers.Count; i++)
        {
            Assert.Equal(expected.Rows[i]["kind"], answers[i]!["kind"]!.GetValue<string>());
            Assert.Equal(expected.Rows[i]["name"], answers[i]!["name"]!.GetValue<string>());
            Assert.Equal(expected.Rows[i]["state"], answers[i]!["state"]!.GetValue<string>());
        }
    }

    [Then("the sync state request is refused with {int}")]
    public void ThenRefused(int status) => Assert.Equal(status, (int)_response!.StatusCode);

    private static JsonObject Copy(string kind, string name, Guid? projectId, int baseVersion, string content) => new()
    {
        ["kind"] = kind,
        ["name"] = name,
        ["projectId"] = projectId?.ToString(),
        ["baseVersion"] = baseVersion,
        ["contentHash"] = Hash(kind, content).ToLowerInvariant(),
    };

    private async Task AskAsync(string login, params JsonObject[] copies)
    {
        _response = await _scenario.User(login).Http.PostAsJsonAsync("/v1/sync-state", new JsonObject { ["items"] = new JsonArray(copies) });
        _body = await _response.Content.ReadFromJsonAsync<JsonObject>();
    }

    private async Task<Guid> ProjectOfSkillAsync(string login, string skill) =>
        (await _scenario.User(login).GetJsonAsync("/v1/skills?includeProjects=true"))["skills"]!.AsArray()
            .Single(s => s!["name"]!.GetValue<string>() == skill)!["projectId"]!.GetValue<Guid>();

    private static async Task<HttpResponseMessage> PushAsync(RegistryUser user, string kind, string name, string label, int baseVersion, JsonObject? project)
    {
        if (kind == "agent")
            return await user.PushAgentAsync(name, baseVersion, project, markdown: Content(name, label));

        var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(Encoding.UTF8.GetBytes(Content(name, label)));
        file.Headers.ContentType = new MediaTypeHeaderValue("text/markdown");
        form.Add(file, "files", "SKILL.md");
        form.Add(new StringContent(baseVersion.ToString()), "baseVersion");
        if (project is not null)
            form.Add(new StringContent(new JsonObject { ["machineId"] = await user.EnsureMachineAsync(), ["facts"] = project.DeepClone() }.ToJsonString()), "project");
        return await user.Http.PostAsync("/v1/skills", form);
    }

    private static async Task<JsonObject> AssertPushedAsync(HttpResponseMessage push)
    {
        var body = await push.Content.ReadFromJsonAsync<JsonObject>();
        Assert.True(push.StatusCode == HttpStatusCode.Created, $"Expected 201, got {(int)push.StatusCode}: {body}");
        return body!;
    }
}
