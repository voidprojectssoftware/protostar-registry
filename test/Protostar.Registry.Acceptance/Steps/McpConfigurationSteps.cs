using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Npgsql;
using Protostar.Registry.Acceptance.Support;
using Reqnroll;
using Xunit;

namespace Protostar.Registry.Acceptance.Steps;

/// <summary>Steps for McpConfigurations.feature: an agent reading, comparing, writing and deleting configurations over <c>/mcp</c>, read back over HTTP.</summary>
/// <remarks>The machines' snapshots come from ConfigurationDiffSteps; the configuration reads over HTTP from ConfigurationSteps.</remarks>
[Binding]
public sealed class McpConfigurationSteps
{
    private const string Problems = "https://protostar.dev/problems/";

    private readonly RegistryScenario _scenario;
    private readonly McpSteps _mcp;
    private CallToolResult? _last;

    public McpConfigurationSteps(RegistryScenario scenario, McpSteps mcp)
    {
        _scenario = scenario;
        _mcp = mcp;
    }

    private McpClient Client => _mcp.Client;

    private RegistryUser Alice => _scenario.User("alice");

    private JsonObject Answer
    {
        get
        {
            Assert.True(_last!.IsError is not true, $"The call failed: {RegistryMcp.Json(_last)}");
            return RegistryMcp.Json(_last);
        }
    }

    private async Task<JsonObject> CallAsync(string tool, Dictionary<string, object?> arguments)
    {
        _last = await Client.CallToolAsync(tool, arguments);
        return RegistryMcp.Json(_last);
    }

    private static JsonObject Written(string model, params JsonObject[] more) => MachineSnapshotSteps.Document(model, more);

    // ── reading and comparing ─────────────────────────────────────────────────────

    [Then("list_config lists the snapshots of {string} and {string}")]
    public Task ThenListsTwo(string first, string second) => ThenListsSnapshots(first, second);

    [Then("list_config lists the snapshots of {string}")]
    public Task ThenListsOne(string machine) => ThenListsSnapshots(machine);

    private async Task ThenListsSnapshots(params string[] machines)
    {
        var list = await CallAsync("list_config", []);
        Assert.Equal(
            machines.Order(StringComparer.Ordinal),
            list["snapshots"]!.AsArray().Select(s => s!["machineName"]!.GetValue<string>()).Order(StringComparer.Ordinal));
    }

    [Then("list_config lists no snapshots and no configurations")]
    public async Task ThenListsNothing()
    {
        var list = await CallAsync("list_config", []);
        Assert.Empty(list["snapshots"]!.AsArray());
        Assert.Empty(list["configurations"]!.AsArray());
    }

    [Then("get_config for the machine {string} is the redacted document the HTTP API serves")]
    public async Task ThenMachineReadIsHttp(string machine)
    {
        var read = await CallAsync("get_config", new() { ["machine"] = machine });
        Assert.True(read["redacted"]!.GetValue<bool>());
        var id = read["machineId"]!.GetValue<Guid>();
        var http = await Alice.GetJsonAsync($"/v1/snapshots/{id}/content?redacted=true");
        Assert.Equal(machine, http["machineName"]!.GetValue<string>());
        AssertSameDocument(http, read);
    }

    [Then("get_config for the configuration {string} is the redacted document the HTTP API serves")]
    public async Task ThenConfigurationReadIsHttp(string name)
    {
        var read = await CallAsync("get_config", new() { ["name"] = name });
        var http = await Alice.GetJsonAsync($"/v1/configurations/{name}/content?redacted=true");
        AssertSameDocument(http, read);
    }

    private static void AssertSameDocument(JsonNode http, JsonObject read)
    {
        Assert.Equal(http["version"]!.GetValue<int>(), read["version"]!.GetValue<int>());
        Assert.Equal(http["documentHash"]!.GetValue<string>(), read["documentHash"]!.GetValue<string>());
        Assert.Null(read["nextOffset"]);
        Assert.True(JsonNode.DeepEquals(http["document"], read["document"]), $"MCP: {read["document"]}\nHTTP: {http["document"]}");
    }

    [Then("diff_config of {string} and {string} is the HTTP API's diff of the two machines")]
    public async Task ThenDiffIsHttp(string left, string right)
    {
        var diff = await CallAsync("diff_config", new() { ["left_machine"] = left, ["right_machine"] = right });
        Assert.True(_last!.IsError is not true, diff.ToJsonString());
        var response = await Alice.Http.PostAsJsonAsync("/v1/snapshots/diff", new JsonObject
        {
            ["left"] = new JsonObject { ["machineId"] = diff["left"]!["machineId"]!.GetValue<Guid>() },
            ["right"] = new JsonObject { ["machineId"] = diff["right"]!["machineId"]!.GetValue<Guid>() },
        });
        var http = (await response.Content.ReadFromJsonAsync<JsonObject>())!;
        Assert.Equal(left, http["left"]!["machineName"]!.GetValue<string>());
        Assert.NotEmpty(http["entries"]!.AsArray());
        foreach (var field in new[] { "harness", "left", "right", "equal", "entries" })
            Assert.True(JsonNode.DeepEquals(WithoutNulls(http[field]), WithoutNulls(diff[field])), $"{field}: MCP {diff[field]}\nHTTP {http[field]}");
    }

    // The tools leave absent values out where the HTTP API writes null; the facts are the same.
    private static JsonNode? WithoutNulls(JsonNode? node) => node switch
    {
        JsonObject o => new JsonObject(o.Where(p => p.Value is not null).Select(p => KeyValuePair.Create(p.Key, WithoutNulls(p.Value)))),
        JsonArray a => new JsonArray([.. a.Select(WithoutNulls)]),
        _ => node?.DeepClone(),
    };

    [When("the agent diffs the machine {string} with the configuration {string}")]
    public Task WhenDiffsMachineWithConfiguration(string machine, string name) =>
        CallAsync("diff_config", new() { ["left_machine"] = machine, ["right_name"] = name });

    [Then("the tool's diff lists {string} as {string}")]
    public void ThenDiffLists(string key, string change) =>
        Assert.Equal(change, Answer["entries"]!.AsArray().Single(e => e!["key"]!.GetValue<string>() == key)!["change"]!.GetValue<string>());

    // ── writing ───────────────────────────────────────────────────────────────────

    [When("the agent creates the configuration {string} from a written document with model {string}")]
    public Task WhenCreates(string name, string model) => CallAsync("create_config", new() { ["name"] = name, ["document"] = Written(model) });

    [When("the agent creates the configuration {string} from a written document with an env value {string}")]
    public Task WhenCreatesWithEnv(string name, string value) => CallAsync("create_config", new()
    {
        ["name"] = name,
        ["document"] = Written("opus", new JsonObject { ["key"] = "settings/env/EDITOR", ["kind"] = "env", ["value"] = value }),
    });

    [When("the agent creates the configuration {string} from a written document with the env value held back")]
    public Task WhenCreatesHeldBack(string name) => CallAsync("create_config", new()
    {
        ["name"] = name,
        ["document"] = Written("opus", new JsonObject { ["key"] = "settings/env/EDITOR", ["kind"] = "env", ["heldBack"] = true }),
    });

    [When("the agent edits {string} based on version {int}, replacing {string} with {string}")]
    public Task WhenEdits(string name, int baseVersion, string oldText, string newText) => CallAsync("edit_config", new()
    {
        ["name"] = name,
        ["base_version"] = baseVersion,
        ["edits"] = new JsonArray(new JsonObject { ["old_text"] = oldText, ["new_text"] = newText }),
    });

    [When("the agent renames the configuration {string} to {string}")]
    public async Task WhenRenames(string name, string newName)
    {
        await CallAsync("rename_config", new() { ["name"] = name, ["new_name"] = newName });
        Assert.Equal("renamed", Answer["change"]!.GetValue<string>());
    }

    [Then("the tool answers {string} at version {int}")]
    public void ThenAnswers(string change, int version)
    {
        Assert.Equal(change, Answer["change"]!.GetValue<string>());
        Assert.Equal(version, Answer["version"]!.GetValue<int>());
    }

    [Then("the tool is refused with {string}")]
    public void ThenRefused(string problem)
    {
        Assert.True(_last!.IsError is true, $"The call was not refused: {RegistryMcp.Json(_last)}");
        Assert.Equal(Problems + problem, RegistryMcp.Json(_last)["type"]!.GetValue<string>());
    }

    [Then("the tool is refused with {string} and currentVersion {int}")]
    public void ThenRefusedWithCurrent(string problem, int current)
    {
        ThenRefused(problem);
        Assert.Equal(current, RegistryMcp.Json(_last!)["currentVersion"]!.GetValue<int>());
    }

    [Then("no configuration row holds {string}, though it holds the name EDITOR")]
    public async Task ThenNoRowHolds(string value)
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
        Assert.DoesNotContain(value, text);
    }

    // ── deleting ──────────────────────────────────────────────────────────────────

    [When("the agent previews deleting the configuration {string}")]
    public Task WhenPreviewsConfiguration(string name) => CallAsync("preview_delete_config", new() { ["name"] = name });

    [When("the agent previews deleting the snapshot of {string}")]
    public Task WhenPreviewsSnapshot(string machine) => CallAsync("preview_delete_config", new() { ["machine"] = machine });

    [Then("the preview says {int} versions go and confirm is {string}")]
    public void ThenPreviewSays(int versions, string confirm)
    {
        Assert.Equal(versions, Answer["versions"]!.GetValue<int>());
        Assert.Equal(confirm, Answer["confirm"]!.GetValue<string>());
        Assert.Contains("cannot be undone", Answer["goes"]!.GetValue<string>());
    }

    [Then("the preview's confirm is the desktop's id")]
    public async Task ThenConfirmIsDesktopId() =>
        Assert.Equal((await DesktopIdAsync()).ToString(), Answer["confirm"]!.GetValue<string>());

    [When("the agent deletes the configuration {string} confirming {string}")]
    public Task WhenDeletesConfiguration(string name, string confirm) =>
        CallAsync("delete_config", new() { ["name"] = name, ["confirm"] = confirm });

    [When("the agent deletes the snapshot of {string} confirming {string}")]
    public Task WhenDeletesSnapshot(string machine, string confirm) =>
        CallAsync("delete_config", new() { ["machine"] = machine, ["confirm"] = confirm });

    [When("the agent deletes the snapshot of {string} confirming its whole id")]
    public async Task WhenDeletesSnapshotById(string machine) =>
        await CallAsync("delete_config", new() { ["machine"] = machine, ["confirm"] = (await DesktopIdAsync()).ToString() });

    [Then("the configuration tool answers deleted")]
    public void ThenDeleted() => Assert.True(Answer["deleted"]!.GetValue<bool>());

    private async Task<Guid> DesktopIdAsync() =>
        (await Alice.GetJsonAsync("/v1/snapshots"))["snapshots"]!.AsArray()
        .Single(s => s!["machineName"]!.GetValue<string>() == "alice-desktop")!["machineId"]!.GetValue<Guid>();

    // ── another user ──────────────────────────────────────────────────────────────

    [Then("get_config for the configuration {string} is refused with {string}")]
    public async Task ThenConfigurationRefused(string name, string problem)
    {
        await CallAsync("get_config", new() { ["name"] = name });
        ThenRefused(problem);
    }

    [Then("get_config for the machine {string} is refused with {string}")]
    public async Task ThenMachineRefused(string machine, string problem)
    {
        await CallAsync("get_config", new() { ["machine"] = machine });
        ThenRefused(problem);
    }

    [Then("get_config for alice's laptop by id is refused with {string}")]
    public async Task ThenLaptopByIdRefused(string problem)
    {
        await CallAsync("get_config", new() { ["machine"] = (await Alice.EnsureMachineAsync()).ToString() });
        ThenRefused(problem);
    }
}
