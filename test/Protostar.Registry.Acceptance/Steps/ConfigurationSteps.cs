using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using Npgsql;
using Protostar.Registry.Acceptance.Support;
using Reqnroll;
using Xunit;

namespace Protostar.Registry.Acceptance.Steps;

/// <summary>Steps for NamedConfigurations.feature: create, version, read, compare, rename and delete a named configuration.</summary>
[Binding]
public sealed class ConfigurationSteps
{
    private readonly RegistryScenario _scenario;
    private HttpStatusCode _status;
    private JsonObject _answer = new();
    private string _body = "";

    public ConfigurationSteps(RegistryScenario scenario) => _scenario = scenario;

    private static JsonObject Push(string name, JsonObject? document, int? baseVersion, JsonObject? fromMachine = null)
    {
        var body = new JsonObject { ["name"] = name, ["harness"] = RegistryUser.Harness, ["baseVersion"] = baseVersion };
        if (document is not null)
            body["document"] = document;
        if (fromMachine is not null)
            body["fromMachine"] = fromMachine;
        return body;
    }

    private Task PushAsync(string login, JsonObject body) => SendAsync(_scenario.User(login).Http.PostAsJsonAsync("/v1/configurations", body));

    [When("{word} creates the configuration {string} from her laptop's snapshot")]
    public async Task WhenCreatesFromLaptop(string login, string name) =>
        await PushAsync(login, Push(name, null, 0, new JsonObject { ["machineId"] = await _scenario.User(login).EnsureMachineAsync() }));

    [Given("{word} has created the configuration {string} with model {string}")]
    public async Task GivenHasCreated(string login, string name, string model)
    {
        await PushAsync(login, Push(name, MachineSnapshotSteps.Document(model), 0));
        Assert.Equal(HttpStatusCode.Created, _status);
    }

    [When("{word} pushes {string} with model {string} based on version {int}")]
    public Task WhenPushesBasedOn(string login, string name, string model, int baseVersion) =>
        PushAsync(login, Push(name, MachineSnapshotSteps.Document(model), baseVersion));

    [When("{word} pushes {string} with model {string} and no base version")]
    public Task WhenPushesWithoutBase(string login, string name, string model) =>
        PushAsync(login, Push(name, MachineSnapshotSteps.Document(model), null));

    [When("{word} creates the configuration {string} from a document with an env value {string} and a header {string}")]
    public Task WhenCreatesWithValues(string login, string name, string env, string header) =>
        PushAsync(login, Push(name, MachineSnapshotSteps.Document("opus", Secrets(env, header)), 0));

    [When("{word} creates the configuration {string} from a document with those values held back")]
    public Task WhenCreatesHeldBack(string login, string name) =>
        PushAsync(login, Push(name, MachineSnapshotSteps.Document("opus", Secrets(null, null)), 0));

    private static JsonObject[] Secrets(string? env, string? header) =>
    [
        env is null
            ? new JsonObject { ["key"] = "settings/env/EDITOR", ["kind"] = "env", ["heldBack"] = true }
            : new JsonObject { ["key"] = "settings/env/EDITOR", ["kind"] = "env", ["value"] = env },
        new JsonObject
        {
            ["key"] = "mcp/github", ["kind"] = "mcp-server",
            ["value"] = new JsonObject
            {
                ["command"] = "npx",
                ["headers"] = new JsonObject { ["Authorization"] = header is null ? new JsonObject { ["heldBack"] = true } : header },
            },
        },
    ];

    [When("{word} renames the configuration {string} to {string}")]
    public async Task WhenRenames(string login, string name, string newName)
    {
        var response = await _scenario.User(login).Http.PostAsJsonAsync($"/v1/configurations/{Uri.EscapeDataString(name)}/rename", new { newName });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [When("{word} deletes the configuration {string}")]
    public async Task WhenDeletes(string login, string name)
    {
        var response = await _scenario.User(login).Http.DeleteAsync($"/v1/configurations/{Uri.EscapeDataString(name)}");
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    [When("{word} diffs her laptop with the configuration {string}")]
    public async Task WhenDiffsLaptopWith(string login, string name)
    {
        var user = _scenario.User(login);
        await SendAsync(user.Http.PostAsJsonAsync("/v1/snapshots/diff", new JsonObject
        {
            ["left"] = new JsonObject { ["machineId"] = await user.EnsureMachineAsync() },
            ["right"] = new JsonObject { ["configuration"] = name },
        }));
    }

    [When("{word} diffs the configuration {string} with a document for her laptop with model {string}")]
    public async Task WhenDiffsConfigurationWithDocument(string login, string name, string model)
    {
        var user = _scenario.User(login);
        await SendAsync(user.Http.PostAsJsonAsync("/v1/snapshots/diff", new JsonObject
        {
            ["left"] = new JsonObject { ["configuration"] = name },
            ["right"] = new JsonObject { ["machineId"] = await user.EnsureMachineAsync(), ["document"] = MachineSnapshotSteps.Document(model) },
        }));
    }

    [Then("the configuration push answers {string} at version {int}")]
    public void ThenThePushAnswers(string status, int version)
    {
        Assert.True(_status is HttpStatusCode.Created or HttpStatusCode.OK, _body);
        Assert.Equal(status == "created" ? HttpStatusCode.Created : HttpStatusCode.OK, _status);
        Assert.Equal(status, _answer["status"]!.GetValue<string>());
        Assert.Equal(version, _answer["version"]!.GetValue<int>());
    }

    [Then("the configuration push is refused as stale at version {int}")]
    public void ThenRefusedAsStale(int current)
    {
        Assert.Equal(HttpStatusCode.Conflict, _status);
        Assert.Equal("https://protostar.dev/problems/stale-configuration-version", _answer["type"]!.GetValue<string>());
        Assert.Equal(current, _answer["currentVersion"]!.GetValue<int>());
    }

    [Then("the configuration push is refused as renamed to {string} at version {int}")]
    public void ThenRefusedAsRenamed(string renamedTo, int lastVersion)
    {
        Assert.Equal(HttpStatusCode.Conflict, _status);
        Assert.Equal("https://protostar.dev/problems/configuration-renamed", _answer["type"]!.GetValue<string>());
        Assert.Equal(renamedTo, _answer["renamedTo"]!.GetValue<string>());
        Assert.Equal(lastVersion, _answer["lastVersion"]!.GetValue<int>());
    }

    [Then("the configuration push is refused as deleted at version {int}")]
    public void ThenRefusedAsDeleted(int lastVersion)
    {
        Assert.Equal(HttpStatusCode.Conflict, _status);
        Assert.Equal("https://protostar.dev/problems/configuration-deleted", _answer["type"]!.GetValue<string>());
        Assert.Equal(lastVersion, _answer["lastVersion"]!.GetValue<int>());
    }

    [Then("the configuration push is refused as invalid")]
    public void ThenRefusedAsInvalid()
    {
        Assert.Equal(HttpStatusCode.BadRequest, _status);
        Assert.Equal("https://protostar.dev/problems/invalid-configuration", _answer["type"]!.GetValue<string>());
    }

    [Then("the configuration push is refused as a configuration secret naming {string} and {string}")]
    public void ThenRefusedAsSecret(string first, string second)
    {
        Assert.Equal(HttpStatusCode.BadRequest, _status);
        Assert.Equal("https://protostar.dev/problems/configuration-secret", _answer["type"]!.GetValue<string>());
        Assert.Equal(
            new[] { first, second }.Order(StringComparer.Ordinal),
            _answer["secrets"]!.AsArray().Select(s => s!["key"]!.GetValue<string>()).Order(StringComparer.Ordinal));
    }

    [Then("the configuration refusal does not hold {string} or {string}")]
    public void ThenRefusalDoesNotHold(string a, string b)
    {
        Assert.DoesNotContain(a, _body);
        Assert.DoesNotContain(b, _body);
    }

    [Then("no configuration row holds {string} or {string}")]
    public async Task ThenNoRowHolds(string a, string b)
    {
        await using var connection = new NpgsqlConnection(RegistryInfrastructure.ConnectionString(_scenario.Database));
        await connection.OpenAsync();
        var stored = new StringBuilder();
        foreach (var query in new[]
        {
            "SELECT \"Document\"::text FROM \"ConfigurationVersions\"",
            "SELECT convert_from(\"Content\", 'UTF8') FROM \"ConfigurationVersionFiles\"",
        })
        {
            await using var command = new NpgsqlCommand(query, connection);
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                stored.AppendLine(reader.GetString(0));
        }

        var text = stored.ToString();
        Assert.Contains("EDITOR", text);
        Assert.Contains("Authorization", text);
        Assert.DoesNotContain(a, text);
        Assert.DoesNotContain(b, text);
    }

    [Then("{word}'s configuration {string} at version {int} has model {string} and its hook script")]
    public async Task ThenVersionHasModelAndScript(string login, string name, int version, string model)
    {
        var content = await _scenario.User(login).GetJsonAsync($"/v1/configurations/{Uri.EscapeDataString(name)}/content?version={version}");
        var entries = content["document"]!["entries"]!.AsArray().ToDictionary(e => e!["key"]!.GetValue<string>(), e => e!);
        Assert.Equal(model, entries["settings/model"]["value"]!.GetValue<string>());
        Assert.Equal("#!/bin/sh\nprettier --write \"$1\"\n", Encoding.UTF8.GetString(Convert.FromBase64String(entries["file/hooks/format.sh"]["content"]!.GetValue<string>())));
    }

    [Then("{word}'s configuration {string} says it was copied from version {int} of her laptop")]
    public async Task ThenCopiedFrom(string login, string name, int version)
    {
        var user = _scenario.User(login);
        var source = (await user.GetJsonAsync($"/v1/configurations/{Uri.EscapeDataString(name)}/content"))["source"]!;
        Assert.Equal(await user.EnsureMachineAsync(), source["machineId"]!.GetValue<Guid>());
        Assert.Equal($"{login}-laptop", source["machineName"]!.GetValue<string>());
        Assert.Equal("linux", source["operatingSystem"]!.GetValue<string>());
        Assert.Equal(version, source["version"]!.GetValue<int>());
    }

    [Then("{word}'s configuration {string} has model {string} at version {int}")]
    public async Task ThenHasModelAt(string login, string name, string model, int version)
    {
        var content = await _scenario.User(login).GetJsonAsync($"/v1/configurations/{Uri.EscapeDataString(name)}/content");
        Assert.Equal(version, content["version"]!.GetValue<int>());
        var entries = content["document"]!["entries"]!.AsArray().ToDictionary(e => e!["key"]!.GetValue<string>(), e => e!);
        Assert.Equal(model, entries["settings/model"]["value"]!.GetValue<string>());
    }

    [Then("{word}'s configurations are {string}")]
    public async Task ThenConfigurationsAre(string login, string names) =>
        Assert.Equal(names.Split(", "), (await ListAsync(login))["configurations"]!.AsArray().Select(c => c!["name"]!.GetValue<string>()));

    [Then("{word} has no configurations")]
    public async Task ThenHasNone(string login) => Assert.Empty((await ListAsync(login))["configurations"]!.AsArray());

    [Then("{word}'s removed configurations are {string} renamed to {string} at version {int}")]
    public async Task ThenRemovedRenamed(string login, string name, string renamedTo, int lastVersion)
    {
        var removed = Assert.Single((await ListAsync(login))["removed"]!.AsArray())!;
        Assert.Equal(name, removed["name"]!.GetValue<string>());
        Assert.Equal(renamedTo, removed["renamedTo"]!.GetValue<string>());
        Assert.Equal(lastVersion, removed["lastVersion"]!.GetValue<int>());
    }

    [Then("{word}'s removed configurations are {string} deleted at version {int}, {string} deleted at version {int}")]
    public async Task ThenRemovedDeleted(string login, string first, int firstVersion, string second, int secondVersion)
    {
        var removed = (await ListAsync(login))["removed"]!.AsArray()
            .Select(r => (r!["name"]!.GetValue<string>(), r["lastVersion"]!.GetValue<int>(), r["renamedTo"]?.GetValue<string>()))
            .ToList();
        Assert.Equal([(first, firstVersion, null), (second, secondVersion, null)], removed);
    }

    [Then("the configuration diff lists {string} as {string} from {string} to {string}")]
    public void ThenDiffLists(string key, string change, string from, string to)
    {
        Assert.Equal(HttpStatusCode.OK, _status);
        var entry = _answer["entries"]!.AsArray().Single(e => e!["key"]!.GetValue<string>() == key)!;
        Assert.Equal(change, entry["change"]!.GetValue<string>());
        Assert.Equal(from, entry["left"]!["value"]!.GetValue<string>());
        Assert.Equal(to, entry["right"]!["value"]!.GetValue<string>());
    }

    [Then("the configuration diff lists {string} nowhere")]
    public void ThenDiffListsNowhere(string key)
    {
        Assert.Equal(HttpStatusCode.OK, _status);
        Assert.DoesNotContain(_answer["entries"]!.AsArray(), e => e!["key"]!.GetValue<string>() == key);
    }

    [Then("the configuration diff's right side is the configuration {string} at version {int}")]
    public void ThenDiffRightSide(string name, int version)
    {
        var right = _answer["right"]!;
        Assert.Equal(name, right["configuration"]!.GetValue<string>());
        Assert.Null(right["machineId"]);
        Assert.Equal(version, right["version"]!.GetValue<int>());
    }

    [Then("bob reading alice's configuration {string} is refused as an unknown configuration")]
    public async Task ThenBobReadingIsRefused(string name)
    {
        var response = await _scenario.User("bob").Http.GetAsync($"/v1/configurations/{Uri.EscapeDataString(name)}/content");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("https://protostar.dev/problems/unknown-configuration", (await response.Content.ReadFromJsonAsync<JsonObject>())!["type"]!.GetValue<string>());
    }

    [Then("bob copying alice's laptop snapshot into a configuration is refused as an unknown snapshot")]
    public async Task ThenBobCopyingIsRefused()
    {
        var laptop = await _scenario.User("alice").EnsureMachineAsync();
        await PushAsync("bob", Push("stolen", null, 0, new JsonObject { ["machineId"] = laptop }));
        Assert.Equal(HttpStatusCode.NotFound, _status);
        Assert.Equal("https://protostar.dev/problems/unknown-snapshot", _answer["type"]!.GetValue<string>());
    }

    private Task<JsonNode> ListAsync(string login) => _scenario.User(login).GetJsonAsync("/v1/configurations");

    private async Task SendAsync(Task<HttpResponseMessage> request)
    {
        var response = await request;
        _status = response.StatusCode;
        _body = await response.Content.ReadAsStringAsync();
        _answer = _body.Length > 0 ? JsonNode.Parse(_body)!.AsObject() : new JsonObject();
    }
}
