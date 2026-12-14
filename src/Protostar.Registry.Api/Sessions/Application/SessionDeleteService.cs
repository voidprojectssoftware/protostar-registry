using System.Diagnostics;
using Protostar.Registry.Api.Common;
using Protostar.Registry.Api.Identity;
using Protostar.Registry.Api.Infrastructure;

namespace Protostar.Registry.Api.Sessions;

/// <summary>Application service for what deleting a session removes, and for deleting one only when it is named by its whole id (ADR 0007, registry#134).</summary>
/// <remarks>
/// The one source of a session delete's facts (CLI ADR 0002 rule 4: title, project, machine, dates, size, subagents): the
/// HTTP preview the CLI's question reads, <c>preview_delete_session</c>, and what <c>delete_session</c> answers went. The
/// delete itself is <see cref="TranscriptService.DeleteAsync"/>, as the HTTP delete's, so it leaves the same marker and a
/// later upload of the session is refused.
/// </remarks>
public sealed class SessionDeleteService
{
    private readonly SessionHistoryService _history;
    private readonly TranscriptService _transcripts;

    public SessionDeleteService(SessionHistoryService history, TranscriptService transcripts)
    {
        _history = history;
        _transcripts = transcripts;
    }

    /// <summary>What deleting the session <paramref name="id"/> names would remove; <paramref name="id"/> may be the start of one, as get_session takes it.</summary>
    public async Task<DeleteStep<SessionLookup, SessionDeletePreview>> PreviewAsync(RegistryCaller caller, string? id, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<SessionDeleteService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Session).Caller(caller);
        try
        {
            return Record(activity, Preview(await _history.FindAsync(caller, id, cancellationToken)));
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    /// <summary>What deleting the session with exactly that harness and key would remove, as the HTTP API names one.</summary>
    public async Task<DeleteStep<SessionLookup, SessionDeletePreview>> PreviewAsync(
        RegistryCaller caller, string harness, string key, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<SessionDeleteService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Session).Caller(caller);
        try
        {
            var step = Preview(await _transcripts.GetAsync(caller, harness, key, cancellationToken) is { Failure: TranscriptFailure.None, Value: var found }
                ? SessionLookup.Found(found.View, found.Subagents)
                : SessionLookup.NotFound(key));
            return Record(activity, step);
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    /// <summary>What deleting the session with the registry id <paramref name="id"/> (ADR 0009) would remove.</summary>
    public async Task<DeleteStep<SessionLookup, SessionDeletePreview>> PreviewAsync(RegistryCaller caller, Guid id, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<SessionDeleteService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Session, id).Caller(caller);
        try
        {
            return Record(activity, await _transcripts.LocateAsync(caller, id, cancellationToken) is { } at
                ? await PreviewAsync(caller, at.Harness, at.Key, cancellationToken)
                : Preview(SessionLookup.NotFound(id.ToString())));
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    /// <summary>Deletes the session <paramref name="id"/> names when <paramref name="confirm"/> is its whole id; answers what went.</summary>
    /// <param name="confirm">The session's whole id, ignoring case as the CLI's <c>--yes</c> does; the start of it is refused.</param>
    public async Task<DeleteStep<SessionLookup, SessionDeletePreview>> DeleteAsync(
        RegistryCaller caller, string? id, string? confirm, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<SessionDeleteService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Session).Caller(caller);
        try
        {
            var preview = Preview(await _history.FindAsync(caller, id, cancellationToken));
            if (preview.Preview is not { } goes)
                return Record(activity, preview);
            if (DeleteConfirmation.Problem(goes.Confirm, confirm, ignoreCase: true) is { } problem)
                return Record(activity, preview with { Preview = null, Refusal = DeleteRefusal.NotConfirmed, Message = problem });

            var deleted = await _transcripts.DeleteAsync(caller, goes.Harness, goes.Id, cancellationToken);
            return Record(activity, deleted.Failure == TranscriptFailure.None
                ? preview
                : preview with { Preview = null, Refusal = deleted.Failure == TranscriptFailure.NotFound ? DeleteRefusal.NotFound : DeleteRefusal.NotAllowed, Message = deleted.Message });
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    // Tags the span with the session a preview or delete found and how it ended: a lookup that found nothing carries the
    // lookup's own outcome as its refusal.
    private static DeleteStep<SessionLookup, SessionDeletePreview> Record(Activity? activity, DeleteStep<SessionLookup, SessionDeletePreview> step)
    {
        if (step.Find.Session is { } session)
            activity.ResourceId(session.Transcript.Id).Project(session.Transcript.ProjectId).Machine(session.Transcript.MachineId);
        if (step.Refusal != DeleteRefusal.None)
            activity.Refused(step.Refusal);
        else if (step.Preview is null)
            activity.Refused(step.Find.Outcome);
        else
            activity.Outcome(ProtostarOutcome.Ok);
        return step;
    }

    private static DeleteStep<SessionLookup, SessionDeletePreview> Preview(SessionLookup lookup)
    {
        if (lookup.Session is not { } session)
            return DeleteStep<SessionLookup, SessionDeletePreview>.NotFound(lookup);
        if (session.Transcript.Kind != TranscriptKind.Session)
            return DeleteStep<SessionLookup, SessionDeletePreview>.Refused(
                lookup, DeleteRefusal.NotAllowed,
                $"{session.Transcript.Key.Value} is a subagent, and a subagent is deleted with its session. Delete the session {session.Transcript.ParentKey?.Value} instead.");
        return new(lookup, SessionDeletePreview.Of(session, lookup.Subagents));
    }
}

/// <summary>What deleting a session removes and what stays: the delete preview the CLI's question and <c>delete_session</c> share.</summary>
/// <param name="Id">The session's whole id (its key).</param>
/// <param name="Harness">The harness that wrote it.</param>
/// <param name="Confirm">What <c>confirm</c> must be to delete it: its whole id.</param>
/// <param name="Title">Its title, or its first prompt, redacted; <c>null</c> when it has neither.</param>
/// <param name="ProjectId">Its project.</param>
/// <param name="Project">That project's name.</param>
/// <param name="MachineId">The machine it was backed up from.</param>
/// <param name="MachineName">That machine's name.</param>
/// <param name="StartedAt">When it started.</param>
/// <param name="LastActivityAt">When it was last active.</param>
/// <param name="Bytes">The stored size of the session and its subagents' transcripts, in bytes, all of which goes.</param>
/// <param name="Subagents">How many subagent transcripts go with it.</param>
/// <param name="Goes">What the delete removes, in a sentence.</param>
/// <param name="Stays">What it leaves, in a sentence or two.</param>
/// <param name="RegistryId">The id the registry gave the session (ADR 0009), which <c>/v1/transcripts/{id}</c> takes; <c>Id</c> is its key, as the MCP session tools name it.</param>
public sealed record SessionDeletePreview(
    string Id, string Harness, string Confirm, string? Title, Guid? ProjectId, string? Project, Guid MachineId, string? MachineName,
    DateTimeOffset? StartedAt, DateTimeOffset? LastActivityAt, long Bytes, int Subagents, string Goes, string Stays, Guid RegistryId)
{
    internal static SessionDeletePreview Of(TranscriptView session, IReadOnlyList<TranscriptView> subagents)
    {
        var t = session.Transcript;
        var subagentWords = subagents.Count == 1 ? "its 1 subagent transcript" : $"its {subagents.Count} subagent transcripts";
        return new(
            t.Key.Value, t.Harness.Value, t.Key.Value, session.Title, t.ProjectId, session.ProjectName, t.MachineId, session.Machine?.Name,
            t.Summary.StartedAt, t.Summary.LastActivityAt, t.Length + subagents.Sum(s => s.Transcript.Length), subagents.Count,
            $"The session {t.Key.Value} goes from the registry for good, with {subagentWords}, their search entries and their stored content; " +
            "it cannot be undone.",
            "Transcripts on machines are not deleted, and no machine backs the session up again: the registry keeps only its id, and refuses " +
            "an upload of it. Backups of the registry made before the delete still hold it.",
            t.Id);
    }
}
