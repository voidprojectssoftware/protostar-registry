namespace Protostar.Registry.Api.Sessions;

/// <summary>Raised when a subagent's transcript is deleted on its own.</summary>
/// <remarks>
/// A subagent is part of its session: deleting one alone would leave a session that looks whole but is not. The
/// application service translates it to a 400 that names the session to delete instead.
/// </remarks>
public sealed class SubagentDeleteException(string sessionKey)
    : Exception($"A subagent is deleted with its session. Delete the session {sessionKey} instead.");
