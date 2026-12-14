using System.Diagnostics;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Protostar.Registry.Api.Common;
using Protostar.Registry.Api.Identity;
using Protostar.Registry.Api.Infrastructure;

namespace Protostar.Registry.Api.Configurations;

/// <summary>Application service for named configurations: push a version, list them, read one, rename and delete one (ADR 0004).</summary>
/// <remarks>
/// Every query is scoped to the caller as creator; another user's configuration answers as missing. A push carries either a
/// document, checked as a snapshot push is (format, secrets, size), or the machine whose stored snapshot it copies, which the
/// registry copies itself so the copy is the stored bytes, never a redacted read of them.
/// </remarks>
public sealed class ConfigurationService
{
    private readonly RegistryDbContext _db;
    private readonly SnapshotService _snapshots;

    public ConfigurationService(RegistryDbContext db, SnapshotService snapshots)
    {
        _db = db;
        _snapshots = snapshots;
    }

    /// <summary>Validates what <paramref name="request"/> sends and records it as the next version of the caller's configuration of that name.</summary>
    /// <param name="caller">Who pushes; the configuration's creator.</param>
    /// <param name="request">The push as the client sent it.</param>
    /// <param name="cancellationToken">Cancels the push.</param>
    /// <remarks>
    /// <c>baseVersion</c> is required: 0 creates the configuration, any other number must be the current version unless the
    /// document is unchanged. A name that was deleted or renamed away refuses a base from its old versions, naming where it
    /// went. Two pushes racing are decided by the unique indexes; the loser is unchanged when the winner stored the same
    /// document, otherwise stale.
    /// </remarks>
    public async Task<ConfigurationPushResult> PushAsync(RegistryCaller caller, ConfigurationPush request, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<ConfigurationService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Configuration, name: request.Name).Caller(caller).Machine(request.FromMachine?.MachineId);
        try
        {
            return Record(activity, await PushCoreAsync(caller, request, cancellationToken));
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    // The push itself, inside PushAsync's span.
    private async Task<ConfigurationPushResult> PushCoreAsync(RegistryCaller caller, ConfigurationPush request, CancellationToken cancellationToken)
    {
        var creatorId = caller.UserId;
        var name = request.Name ?? "";
        if (!Configuration.IsValidName(name))
            return ConfigurationPushResult.Fail(ConfigurationPushError.Invalid, Configuration.InvalidName);
        if (request.BaseVersion is not { } baseVersion || baseVersion < 0)
            return ConfigurationPushResult.Fail(ConfigurationPushError.Invalid, "baseVersion is required: 0 to create the configuration, or the version the document was edited from.");
        if ((request.Document is null) == (request.FromMachine is null))
            return ConfigurationPushResult.Fail(ConfigurationPushError.Invalid, "Send either document or fromMachine, not both.");

        ConfigurationDocument document;
        IReadOnlyDictionary<string, byte[]> files;
        ConfigurationSource? source = null;
        if (request.FromMachine is { } from)
        {
            if (from.MachineId is not { } machineId || machineId == Guid.Empty)
                return ConfigurationPushResult.Fail(ConfigurationPushError.Invalid, "fromMachine needs machineId, a GUID.");
            var found = await _snapshots.FindVersionAsync(caller, machineId, request.Harness, from.Version, cancellationToken);
            if (found.Value is not { } stored)
                return ConfigurationPushResult.Fail(ConfigurationPushError.UnknownSnapshot, found.Missing!);
            (document, files) = (stored.Document, stored.Files);
            source = new ConfigurationSource(machineId, stored.MachineName, stored.OperatingSystem, stored.Version);
        }
        else
        {
            var parsed = ConfigurationDocument.Parse(request.Document);
            if (parsed.Document is not { } sent)
            {
                var error = parsed.Refusal switch
                {
                    ConfigurationDocumentRefusal.Secret => ConfigurationPushError.Secret,
                    ConfigurationDocumentRefusal.TooLarge => ConfigurationPushError.TooLarge,
                    _ => ConfigurationPushError.Invalid,
                };
                return ConfigurationPushResult.Fail(error, parsed.Problem!, parsed.Secrets);
            }

            if (request.Harness is { } harness && harness != sent.Harness)
                return ConfigurationPushResult.Fail(ConfigurationPushError.Invalid, $"The request names harness '{harness}' but the document is for '{sent.Harness}'.");
            (document, files) = (sent, parsed.Files);
        }

        if (await _db.Users.FindAsync([creatorId], cancellationToken) is null)
            return ConfigurationPushResult.Fail(ConfigurationPushError.UnknownCreator, "The authenticated user no longer exists.");

        var configuration = await _db.Configurations
            .FirstOrDefaultAsync(c => c.CreatorId == creatorId && c.Harness == document.Harness && c.Name == name, cancellationToken);
        var now = DateTimeOffset.UtcNow;
        if (configuration is null)
        {
            var tombstone = await _db.ConfigurationTombstones
                .FirstOrDefaultAsync(t => t.CreatorId == creatorId && t.Harness == document.Harness && t.Name == name, cancellationToken);
            if (tombstone is not null && tombstone.Refuses(baseVersion))
                return ConfigurationPushResult.Removed(tombstone, baseVersion);

            configuration = Configuration.Create(creatorId, document.Harness, name, now, tombstone);
            _db.Configurations.Add(configuration);
            if (tombstone is not null)
                _db.ConfigurationTombstones.Remove(tombstone);
        }

        ConfigurationPushOutcome outcome;
        try
        {
            outcome = configuration.Push(creatorId, document, files, baseVersion, source, now);
        }
        catch (ConfigurationVersionStaleException ex)
        {
            return ConfigurationPushResult.Stale(name, ex.CurrentVersion, ex.Message);
        }

        if (!outcome.Created)
            return ConfigurationPushResult.Stored(false, configuration, document);

        _db.Add(configuration.Versions.Single());
        try
        {
            await _db.SaveChangesRacingAsync(cancellationToken);
            return ConfigurationPushResult.Stored(true, configuration, document);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            return await LostRaceAsync(creatorId, document, name, baseVersion, cancellationToken);
        }
    }

    // Another push of the same name saved first: unchanged when it stored the same document, otherwise stale.
    private async Task<ConfigurationPushResult> LostRaceAsync(
        Guid creatorId, ConfigurationDocument document, string name, int baseVersion, CancellationToken cancellationToken)
    {
        _db.ChangeTracker.Clear();
        var winner = await _db.Configurations.AsNoTracking()
            .FirstAsync(c => c.CreatorId == creatorId && c.Harness == document.Harness && c.Name == name, cancellationToken);
        var decision = VersionLine.AfterLostRace(winner.CurrentVersionNumber, winner.CurrentDocumentHash!, document.Hash);
        return decision.Outcome == VersionOutcome.Unchanged
            ? ConfigurationPushResult.Stored(false, winner, document)
            : ConfigurationPushResult.Stale(name, decision.Number, new ConfigurationVersionStaleException(name, baseVersion, decision.Number).Message);
    }

    /// <summary>The caller's configurations for <paramref name="harness"/>, by name, each described by its current version.</summary>
    /// <param name="caller">Whose.</param>
    /// <param name="harness">The harness; <c>null</c> for <see cref="SnapshotService.DefaultHarness"/>.</param>
    /// <param name="cancellationToken">Cancels the query.</param>
    public async Task<IReadOnlyList<ConfigurationSummary>> ListAsync(RegistryCaller caller, string? harness, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<ConfigurationService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Configuration).Caller(caller);
        try
        {
            harness ??= SnapshotService.DefaultHarness;
            var rows = await _db.Configurations.AsNoTracking()
                .Where(c => c.CreatorId == caller.UserId && c.Harness == harness && c.CurrentVersionNumber > 0)
                .Select(c => new
                {
                    c.Id,
                    c.Name,
                    c.Harness,
                    c.FirstVersionNumber,
                    Version = _db.ConfigurationVersions
                        .Where(v => v.ConfigurationId == c.Id && v.VersionNumber == c.CurrentVersionNumber)
                        .Select(v => new { v.VersionNumber, v.DocumentHash, v.EntryCount, v.Size, v.PushedAt })
                        .First(),
                })
                .ToListAsync(cancellationToken);

            activity.Items(rows.Count).Outcome(ProtostarOutcome.Ok);
            return rows
                .Select(r => new ConfigurationSummary(
                    r.Id, r.Name, r.Harness, r.Version.VersionNumber, r.FirstVersionNumber, r.Version.DocumentHash.Value, r.Version.EntryCount, r.Version.Size,
                    r.Version.PushedAt))
                .OrderBy(c => c.Name, StringComparer.Ordinal)
                .ToList();
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    /// <summary>The caller's configuration names for <paramref name="harness"/> that were deleted or renamed away and not taken since.</summary>
    public async Task<IReadOnlyList<RemovedConfiguration>> ListRemovedAsync(RegistryCaller caller, string? harness, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<ConfigurationService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Configuration).Caller(caller);
        try
        {
            harness ??= SnapshotService.DefaultHarness;
            var rows = await _db.ConfigurationTombstones.AsNoTracking()
                .Where(t => t.CreatorId == caller.UserId && t.Harness == harness)
                .Select(t => new RemovedConfiguration(t.Name, t.Harness, t.LastVersion, t.RenamedTo, t.RemovedAt))
                .ToListAsync(cancellationToken);
            activity.Items(rows.Count).Outcome(ProtostarOutcome.Ok);
            return rows.OrderBy(r => r.Name, StringComparer.Ordinal).ToList();
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    /// <summary>One version of the caller's configuration <paramref name="name"/>, with its document, or why there is none.</summary>
    /// <param name="caller">Who reads.</param>
    /// <param name="name">The configuration's name.</param>
    /// <param name="harness">The harness; <c>null</c> for <see cref="SnapshotService.DefaultHarness"/>.</param>
    /// <param name="version">The version; <c>null</c> for the current one.</param>
    /// <param name="redacted">Pass every value and file through the secret patterns, as <see cref="ConfigurationDocument.ToJson"/> describes.</param>
    /// <param name="cancellationToken">Cancels the query.</param>
    public async Task<SnapshotLookup<ConfigurationContent>> GetContentAsync(
        RegistryCaller caller, string name, string? harness, int? version, bool redacted, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<ConfigurationService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Configuration, name: name, version: version).Caller(caller);
        try
        {
            var found = await FindVersionAsync(caller, name, harness, version, cancellationToken);
            if (found.Value is not { } stored)
                return Record(activity, SnapshotLookup<ConfigurationContent>.NotFound(found.Missing!));

            activity.ResourceId(stored.Id).ResourceVersion(stored.Version);
            return Record(activity, SnapshotLookup<ConfigurationContent>.Found(new ConfigurationContent(
                stored.Id, stored.Name, stored.Document.Harness, stored.Version, stored.Document.Hash.Value, stored.PushedAt, stored.Source, redacted,
                stored.Document.ToJson(stored.Files, redacted))));
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    /// <summary>One version of the caller's configuration <paramref name="name"/> with its files, or why there is none.</summary>
    /// <param name="caller">Who reads.</param>
    /// <param name="name">The configuration's name.</param>
    /// <param name="harness">The harness; <c>null</c> for <see cref="SnapshotService.DefaultHarness"/>.</param>
    /// <param name="version">The version; <c>null</c> for the current one.</param>
    /// <param name="cancellationToken">Cancels the query.</param>
    public async Task<SnapshotLookup<StoredConfigurationVersion>> FindVersionAsync(
        RegistryCaller caller, string name, string? harness, int? version, CancellationToken cancellationToken)
    {
        harness ??= SnapshotService.DefaultHarness;
        var what = version is { } v ? $"version {v} of a configuration" : "configuration";
        var missing = SnapshotLookup<StoredConfigurationVersion>.NotFound($"You have no {what} called '{name}' for {harness}.");

        var configuration = await _db.Configurations.AsNoTracking()
            .Where(c => c.CreatorId == caller.UserId && c.Harness == harness && c.Name == name && c.CurrentVersionNumber > 0)
            .Select(c => new { c.Id, c.CurrentVersionNumber })
            .FirstOrDefaultAsync(cancellationToken);
        if (configuration is null)
            return missing;

        var number = version ?? configuration.CurrentVersionNumber;
        var found = await _db.ConfigurationVersions.AsNoTracking()
            .Include(x => x.Files)
            .FirstOrDefaultAsync(x => x.ConfigurationId == configuration.Id && x.VersionNumber == number, cancellationToken);
        if (found is null)
            return missing;

        var files = found.Files.ToDictionary(f => f.Key, f => f.Content, StringComparer.Ordinal);
        return SnapshotLookup<StoredConfigurationVersion>.Found(
            new StoredConfigurationVersion(configuration.Id, name, found.VersionNumber, found.PushedAt, found.Source, found.ToDocument(), files));
    }

    /// <summary>Renames the caller's configuration <paramref name="name"/> to <paramref name="newName"/>, keeping every version.</summary>
    /// <remarks>
    /// The old name is remembered, so an edit begun before the rename is refused and told the new name. Names renamed to the
    /// old one follow to the new one, and a tombstone of the new name is dropped, since the name is live again.
    /// </remarks>
    public async Task<ConfigurationChangeResult> RenameAsync(
        RegistryCaller caller, string name, string? harness, string newName, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<ConfigurationService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Configuration, name: name).Caller(caller);
        try
        {
            return Record(activity, await RenameCoreAsync(caller, name, harness, newName, cancellationToken));
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    // The rename itself, inside RenameAsync's span.
    private async Task<ConfigurationChangeResult> RenameCoreAsync(
        RegistryCaller caller, string name, string? harness, string newName, CancellationToken cancellationToken)
    {
        harness ??= SnapshotService.DefaultHarness;
        var creatorId = caller.UserId;
        var configuration = await FindAsync(creatorId, harness, name, cancellationToken);
        if (configuration is null)
            return ConfigurationChangeResult.Fail(ConfigurationChangeError.NotFound, Missing(name, harness));

        var namesInScope = await _db.Configurations.AsNoTracking()
            .Where(c => c.CreatorId == creatorId && c.Harness == harness)
            .Select(c => c.Name)
            .ToListAsync(cancellationToken);
        try
        {
            if (!configuration.Rename(creatorId, newName, namesInScope))
                return ConfigurationChangeResult.Ok(configuration.Id, name);
        }
        catch (ArgumentException)
        {
            return ConfigurationChangeResult.Fail(ConfigurationChangeError.InvalidName, Configuration.InvalidName);
        }
        catch (ConfigurationNameTakenException ex)
        {
            return ConfigurationChangeResult.Fail(ConfigurationChangeError.NameTaken, ex.Message);
        }

        var tombstones = await TombstonesAsync(creatorId, harness, cancellationToken);
        _db.ConfigurationTombstones.RemoveRange(Tombstones.Renamed(tombstones, name, newName));
        _db.ConfigurationTombstones.Add(ConfigurationTombstone.Renamed(configuration, name, DateTimeOffset.UtcNow));

        try
        {
            await _db.SaveChangesRacingAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            // A create of the new name landed between the check and the save; the unique index refused this.
            return ConfigurationChangeResult.Fail(ConfigurationChangeError.NameTaken, new ConfigurationNameTakenException(newName).Message);
        }

        return ConfigurationChangeResult.Ok(configuration.Id, newName);
    }

    /// <summary>Deletes the caller's configuration <paramref name="name"/> with every version; its name is remembered.</summary>
    /// <remarks>The versions and their files cascade from the configuration row. No machine's files change.</remarks>
    public async Task<ConfigurationChangeResult> DeleteAsync(RegistryCaller caller, string name, string? harness, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<ConfigurationService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Configuration, name: name).Caller(caller);
        try
        {
            return Record(activity, await DeleteCoreAsync(caller, name, harness, cancellationToken));
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    // The delete itself, inside DeleteAsync's span.
    private async Task<ConfigurationChangeResult> DeleteCoreAsync(RegistryCaller caller, string name, string? harness, CancellationToken cancellationToken)
    {
        harness ??= SnapshotService.DefaultHarness;
        var creatorId = caller.UserId;
        var configuration = await FindAsync(creatorId, harness, name, cancellationToken);
        if (configuration is null)
            return ConfigurationChangeResult.Fail(ConfigurationChangeError.NotFound, Missing(name, harness));

        configuration.EnsureCanDelete(creatorId);
        Tombstones.Deleted(await TombstonesAsync(creatorId, harness, cancellationToken), name);
        _db.ConfigurationTombstones.Add(ConfigurationTombstone.Deleted(configuration, DateTimeOffset.UtcNow));
        _db.Configurations.Remove(configuration);

        try
        {
            await _db.SaveChangesRacingAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (ex is DbUpdateConcurrencyException || ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            // Another delete removed it, or saved its tombstone, first; it is gone either way.
            return ConfigurationChangeResult.Fail(ConfigurationChangeError.NotFound, Missing(name, harness));
        }

        return ConfigurationChangeResult.Ok(configuration.Id, name);
    }

    /// <summary>What <paramref name="name"/> or <paramref name="machine"/> names among the caller's configurations and machines' snapshots for <paramref name="harness"/>.</summary>
    /// <param name="caller">Whose.</param>
    /// <param name="name">A configuration's name; <c>null</c> with <paramref name="machine"/>.</param>
    /// <param name="machine">A machine with a snapshot: its whole id, or its name in any case; <c>null</c> with <paramref name="name"/>.</param>
    /// <param name="harness">The harness; <c>null</c> for <see cref="SnapshotService.DefaultHarness"/>.</param>
    /// <param name="cancellationToken">Cancels the query.</param>
    /// <remarks>
    /// Exactly one of the two is given. A configuration is named as given: whether it exists is decided by the read or write
    /// that follows. A machine's name finds it only when one of the caller's machines with a snapshot has that name; when
    /// several do, the refusal lists them so the caller can name one by id.
    /// </remarks>
    public async Task<ConfigurationTarget> FindTargetAsync(
        RegistryCaller caller, string? name, string? machine, string? harness, CancellationToken cancellationToken)
    {
        harness ??= SnapshotService.DefaultHarness;
        if (string.IsNullOrEmpty(name) == string.IsNullOrEmpty(machine))
        {
            return ConfigurationTarget.Unknown(
                ConfigurationTargetOutcome.Invalid,
                "Name a configuration with name, or a machine's snapshot with machine (its id or name, as list_config shows), not both.");
        }

        if (!string.IsNullOrEmpty(name))
        {
            return Configuration.IsValidName(name)
                ? ConfigurationTarget.Configuration(name)
                : ConfigurationTarget.Unknown(ConfigurationTargetOutcome.Invalid, Configuration.InvalidName);
        }

        var snapshots = (await _snapshots.ListAsync(caller, cancellationToken)).Where(s => s.Harness == harness).ToList();
        if (Guid.TryParse(machine, out var machineId))
        {
            return snapshots.FirstOrDefault(s => s.MachineId == machineId) is { } byId
                ? ConfigurationTarget.Machine(byId)
                : ConfigurationTarget.Unknown(ConfigurationTargetOutcome.UnknownSnapshot, $"You have no snapshot of machine {machineId} for {harness}.", snapshots);
        }

        var named = snapshots.Where(s => string.Equals(s.MachineName, machine, StringComparison.OrdinalIgnoreCase)).ToList();
        return named.Count switch
        {
            1 => ConfigurationTarget.Machine(named[0]),
            0 => ConfigurationTarget.Unknown(
                ConfigurationTargetOutcome.UnknownSnapshot, $"None of your machines called '{machine}' has a snapshot for {harness}.", snapshots),
            _ => ConfigurationTarget.Unknown(
                ConfigurationTargetOutcome.AmbiguousMachine, $"{named.Count} of your machines with a snapshot are called '{machine}'. Name one by its id.", named),
        };
    }

    /// <summary>One version of the caller's configuration <paramref name="name"/>, or of their snapshot of <paramref name="machine"/>, with its document.</summary>
    /// <param name="caller">Who reads.</param>
    /// <param name="name">A configuration's name; <c>null</c> with <paramref name="machine"/>.</param>
    /// <param name="machine">A machine's id or name, as <see cref="FindTargetAsync"/> finds it; <c>null</c> with <paramref name="name"/>.</param>
    /// <param name="harness">The harness; <c>null</c> for <see cref="SnapshotService.DefaultHarness"/>.</param>
    /// <param name="version">The version; <c>null</c> for the current one.</param>
    /// <param name="redacted">Pass every value and file through the secret patterns, as <see cref="ConfigurationDocument.ToJson"/> describes.</param>
    /// <param name="cancellationToken">Cancels the query.</param>
    public async Task<ConfigurationRead> ReadAsync(
        RegistryCaller caller, string? name, string? machine, string? harness, int? version, bool redacted, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<ConfigurationService>();
        activity.Resource(name is null ? ProtostarAttributes.ResourceKinds.Snapshot : ProtostarAttributes.ResourceKinds.Configuration, name: name, version: version)
            .Caller(caller);
        try
        {
            var target = await FindTargetAsync(caller, name, machine, harness, cancellationToken);
            if (target.Outcome != ConfigurationTargetOutcome.Found)
                return Record(activity, new ConfigurationRead(target, null, null));

            if (target.Name is { } configurationName)
            {
                var configuration = await GetContentAsync(caller, configurationName, harness, version, redacted, cancellationToken);
                return Record(activity, configuration.Value is { } content
                    ? new ConfigurationRead(target, content, null)
                    : new ConfigurationRead(ConfigurationTarget.Unknown(ConfigurationTargetOutcome.UnknownConfiguration, configuration.Missing!), null, null));
            }

            var snapshot = await _snapshots.GetContentAsync(caller, target.Snapshot!.MachineId, harness, version, redacted, cancellationToken);
            return Record(activity, snapshot.Value is { } stored
                ? new ConfigurationRead(target, null, stored)
                : new ConfigurationRead(ConfigurationTarget.Unknown(ConfigurationTargetOutcome.UnknownSnapshot, snapshot.Missing!), null, null));
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    // Tags the span with the version a push left current and how it ended.
    private static ConfigurationPushResult Record(Activity? activity, ConfigurationPushResult result)
    {
        if (result.Error is { } error)
            activity.Refused(error);
        else if (result.Pushed is { } pushed)
            activity.ResourceId(pushed.Id).ResourceName(pushed.Name).ResourceVersion(pushed.Version)
                .Outcome(result.Created ? ProtostarOutcome.Created : ProtostarOutcome.Unchanged);
        return result;
    }

    // Tags the span with how a rename or delete ended.
    private static ConfigurationChangeResult Record(Activity? activity, ConfigurationChangeResult result)
    {
        if (result.Error is { } error)
            activity.Refused(error);
        else
            activity.Outcome(ProtostarOutcome.Ok);
        return result;
    }

    // Tags the span with whether a read found what it asked for; a miss answers 404.
    private static SnapshotLookup<T> Record<T>(Activity? activity, SnapshotLookup<T> lookup)
    {
        if (lookup.Missing is not null)
            activity.Refused("not-found");
        else
            activity.Outcome(ProtostarOutcome.Ok);
        return lookup;
    }

    // Tags the span with what a read by name or machine found, or why it found nothing.
    private static ConfigurationRead Record(Activity? activity, ConfigurationRead read)
    {
        if (read.Target.Outcome != ConfigurationTargetOutcome.Found)
            activity.Refused(read.Target.Outcome);
        else if (read.Configuration is { } configuration)
            activity.ResourceId(configuration.Id).ResourceVersion(configuration.Version).Outcome(ProtostarOutcome.Ok);
        else
            activity.Machine(read.Target.Snapshot?.MachineId).Outcome(ProtostarOutcome.Ok);
        return read;
    }

    private Task<Configuration?> FindAsync(Guid creatorId, string harness, string name, CancellationToken cancellationToken) =>
        _db.Configurations.FirstOrDefaultAsync(c => c.CreatorId == creatorId && c.Harness == harness && c.Name == name, cancellationToken);

    private Task<List<ConfigurationTombstone>> TombstonesAsync(Guid creatorId, string harness, CancellationToken cancellationToken) =>
        _db.ConfigurationTombstones.Where(t => t.CreatorId == creatorId && t.Harness == harness).ToListAsync(cancellationToken);

    private static string Missing(string name, string harness) => $"You have no configuration called '{name}' for {harness}.";
}

/// <summary>A configuration push as a client sends it.</summary>
/// <param name="Name">The configuration's name.</param>
/// <param name="Harness">The harness; optional, and when given it must match the document's (or the snapshot's).</param>
/// <param name="BaseVersion">The version the document was edited from; 0 to create. Required.</param>
/// <param name="Document">The document, as a snapshot push sends it; or <c>null</c> with <paramref name="FromMachine"/>.</param>
/// <param name="FromMachine">The stored snapshot to copy; or <c>null</c> with <paramref name="Document"/>.</param>
public sealed record ConfigurationPush(string? Name, string? Harness, int? BaseVersion, JsonNode? Document, SnapshotReference? FromMachine);

/// <summary>A machine's stored snapshot: the machine, and a version or the current one.</summary>
public sealed record SnapshotReference(Guid? MachineId, int? Version);

/// <summary>Why a configuration push stored nothing.</summary>
public enum ConfigurationPushError
{
    /// <summary>The request or its document does not follow the format, or the name is not valid.</summary>
    Invalid,

    /// <summary>The document holds a value that is never stored; see <see cref="ConfigurationPushResult.Secrets"/>.</summary>
    Secret,

    /// <summary>The document is over the size limits.</summary>
    TooLarge,

    /// <summary><c>fromMachine</c> names a snapshot or version the caller does not have.</summary>
    UnknownSnapshot,

    /// <summary>The authenticated user no longer exists.</summary>
    UnknownCreator,

    /// <summary>The base version is not the current one; see <see cref="ConfigurationPushResult.CurrentVersion"/>.</summary>
    Stale,

    /// <summary>The base version is one of a configuration deleted or renamed away under this name.</summary>
    Removed,
}

/// <summary>The outcome of a configuration push: what is current now, or why nothing was stored.</summary>
public sealed record ConfigurationPushResult(
    bool Created, ConfigurationPushed? Pushed, ConfigurationPushError? Error, string? Message, IReadOnlyList<ConfigurationSecret> Secrets)
{
    /// <summary>For <see cref="ConfigurationPushError.Stale"/>, the current version.</summary>
    public int? CurrentVersion { get; init; }

    /// <summary>For <see cref="ConfigurationPushError.Removed"/>, the removed configuration's last version under this name.</summary>
    public int? LastVersion { get; init; }

    /// <summary>For <see cref="ConfigurationPushError.Removed"/> by a rename, the name it has now.</summary>
    public string? RenamedTo { get; init; }

    public static ConfigurationPushResult Stored(bool created, Configuration configuration, ConfigurationDocument document) =>
        new(created, new ConfigurationPushed(configuration.Id, configuration.Name, document.Harness, configuration.CurrentVersionNumber, document.Hash.Value, document.EntryCount), null, null, []);

    public static ConfigurationPushResult Fail(ConfigurationPushError error, string message, IReadOnlyList<ConfigurationSecret>? secrets = null) =>
        new(false, null, error, message, secrets ?? []);

    public static ConfigurationPushResult Stale(string name, int currentVersion, string message) =>
        new(false, null, ConfigurationPushError.Stale, message, []) { CurrentVersion = currentVersion };

    public static ConfigurationPushResult Removed(ConfigurationTombstone tombstone, int baseVersion) =>
        Removed(tombstone.Name, tombstone.LastVersion, tombstone.RenamedTo, baseVersion);

    public static ConfigurationPushResult Removed(string name, int lastVersion, string? renamedTo, int baseVersion) =>
        new(false, null, ConfigurationPushError.Removed, renamedTo is not null
            ? $"This edit was based on version {baseVersion} of '{name}', which was renamed to '{renamedTo}' at version {lastVersion}. Nothing was stored."
            : $"This edit was based on version {baseVersion} of '{name}', which was deleted at version {lastVersion}. Nothing was stored.", [])
        {
            LastVersion = lastVersion,
            RenamedTo = renamedTo,
        };
}

/// <summary>The version a push left current: new when <see cref="ConfigurationPushResult.Created"/>, otherwise the one it matched.</summary>
public sealed record ConfigurationPushed(Guid Id, string Name, string Harness, int Version, string DocumentHash, int Entries);

/// <summary>One configuration in the caller's list, described by its current version.</summary>
public sealed record ConfigurationSummary(
    Guid Id, string Name, string Harness, int Version, int FirstVersion, string DocumentHash, int Entries, long Size, DateTimeOffset PushedAt);

/// <summary>A configuration name deleted, or renamed to <see cref="RenamedTo"/>, and not taken since.</summary>
public sealed record RemovedConfiguration(string Name, string Harness, int LastVersion, string? RenamedTo, DateTimeOffset RemovedAt);

/// <summary>One stored version of a configuration: its document and its files' bytes by entry key.</summary>
public sealed record StoredConfigurationVersion(
    Guid Id, string Name, int Version, DateTimeOffset PushedAt, ConfigurationSource? Source, ConfigurationDocument Document,
    IReadOnlyDictionary<string, byte[]> Files);

/// <summary>One version of a configuration with its document; file entries carry their bytes as base64 <c>content</c>.</summary>
public sealed record ConfigurationContent(
    Guid Id, string Name, string Harness, int Version, string DocumentHash, DateTimeOffset PushedAt, ConfigurationSource? Source, bool Redacted,
    JsonObject Document);

/// <summary>Why a rename or delete changed nothing.</summary>
public enum ConfigurationChangeError
{
    /// <summary>The caller has no configuration of that name.</summary>
    NotFound,

    /// <summary>The new name fails <see cref="Configuration.IsValidName"/>.</summary>
    InvalidName,

    /// <summary>The caller already has a configuration of the new name.</summary>
    NameTaken,
}

/// <summary>The outcome of a rename or delete: the configuration's id and name afterwards, or why nothing changed.</summary>
/// <param name="Name">The configuration's name afterwards; <c>null</c> when nothing changed for an error.</param>
/// <param name="Error">Why nothing changed; <c>null</c> when it worked.</param>
/// <param name="Message">The error in words.</param>
/// <param name="Id">The configuration's id (ADR 0009); <c>null</c> on an error.</param>
public sealed record ConfigurationChangeResult(string? Name, ConfigurationChangeError? Error, string? Message, Guid? Id = null)
{
    public static ConfigurationChangeResult Ok(Guid id, string name) => new(name, null, null, id);

    public static ConfigurationChangeResult Fail(ConfigurationChangeError error, string message) => new(null, error, message);
}
