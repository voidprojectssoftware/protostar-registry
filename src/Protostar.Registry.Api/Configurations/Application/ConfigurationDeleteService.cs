using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Protostar.Registry.Api.Common;
using Protostar.Registry.Api.Identity;
using Protostar.Registry.Api.Infrastructure;

namespace Protostar.Registry.Api.Configurations;

/// <summary>Application service for what deleting a named configuration or a machine's snapshot removes, and for deleting one only when it is named in full (ADR 0007).</summary>
/// <remarks>
/// The one source of a configuration delete's facts: <c>preview_delete_config</c>, and what <c>delete_config</c> answers went.
/// The delete itself is <see cref="ConfigurationService.DeleteAsync"/> or <see cref="SnapshotService.DeleteAsync"/>, as the
/// HTTP deletes', so a configuration leaves the same tombstone. Versions are counted as stored, which is what goes.
/// </remarks>
public sealed class ConfigurationDeleteService
{
    private readonly RegistryDbContext _db;
    private readonly ConfigurationService _configurations;
    private readonly SnapshotService _snapshots;

    public ConfigurationDeleteService(RegistryDbContext db, ConfigurationService configurations, SnapshotService snapshots)
    {
        _db = db;
        _configurations = configurations;
        _snapshots = snapshots;
    }

    /// <summary>What deleting the configuration <paramref name="name"/>, or the snapshot of <paramref name="machine"/>, would remove.</summary>
    /// <param name="caller">The caller.</param>
    /// <param name="name">A configuration's name; <c>null</c> with <paramref name="machine"/>.</param>
    /// <param name="machine">A machine's id or name, as <see cref="ConfigurationService.FindTargetAsync"/> finds it; <c>null</c> with <paramref name="name"/>.</param>
    /// <param name="harness">The harness; <c>null</c> for <see cref="SnapshotService.DefaultHarness"/>.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    public async Task<DeleteStep<ConfigurationTarget, ConfigurationDeletePreview>> PreviewAsync(
        RegistryCaller caller, string? name, string? machine, string? harness, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<ConfigurationDeleteService>();
        activity.Resource(name is null ? ProtostarAttributes.ResourceKinds.Snapshot : ProtostarAttributes.ResourceKinds.Configuration, name: name).Caller(caller);
        try
        {
            harness ??= SnapshotService.DefaultHarness;
            var target = await _configurations.FindTargetAsync(caller, name, machine, harness, cancellationToken);
            if (target.Outcome != ConfigurationTargetOutcome.Found)
                return Record(activity, DeleteStep<ConfigurationTarget, ConfigurationDeletePreview>.NotFound(target));

            if (target.Name is { } configurationName)
            {
                var configuration = await _db.Configurations.AsNoTracking()
                    .Where(c => c.CreatorId == caller.UserId && c.Harness == harness && c.Name == configurationName && c.CurrentVersionNumber > 0)
                    .Select(c => new { c.Id, c.CurrentVersionNumber })
                    .FirstOrDefaultAsync(cancellationToken);
                if (configuration is null)
                {
                    return Record(activity, DeleteStep<ConfigurationTarget, ConfigurationDeletePreview>.NotFound(ConfigurationTarget.Unknown(
                        ConfigurationTargetOutcome.UnknownConfiguration, $"You have no configuration called '{configurationName}' for {harness}.")));
                }

                var versions = await _db.ConfigurationVersions.CountAsync(v => v.ConfigurationId == configuration.Id, cancellationToken);
                var current = await _db.ConfigurationVersions.AsNoTracking()
                    .Where(v => v.ConfigurationId == configuration.Id && v.VersionNumber == configuration.CurrentVersionNumber)
                    .Select(v => new { v.EntryCount, v.Size })
                    .FirstAsync(cancellationToken);
                return Record(activity, new(target, ConfigurationDeletePreview.OfConfiguration(
                    configurationName, harness, versions, configuration.CurrentVersionNumber, current.EntryCount, current.Size)));
            }

            var snapshot = target.Snapshot!;
            var snapshotVersions = await _db.MachineSnapshotVersions.CountAsync(
                v => _db.MachineSnapshots.Any(s => s.Id == v.SnapshotId && s.OwnerId == caller.UserId && s.MachineId == snapshot.MachineId && s.Harness == harness),
                cancellationToken);
            return Record(activity, new(target, ConfigurationDeletePreview.OfSnapshot(snapshot, snapshotVersions)));
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    /// <summary>Deletes what the arguments find when <paramref name="confirm"/> names it in full; answers what went.</summary>
    /// <param name="confirm">The preview's <see cref="ConfigurationDeletePreview.Confirm"/>: the configuration's name, or the machine's whole id.</param>
    public async Task<DeleteStep<ConfigurationTarget, ConfigurationDeletePreview>> DeleteAsync(
        RegistryCaller caller, string? name, string? machine, string? harness, string? confirm, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<ConfigurationDeleteService>();
        activity.Resource(name is null ? ProtostarAttributes.ResourceKinds.Snapshot : ProtostarAttributes.ResourceKinds.Configuration, name: name).Caller(caller);
        try
        {
            var preview = await PreviewAsync(caller, name, machine, harness, cancellationToken);
            if (preview.Preview is not { } goes)
                return Record(activity, preview);

            // A machine's id is a GUID, compared ignoring case as a session's id is; a configuration's name is compared exactly.
            if (DeleteConfirmation.Problem(goes.Confirm, confirm, ignoreCase: goes.MachineId is not null) is { } problem)
                return Record(activity, DeleteStep<ConfigurationTarget, ConfigurationDeletePreview>.Refused(preview.Find, DeleteRefusal.NotConfirmed, problem));

            if (goes.Name is { } configurationName)
            {
                var deleted = await _configurations.DeleteAsync(caller, configurationName, goes.Harness, cancellationToken);
                return Record(activity, deleted.Error is null
                    ? preview
                    : DeleteStep<ConfigurationTarget, ConfigurationDeletePreview>.Refused(preview.Find, DeleteRefusal.NotFound, deleted.Message!));
            }

            var gone = await _snapshots.DeleteAsync(caller, goes.MachineId!.Value, goes.Harness, cancellationToken);
            return Record(activity, gone.Missing is null
                ? preview
                : DeleteStep<ConfigurationTarget, ConfigurationDeletePreview>.Refused(preview.Find, DeleteRefusal.NotFound, gone.Missing));
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    // Tags a delete step: refused by the confirmation, refused by the lookup, or what goes.
    private static DeleteStep<ConfigurationTarget, ConfigurationDeletePreview> Record(
        Activity? activity, DeleteStep<ConfigurationTarget, ConfigurationDeletePreview> step)
    {
        if (step.Refusal != DeleteRefusal.None)
            activity.Refused(step.Refusal);
        else if (step.Preview is not { } goes)
            activity.Refused(step.Find.Outcome);
        else
            activity.ResourceName(goes.Name).Machine(goes.MachineId).ResourceVersion(goes.CurrentVersion).Items(goes.Versions).Outcome(ProtostarOutcome.Ok);
        return step;
    }
}

/// <summary>What deleting a named configuration or a machine's snapshot removes and what stays: the preview <c>delete_config</c> answers with.</summary>
/// <param name="Kind"><c>configuration</c> or <c>snapshot</c>.</param>
/// <param name="Name">The configuration's name; <c>null</c> for a snapshot.</param>
/// <param name="MachineId">The snapshot's machine; <c>null</c> for a configuration.</param>
/// <param name="MachineName">That machine's name.</param>
/// <param name="Harness">The harness.</param>
/// <param name="Confirm">What <c>confirm</c> must be: the configuration's name, or the machine's whole id.</param>
/// <param name="Versions">How many versions the registry holds, all of which go.</param>
/// <param name="CurrentVersion">The current version's number.</param>
/// <param name="Entries">The current version's entries.</param>
/// <param name="Bytes">The current version's size in bytes, with its files.</param>
/// <param name="NameStaysReserved">For a configuration, true: an edit begun from one of its versions is refused afterwards. <c>null</c> for a snapshot.</param>
/// <param name="Goes">What the delete removes, in a sentence.</param>
/// <param name="Stays">What it leaves, in a sentence.</param>
public sealed record ConfigurationDeletePreview(
    string Kind, string? Name, Guid? MachineId, string? MachineName, string Harness, string Confirm, int Versions, int CurrentVersion, int Entries,
    long Bytes, bool? NameStaysReserved, string Goes, string Stays)
{
    internal static ConfigurationDeletePreview OfConfiguration(string name, string harness, int versions, int currentVersion, int entries, long bytes) =>
        new("configuration", name, null, null, harness, name, versions, currentVersion, entries, bytes, true,
            $"The configuration {name} for {harness} goes from the registry with {Count(versions)}; it cannot be undone.",
            "No machine's files change. The name stays reserved: an edit begun from one of its versions is refused. A new " +
            "configuration may take the name, starting from base version 0.");

    internal static ConfigurationDeletePreview OfSnapshot(SnapshotSummary snapshot, int versions) =>
        new("snapshot", null, snapshot.MachineId, snapshot.MachineName, snapshot.Harness, snapshot.MachineId.ToString(), versions, snapshot.Version,
            snapshot.Entries, snapshot.Size, null,
            $"The snapshot of the machine {snapshot.MachineName} for {snapshot.Harness} goes from the registry with {Count(versions)}; it cannot be undone.",
            "The machine stays registered and its files do not change; its next push starts its snapshot again at version 1. " +
            "Configurations copied from it keep their copies.");

    private static string Count(int versions) => versions == 1 ? "its 1 version" : $"all {versions} of its versions";
}
