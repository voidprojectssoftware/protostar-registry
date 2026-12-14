using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Protostar.Registry.Api.Identity;
using Protostar.Registry.Api.Infrastructure;
using Protostar.Registry.Api.Projects;

namespace Protostar.Registry.Api.Sessions;

/// <summary>Application service for reading sessions the way an agent asks for them: by an id or the start of one, as a conversation.</summary>
/// <remarks>
/// <para>
/// The rules the CLI's local MCP server and <c>sessions show</c> applied on the client move here (ADR 0007): finding a session
/// from the start of its id, nesting each subagent's conversation where it ran, and the argument limits an agent works
/// within. Every read is the caller's own and redacted.
/// </para>
/// <para>
/// A page of a conversation is read from the start of the transcript and skipped to its offset (CLI ADR 0001's re-read),
/// now in process instead of over HTTP. A transcript is stored as compressed chunks, one per append, so a byte range inside one
/// means nothing, and which chunk holds message <c>n</c> depends on <c>full</c> and on where subagents nest. Reading stops
/// at the end of the page, so the chunks after it are never fetched.
/// </para>
/// </remarks>
public sealed class SessionHistoryService
{
    /// <summary>The most sessions one listing returns to an agent.</summary>
    public const int MaxListLimit = 100;

    /// <summary>The most candidates an ambiguous id lists; past it, more of the id is needed anyway.</summary>
    public const int MaxCandidates = 10;

    private readonly RegistryDbContext _db;
    private readonly TranscriptService _transcripts;
    private readonly ProjectService _projects;

    public SessionHistoryService(RegistryDbContext db, TranscriptService transcripts, ProjectService projects)
    {
        _db = db;
        _transcripts = transcripts;
        _projects = projects;
    }

    /// <summary>The caller's sessions, newest activity first, filtered as an agent asks, or why the arguments were refused.</summary>
    /// <param name="project">A project by <see cref="ProjectReference"/>'s rule; one it does not name refuses with <see cref="TranscriptResult{T}.ProjectRefused"/>.</param>
    /// <param name="machine">A machine id, as text.</param>
    /// <param name="since">Only sessions active on or after this ISO 8601 date or time.</param>
    /// <param name="limit">1 to <see cref="MaxListLimit"/>.</param>
    public async Task<TranscriptResult<IReadOnlyList<TranscriptView>>> ListAsync(
        RegistryCaller caller, string? project, string? machine, string? since, int limit, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<SessionHistoryService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Session).Caller(caller);
        try
        {
            var result = await ListCoreAsync(caller, project, machine, since, limit, cancellationToken);
            if (result.Value is { } sessions)
                activity.Items(sessions.Count).Outcome(ProtostarOutcome.Ok);
            else
                activity.Refused(result.Failure);
            return result;
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    private async Task<TranscriptResult<IReadOnlyList<TranscriptView>>> ListCoreAsync(
        RegistryCaller caller, string? project, string? machine, string? since, int limit, CancellationToken cancellationToken)
    {
        Guid? machineId = null;
        if (machine is not null)
        {
            if (!Guid.TryParse(machine, out var parsed))
                return TranscriptResult<IReadOnlyList<TranscriptView>>.Invalid("machine must be a machine id (a UUID).");
            machineId = parsed;
        }
        if (limit is < 1 or > MaxListLimit)
            return TranscriptResult<IReadOnlyList<TranscriptView>>.Invalid($"limit must be 1 to {MaxListLimit}.");

        // One project by the registry's rule (registry#133): text several projects share is refused with them, never a union.
        if (!string.IsNullOrWhiteSpace(project))
        {
            var find = await _projects.FindAsync(caller, project, cancellationToken);
            if (find.Outcome != ProjectFindOutcome.Found)
                return TranscriptResult<IReadOnlyList<TranscriptView>>.Invalid(find.Message!) with { ProjectRefused = find };
            project = find.Project!.ProjectId.ToString();
        }

        return await _transcripts.ListAsync(
            caller, new TranscriptListRequest(TranscriptKind.Session, null, machineId, project, since, null, limit, null), cancellationToken);
    }

    /// <summary>
    /// The transcript <paramref name="id"/> names: the registry's id for it (ADR 0009), a whole key (a subagent's included), or the start of
    /// one session's key.
    /// </summary>
    /// <remarks>
    /// The registry's id is tried first, then a whole key, each found directly. Anything else is matched, ignoring case, against the start of the caller's session keys,
    /// newest first: one match is found, several are <see cref="SessionLookupOutcome.Ambiguous"/> with up to
    /// <see cref="MaxCandidates"/> candidates. A start shorter than <see cref="TranscriptKeyPrefix.MinLength"/> characters is
    /// refused, as the transcript listing's <c>keyPrefix</c> is.
    /// </remarks>
    public async Task<SessionLookup> FindAsync(RegistryCaller caller, string? id, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(id))
            return SessionLookup.Invalid("id is required: a session's id or key, from list_sessions or search.");
        id = id.Trim();

        // The registry's own id for the transcript (ADR 0009) wins: a Claude Code key is a GUID too, and the id is what every answer gives
        // as `id`. A GUID that is none of the caller's ids is then read as a key.
        if (Guid.TryParse(id, out var registryId) && await _transcripts.GetByIdAsync(caller, registryId, cancellationToken) is { Failure: TranscriptFailure.None, Value: var byId })
            return SessionLookup.Found(byId.View, byId.Subagents);

        if (TranscriptKey.TryCreate(id, out var key))
        {
            var exact = await _db.Transcripts.AsNoTracking()
                .Where(t => t.OwnerId == caller.UserId && t.Key == key)
                .Select(t => t.Harness)
                .ToListAsync(cancellationToken);
            if (exact.Count > 0)
            {
                var opened = new List<(TranscriptView View, IReadOnlyList<TranscriptView> Subagents)>();
                foreach (var harness in exact)
                {
                    if (await _transcripts.GetAsync(caller, harness.Value, id, cancellationToken) is { Failure: TranscriptFailure.None, Value: var found })
                        opened.Add(found);
                }
                if (opened.Count == 1)
                    return SessionLookup.Found(opened[0].View, opened[0].Subagents);
                if (opened.Count > 1)
                    return SessionLookup.Ambiguous(id, [.. opened.Select(o => o.View)]);
            }
        }

        if (!TranscriptKeyPrefix.TryCreate(id, out _))
        {
            return SessionLookup.Invalid(
                $"'{id}' is not a session id, and the start of one needs at least {TranscriptKeyPrefix.MinLength} of its characters " +
                "(letters, digits, '.', '_' or '-').");
        }

        var listed = await _transcripts.ListAsync(
            caller, new TranscriptListRequest(TranscriptKind.Session, null, null, null, null, null, MaxCandidates + 1, id), cancellationToken);
        var matches = listed.Value ?? [];
        if (matches.Count == 0)
            return SessionLookup.NotFound(id);
        if (matches.Count > 1)
            return SessionLookup.Ambiguous(id, [.. matches.Take(MaxCandidates)]);

        var match = matches[0].Transcript;
        return await _transcripts.GetAsync(caller, match.Harness.Value, match.Key.Value, cancellationToken) is { Failure: TranscriptFailure.None, Value: var one }
            ? SessionLookup.Found(one.View, one.Subagents)
            : SessionLookup.NotFound(id);
    }

    /// <summary>The skills the session <paramref name="id"/> names used, its subagents' included; empty unless it was found.</summary>
    public async Task<SessionUses<SessionSkill>> GetSkillsAsync(RegistryCaller caller, string? id, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<SessionHistoryService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Session).Caller(caller);
        try
        {
            var uses = await GetSkillsCoreAsync(caller, id, cancellationToken);
            Record(activity, uses.Lookup).Items(uses.Uses.Count);
            return uses;
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    private async Task<SessionUses<SessionSkill>> GetSkillsCoreAsync(RegistryCaller caller, string? id, CancellationToken cancellationToken)
    {
        var lookup = await FindAsync(caller, id, cancellationToken);
        if (lookup.Session is not { } session)
            return new SessionUses<SessionSkill>(lookup, []);
        var skills = await _transcripts.GetSkillsAsync(caller, session.Transcript.Harness.Value, session.Transcript.Key.Value, cancellationToken);
        return new SessionUses<SessionSkill>(lookup, skills.Value.Skills ?? []);
    }

    /// <summary>The caller's custom agents the session <paramref name="id"/> names delegated to, its subagents' included; empty unless it was found.</summary>
    public async Task<SessionUses<SessionAgent>> GetAgentsAsync(RegistryCaller caller, string? id, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<SessionHistoryService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Session).Caller(caller);
        try
        {
            var uses = await GetAgentsCoreAsync(caller, id, cancellationToken);
            Record(activity, uses.Lookup).Items(uses.Uses.Count);
            return uses;
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    private async Task<SessionUses<SessionAgent>> GetAgentsCoreAsync(RegistryCaller caller, string? id, CancellationToken cancellationToken)
    {
        var lookup = await FindAsync(caller, id, cancellationToken);
        if (lookup.Session is not { } session)
            return new SessionUses<SessionAgent>(lookup, []);
        var agents = await _transcripts.GetAgentsAsync(caller, session.Transcript.Harness.Value, session.Transcript.Key.Value, cancellationToken);
        return new SessionUses<SessionAgent>(lookup, agents.Value.Agents ?? []);
    }

    /// <summary>The session <paramref name="id"/> names and its conversation from message <paramref name="offset"/> on, read as it is consumed.</summary>
    /// <param name="full">
    /// Also tool results, the lines of subagents written into the session's own file, and each subagent's transcript, nested
    /// right after the result of the call that started it. Without it, tool calls are listed but nothing they returned.
    /// </param>
    /// <param name="offset">The index of the first message wanted: 0 or more.</param>
    /// <remarks>
    /// Each message carries its index in the whole conversation, so the next page starts at the first one not taken. The span
    /// covers the lookup only: the messages are read as the caller consumes them, after this method returns.
    /// </remarks>
    public async Task<SessionConversation> ReadAsync(RegistryCaller caller, string? id, bool full, int offset, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<SessionHistoryService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Session).Caller(caller);
        try
        {
            var conversation = await ReadCoreAsync(caller, id, full, offset, cancellationToken);
            Record(activity, conversation.Lookup);
            return conversation;
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    private async Task<SessionConversation> ReadCoreAsync(RegistryCaller caller, string? id, bool full, int offset, CancellationToken cancellationToken)
    {
        if (offset < 0)
            return new SessionConversation(SessionLookup.Invalid("offset must be 0 or more."), Empty());
        var lookup = await FindAsync(caller, id, cancellationToken);
        return lookup.Session is { } session
            ? new SessionConversation(lookup, Indexed(ReadAsync(caller, session, lookup.Subagents, full, cancellationToken), offset, cancellationToken))
            : new SessionConversation(lookup, Empty());
    }

    // Tags the span with the session a lookup found, or why it found none.
    private static Activity? Record(Activity? activity, SessionLookup lookup)
    {
        if (lookup.Session is { } session)
        {
            activity.ResourceId(session.Transcript.Id).Project(session.Transcript.ProjectId).Machine(session.Transcript.MachineId)
                .Outcome(ProtostarOutcome.Ok);
        }
        else
            activity.Refused(lookup.Outcome);
        return activity;
    }

    private static async IAsyncEnumerable<(int Index, ShownEntry Entry)> Indexed(
        IAsyncEnumerable<ShownEntry> entries, int offset, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var index = 0;
        await foreach (var entry in entries.WithCancellation(cancellationToken))
        {
            if (index >= offset)
                yield return (index, entry);
            index++;
        }
    }

    private static async IAsyncEnumerable<(int Index, ShownEntry Entry)> Empty()
    {
        await Task.CompletedTask;
        yield break;
    }

    private async IAsyncEnumerable<ShownEntry> ReadAsync(
        RegistryCaller caller, TranscriptView session, IReadOnlyList<TranscriptView> subagents, bool full,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var transcript = session.Transcript;
        var key = transcript.Key.Value;
        var unread = full ? subagents.ToDictionary(s => s.Transcript.Key.Value, StringComparer.Ordinal) : [];
        var links = new ConversationLinks();
        await foreach (var line in LinesAsync(caller, transcript, cancellationToken))
        {
            foreach (var read in Conversations.Read(transcript.Harness, line))
            {
                if (!full && (read is ToolResultEntry || read.Sidechain))
                    continue;

                var entry = links.Link(read, out var call);
                yield return new ShownEntry(transcript.Id, key, entry.Sidechain ? 1 : 0, entry);

                if (entry is ToolResultEntry { AgentId: { } agentId } && unread.Remove(Conversations.SubagentKey(key, agentId), out var ran))
                {
                    await foreach (var nested in SubagentAsync(caller, ran, call, linked: true, cancellationToken))
                        yield return nested;
                }
            }
        }

        // Subagents no call result named (a version that recorded no agent id, or a session cut short) still show, after it.
        foreach (var subagent in unread.Values.OrderBy(s => s.Transcript.Summary.StartedAt))
        {
            await foreach (var nested in SubagentAsync(caller, subagent, null, linked: false, cancellationToken))
                yield return nested;
        }
    }

    private async IAsyncEnumerable<ShownEntry> SubagentAsync(
        RegistryCaller caller, TranscriptView subagent, SubagentCall? call, bool linked, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var key = subagent.Transcript.Key.Value;
        yield return new ShownEntry(subagent.Transcript.Id, key, 1, new SubagentStartEntry(key, call?.AgentType, call?.Description ?? subagent.Title, linked));
        var links = new ConversationLinks();
        await foreach (var line in LinesAsync(caller, subagent.Transcript, cancellationToken))
        {
            foreach (var entry in Conversations.Read(subagent.Transcript.Harness, line))
                yield return new ShownEntry(subagent.Transcript.Id, key, 1, links.Link(entry, out _));
        }

        yield return new ShownEntry(subagent.Transcript.Id, key, 1, new SubagentEndEntry(key));
    }

    private async IAsyncEnumerable<string> LinesAsync(RegistryCaller caller, Transcript transcript, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (await _transcripts.OpenAsync(caller, transcript.Harness.Value, transcript.Key.Value, cancellationToken) is not { } opened)
            yield break;
        await foreach (var line in _transcripts.ReadRedactedLinesAsync(opened.Chunks, cancellationToken))
            yield return line;
    }
}

/// <summary>Whether <see cref="SessionHistoryService.FindAsync"/> found the session it was asked for.</summary>
public enum SessionLookupOutcome
{
    Found,

    /// <summary>The id was missing or could not name a session; <see cref="SessionLookup.Message"/> says why.</summary>
    Invalid,

    /// <summary>No transcript has that key, and no session key starts with it.</summary>
    NotFound,

    /// <summary>More than one session key starts with it; <see cref="SessionLookup.Candidates"/> lists them.</summary>
    Ambiguous,
}

/// <summary>The result of looking a session up by an id or the start of one.</summary>
/// <param name="Session">The transcript found.</param>
/// <param name="Subagents">For a session found, its subagents, earliest first.</param>
/// <param name="Candidates">For <see cref="SessionLookupOutcome.Ambiguous"/>, the matches, newest first.</param>
public sealed record SessionLookup(
    SessionLookupOutcome Outcome, string? Message, TranscriptView? Session, IReadOnlyList<TranscriptView> Subagents, IReadOnlyList<TranscriptView> Candidates)
{
    public static SessionLookup Found(TranscriptView session, IReadOnlyList<TranscriptView> subagents) =>
        new(SessionLookupOutcome.Found, null, session, subagents, []);

    public static SessionLookup Invalid(string message) => new(SessionLookupOutcome.Invalid, message, null, [], []);

    public static SessionLookup NotFound(string id) =>
        new(SessionLookupOutcome.NotFound, $"No backed-up session matches '{id}'. Use search or list_sessions to find its id.", null, [], []);

    public static SessionLookup Ambiguous(string id, IReadOnlyList<TranscriptView> candidates) =>
        new(SessionLookupOutcome.Ambiguous, $"'{id}' matches more than one session. Give more of the id.", null, [], candidates);
}

/// <summary>What a session used, and the lookup that found it.</summary>
/// <param name="Uses">Earliest first used first; empty unless the session was found.</param>
public sealed record SessionUses<T>(SessionLookup Lookup, IReadOnlyList<T> Uses);

/// <summary>A session and its conversation, read as it is consumed.</summary>
/// <param name="Messages">From the offset asked for on, each with its index in the whole conversation; empty unless the session was found.</param>
public sealed record SessionConversation(SessionLookup Lookup, IAsyncEnumerable<(int Index, ShownEntry Entry)> Messages);

/// <summary>One entry of a read conversation, and where it sits.</summary>
/// <param name="TranscriptId">The id of the transcript the entry came from (ADR 0009): the session's, or a subagent's.</param>
/// <param name="TranscriptKey">That transcript's harness key.</param>
/// <param name="Depth">0 for the session itself, 1 inside a subagent.</param>
public sealed record ShownEntry(Guid TranscriptId, string TranscriptKey, int Depth, ConversationEntry Entry);
