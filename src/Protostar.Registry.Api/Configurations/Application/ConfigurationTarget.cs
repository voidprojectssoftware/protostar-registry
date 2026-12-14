namespace Protostar.Registry.Api.Configurations;

/// <summary>How a lookup of a configuration or a machine's snapshot ended.</summary>
public enum ConfigurationTargetOutcome
{
    /// <summary>Found: a named configuration, or one machine's snapshot.</summary>
    Found,

    /// <summary>The arguments name neither, or both.</summary>
    Invalid,

    /// <summary>The caller has no configuration of that name.</summary>
    UnknownConfiguration,

    /// <summary>No machine of the caller's with a snapshot has that id or name.</summary>
    UnknownSnapshot,

    /// <summary>Several of the caller's machines with a snapshot have that name; <see cref="ConfigurationTarget.Candidates"/> lists them.</summary>
    AmbiguousMachine,
}

/// <summary>What a configuration argument names: one of the caller's named configurations, or one of their machines' snapshots.</summary>
/// <param name="Outcome">How the lookup ended.</param>
/// <param name="Name">For a configuration, its name.</param>
/// <param name="Snapshot">For a machine, its snapshot, described by its current version.</param>
/// <param name="Message">For a refusal, why, in words.</param>
/// <param name="Candidates">For an unknown or ambiguous machine, the caller's snapshots to choose from.</param>
public sealed record ConfigurationTarget(
    ConfigurationTargetOutcome Outcome, string? Name, SnapshotSummary? Snapshot, string? Message, IReadOnlyList<SnapshotSummary> Candidates)
{
    public static ConfigurationTarget Configuration(string name) => new(ConfigurationTargetOutcome.Found, name, null, null, []);

    public static ConfigurationTarget Machine(SnapshotSummary snapshot) => new(ConfigurationTargetOutcome.Found, null, snapshot, null, []);

    public static ConfigurationTarget Unknown(ConfigurationTargetOutcome outcome, string message, IReadOnlyList<SnapshotSummary>? candidates = null) =>
        new(outcome, null, null, message, candidates ?? []);
}

/// <summary>A configuration or snapshot read: the lookup, and the configuration's or the snapshot's content when it found one.</summary>
/// <param name="Target">The lookup; its outcome is not <see cref="ConfigurationTargetOutcome.Found"/> when there is nothing to read.</param>
/// <param name="Configuration">The named configuration's version, or <c>null</c>.</param>
/// <param name="Snapshot">The machine's snapshot version, or <c>null</c>.</param>
public sealed record ConfigurationRead(ConfigurationTarget Target, ConfigurationContent? Configuration, SnapshotContent? Snapshot);

/// <summary>One side of a diff as an agent names it: a configuration by name or a machine by id or name, and a version or the current one.</summary>
public sealed record ConfigurationDiffTarget(string? Configuration, string? Machine, int? Version);

/// <summary>A diff of two named sides: the lookup that found nothing, or the diff's own result.</summary>
public sealed record ConfigurationTargetDiff(ConfigurationTarget? Refused, ConfigurationDiffResult? Diff);
