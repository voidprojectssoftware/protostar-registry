using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using Protostar.Registry.Acceptance.Support;
using Reqnroll;
using Xunit;

namespace Protostar.Registry.Acceptance.Steps;

/// <summary>Steps for MemoryFileIds.feature: a memory file's own id in every answer, and the routes that take it (ADR 0009).</summary>
[Binding]
public sealed class MemoryFileIdSteps
{
    private const string UnknownFile = "https://protostar.dev/problems/unknown-memory-file";

    private readonly RegistryScenario _scenario;
    private readonly string _rootCommit = RegistryUser.NewCommit();
    private Guid _projectId;
    private Guid _id;
    private JsonObject? _pushed;
    private JsonObject? _answer;

    public MemoryFileIdSteps(RegistryScenario scenario) => _scenario = scenario;

    private RegistryUser Alice => _scenario.User("alice");

    [When("alice's laptop backs up {string} reading {string} by id")]
    [Given("alice's laptop has backed up {string} reading {string} by id")]
    public async Task WhenBacksUp(string path, string text)
    {
        var response = await Alice.Http.PostAsJsonAsync("/v1/memory", new
        {
            machineId = await Alice.EnsureMachineAsync(),
            project = RegistryUser.GitFolder("/home/alice/src/demo", _rootCommit),
            files = new[] { new { path, content = Encoding.UTF8.GetBytes(text) } },
        });
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        _pushed = (await response.Content.ReadFromJsonAsync<JsonObject>())!;
        _projectId = _pushed["projectId"]!.GetValue<Guid>();
        _id = _pushed["files"]![0]!["id"]!.GetValue<Guid>();
    }

    [Then("the push answers an id for {string}")]
    public void ThenThePushAnswersAnId(string path)
    {
        var file = Assert.Single(_pushed!["files"]!.AsArray())!;
        Assert.Equal(path, file["path"]!.GetValue<string>());
        Assert.NotEqual(Guid.Empty, file["id"]!.GetValue<Guid>());
    }

    [Then("the listing and the download give {string} that id")]
    public async Task ThenListingAndDownloadGiveTheId(string path)
    {
        var listed = Assert.Single((await Alice.GetJsonAsync($"/v1/memory/{_projectId}"))["files"]!.AsArray())!;
        var plural = Assert.Single((await Alice.GetJsonAsync($"/v1/memories?projectId={_projectId}"))["files"]!.AsArray())!;
        var downloaded = Assert.Single((await Alice.GetJsonAsync($"/v1/memory/{_projectId}/content"))["files"]!.AsArray())!;
        Assert.Equal((path, _id), (listed["path"]!.GetValue<string>(), listed["id"]!.GetValue<Guid>()));
        Assert.Equal((path, _id), (plural["path"]!.GetValue<string>(), plural["id"]!.GetValue<Guid>()));
        Assert.Equal((path, _id), (downloaded["path"]!.GetValue<string>(), downloaded["id"]!.GetValue<Guid>()));
    }

    [Then("reading that id answers {string} at version {int} with no content")]
    public async Task ThenReadingAnswers(string path, int version)
    {
        var file = await Alice.GetJsonAsync($"/v1/memories/{_id}");
        Assert.Equal((_id, _projectId, path), (file["id"]!.GetValue<Guid>(), file["projectId"]!.GetValue<Guid>(), file["path"]!.GetValue<string>()));
        Assert.Equal(version, Assert.Single(file["versions"]!.AsArray())!["version"]!.GetValue<int>());
        Assert.Single(file["copies"]!.AsArray());
        Assert.Null(file["content"]);
    }

    [Then("reading that id with its content reads {string}")]
    public async Task ThenReadingWithContent(string text)
    {
        var file = await Alice.GetJsonAsync($"/v1/memories/{_id}?content=true");
        Assert.Equal(_id, file["content"]!["id"]!.GetValue<Guid>());
        Assert.Equal(text, Encoding.UTF8.GetString(Convert.FromBase64String(file["content"]!["content"]!.GetValue<string>())));
    }

    [When("alice writes {string} to that id on version {int}")]
    public Task WhenWrites(string text, int version) => PutAsync(text, version);

    [When("alice creates that id again reading {string}")]
    public Task WhenCreatesAgain(string text) => PutAsync(text, null);

    [Then("the write answers {string} at version {int} with that id")]
    public void ThenTheWriteAnswers(string change, int version) =>
        Assert.Equal((change, version, _id), (_answer!["change"]!.GetValue<string>(), _answer["version"]!.GetValue<int>(), _answer["id"]!.GetValue<Guid>()));

    [When("alice erases that id with every version")]
    public async Task WhenErases()
    {
        var response = await Alice.Http.DeleteAsync($"/v1/memories/{_id}?allVersions=true");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        _answer = (await response.Content.ReadFromJsonAsync<JsonObject>())!;
    }

    [Then("the delete answers {string} with that id")]
    public void ThenTheDeleteAnswers(string change) =>
        Assert.Equal((change, _id), (_answer!["change"]!.GetValue<string>(), _answer["id"]!.GetValue<Guid>()));

    [Then("reading that id answers it erased, with no content")]
    public async Task ThenReadingAnswersErased()
    {
        var file = await Alice.GetJsonAsync($"/v1/memories/{_id}?content=true");
        Assert.Equal((_id, true), (file["id"]!.GetValue<Guid>(), file["erased"]!.GetValue<bool>()));
        Assert.Empty(file["versions"]!.AsArray());
        Assert.Null(file["content"]);
    }

    [Then("bob reading that id is refused as an unknown memory file")]
    public Task ThenBobReadingIsRefused() => AssertUnknownAsync(_scenario.User("bob").Http.GetAsync($"/v1/memories/{_id}"));

    [Then("bob deleting that id is refused as an unknown memory file")]
    public Task ThenBobDeletingIsRefused() => AssertUnknownAsync(_scenario.User("bob").Http.DeleteAsync($"/v1/memories/{_id}"));

    [Then("alice reading a new id is refused as an unknown memory file")]
    public Task ThenANewIdIsRefused() => AssertUnknownAsync(Alice.Http.GetAsync($"/v1/memories/{Guid.NewGuid()}"));

    [Then("alice listing memories with no project is refused as a bad request")]
    public async Task ThenListingWithNoProjectIsRefused()
    {
        using var response = await Alice.Http.GetAsync("/v1/memories");
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, response.StatusCode);
    }

    private async Task PutAsync(string text, int? baseVersion)
    {
        var response = await Alice.Http.PutAsJsonAsync(
            $"/v1/memories/{_id}", new { machineId = await Alice.EnsureMachineAsync(), content = Encoding.UTF8.GetBytes(text), baseVersion });
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        _answer = (await response.Content.ReadFromJsonAsync<JsonObject>())!;
    }

    private static async Task AssertUnknownAsync(Task<HttpResponseMessage> request)
    {
        var response = await request;
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(UnknownFile, (await response.Content.ReadFromJsonAsync<JsonObject>())!["type"]!.GetValue<string>());
    }
}
