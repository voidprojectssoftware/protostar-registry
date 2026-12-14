using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using Npgsql;
using Protostar.Registry.Acceptance.Support;
using Reqnroll;
using Xunit;

namespace Protostar.Registry.Acceptance.Steps;

/// <summary>Steps for MachineSnapshots.feature: push, read, list and delete a machine's snapshot, and the values never stored.</summary>
[Binding]
public sealed class MachineSnapshotSteps
{
    private static readonly string GitHubToken = "gh" + "p_" + "abcdefghijklmnopqrstuvwxyz0123456789";

    private readonly RegistryScenario _scenario;
    private HttpStatusCode _status;
    private JsonObject _answer = new();
    private string _body = "";

    public MachineSnapshotSteps(RegistryScenario scenario) => _scenario = scenario;

    /// <summary>A snapshot document with a model setting and one hook script, as the CLI would build it.</summary>
    public static JsonObject Document(string model, params JsonObject[] more) => new()
    {
        ["format"] = 1,
        ["harness"] = RegistryUser.Harness,
        ["entries"] = new JsonArray(
        [
            new JsonObject { ["key"] = "settings/model", ["kind"] = "setting", ["value"] = model },
            new JsonObject
            {
                ["key"] = "hooks/PostToolUse/Edit|Write", ["kind"] = "hook",
                ["value"] = new JsonArray(new JsonObject { ["type"] = "command", ["command"] = "~/.claude/hooks/format.sh" }),
            },
            File("file/hooks/format.sh", "#!/bin/sh\nprettier --write \"$1\"\n"),
            .. more,
        ]),
    };

    private static JsonObject File(string key, string text) =>
        new() { ["key"] = key, ["kind"] = "file", ["content"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(text)), ["executable"] = true };

    private static JsonObject HeldBack() => new() { ["heldBack"] = true };

    [Given("{word} pushes her laptop's snapshot with model {string}")]
    [When("{word} pushes her laptop's snapshot with model {string}")]
    public Task WhenPushes(string login, string model) => SendAsync(_scenario.User(login).PushSnapshotAsync(Document(model)));

    [When("{word} pushes her laptop's snapshot with an env value {string}, an MCP env value {string} and a header {string}")]
    public Task WhenPushesValues(string login, string env, string mcpEnv, string header) =>
        SendAsync(_scenario.User(login).PushSnapshotAsync(Document("opus", Secrets(env, mcpEnv, header))));

    [When("{word} pushes her laptop's snapshot with those values held back")]
    public Task WhenPushesHeldBack(string login) => SendAsync(_scenario.User(login).PushSnapshotAsync(Document("opus", Secrets(null, null, null))));

    // The env entry and the MCP server, with values or (null) held back.
    private static JsonObject[] Secrets(string? env, string? mcpEnv, string? header) =>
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
                ["env"] = new JsonObject { ["GITHUB_TOKEN"] = mcpEnv is null ? HeldBack() : mcpEnv },
                ["headers"] = new JsonObject { ["Authorization"] = header is null ? HeldBack() : header },
            },
        },
    ];

    [When("{word} pushes her laptop's snapshot with a hook script holding a GitHub token")]
    public Task WhenPushesTokenScript(string login) =>
        SendAsync(_scenario.User(login).PushSnapshotAsync(Document("opus", File("file/hooks/deploy.sh", $"#!/bin/sh\nexport GH={GitHubToken}\n"))));

    [When("{word} pushes a snapshot for a machine she never registered")]
    public Task WhenPushesUnregistered(string login) => SendAsync(_scenario.User(login).PushSnapshotAsync(Document("opus"), Guid.NewGuid()));

    [When("{word} deletes her laptop's snapshot")]
    public async Task WhenDeletes(string login)
    {
        var user = _scenario.User(login);
        var response = await user.Http.DeleteAsync($"/v1/snapshots/{await user.EnsureMachineAsync()}");
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    [Then("the push answers {string} at version {int}")]
    public void ThenThePushAnswers(string status, int version)
    {
        Assert.True(_status is HttpStatusCode.Created or HttpStatusCode.OK, _body);
        Assert.Equal(status == "created" ? HttpStatusCode.Created : HttpStatusCode.OK, _status);
        Assert.Equal(status, _answer["status"]!.GetValue<string>());
        Assert.Equal(version, _answer["version"]!.GetValue<int>());
    }

    [Then("{word}'s snapshot list shows her laptop at version {int}")]
    public async Task ThenTheListShows(string login, int version)
    {
        var user = _scenario.User(login);
        var snapshot = Assert.Single((await user.GetJsonAsync("/v1/snapshots"))["snapshots"]!.AsArray())!;
        Assert.Equal(await user.EnsureMachineAsync(), snapshot["machineId"]!.GetValue<Guid>());
        Assert.Equal($"{login}-laptop", snapshot["machineName"]!.GetValue<string>());
        Assert.Equal("linux", snapshot["operatingSystem"]!.GetValue<string>());
        Assert.Equal(version, snapshot["version"]!.GetValue<int>());
        Assert.Equal(3, snapshot["entries"]!.GetValue<int>());
    }

    [Then("reading version {int} of her laptop's snapshot shows model {string} and its hook script")]
    public async Task ThenReadingShows(int version, string model)
    {
        var user = _scenario.User("alice");
        var content = await user.GetJsonAsync($"/v1/snapshots/{await user.EnsureMachineAsync()}/content?version={version}");
        Assert.Equal(version, content["version"]!.GetValue<int>());
        var entries = content["document"]!["entries"]!.AsArray().ToDictionary(e => e!["key"]!.GetValue<string>(), e => e!);
        Assert.Equal(model, entries["settings/model"]["value"]!.GetValue<string>());
        var script = entries["file/hooks/format.sh"];
        Assert.Equal("#!/bin/sh\nprettier --write \"$1\"\n", Encoding.UTF8.GetString(Convert.FromBase64String(script["content"]!.GetValue<string>())));
        Assert.True(script["executable"]!.GetValue<bool>());
    }

    [Then("the push is refused as a configuration secret naming {string}, {string} and {string}")]
    public void ThenRefusedNaming(string first, string second, string third) =>
        Assert.Equal(new[] { first, second, third }.Order(StringComparer.Ordinal), SecretKeys().Select(s => s.Key).Order(StringComparer.Ordinal));

    [Then("the push is refused as a configuration secret naming {string} with type {string}")]
    public void ThenRefusedNamingType(string key, string type) => Assert.Contains((key, type), SecretKeys());

    private List<(string Key, string Type)> SecretKeys()
    {
        Assert.Equal(HttpStatusCode.BadRequest, _status);
        Assert.Equal("https://protostar.dev/problems/configuration-secret", _answer["type"]!.GetValue<string>());
        return _answer["secrets"]!.AsArray().Select(s => (s!["key"]!.GetValue<string>(), s["type"]!.GetValue<string>())).ToList();
    }

    [Then("the refusal does not hold {string}, {string} or {string}")]
    public void ThenTheRefusalDoesNotHold(string a, string b, string c)
    {
        foreach (var value in new[] { a, b, c })
            Assert.DoesNotContain(value, _body);
    }

    [Then("the refusal does not hold the token")]
    public void ThenTheRefusalDoesNotHoldTheToken() => Assert.DoesNotContain(GitHubToken, _body);

    [Then("the database holds the names {string}, {string} and {string} and none of {string}, {string} or {string}")]
    public async Task ThenTheDatabaseHolds(string name1, string name2, string name3, string value1, string value2, string value3)
    {
        // Everything stored for snapshots, read straight from Postgres: the documents as text and every file's bytes.
        await using var connection = new NpgsqlConnection(RegistryInfrastructure.ConnectionString(_scenario.Database));
        await connection.OpenAsync();
        var stored = new StringBuilder();
        await using (var documents = new NpgsqlCommand("SELECT \"Document\"::text FROM \"MachineSnapshotVersions\"", connection))
        await using (var reader = await documents.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
                stored.AppendLine(reader.GetString(0));
        }

        await using (var files = new NpgsqlCommand("SELECT \"Content\" FROM \"ConfigurationFiles\"", connection))
        await using (var reader = await files.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
                stored.AppendLine(Encoding.UTF8.GetString((byte[])reader[0]));
        }

        var text = stored.ToString();
        foreach (var name in new[] { name1, name2, name3 })
            Assert.Contains(name, text);
        foreach (var value in new[] { value1, value2, value3 })
            Assert.DoesNotContain(value, text);
    }

    [Then("{word} has no snapshots")]
    public async Task ThenHasNoSnapshots(string login) =>
        Assert.Empty((await _scenario.User(login).GetJsonAsync("/v1/snapshots"))["snapshots"]!.AsArray());

    [Then("the push is refused as an unknown machine")]
    public void ThenRefusedUnknownMachine()
    {
        Assert.Equal(HttpStatusCode.BadRequest, _status);
        Assert.Equal("https://protostar.dev/problems/unknown-machine", _answer["type"]!.GetValue<string>());
    }

    [Then("bob reading alice's laptop snapshot is refused as an unknown snapshot")]
    public async Task ThenBobReadingIsRefused()
    {
        var response = await _scenario.User("bob").Http.GetAsync($"/v1/snapshots/{await _scenario.User("alice").EnsureMachineAsync()}/content");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("https://protostar.dev/problems/unknown-snapshot", (await response.Content.ReadFromJsonAsync<JsonObject>())!["type"]!.GetValue<string>());
    }

    [Then("{word}'s laptop is still registered")]
    public async Task ThenLaptopStillRegistered(string login)
    {
        var user = _scenario.User(login);
        var laptop = await user.EnsureMachineAsync();
        Assert.Contains((await user.GetJsonAsync("/v1/machines")).AsArray(), m => m!["id"]!.GetValue<Guid>() == laptop);
    }

    private async Task SendAsync(Task<HttpResponseMessage> request)
    {
        var response = await request;
        _status = response.StatusCode;
        _body = await response.Content.ReadAsStringAsync();
        _answer = _body.Length > 0 ? JsonNode.Parse(_body)!.AsObject() : new JsonObject();
    }
}
