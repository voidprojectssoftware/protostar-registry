using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Protostar.Registry.Api.Common;
using Protostar.Registry.Api.Mcp;

namespace Protostar.Registry.Api.Sessions;

/// <summary>The session tools of the MCP endpoint: list, read, and what a session used. Each maps its arguments to <see cref="SessionHistoryService"/> and shapes the answer.</summary>
/// <remarks>
/// Names, arguments and result fields are those of the CLI's local server (<c>protostar mcp</c>), which these replace (ADR
/// 0007); a refusal is the registry's problem type instead of the CLI's error code.
/// </remarks>
[McpServerToolType]
public sealed class SessionTools
{
    /// <summary>The most characters of one text field of a message (a prompt, a reply, a tool result or input); a longer one is cut.</summary>
    public const int MaxFieldChars = 4_000;

    private readonly SessionHistoryService _history;
    private readonly SessionDeleteService _deletes;

    public SessionTools(SessionHistoryService history, SessionDeleteService deletes)
    {
        _history = history;
        _deletes = deletes;
    }

    [McpServerTool(Name = "preview_delete_session", Title = "Preview deleting a session", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Say what delete_session would remove, changing nothing: id, key, harness, title, projectId, project, machineId, machineName, " +
        "startedAt, lastActivityAt, bytes (the session's and its subagents' stored size), subagents (how many go with it), goes and stays (in " +
        "words), and confirm, the session's whole key, which delete_session needs. Show it to the developer before deleting. A subagent is refused: " +
        "it goes with its session.")]
    public async Task<CallToolResult> PreviewDeleteSessionAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("The session's id, its key, or enough of its key's start to name one session; an id wins over a key that is the same.")] string id,
        CancellationToken cancellationToken = default) =>
        DeleteResult.Preview(await _deletes.PreviewAsync(McpEndpoint.Caller(context), id, cancellationToken), Refusal, SessionProblemTypes.UnknownTranscript);

    [McpServerTool(Name = "delete_session", Title = "Delete a session", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false)]
    [Description("Delete one backed-up session from the registry for good, with its subagents, their search entries and their stored content. " +
        "It cannot be undone. Transcripts on machines are not deleted, and no machine backs the session up again: the registry keeps only its " +
        "key. Call preview_delete_session first and show the developer what goes. Refused, with nothing changed, unless confirm is the " +
        "session's whole key. Answers deleted: true with what went.")]
    public async Task<CallToolResult> DeleteSessionAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("The session's id, its key, or enough of its key's start to name one session; an id wins over a key that is the same.")] string id,
        [Description("The session's whole key, exactly as preview_delete_session's confirm gives it. The start of it is refused.")] string confirm,
        CancellationToken cancellationToken = default) =>
        DeleteResult.Deleted(await _deletes.DeleteAsync(McpEndpoint.Caller(context), id, confirm, cancellationToken), Refusal, SessionProblemTypes.UnknownTranscript);

    [McpServerTool(Name = "list_sessions", Title = "List sessions", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("List the developer's backed-up sessions from every machine, newest activity first: id (the registry's id for the session, for get_session), " +
        "key (the harness's own key for it, which get_session also takes), title, firstPrompt, " +
        "project, machineName, gitBranch, startedAt, lastActivityAt, message counts and subagentCount. When the list is too long for one answer, " +
        "omitted says how many were left out: narrow it with project, machine or since.")]
    public async Task<CallToolResult> ListSessionsAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("Only sessions in this project: its name or id, or text in its name or origin (for example the repo name). Text that fits several projects is refused with them as candidates.")] string? project = null,
        [Description("Only sessions from this machine id (a UUID, as machineId shows it).")] string? machine = null,
        [Description("Only sessions active on or after this date or time, ISO 8601 (for example 2026-11-01).")] string? since = null,
        [Description("How many sessions, 1 to 100. Defaults to 25.")] int limit = 25,
        CancellationToken cancellationToken = default)
    {
        var listed = await _history.ListAsync(McpEndpoint.Caller(context), project, machine, since, limit, cancellationToken);
        if (listed.ProjectRefused is { } refused)
            return WriteResult.ProjectRefusal(refused);
        return listed.Value is { } sessions
            ? ToolResult.Ok(ToolResult.Fitted("sessions", [.. sessions.Select(Record)]))
            : ToolResult.Invalid(listed.Message!);
    }

    [McpServerTool(Name = "get_session", Title = "Read a session", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Read a backed-up session as a conversation, in order, with secrets redacted: prompts, replies and tool calls (with full, also tool " +
        "inputs and results, and each subagent's conversation nested where it ran). Each message has an index, and the transcript it is in as " +
        "transcriptId (the registry's id: the session's, or a subagent's) and transcriptKey (its harness key). A long session comes in pages: " +
        "when nextOffset is present, call again with offset set to it. A field longer than 4,000 characters is cut, and its message has truncated: true.")]
    public async Task<CallToolResult> GetSessionAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("The session's id, its key, or enough of its key's start to name one session; an id wins over a key that is the same. A subagent's id or full key works too.")] string id,
        [Description("Also tool inputs and results, and subagents' conversations. Defaults to false.")] bool full = false,
        [Description("The index of the first message to return, from a previous page's nextOffset. Defaults to 0.")] int offset = 0,
        CancellationToken cancellationToken = default)
    {
        var read = await _history.ReadAsync(McpEndpoint.Caller(context), id, full, offset, cancellationToken);
        if (read.Lookup.Session is not { } session)
            return Refusal(read.Lookup);

        var harness = session.Transcript.Harness.Value;
        var page = await ToolResult.PageAsync(
            read.Messages, (index, shown) => Message(index, shown, harness, full), ToolResult.MaxChars - ToolResult.EnvelopeChars, cancellationToken);
        var answer = new JsonObject { ["session"] = Record(session), ["offset"] = offset, ["messages"] = page.Items };
        if (page.NextOffset is { } next)
            answer["nextOffset"] = next;
        return ToolResult.Ok(answer);
    }

    [McpServerTool(Name = "get_session_skills", Title = "Skills a session used", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("List the skills a backed-up session used (its subagents' included), earliest first used first, so the same approach can be " +
        "repeated with the same skills: name, uses, firstUsedAt, lastUsedAt, and the registry skill it matched (skillId) with the version " +
        "inferred from when versions were pushed (version, versionInferred). deleted: true for a skill since deleted from the registry.")]
    public async Task<CallToolResult> GetSessionSkillsAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("The session's id, its key, or enough of its key's start to name one session; an id wins over a key that is the same.")] string id,
        CancellationToken cancellationToken = default)
    {
        var used = await _history.GetSkillsAsync(McpEndpoint.Caller(context), id, cancellationToken);
        return used.Lookup.Session is { } session
            ? ToolResult.Ok(new JsonObject
            {
                ["session"] = Record(session),
                ["skills"] = new JsonArray([.. used.Uses.Select(s => ToolResult.Node(TranscriptSkillResponse.From(s)))]),
            })
            : Refusal(used.Lookup);
    }

    [McpServerTool(Name = "get_session_agents", Title = "Agents a session used", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("List the developer's custom agents a backed-up session delegated to (its subagents' included), earliest first used first, so " +
        "the work can be delegated the same way again: name (as the session called it), currentName (the agent's name now, which get_agent " +
        "takes; it differs once the agent was renamed), uses, firstUsedAt, lastUsedAt, agentId, projectId (absent for a personal agent), and the " +
        "version inferred from when versions were pushed (version, versionInferred). deleted: true for an agent since deleted from the registry. " +
        "Built-in and plugin agent types are never listed.")]
    public async Task<CallToolResult> GetSessionAgentsAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("The session's id, its key, or enough of its key's start to name one session; an id wins over a key that is the same.")] string id,
        CancellationToken cancellationToken = default)
    {
        var used = await _history.GetAgentsAsync(McpEndpoint.Caller(context), id, cancellationToken);
        return used.Lookup.Session is { } session
            ? ToolResult.Ok(new JsonObject
            {
                ["session"] = Record(session),
                ["agents"] = new JsonArray([.. used.Uses.Select(a => ToolResult.Node(TranscriptAgentResponse.From(a)))]),
            })
            : Refusal(used.Lookup);
    }

    // The session as list_sessions shows it: the CLI's record, the registry's own fields with `id` first.
    private static JsonNode Record(TranscriptView view)
    {
        var t = TranscriptResponse.From(view);
        return ToolResult.Node(new SessionRecord(
            t.Id, t.Harness, t.Key, t.Kind, t.ParentKey, t.Title, t.FirstPrompt, t.ProjectId, t.Project, t.ProjectSubpath, t.WorkingDirectory,
            t.GitBranch, t.MachineId, t.MachineName, t.SourcePath, t.StartedAt, t.LastActivityAt, t.UserMessages, t.AssistantMessages, t.Length,
            t.SubagentCount, t.Provenance));
    }

    // `Id` is the registry's id for the session (ADR 0009) and `Key` the harness's key for it, as in the HTTP API and the CLI's
    // `sessions --json` record.
    private sealed record SessionRecord(
        Guid Id, string Harness, string Key, TranscriptKind Kind, string? ParentKey, string? Title, string? FirstPrompt, Guid? ProjectId,
        string? Project, string? ProjectSubpath, string? WorkingDirectory, string? GitBranch, Guid MachineId, string? MachineName, string SourcePath,
        DateTimeOffset? StartedAt, DateTimeOffset? LastActivityAt, int UserMessages, int AssistantMessages, long Length, int SubagentCount,
        Provenance? Provenance);

    private static CallToolResult Refusal(SessionLookup lookup) => lookup.Outcome switch
    {
        SessionLookupOutcome.Invalid => ToolResult.Invalid(lookup.Message!),
        SessionLookupOutcome.Ambiguous => ToolResult.Problem(
            SessionProblemTypes.AmbiguousSession, lookup.Message!, StatusCodes.Status409Conflict,
            new JsonObject { ["candidates"] = new JsonArray([.. lookup.Candidates.Select(Candidate)]) }),
        _ => ToolResult.Problem(SessionProblemTypes.UnknownTranscript, lookup.Message!, StatusCodes.Status404NotFound),
    };

    private static JsonNode Candidate(TranscriptView view)
    {
        var node = new JsonObject { ["id"] = view.Transcript.Id, ["key"] = view.Transcript.Key.Value, ["harness"] = view.Transcript.Harness.Value };
        if (view.Title is { } title)
            node["title"] = title;
        if (view.Transcript.Summary.LastActivityAt is { } at)
            node["lastActivityAt"] = at;
        return node;
    }

    // One message as get_session shows it: `index` first, then the CLI's `sessions show --json` record, each long text field cut.
    private static JsonObject Message(int index, ShownEntry shown, string harness, bool full)
    {
        var record = new JsonObject { ["index"] = index, ["type"] = null, ["transcriptId"] = shown.TranscriptId, ["transcriptKey"] = shown.TranscriptKey, ["harness"] = harness };
        if (shown.Entry.At is { } at)
            record["at"] = at;
        if (shown.Entry.Sidechain)
            record["sidechain"] = true;
        switch (shown.Entry)
        {
            case PromptEntry prompt:
                (record["type"], record["text"]) = ("prompt", prompt.Text);
                break;
            case ReplyEntry reply:
                (record["type"], record["text"]) = ("reply", reply.Text);
                break;
            case ToolCallEntry call:
                (record["type"], record["tool"], record["toolUseId"], record["summary"]) = ("toolCall", call.Name, call.Id, call.Summary);
                if (call.Subagent?.AgentType is { } type)
                    record["agentType"] = type;
                if (call.Subagent?.Description is { } description)
                    record["description"] = description;
                if (full && call.Input.ValueKind != JsonValueKind.Undefined)
                    record["input"] = JsonNode.Parse(call.Input.GetRawText());
                break;
            case ToolResultEntry result:
                (record["type"], record["toolUseId"], record["text"], record["isError"]) = ("toolResult", result.ToolUseId, result.Text, result.IsError);
                if (result.AgentId is { } agentId)
                    record["agentId"] = agentId;
                break;
            case SubagentStartEntry start:
                (record["type"], record["linked"]) = ("subagentStart", start.Linked);
                if (start.AgentType is { } agentType)
                    record["agentType"] = agentType;
                if (start.Description is { } startDescription)
                    record["description"] = startDescription;
                break;
            case SubagentEndEntry:
                record["type"] = "subagentEnd";
                break;
        }

        return Shorten(record);
    }

    // The record with each long text cut to MaxFieldChars and marked; a long tool input becomes its cut JSON text.
    private static JsonObject Shorten(JsonObject record)
    {
        foreach (var name in new[] { "text", "summary" })
        {
            if (record[name] is JsonValue value && value.TryGetValue<string>(out var text) && text.Length > MaxFieldChars)
            {
                record[name] = text[..MaxFieldChars];
                record["truncated"] = true;
            }
        }

        if (record["input"] is { } input && ToolResult.Serialize(input) is { Length: > MaxFieldChars } raw)
        {
            record["input"] = raw[..MaxFieldChars];
            record["truncated"] = true;
        }

        return record;
    }
}
