using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Protostar.Registry.Api.Sessions;

/// <summary>One thing that happened in a session, as a transcript line reads.</summary>
/// <param name="At">The line's timestamp, when it has one.</param>
/// <param name="Sidechain">
/// Whether the line belongs to a subagent's run written into the session's own file, as older Claude Code versions did.
/// Newer versions write each subagent to a transcript of its own.
/// </param>
public abstract record ConversationEntry(DateTimeOffset? At, bool Sidechain);

/// <summary>Something the user typed.</summary>
public sealed record PromptEntry(DateTimeOffset? At, bool Sidechain, string Text) : ConversationEntry(At, Sidechain);

/// <summary>Text the model replied with.</summary>
public sealed record ReplyEntry(DateTimeOffset? At, bool Sidechain, string Text) : ConversationEntry(At, Sidechain);

/// <summary>A tool the model called.</summary>
/// <param name="Id">The call's id, which its result names.</param>
/// <param name="Name">The tool, for example <c>Bash</c>.</param>
/// <param name="Summary">The input in one short line: the command, path, pattern or description that says what the call did.</param>
/// <param name="Input">The full input.</param>
/// <param name="Subagent">For a call that starts a subagent, its type and description; <c>null</c> otherwise.</param>
public sealed record ToolCallEntry(DateTimeOffset? At, bool Sidechain, string Id, string Name, string Summary, JsonElement Input, SubagentCall? Subagent)
    : ConversationEntry(At, Sidechain);

/// <summary>What a tool call returned.</summary>
/// <param name="ToolUseId">The id of the call it answers.</param>
/// <param name="AgentId">
/// For a call that ran a subagent, the subagent's agent id, which names its transcript; <c>null</c> otherwise. One line on its
/// own cannot tell which call a result answers, so <see cref="ClaudeCodeConversation"/> may set it on any result that names an
/// agent id; <see cref="ConversationLinks"/> clears it unless the call it answers ran a subagent.
/// </param>
public sealed record ToolResultEntry(DateTimeOffset? At, bool Sidechain, string ToolUseId, string Text, bool IsError, string? AgentId)
    : ConversationEntry(At, Sidechain);

/// <summary>Where a subagent's transcript starts, nested in the session it ran in.</summary>
/// <param name="Linked">Whether it was matched to the call that started it; an unmatched one is read after the session.</param>
public sealed record SubagentStartEntry(string SubagentKey, string? AgentType, string? Description, bool Linked) : ConversationEntry(null, false);

/// <summary>Where a subagent's transcript ends.</summary>
public sealed record SubagentEndEntry(string SubagentKey) : ConversationEntry(null, false);

/// <summary>What a call that starts a subagent asked for.</summary>
/// <param name="AgentType">The kind of subagent, for example <c>general-purpose</c>.</param>
/// <param name="Description">The short description the model gave it.</param>
public sealed record SubagentCall(string? AgentType, string? Description);

/// <summary>Reads transcript lines as a conversation; a harness whose lines it cannot read yields nothing.</summary>
public static class Conversations
{
    /// <summary>The conversation entries one line of a <paramref name="harness"/> transcript holds, in order.</summary>
    /// <remarks>Never throws for a line's content: a blank, malformed or unknown line yields nothing.</remarks>
    public static IEnumerable<ConversationEntry> Read(HarnessId harness, string line) =>
        harness.Value == ClaudeCodeTranscriptParser.Harness ? ClaudeCodeConversation.Read(line) : [];

    /// <summary>The key of the subagent transcript an agent id names in session <paramref name="sessionKey"/>.</summary>
    public static string SubagentKey(string sessionKey, string agentId) => $"{sessionKey}.agent-{agentId}";
}

/// <summary>Links tool results to the calls they answer, while a transcript is read in order.</summary>
/// <remarks>
/// Only the result of a call that ran a subagent names one (protostar-cli#121): an agent id on any other result is text that
/// happens to mention it, so it is cleared there.
/// </remarks>
public sealed class ConversationLinks
{
    private readonly Dictionary<string, ToolCallEntry> _calls = new(StringComparer.Ordinal);

    /// <summary><paramref name="read"/> as it should be shown, and the subagent call it answers when it is the result of one.</summary>
    public ConversationEntry Link(ConversationEntry read, out SubagentCall? subagent)
    {
        subagent = null;
        switch (read)
        {
            case ToolCallEntry call:
                _calls[call.Id] = call;
                return read;
            case ToolResultEntry { AgentId: not null } result:
                subagent = _calls.GetValueOrDefault(result.ToolUseId)?.Subagent;
                return subagent is null ? result with { AgentId = null } : read;
            default:
                return read;
        }
    }
}

/// <summary>Reads Claude Code's JSONL lines as conversation entries.</summary>
/// <remarks>
/// <para>
/// Read here: <c>user</c> lines (a typed prompt, or tool results) and <c>assistant</c> lines (text and tool calls). A
/// <c>user</c> line marked <c>isMeta</c> was injected by the harness, not typed, and thinking blocks are the model's private
/// reasoning, so neither is shown. Every other type and any line that is not valid JSON yield nothing, as in
/// <see cref="ClaudeCodeTranscriptParser"/>. Moved from the CLI's harness (ADR 0007), where <c>sessions show</c> and its local
/// MCP server read the same way.
/// </para>
/// <para>
/// A subagent links to its parent through the result of the call that started it: the <c>user</c> line carrying that
/// <c>tool_result</c> has <c>toolUseResult.agentId</c>, and the subagent's transcript key is
/// <c>&lt;session id&gt;.agent-&lt;agentId&gt;</c>. Versions that do not write <c>toolUseResult</c> still end the result text with
/// <c>agentId: &lt;id&gt;</c>, so the last such mention is used instead.
/// </para>
/// </remarks>
public static partial class ClaudeCodeConversation
{
    // The input fields that say what a call did, most telling first; a tool with none of them shows its first string.
    private static readonly string[] SummaryFields = ["command", "file_path", "notebook_path", "path", "pattern", "url", "query", "description", "prompt"];

    // Right to left: the id the harness appends ends the text, after anything the subagent itself said.
    [GeneratedRegex(@"agentId:\s*([A-Za-z0-9_-]{1,100})", RegexOptions.RightToLeft)]
    private static partial Regex AgentIdInText();

    /// <summary>The entries <paramref name="line"/> holds, in the order they happened.</summary>
    public static IEnumerable<ConversationEntry> Read(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return [];
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return [];
            return String(root, "type") switch
            {
                "user" => ReadUser(root),
                "assistant" => ReadAssistant(root),
                _ => [],
            };
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static List<ConversationEntry> ReadUser(JsonElement root)
    {
        var entries = new List<ConversationEntry>();
        if (root.TryGetProperty("isMeta", out var meta) && meta.ValueKind == JsonValueKind.True)
            return entries;
        var (at, sidechain) = (Timestamp(root), IsSidechain(root));
        switch (Content(root))
        {
            case { ValueKind: JsonValueKind.String } text when !string.IsNullOrWhiteSpace(text.GetString()):
                entries.Add(new PromptEntry(at, sidechain, text.GetString()!));
                break;
            case { ValueKind: JsonValueKind.Array } blocks:
                foreach (var block in blocks.EnumerateArray())
                {
                    switch (String(block, "type"))
                    {
                        case "text" when String(block, "text") is { Length: > 0 } typed && !string.IsNullOrWhiteSpace(typed):
                            entries.Add(new PromptEntry(at, sidechain, typed));
                            break;
                        case "tool_result":
                            var resultText = Text(block.TryGetProperty("content", out var c) ? c : default);
                            var isError = block.TryGetProperty("is_error", out var e) && e.ValueKind == JsonValueKind.True;
                            entries.Add(new ToolResultEntry(at, sidechain, String(block, "tool_use_id") ?? "", resultText, isError, AgentId(root, resultText)));
                            break;
                    }
                }
                break;
        }

        return entries;
    }

    private static List<ConversationEntry> ReadAssistant(JsonElement root)
    {
        var entries = new List<ConversationEntry>();
        var (at, sidechain) = (Timestamp(root), IsSidechain(root));
        switch (Content(root))
        {
            case { ValueKind: JsonValueKind.String } text when !string.IsNullOrWhiteSpace(text.GetString()):
                entries.Add(new ReplyEntry(at, sidechain, text.GetString()!));
                break;
            case { ValueKind: JsonValueKind.Array } blocks:
                foreach (var block in blocks.EnumerateArray())
                {
                    switch (String(block, "type"))
                    {
                        case "text" when String(block, "text") is { } reply && !string.IsNullOrWhiteSpace(reply):
                            entries.Add(new ReplyEntry(at, sidechain, reply));
                            break;
                        case "tool_use":
                            var input = block.TryGetProperty("input", out var i) ? i.Clone() : default;
                            var name = String(block, "name") ?? "tool";
                            // Task is the subagent tool's older name, Agent its newer one; both carry subagent_type.
                            var subagent = name is "Task" or "Agent" || input.ValueKind == JsonValueKind.Object && input.TryGetProperty("subagent_type", out _)
                                ? new SubagentCall(String(input, "subagent_type"), String(input, "description"))
                                : null;
                            entries.Add(new ToolCallEntry(at, sidechain, String(block, "id") ?? "", name, Summary(input), input, subagent));
                            break;
                    }
                }
                break;
        }

        return entries;
    }

    private static JsonElement Content(JsonElement root) =>
        root.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.Object &&
        message.TryGetProperty("content", out var content)
            ? content
            : default;

    // A result's content is a string, or blocks of which only the text ones are readable.
    private static string Text(JsonElement content)
    {
        if (content.ValueKind == JsonValueKind.String)
            return content.GetString()!;
        if (content.ValueKind != JsonValueKind.Array)
            return "";
        var text = new StringBuilder();
        foreach (var block in content.EnumerateArray())
        {
            if (String(block, "type") == "text" && String(block, "text") is { } part)
                text.Append(text.Length > 0 ? "\n" : "").Append(part);
        }

        return text.ToString();
    }

    private static string? AgentId(JsonElement root, string resultText)
    {
        if (root.TryGetProperty("toolUseResult", out var result) && String(result, "agentId") is { Length: > 0 } id)
            return id;
        var match = AgentIdInText().Match(resultText);
        return match.Success ? match.Groups[1].Value : null;
    }

    private static string Summary(JsonElement input)
    {
        if (input.ValueKind != JsonValueKind.Object)
            return "";
        var value = SummaryFields.Select(field => String(input, field)).FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))
            ?? input.EnumerateObject().Where(p => p.Value.ValueKind == JsonValueKind.String).Select(p => p.Value.GetString()).FirstOrDefault()
            ?? "";
        return string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }

    private static DateTimeOffset? Timestamp(JsonElement root) =>
        String(root, "timestamp") is { } text && DateTimeOffset.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, out var at) ? at : null;

    private static bool IsSidechain(JsonElement root) =>
        root.TryGetProperty("isSidechain", out var sidechain) && sidechain.ValueKind == JsonValueKind.True;

    private static string? String(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
