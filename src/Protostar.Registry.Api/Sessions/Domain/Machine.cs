namespace Protostar.Registry.Api.Sessions;

/// <summary>A computer or VM a user backs up from, identified by an id the client generates once and keeps.</summary>
/// <remarks>
/// The id comes from the client so a machine can register itself with an idempotent PUT and keep the same
/// identity across reinstalls of the CLI. Machine ids are unique per owner, not globally; two users can
/// never see or change each other's machines.
/// </remarks>
public sealed class Machine
{
    private Machine()
    {
    }

    /// <summary>The client-generated id.</summary>
    public Guid Id { get; private set; }

    public Guid OwnerId { get; private set; }

    /// <summary>A display name, usually the host name.</summary>
    public string Name { get; private set; } = default!;

    /// <summary>The operating system, for example <c>linux</c>, <c>windows</c> or <c>macos</c>.</summary>
    public string OperatingSystem { get; private set; } = default!;

    public DateTimeOffset RegisteredAt { get; private set; }

    /// <summary>When the machine first registered or last sent content.</summary>
    /// <remarks>
    /// Only <see cref="Seen"/> moves it after registration: registering again or renaming (<see cref="Update"/>) does not, since
    /// another machine may rename this one and it has not been seen for that (registry#204). Never moves backwards. Concurrent requests each take their own clock reading, and the one saved last may
    /// have read the clock first; it must not wind the machine back to before a sighting already recorded.
    /// </remarks>
    public DateTimeOffset LastSeenAt { get; private set; }

    /// <summary>Registers a new machine.</summary>
    /// <exception cref="MachineIdMissingException"><paramref name="id"/> is all zeros, which no client generates on purpose.</exception>
    public static Machine Register(Guid id, Guid ownerId, string name, string operatingSystem, DateTimeOffset now)
    {
        if (id == Guid.Empty)
            throw new MachineIdMissingException();

        var machine = new Machine { Id = id, OwnerId = ownerId, RegisteredAt = now, LastSeenAt = now };
        machine.Update(name, operatingSystem);
        return machine;
    }

    /// <summary>The id of the machine an MCP client signed in with the browser acts as: one per user and OAuth client, always the same.</summary>
    /// <remarks>
    /// A browser sign-in for <c>/mcp</c> has no machine of its own to name, unlike the CLI and an access token (ADR 0006), so the
    /// client stands in for one, as an access token's name does: every Claude Code a user signs in with <c>protostar-mcp</c> is
    /// one machine, and claude.ai would be another. Derived rather than stored, so a second sign-in, a refresh and a second
    /// instance of the registry all reach the same machine without a lookup table. An RFC 9562 version 8 id from SHA-256 of the
    /// owner and the client id; it cannot collide with a client-generated (random, version 4) machine id.
    /// </remarks>
    public static Guid IdForClient(Guid ownerId, string clientId)
    {
        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"mcp-client:{ownerId:N}:{clientId}"));
        var bytes = hash[..16];
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x80);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        return new Guid(bytes, bigEndian: true);
    }

    /// <summary>Refreshes the machine's details, for example after a rename.</summary>
    /// <remarks>Leaves <see cref="LastSeenAt"/> alone: a rename may come from another machine, so it is not a sighting of this one.</remarks>
    public void Update(string name, string operatingSystem)
    {
        Name = string.IsNullOrWhiteSpace(name) ? "unnamed" : name.Trim()[..Math.Min(name.Trim().Length, 200)];
        OperatingSystem = NormaliseOperatingSystem(operatingSystem) ?? "unknown";
    }

    /// <summary>An operating system name as a machine records it: trimmed and lowercase; <c>null</c> when none is given.</summary>
    public static string? NormaliseOperatingSystem(string? operatingSystem) =>
        string.IsNullOrWhiteSpace(operatingSystem) ? null : operatingSystem.Trim().ToLowerInvariant();

    /// <summary>Records that the machine sent content.</summary>
    public void Seen(DateTimeOffset now)
    {
        if (now > LastSeenAt)
            LastSeenAt = now;
    }
}
