namespace Protostar.Registry.Api.Sessions;

/// <summary>What the registry keeps of a session its owner deleted: the session's id and when it went, nothing else.</summary>
/// <remarks>
/// <para>
/// Every client treats a session the registry does not hold as lost and sends it again: the capture hooks, a push, and a
/// push that verifies its backups, from this machine or from one that lost its record of what it sent. Without this
/// marker a deleted session would come back with the next of them. With it, registering the session or any of its
/// subagents is refused as deleted, and a lookup answers that it was deleted rather than that it is unknown.
/// </para>
/// <para>
/// Only the key is kept, never a title, a path or a line of content, so the marker holds nothing the delete was meant
/// to remove. A subagent is covered through its session's key, which it names as its parent.
/// </para>
/// </remarks>
public sealed class DeletedTranscript
{
    private DeletedTranscript()
    {
    }

    public Guid OwnerId { get; private set; }

    public HarnessId Harness { get; private set; } = default!;

    /// <summary>The deleted session's key.</summary>
    public TranscriptKey Key { get; private set; } = default!;

    public DateTimeOffset DeletedAt { get; private set; }

    internal static DeletedTranscript Of(Transcript session, DateTimeOffset now) => new()
    {
        OwnerId = session.OwnerId,
        Harness = session.Harness,
        Key = session.Key,
        DeletedAt = now,
    };
}
