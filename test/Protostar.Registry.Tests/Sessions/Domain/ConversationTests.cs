using System.Text.Json.Nodes;
using Protostar.Registry.Api.Sessions;

namespace Protostar.Registry.Tests.Sessions.Domain;

/// <summary>Reading Claude Code transcript lines as a conversation, and linking results to the calls that ran subagents.</summary>
public sealed class ConversationTests
{
    private static readonly HarnessId ClaudeCode = Harness(ClaudeCodeTranscriptParser.Harness);

    [Fact]
    public void A_typed_prompt_is_a_prompt_with_its_time()
    {
        var entry = Assert.Single(Conversations.Read(ClaudeCode, Line("user", "hello")));

        var prompt = Assert.IsType<PromptEntry>(entry);
        Assert.Equal("hello", prompt.Text);
        Assert.Equal(new DateTimeOffset(2026, 11, 19, 10, 0, 0, TimeSpan.Zero), prompt.At);
    }

    [Fact]
    public void A_line_the_harness_injected_shows_nothing()
    {
        var line = JsonNode.Parse(Line("user", "injected"))!.AsObject();
        line["isMeta"] = true;

        Assert.Empty(Conversations.Read(ClaudeCode, line.ToJsonString()));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[1,2]")]
    [InlineData("""{"type":"summary","summary":"x"}""")]
    public void A_blank_malformed_or_unknown_line_shows_nothing(string line) =>
        Assert.Empty(Conversations.Read(ClaudeCode, line));

    [Fact]
    public void A_harness_whose_lines_the_registry_cannot_read_shows_nothing() =>
        Assert.Empty(Conversations.Read(Harness("other-harness"), Line("user", "hello")));

    [Fact]
    public void An_assistant_line_is_its_replies_and_tool_calls_in_order_and_a_subagent_call_says_what_it_asked_for()
    {
        var content = new JsonArray(
            new JsonObject { ["type"] = "thinking", ["thinking"] = "private" },
            new JsonObject { ["type"] = "text", ["text"] = "Looking." },
            new JsonObject { ["type"] = "tool_use", ["id"] = "t1", ["name"] = "Bash", ["input"] = new JsonObject { ["command"] = "ls   -la" } },
            new JsonObject
            {
                ["type"] = "tool_use", ["id"] = "t2", ["name"] = "Task",
                ["input"] = new JsonObject { ["subagent_type"] = "reviewer", ["description"] = "Review it" },
            });

        var entries = Conversations.Read(ClaudeCode, Line("assistant", content)).ToList();

        Assert.Equal("Looking.", Assert.IsType<ReplyEntry>(entries[0]).Text);
        var bash = Assert.IsType<ToolCallEntry>(entries[1]);
        Assert.Equal(("Bash", "ls -la", null), (bash.Name, bash.Summary, bash.Subagent));
        Assert.Equal(new SubagentCall("reviewer", "Review it"), Assert.IsType<ToolCallEntry>(entries[2]).Subagent);
        Assert.Equal(3, entries.Count);
    }

    [Fact]
    public void A_result_names_the_agent_id_the_harness_recorded_or_the_last_one_its_text_ends_with()
    {
        var recorded = JsonNode.Parse(Line("user", Results("done")))!.AsObject();
        recorded["toolUseResult"] = new JsonObject { ["agentId"] = "a1" };
        var inText = Line("user", Results("said agentId: zz\nagentId: a2"));

        Assert.Equal("a1", Assert.IsType<ToolResultEntry>(Assert.Single(Conversations.Read(ClaudeCode, recorded.ToJsonString()))).AgentId);
        Assert.Equal("a2", Assert.IsType<ToolResultEntry>(Assert.Single(Conversations.Read(ClaudeCode, inText))).AgentId);
    }

    [Fact]
    public void Linking_keeps_an_agent_id_only_on_the_result_of_a_call_that_ran_a_subagent()
    {
        var links = new ConversationLinks();
        var subagentCall = new ToolCallEntry(null, false, "t1", "Agent", "", default, new SubagentCall("reviewer", "Review"));
        var bashCall = new ToolCallEntry(null, false, "t2", "Bash", "", default, null);
        links.Link(subagentCall, out _);
        links.Link(bashCall, out _);

        var ran = links.Link(new ToolResultEntry(null, false, "t1", "ok", false, "a1"), out var call);
        var mentioned = links.Link(new ToolResultEntry(null, false, "t2", "log agentId: a9", false, "a9"), out var none);

        Assert.Equal(("a1", new SubagentCall("reviewer", "Review")), (((ToolResultEntry)ran).AgentId, call));
        Assert.Equal(((string?)null, (SubagentCall?)null), (((ToolResultEntry)mentioned).AgentId, none));
    }

    [Fact]
    public void A_subagent_transcript_key_is_the_session_key_and_agent_id() =>
        Assert.Equal("s1.agent-a1", Conversations.SubagentKey("s1", "a1"));

    private static HarnessId Harness(string id)
    {
        Assert.True(HarnessId.TryCreate(id, out var harness));
        return harness;
    }

    private static JsonArray Results(string text) =>
        new(new JsonObject { ["type"] = "tool_result", ["tool_use_id"] = "t1", ["content"] = text });

    private static string Line(string type, JsonNode content) => new JsonObject
    {
        ["type"] = type,
        ["timestamp"] = "2026-11-19T10:00:00Z",
        ["message"] = new JsonObject { ["role"] = type, ["content"] = content },
    }.ToJsonString();
}
