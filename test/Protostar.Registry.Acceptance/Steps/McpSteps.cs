using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Protostar.Registry.Acceptance.Support;
using Reqnroll;
using Xunit;

namespace Protostar.Registry.Acceptance.Steps;

/// <summary>Steps for McpEndpoint.feature: an agent driving <c>/mcp</c> with the MCP SDK's client and an access token.</summary>
[Binding]
public sealed class McpSteps : IAsyncDisposable
{
    private const string Problems = "https://protostar.dev/problems/";

    // The fields the CLI's local server put in each record (protostar-cli Mcp/HistoryTools.cs and the JSON it reuses);
    // a record of this endpoint may leave out an absent value, as the CLI's did, but carries nothing the CLI's did not. The one
    // addition is `provenance` (ADR 0012), where the session was registered from, which the CLI's local server never had.
    private static readonly string[] SessionFields =
    [
        "id", "harness", "key", "kind", "parentKey", "title", "firstPrompt", "projectId", "project", "projectSubpath", "workingDirectory",
        "gitBranch", "machineId", "machineName", "sourcePath", "startedAt", "lastActivityAt", "userMessages", "assistantMessages", "length",
        "subagentCount", "provenance",
    ];

    private static readonly string[] HitFields =
    [
        "kind", "id", "key", "harness", "parentKey", "title", "path", "name", "version", "description", "projectId", "project", "machineId", "machineName",
        "date", "snippet", "provenance",
    ];

    private static readonly string[] UsedSkillFields = ["name", "uses", "firstUsedAt", "lastUsedAt", "skillId", "version", "versionInferred", "deleted", "currentName"];

    private static readonly string[] UsedAgentFields =
        ["name", "uses", "firstUsedAt", "lastUsedAt", "agentId", "projectId", "version", "versionInferred", "deleted", "currentName"];

    private static readonly string[] AgentFields = ["id", "name", "projectId", "project", "version", "description", "path", "pushedAt", "content", "truncated"];

    private static readonly string[] MemoryFileFields = ["id", "path", "version", "machineId", "machineName", "writtenAt", "deletedEverywhere", "content", "truncated"];

    private readonly RegistryScenario _scenario;
    private readonly AccessTokenSteps _tokens;
    private McpClient? _client;
    private IList<McpClientTool> _tools = [];
    private List<(string Tool, string Class)> _classified = [];
    private CallToolResult? _last;
    private string? _session;
    private Guid _registryId;
    internal Guid ProjectId;
    private readonly List<string> _pages = [];

    public McpSteps(RegistryScenario scenario, AccessTokenSteps tokens)
    {
        _scenario = scenario;
        _tokens = tokens;
    }

    internal McpClient Client => _client ?? throw new InvalidOperationException("The agent has not connected in this scenario.");

    public async ValueTask DisposeAsync()
    {
        if (_client is not null)
            await _client.DisposeAsync();
    }

    // ── connecting and classifying ────────────────────────────────────────────────

    [Given("a running registry with a write tool that counts its calls")]
    public Task GivenARegistryWithAWriteTool() => _scenario.StartAsync(ProbeWriteTool.AddTo);

    [When("{word}'s agent connects to the MCP endpoint with the token {string}")]
    public async Task WhenTheAgentConnects(string login, string name)
    {
        if (_client is not null)
            await _client.DisposeAsync();
        _client = await RegistryMcp.ConnectAsync(_scenario, _tokens.Value(name));
        _tools = await _client.ListToolsAsync();
    }

    /// <summary>The access tokens the browser sign-ins of this scenario issued, latest last.</summary>
    public List<string> IssuedTokens { get; } = [];

    [When("{string} adds the MCP endpoint to her/his client with no token and signs in with the browser")]
    public async Task WhenTheClientSignsIn(string login)
    {
        if (_client is not null)
            await _client.DisposeAsync();
        using var browser = await _scenario.CreateBrowserAsync(login);
        _client = await RegistryMcp.ConnectWithBrowserSignInAsync(_scenario, browser, IssuedTokens);
        _tools = await _client.ListToolsAsync();
    }

    // McpEndpoint.feature pins the whole list; elsewhere a scenario names the tools it relies on.
    [Then("the agent sees the tools {string} among others")]
    public void ThenTheAgentSeesAmongOthers(string names) =>
        Assert.Empty(names.Split(", ").Except(_tools.Select(t => t.Name)));

    [Then("the agent sees exactly the tools {string}")]
    public void ThenTheAgentSeesExactly(string names) =>
        Assert.Equal(names.Split(", ").Order(StringComparer.Ordinal), _tools.Select(t => t.Name).Order(StringComparer.Ordinal));

    [Then("the MCP endpoint serves exactly these tools")]
    public void ThenTheEndpointServesExactly(DataTable table)
    {
        _classified = table.Rows.Select(r => (r["tool"], r["class"])).ToList();
        Assert.Equal(_classified.Select(c => c.Tool).Order(StringComparer.Ordinal), _tools.Select(t => t.Name).Order(StringComparer.Ordinal));
        foreach (var (tool, @class) in _classified)
        {
            var annotations = _tools.Single(t => t.Name == tool).ProtocolTool.Annotations;
            var readable = annotations?.ReadOnlyHint == true;
            Assert.True(readable == (@class == "read"), $"{tool} is classified {@class} but its readOnlyHint is {readable}.");
            // The SDK's destructiveHint defaults to true when absent, so every tool states it.
            var destructive = annotations?.DestructiveHint;
            Assert.True(destructive == (@class == "destructive"), $"{tool} is classified {@class} but its destructiveHint is {destructive?.ToString() ?? "absent"}.");
        }
    }

    [Then("the agent is let in by every {string} tool")]
    public async Task ThenLetIn(string @class)
    {
        var chosen = _classified.Where(c => c.Class == @class).ToList();
        Assert.NotEmpty(chosen);
        foreach (var (tool, _) in chosen)
        {
            var result = await CallWithPlaceholdersAsync(tool);
            Assert.False(Problem(result) == Problems + "read-only-access-token", $"{tool} refused a read-only token.");
        }
    }

    [Then("the agent is refused as read-only by every {string} tool")]
    public async Task ThenRefusedAsReadOnly(string @class)
    {
        foreach (var (tool, _) in _classified.Where(c => c.Class == @class))
            Assert.Equal((tool, Problems + "read-only-access-token"), (tool, Problem(await CallWithPlaceholdersAsync(tool))));
    }

    // Each required argument gets a placeholder of its schema's type, which is enough to get past authorization to the tool's own answer.
    internal async Task<CallToolResult> CallWithPlaceholdersAsync(string tool)
    {
        var schema = _tools.Single(t => t.Name == tool).JsonSchema;
        var required = schema.TryGetProperty("required", out var names) ? names.EnumerateArray().Select(n => n.GetString()!) : [];
        return await Client.CallToolAsync(tool, required.ToDictionary(n => n, n => Placeholder(schema.GetProperty("properties").GetProperty(n))));
    }

    private static object? Placeholder(JsonElement property) =>
        (property.TryGetProperty("type", out var type) ? type.ToString() : "") switch
        {
            "integer" => 1,
            "array" => Array.Empty<object>(),
            _ => "placeholder",
        };

    [When("the agent calls the write tool")]
    public async Task WhenTheAgentCallsTheWriteTool() => _last = await Client.CallToolAsync(ProbeWriteTool.Name);

    [Then("the call is refused as read-only")]
    public void ThenTheCallIsRefusedAsReadOnly()
    {
        Assert.Equal(Problems + "read-only-access-token", Problem(_last!));
        Assert.Equal(403, RegistryMcp.Json(_last!)["status"]!.GetValue<int>());
    }

    [Then("the write tool has run {int} time(s)")]
    public void ThenTheWriteToolRan(int times) =>
        Assert.Equal(times, _scenario.Factory.Services.GetRequiredService<ProbeWriteCalls>().Count);

    // ── history ───────────────────────────────────────────────────────────────────

    [Given("{word} has backed up a session that delegated to her agent {string} and ran a subagent")]
    public async Task GivenASessionWithASubagent(string login, string agent)
    {
        var user = _scenario.User(login);
        Assert.Equal(HttpStatusCode.Created, (await user.PushAgentAsync(agent)).StatusCode);

        var key = Guid.NewGuid().ToString();
        var at = new DateTimeOffset(2026, 11, 19, 10, 0, 0, TimeSpan.Zero);
        await user.BackUpTranscriptAsync(key, RegistryUser.Jsonl(
            Line("user", key, at, "Please review the deploy script"),
            Line("assistant", key, at.AddSeconds(1), new JsonArray(
                new JsonObject { ["type"] = "text", ["text"] = "I will ask the reviewer." },
                new JsonObject
                {
                    ["type"] = "tool_use", ["id"] = "toolu_review", ["name"] = "Agent",
                    ["input"] = new JsonObject { ["subagent_type"] = agent, ["description"] = "Review deploy", ["prompt"] = "Review it" },
                })),
            ToolResultLine(key, at.AddSeconds(30), "toolu_review", "Looks good.", "a1"),
            RegistryUser.SkillCallLine(key, "deploy-check", at.AddSeconds(31)),
            Line("assistant", key, at.AddSeconds(32), "Done.")));
        await user.BackUpTranscriptAsync($"{key}.agent-a1", RegistryUser.Jsonl(
            Line("user", $"{key}.agent-a1", at.AddSeconds(2), "Review it", sidechain: true),
            Line("assistant", $"{key}.agent-a1", at.AddSeconds(3), "LGTM", sidechain: true)), parentKey: key);
        _session = key;
    }

    [Given("{word} has backed up memory {string} in the project {string} saying {string}")]
    public async Task GivenMemory(string login, string path, string project, string content) =>
        ProjectId = await _scenario.User(login).PushMemoryAsync(RegistryUser.GitFolder($"/home/{login}/src/{project}", RegistryUser.NewCommit()), path, content);

    [Given("{word} has backed up the sessions {string} and {string}")]
    public async Task GivenTheSessions(string login, string first, string second)
    {
        await _scenario.User(login).BackUpSessionAsync("first", first);
        await _scenario.User(login).BackUpSessionAsync("second", second);
    }

    [Given("{word} has backed up a session of {int} prompts of {int} characters each")]
    public async Task GivenALongSession(string login, int prompts, int length)
    {
        var user = _scenario.User(login);
        _session = await user.BackUpSessionAsync(key => RegistryUser.Jsonl(
            [.. Enumerable.Range(0, prompts).Select(i => user.PromptLine(key, $"prompt {i:D3} " + new string('x', length - 11)))]));
    }

    [Then("search for {string} finds the memory with the fields of the CLI's hits")]
    public async Task ThenSearchFindsTheMemory(string query)
    {
        var hits = (await OkAsync("search", new() { ["query"] = query }))["hits"]!.AsArray();
        var memory = hits.Single(h => h!["kind"]!.GetValue<string>() == "memory")!.AsObject();
        AssertFields(memory, HitFields, "kind", "id", "projectId", "project", "path", "machineId", "date", "snippet");
        memory["id"]!.GetValue<Guid>();
        Assert.Contains("«", memory["snippet"]!.GetValue<string>());
        var session = hits.Single(h => h!["kind"]!.GetValue<string>() == "session")!.AsObject();
        AssertFields(session, HitFields, "kind", "id", "key", "harness", "title", "machineId", "date", "snippet");
        Assert.Equal(_session, session["key"]!.GetValue<string>());
        Assert.NotEqual(_session, session["id"]!.GetValue<Guid>().ToString());
    }

    [Then("list_sessions lists the session with the fields of the CLI's sessions")]
    public async Task ThenListSessionsLists()
    {
        var session = Assert.Single((await OkAsync("list_sessions", []))["sessions"]!.AsArray())!.AsObject();
        AssertFields(session, SessionFields, "id", "harness", "key", "kind", "title", "firstPrompt", "machineId", "sourcePath", "lastActivityAt", "subagentCount");
        Assert.Equal(_session, session["key"]!.GetValue<string>());
        _registryId = session["id"]!.GetValue<Guid>();
        Assert.NotEqual(_session, _registryId.ToString());
        Assert.Equal("session", session["kind"]!.GetValue<string>());
        Assert.Equal(1, session["subagentCount"]!.GetValue<int>());
    }

    [Then("get_session by the first {int} characters of its id reads the conversation in order")]
    public async Task ThenGetSessionReads(int characters)
    {
        var read = await OkAsync("get_session", new() { ["id"] = _session![..characters] });
        AssertFields(read["session"]!.AsObject(), SessionFields, "id");
        Assert.Equal(0, read["offset"]!.GetValue<int>());
        Assert.Null(read["nextOffset"]);
        Assert.Equal(
            ["prompt:Please review the deploy script", "reply:I will ask the reviewer.", "toolCall:Agent", "toolCall:Skill", "reply:Done."],
            read["messages"]!.AsArray().Select(Describe));
        Assert.Equal(Enumerable.Range(0, 5), read["messages"]!.AsArray().Select(m => m!["index"]!.GetValue<int>()));
        var call = read["messages"]![2]!.AsObject();
        Assert.Equal(("reviewer", "Review deploy", "toolu_review"), (call["agentType"]!.GetValue<string>(), call["description"]!.GetValue<string>(), call["toolUseId"]!.GetValue<string>()));
        Assert.Null(call["input"]);
    }

    [Then("get_session by the id list_sessions gave reads the same session")]
    public async Task ThenGetSessionByRegistryIdReads()
    {
        var read = await OkAsync("get_session", new() { ["id"] = _registryId.ToString() });
        Assert.Equal((_session, _registryId), (read["session"]!["key"]!.GetValue<string>(), read["session"]!["id"]!.GetValue<Guid>()));
    }

    [Then("a session whose key is another session's id: get_session by that value reads the session whose id it is, and the other by its own id")]
    public async Task ThenAnIdWinsOverTheSameKey()
    {
        var alice = _scenario.User("alice");
        var first = Assert.Single((await OkAsync("list_sessions", []))["sessions"]!.AsArray())!["id"]!.GetValue<Guid>();
        await alice.BackUpSessionAsync("my key is the other's id", first.ToString());
        var byValue = (await OkAsync("get_session", new() { ["id"] = first.ToString() }))["session"]!;
        Assert.Equal(first, byValue["id"]!.GetValue<Guid>());
        Assert.NotEqual(first.ToString(), byValue["key"]!.GetValue<string>());
        var other = (await OkAsync("list_sessions", []))["sessions"]!.AsArray().Single(s => s!["key"]!.GetValue<string>() == first.ToString())!["id"]!.GetValue<Guid>();
        Assert.Equal(first.ToString(), (await OkAsync("get_session", new() { ["id"] = other.ToString() }))["session"]!["key"]!.GetValue<string>());
    }

    [Then("get_session with full nests the subagent's conversation after the call that ran it")]
    public async Task ThenGetSessionFullNests()
    {
        var read = await OkAsync("get_session", new() { ["id"] = _session!, ["full"] = true });
        Assert.Equal(
            [
                "prompt:Please review the deploy script", "reply:I will ask the reviewer.", "toolCall:Agent", "toolResult:Looks good.",
                "subagentStart:", "prompt:Review it", "reply:LGTM", "subagentEnd:", "toolCall:Skill", "reply:Done.",
            ],
            read["messages"]!.AsArray().Select(Describe));
        var messages = read["messages"]!.AsArray();
        Assert.Equal("a1", messages[3]!["agentId"]!.GetValue<string>());
        Assert.True(messages[4]!["linked"]!.GetValue<bool>());
        Assert.Equal($"{_session}.agent-a1", messages[5]!["transcriptKey"]!.GetValue<string>());
        Assert.NotEqual(messages[0]!["transcriptId"]!.GetValue<Guid>(), messages[5]!["transcriptId"]!.GetValue<Guid>());
        Assert.NotNull(messages[2]!["input"]);
    }

    [Then("get_session_skills and get_session_agents name the session and what it used")]
    public async Task ThenSessionSkillsAndAgents()
    {
        var skills = await OkAsync("get_session_skills", new() { ["id"] = _session! });
        Assert.Equal(_session, skills["session"]!["key"]!.GetValue<string>());
        var skill = Assert.Single(skills["skills"]!.AsArray())!.AsObject();
        AssertFields(skill, UsedSkillFields, "name", "uses", "versionInferred", "deleted");
        Assert.Equal("deploy-check", skill["name"]!.GetValue<string>());

        var agents = await OkAsync("get_session_agents", new() { ["id"] = _session! });
        var agent = Assert.Single(agents["agents"]!.AsArray())!.AsObject();
        AssertFields(agent, UsedAgentFields, "name", "uses", "agentId", "versionInferred", "deleted");
        Assert.Equal("reviewer", agent["name"]!.GetValue<string>());
    }

    [Then("get_memory for {string} reads {string} with its content")]
    public async Task ThenGetMemoryReads(string project, string path)
    {
        var memory = await OkAsync("get_memory", new() { ["project"] = project });
        Assert.Equal(ProjectId, memory["projectId"]!.GetValue<Guid>());
        Assert.Contains(project, memory["project"]!.GetValue<string>());
        var file = Assert.Single(memory["files"]!.AsArray())!.AsObject();
        AssertFields(file, MemoryFileFields, "id", "path", "version", "machineId", "writtenAt", "content");
        Assert.Equal(path, file["path"]!.GetValue<string>());
        Assert.Contains("deploy key rotation", file["content"]!.GetValue<string>());
        Assert.Null(memory["omitted"]);
    }

    [Then("get_agent {string} reads the agent's file")]
    public async Task ThenGetAgentReads(string name)
    {
        var agent = await OkAsync("get_agent", new() { ["name"] = name });
        AssertFields(agent, AgentFields, "id", "name", "version", "description", "path", "pushedAt", "content");
        Assert.Equal(name, agent["name"]!.GetValue<string>());
        Assert.StartsWith("---\nname: " + name, agent["content"]!.GetValue<string>());
    }

    [Then("get_session {string} is refused with problem {string} listing {int} candidates")]
    public async Task ThenRefusedWithCandidates(string id, string problem, int count)
    {
        var result = await Client.CallToolAsync("get_session", new Dictionary<string, object?> { ["id"] = id });
        Assert.Equal(Problems + problem, Problem(result));
        Assert.Equal(count, RegistryMcp.Json(result)["candidates"]!.AsArray().Count);
    }

    [Then("get_session {string} reads the session {string}")]
    public async Task ThenGetSessionReadsTheSession(string id, string key) =>
        Assert.Equal(key, (await OkAsync("get_session", new() { ["id"] = id }))["session"]!["key"]!.GetValue<string>());

    [Then("get_session {string} is refused with problem {string}")]
    public async Task ThenGetSessionIsRefused(string id, string problem) =>
        Assert.Equal(Problems + problem, Problem(await Client.CallToolAsync("get_session", new Dictionary<string, object?> { ["id"] = id })));

    [When("the agent reads the session page by page")]
    public async Task WhenTheAgentReadsPageByPage()
    {
        int? offset = 0;
        while (offset is { } next)
        {
            var result = await Client.CallToolAsync("get_session", new Dictionary<string, object?> { ["id"] = _session, ["offset"] = next });
            Assert.True(result.IsError is not true, result.Content.OfType<TextContentBlock>().FirstOrDefault()?.Text);
            var text = result.Content.OfType<TextContentBlock>().Single().Text;
            _pages.Add(text);
            offset = JsonNode.Parse(text)!["nextOffset"]?.GetValue<int>();
        }
    }

    [Given("{word} has backed up {int} sessions, each starting with a prompt of {int} characters")]
    public async Task GivenManySessions(string login, int count, int length)
    {
        var user = _scenario.User(login);
        for (var i = 0; i < count; i++)
            await user.BackUpSessionAsync($"session {i:D3} " + new string('x', length - 12));
    }

    [Then("list_sessions with limit {int} answers at most {int} characters, and its sessions and omitted add up to {int}")]
    public async Task ThenListSessionsFits(int limit, int characters, int total)
    {
        var result = await Client.CallToolAsync("list_sessions", new Dictionary<string, object?> { ["limit"] = limit });
        var text = result.Content.OfType<TextContentBlock>().Single().Text;
        var answer = JsonNode.Parse(text)!;
        Assert.InRange(text.Length, 1, characters);
        Assert.True(answer["omitted"] is not null, "Expected some sessions left out of a list over the budget.");
        Assert.Equal(total, answer["sessions"]!.AsArray().Count + answer["omitted"]!.GetValue<int>());
    }

    [Then("it took more than {int} page(s), each at most {int} characters")]
    public void ThenItTookPages(int pages, int characters)
    {
        Assert.True(_pages.Count > pages, $"{_pages.Count} pages.");
        Assert.All(_pages, page => Assert.InRange(page.Length, 1, characters));
    }

    [Then("the pages hold messages {int} to {int}, each once and in order")]
    public void ThenThePagesHold(int first, int last)
    {
        var messages = _pages.SelectMany(p => JsonNode.Parse(p)!["messages"]!.AsArray()).ToList();
        Assert.Equal(Enumerable.Range(first, last - first + 1), messages.Select(m => m!["index"]!.GetValue<int>()));
        Assert.Equal(Enumerable.Range(first, last - first + 1).Select(i => $"prompt {i:D3}"), messages.Select(m => m!["text"]!.GetValue<string>()[..10]));
    }

    // ── another user ──────────────────────────────────────────────────────────────

    [Then("search for {string} finds nothing")]
    public async Task ThenSearchFindsNothing(string query) => Assert.Empty((await OkAsync("search", new() { ["query"] = query }))["hits"]!.AsArray());

    [Then("list_sessions lists nothing")]
    public async Task ThenListSessionsListsNothing() => Assert.Empty((await OkAsync("list_sessions", []))["sessions"]!.AsArray());

    [Then("get_session for alice's session is refused with problem {string}")]
    public Task ThenAlicesSessionIsRefused(string problem) => ThenGetSessionIsRefused(_session!, problem);

    [Then("get_memory for alice's project is refused with problem {string}")]
    public async Task ThenAlicesMemoryIsRefused(string problem) =>
        Assert.Equal(Problems + problem, Problem(await Client.CallToolAsync("get_memory", new Dictionary<string, object?> { ["project"] = ProjectId.ToString() })));

    [Then("get_agent {string} is refused with problem {string}")]
    public async Task ThenGetAgentIsRefused(string name, string problem) =>
        Assert.Equal(Problems + problem, Problem(await Client.CallToolAsync("get_agent", new Dictionary<string, object?> { ["name"] = name })));

    // ── over HTTP ─────────────────────────────────────────────────────────────────

    [Then("a request to the MCP endpoint with the token {string} and the origin {string} is answered {int}")]
    public async Task ThenWithTokenAndOrigin(string name, string origin, int status) =>
        Assert.Equal(status, (int)(await PostToolsListAsync(_tokens.Value(name), origin)).StatusCode);

    [Then("a request to the MCP endpoint without a token and the origin {string} is answered {int}")]
    public async Task ThenWithoutTokenWithOrigin(string origin, int status) =>
        Assert.Equal(status, (int)(await PostToolsListAsync(null, origin)).StatusCode);

    [Then("a request to the MCP endpoint with the token {string} and the registry's own origin is not refused")]
    public async Task ThenOwnOriginIsNotRefused(string name)
    {
        var response = await PostToolsListAsync(_tokens.Value(name), "https://localhost");
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        Assert.Contains("get_session", await response.Content.ReadAsStringAsync());
    }

    [Then("a request to the MCP endpoint with {word}'s signed-in client token is answered {int}")]
    public async Task ThenWithSignedInToken(string login, int status) =>
        Assert.Equal(status, (int)(await PostToolsListAsync(_scenario.User(login).Http.DefaultRequestHeaders.Authorization!.Parameter, null)).StatusCode);

    [Then("a request to the MCP endpoint without a token is answered {int}")]
    public async Task ThenWithoutToken(int status) => Assert.Equal(status, (int)(await PostToolsListAsync(null, null)).StatusCode);

    // A tools/list request as a 2026-07-28 client sends it: no session, the method in a header as well as the body.
    private async Task<HttpResponseMessage> PostToolsListAsync(string? token, string? origin)
    {
        using var http = _scenario.CreateAnonymousClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = JsonContent.Create(new JsonObject
            {
                ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "tools/list",
                ["params"] = new JsonObject
                {
                    ["_meta"] = new JsonObject
                    {
                        ["io.modelcontextprotocol/protocolVersion"] = "2026-07-28",
                        ["io.modelcontextprotocol/clientCapabilities"] = new JsonObject(),
                        ["io.modelcontextprotocol/clientInfo"] = new JsonObject { ["name"] = "acceptance", ["version"] = "1" },
                    },
                },
            }),
        };
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        request.Headers.Add("MCP-Protocol-Version", "2026-07-28");
        request.Headers.Add("Mcp-Method", "tools/list");
        if (token is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (origin is not null)
            request.Headers.Add("Origin", origin);
        var response = await http.SendAsync(request);
        await response.Content.LoadIntoBufferAsync();
        return response;
    }

    // ── helpers ───────────────────────────────────────────────────────────────────

    internal async Task<JsonObject> OkAsync(string tool, Dictionary<string, object?> arguments)
    {
        var result = await Client.CallToolAsync(tool, arguments);
        Assert.True(result.IsError is not true, $"{tool} failed: {result.Content.OfType<TextContentBlock>().FirstOrDefault()?.Text}");
        return RegistryMcp.Json(result);
    }

    internal static string? Problem(CallToolResult result) =>
        result.IsError is true ? RegistryMcp.Json(result)["type"]?.GetValue<string>() : null;

    // Every field of `record` is one the CLI's record has, and each of `present` is there.
    private static void AssertFields(JsonObject record, string[] allowed, params string[] present)
    {
        Assert.Empty(record.Select(p => p.Key).Except(allowed));
        Assert.Empty(present.Except(record.Select(p => p.Key)));
    }

    private static string Describe(JsonNode? message)
    {
        var type = message!["type"]!.GetValue<string>();
        var detail = type switch
        {
            "toolCall" => message["tool"]!.GetValue<string>(),
            "subagentStart" or "subagentEnd" => "",
            _ => message["text"]!.GetValue<string>(),
        };
        return $"{type}:{detail}";
    }

    private static JsonObject Line(string type, string key, DateTimeOffset at, JsonNode content, bool sidechain = false) => new()
    {
        ["type"] = type,
        ["sessionId"] = key,
        ["timestamp"] = at.ToString("O"),
        ["cwd"] = "/home/alice/src/demo",
        ["isSidechain"] = sidechain,
        ["message"] = new JsonObject { ["role"] = type, ["content"] = content },
    };

    private static JsonObject ToolResultLine(string key, DateTimeOffset at, string toolUseId, string text, string agentId) => new()
    {
        ["type"] = "user",
        ["sessionId"] = key,
        ["timestamp"] = at.ToString("O"),
        ["toolUseResult"] = new JsonObject { ["agentId"] = agentId },
        ["message"] = new JsonObject
        {
            ["role"] = "user",
            ["content"] = new JsonArray(new JsonObject { ["type"] = "tool_result", ["tool_use_id"] = toolUseId, ["content"] = text }),
        },
    };
}
