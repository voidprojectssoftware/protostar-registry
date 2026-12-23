using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using Protostar.Registry.Acceptance.Support;
using Reqnroll;
using Xunit;

namespace Protostar.Registry.Acceptance.Steps;

/// <summary>Steps for WritingMemory.feature: memory create and edit by project id, refusing a stale base.</summary>
[Binding]
public sealed class WritingMemorySteps
{
    private readonly RegistryScenario _scenario;
    private Guid _projectId;
    private readonly List<(HttpStatusCode Status, JsonObject Body)> _answers = [];

    public WritingMemorySteps(RegistryScenario scenario) => _scenario = scenario;

    [Given("{word} has backed up the memory note {string} reading {string}")]
    public async Task GivenHasBackedUpANote(string login, string path, string text) =>
        _projectId = await _scenario.User(login).PushMemoryAsync(RegistryUser.GitFolder($"/home/{login}/src/demo", RegistryUser.NewCommit()), path, text);

    [When("{word} edits {string} from version {int} to read {string}")]
    public Task WhenEdits(string login, string path, int baseVersion, string text) => SendAsync(login, path, text, baseVersion);

    [When("{word} creates {string} reading {string}")]
    public Task WhenCreates(string login, string path, string text) => SendAsync(login, path, text, null);

    [When("{word} sends two different edits of {string} from version {int} at once")]
    public async Task WhenSendsTwoEditsAtOnce(string login, string path, int baseVersion)
    {
        var user = _scenario.User(login);
        await user.EnsureMachineAsync();
        var answers = await Task.WhenAll(
            user.WriteMemoryAsync(_projectId, path, "from the laptop", baseVersion),
            user.WriteMemoryAsync(_projectId, path, "from the desktop", baseVersion));
        foreach (var answer in answers)
            _answers.Add((answer.StatusCode, (await answer.Content.ReadFromJsonAsync<JsonObject>())!));
    }

    [Given("{word} has edited {string} from version {int} to read {string}")]
    public async Task GivenHasEdited(string login, string path, int baseVersion, string text)
    {
        var answer = await _scenario.User(login).WriteMemoryAsync(_projectId, path, text, baseVersion);
        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
    }

    [When("{word}'s edit of {string} from version {int} to read {string} is held between reading the note and its versions")]
    public Task WhenEditHeldBetweenFileAndVersions(string login, string path, int baseVersion, string text) =>
        HoldAsync(login, path, baseVersion, text, CommandGate.BetweenFileAndVersions);

    [When("{word}'s edit of {string} from version {int} to read {string} is held just before it saves")]
    public Task WhenEditHeldBeforeSave(string login, string path, int baseVersion, string text) =>
        HoldAsync(login, path, baseVersion, text, CommandGate.BeforeMemorySave);

    [When("{word}'s other edit of {string} from version {int} to read {string} is answered meanwhile")]
    public Task WhenOtherEditAnswered(string login, string path, int baseVersion, string text) => SendAsync(login, path, text, baseVersion);

    [When("the held edit goes on")]
    public async Task WhenTheHeldEditGoesOn()
    {
        _scenario.Factory.Commands.Release();
        var answer = await _held!.WaitAsync(TimeSpan.FromSeconds(60));
        _answers.Add((answer.StatusCode, (await answer.Content.ReadFromJsonAsync<JsonObject>())!));
    }

    [Then("the edit is stored as version {int}")]
    [Then("one edit is stored as version {int}")]
    public void ThenOneEditIsStored(int version)
    {
        var stored = Assert.Single(_answers, a => a.Status == HttpStatusCode.OK);
        Assert.Equal(version, stored.Body["version"]!.GetValue<int>());
    }

    [Then("the other is refused as stale with current version {int}")]
    public void ThenTheOtherIsRefusedAsStale(int current) => AssertRefused("https://protostar.dev/problems/stale-memory-version", current);

    [Then("the create is refused because the file exists at version {int}")]
    public void ThenTheCreateIsRefused(int current) => AssertRefused("https://protostar.dev/problems/memory-file-exists", current);

    [Then("downloading her memory serves {string} at version {int} reading {string}, based on version {int}")]
    public async Task ThenDownloadingServes(string path, int version, string text, int baseVersion)
    {
        var files = (await _scenario.User("alice").GetJsonAsync($"/v1/memory/{_projectId}/content?path={Uri.EscapeDataString(path)}"))["files"]!.AsArray();
        var file = Assert.Single(files)!;
        Assert.Equal(version, file["version"]!.GetValue<int>());
        Assert.Equal(text, Encoding.UTF8.GetString(Convert.FromBase64String(file["content"]!.GetValue<string>())));
        var history = file["history"]!.AsArray().Single(h => h!["version"]!.GetValue<int>() == version)!;
        Assert.Equal(baseVersion, history["base"]!.GetValue<int>());
    }

    private void AssertRefused(string type, int current)
    {
        var refused = Assert.Single(_answers, a => a.Status == HttpStatusCode.Conflict);
        Assert.Equal(type, refused.Body["type"]!.GetValue<string>());
        Assert.Equal(current, refused.Body["currentVersion"]!.GetValue<int>());
    }

    private Task<HttpResponseMessage>? _held;

    private async Task HoldAsync(string login, string path, int baseVersion, string text, Func<string, bool> at)
    {
        var user = _scenario.User(login);
        await user.EnsureMachineAsync();
        var held = _scenario.Factory.Commands.HoldNext(at);
        _held = user.WriteMemoryAsync(_projectId, path, text, baseVersion);
        if (await Task.WhenAny(held, _held).WaitAsync(TimeSpan.FromSeconds(30)) != held)
            Assert.Fail($"The edit was answered {(int)(await _held).StatusCode} without reaching the held point.");
    }

    private async Task SendAsync(string login, string path, string text, int? baseVersion)
    {
        var answer = await _scenario.User(login).WriteMemoryAsync(_projectId, path, text, baseVersion);
        _answers.Add((answer.StatusCode, (await answer.Content.ReadFromJsonAsync<JsonObject>())!));
    }
}
