using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using Protostar.Registry.Acceptance.Support;
using Reqnroll;
using Xunit;

namespace Protostar.Registry.Acceptance.Steps;

/// <summary>Steps for ConfigurationDiff.feature: comparing two snapshots, or a snapshot and a document sent as it is now.</summary>
[Binding]
public sealed class ConfigurationDiffSteps
{
    private readonly RegistryScenario _scenario;
    private Guid? _desktop;
    private HttpStatusCode _status;
    private JsonObject _answer = new();

    public ConfigurationDiffSteps(RegistryScenario scenario) => _scenario = scenario;

    /// <summary>POSTs a diff of two sides and returns the response.</summary>
    public static Task<HttpResponseMessage> DiffAsync(RegistryUser user, JsonObject left, JsonObject right) =>
        user.Http.PostAsJsonAsync("/v1/snapshots/diff", new JsonObject { ["left"] = left, ["right"] = right });

    /// <summary>A side that is a machine's stored snapshot.</summary>
    public static JsonObject Stored(Guid machineId) => new() { ["machineId"] = machineId };

    /// <summary>A side that is a document sent for a machine as it is now.</summary>
    public static JsonObject Sent(Guid machineId, JsonObject document) => new() { ["machineId"] = machineId, ["document"] = document };

    [Given("{word}'s linux laptop has pushed a snapshot with model {string}")]
    public async Task GivenLaptopPushed(string login, string model)
    {
        var response = await _scenario.User(login).PushSnapshotAsync(MachineSnapshotSteps.Document(model));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    [Given("{word}'s windows desktop has pushed a snapshot with model {string}, a changed hook script and an MCP server at {string}")]
    public async Task GivenDesktopPushed(string login, string model, string command)
    {
        var user = _scenario.User(login);
        _desktop = await user.RegisterAnotherMachineAsync("windows");
        var document = MachineSnapshotSteps.Document(model, new JsonObject
        {
            ["key"] = "mcp/db", ["kind"] = "mcp-server", ["value"] = new JsonObject { ["command"] = command, ["args"] = new JsonArray() },
        });
        foreach (var entry in document["entries"]!.AsArray().OfType<JsonObject>().Where(e => e["key"]!.GetValue<string>() == "file/hooks/format.sh"))
            entry["content"] = Convert.ToBase64String(Encoding.UTF8.GetBytes("#!/bin/sh\nprettier --write --single-quote \"$1\"\n"));
        var response = await user.PushSnapshotAsync(document, _desktop);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    [When("{word} diffs her laptop with her desktop")]
    public async Task WhenDiffsLaptopWithDesktop(string login)
    {
        var user = _scenario.User(login);
        await ReadAsync(DiffAsync(user, Stored(await user.EnsureMachineAsync()), Stored(_desktop!.Value)));
    }

    [When("{word} diffs her laptop with a document for her laptop with model {string}")]
    public async Task WhenDiffsWithDocument(string login, string model)
    {
        var user = _scenario.User(login);
        var laptop = await user.EnsureMachineAsync();
        await ReadAsync(DiffAsync(user, Stored(laptop), Sent(laptop, MachineSnapshotSteps.Document(model))));
    }

    [When("{word} diffs her laptop with a document for her laptop holding an env value {string}")]
    public async Task WhenDiffsWithSecret(string login, string value)
    {
        var user = _scenario.User(login);
        var laptop = await user.EnsureMachineAsync();
        var document = MachineSnapshotSteps.Document("opus", new JsonObject { ["key"] = "settings/env/EDITOR", ["kind"] = "env", ["value"] = value });
        await ReadAsync(DiffAsync(user, Stored(laptop), Sent(laptop, document)));
    }

    [When("{word} diffs her laptop with a document for an unregistered machine that says it runs {string}")]
    public async Task WhenDiffsWithUnregistered(string login, string system)
    {
        var user = _scenario.User(login);
        var document = MachineSnapshotSteps.Document("haiku");
        foreach (var entry in document["entries"]!.AsArray().OfType<JsonObject>().Where(e => e["key"]!.GetValue<string>() == "file/hooks/format.sh"))
            entry["content"] = Convert.ToBase64String(Encoding.UTF8.GetBytes("#!/bin/sh\nprettier --check \"$1\"\n"));
        var side = Sent(Guid.NewGuid(), document);
        side["operatingSystem"] = system;
        await ReadAsync(DiffAsync(user, Stored(await user.EnsureMachineAsync()), side));
    }

    [Then("the diff's right side is {string} running {string}, with no version")]
    public void ThenRightSide(string name, string system)
    {
        Assert.Equal(HttpStatusCode.OK, _status);
        Assert.Equal(name, _answer["right"]!["machineName"]!.GetValue<string>());
        Assert.Equal(system, _answer["right"]!["operatingSystem"]!.GetValue<string>());
        Assert.Null(_answer["right"]!["version"]);
    }

    [Then("the diff marks the laptop's hook script on the left, since the other machine runs Windows")]
    public void ThenScriptMarked()
    {
        var mark = Assert.Single(Entry("file/hooks/format.sh")["machineSpecific"]!.AsArray());
        Assert.Equal("left", mark!["side"]!.GetValue<string>());
        Assert.StartsWith("a shell script, and the other machine runs Windows", mark["reason"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [When("bob diffs alice's laptop with alice's laptop")]
    public async Task WhenBobDiffsAlices()
    {
        var laptop = await _scenario.User("alice").EnsureMachineAsync();
        await ReadAsync(DiffAsync(_scenario.User("bob"), Stored(laptop), Stored(laptop)));
    }

    [Then("the diff counts {int} equal entry")]
    public void ThenEqual(int equal)
    {
        Assert.Equal(HttpStatusCode.OK, _status);
        Assert.Equal(equal, _answer["equal"]!.GetValue<int>());
    }

    [Then("the diff lists {string} as {string} from {string} to {string}")]
    public void ThenChangedFromTo(string key, string change, string from, string to)
    {
        var entry = Entry(key);
        Assert.Equal(change, entry["change"]!.GetValue<string>());
        Assert.Equal(from, entry["left"]!["value"]!.GetValue<string>());
        Assert.Equal(to, entry["right"]!["value"]!.GetValue<string>());
    }

    [Then("the diff lists {string} as {string}, marked machine-specific on the right for {string}")]
    public void ThenMarked(string key, string change, string reason)
    {
        var entry = Entry(key);
        Assert.Equal(change, entry["change"]!.GetValue<string>());
        Assert.Null(entry["left"]);
        var mark = Assert.Single(entry["machineSpecific"]!.AsArray());
        Assert.Equal("right", mark!["side"]!.GetValue<string>());
        Assert.StartsWith(reason, mark["reason"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Then("the diff lists {string} as {string} with a line diff")]
    public void ThenLineDiff(string key, string change)
    {
        var entry = Entry(key);
        Assert.Equal(change, entry["change"]!.GetValue<string>());
        Assert.Contains("+prettier --write --single-quote \"$1\"", entry["textDiff"]!.GetValue<string>());
        Assert.Null(entry["left"]!["content"]);
    }

    [Then("the diff marks {string} nowhere, since both sides have it the same")]
    public void ThenNotListed(string key) =>
        Assert.DoesNotContain(key, _answer["entries"]!.AsArray().Select(e => e!["key"]!.GetValue<string>()));

    [Then("{word}'s laptop still has {int} snapshot version")]
    public async Task ThenVersions(string login, int versions)
    {
        var listed = (await _scenario.User(login).GetJsonAsync("/v1/snapshots"))["snapshots"]!.AsArray();
        Assert.Equal(versions, Assert.Single(listed)!["version"]!.GetValue<int>());
        var next = await _scenario.User(login).Http.GetAsync($"/v1/snapshots/{await _scenario.User(login).EnsureMachineAsync()}/content?version={versions + 1}");
        Assert.Equal(HttpStatusCode.NotFound, next.StatusCode);
    }

    [Then("the diff is refused as a configuration secret")]
    public void ThenSecret()
    {
        Assert.Equal(HttpStatusCode.BadRequest, _status);
        Assert.Equal("https://protostar.dev/problems/configuration-secret", _answer["type"]!.GetValue<string>());
        Assert.DoesNotContain("vim", _answer.ToJsonString());
    }

    [Then("the diff is refused as an unknown snapshot")]
    public void ThenUnknownSnapshot()
    {
        Assert.Equal(HttpStatusCode.NotFound, _status);
        Assert.Equal("https://protostar.dev/problems/unknown-snapshot", _answer["type"]!.GetValue<string>());
    }

    private JsonObject Entry(string key) =>
        _answer["entries"]!.AsArray().OfType<JsonObject>().SingleOrDefault(e => e["key"]!.GetValue<string>() == key)
        ?? throw new Xunit.Sdk.XunitException($"The diff does not list {key}: {_answer.ToJsonString()}");

    private async Task ReadAsync(Task<HttpResponseMessage> request)
    {
        var response = await request;
        _status = response.StatusCode;
        _answer = (await response.Content.ReadFromJsonAsync<JsonObject>())!;
    }
}
