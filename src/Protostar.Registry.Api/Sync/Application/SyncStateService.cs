using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Protostar.Registry.Api.Common;
using Protostar.Registry.Api.Identity;
using Protostar.Registry.Api.Infrastructure;
using Protostar.Registry.Api.Skills;

namespace Protostar.Registry.Api.Sync;

/// <summary>Application service that answers how local copies of the caller's skills and agents stand against the registry (registry#132).</summary>
/// <remarks>
/// <para>
/// It reads the request, gathers what the registry holds of each named item (live items, version hashes, tombstones, the
/// folder project's names) in a few queries per kind, and asks <see cref="SyncState.Decide"/> for each copy. The rule is
/// the domain's; this only loads the facts it reads.
/// </para>
/// <para>
/// Every query is scoped to the caller as creator, so another user's items and projects are never seen: a copy that
/// names one is answered as <see cref="SyncStateKind.NotInRegistry"/>, as for a name nobody has.
/// </para>
/// </remarks>
public sealed class SyncStateService
{
    /// <summary>The most copies one request may ask about.</summary>
    public const int MaxItems = 1000;

    private readonly RegistryDbContext _db;

    public SyncStateService(RegistryDbContext db) => _db = db;

    /// <summary>The state of each copy in <paramref name="request"/>, in the order asked, or why the request was refused.</summary>
    public async Task<SyncStateResult> StateAsync(RegistryCaller caller, SyncStateRequest? request, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<SyncStateService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.SyncState).Caller(caller);
        try
        {
            var result = await StateCoreAsync(caller, request, cancellationToken);
            _ = result.Answers is { } answered ? activity.Items(answered.Count).Outcome(ProtostarOutcome.Ok) : activity.Refused("invalid");
            return result;
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    private async Task<SyncStateResult> StateCoreAsync(RegistryCaller caller, SyncStateRequest? request, CancellationToken cancellationToken)
    {
        if (Read(request) is not { } copies)
            return SyncStateResult.Invalid(Problem(request));

        var answers = new SyncStateAnswer[copies.Count];
        foreach (var kind in new[] { SyncItemKind.Skill, SyncItemKind.Agent })
        {
            var ofKind = copies.Select((c, i) => (Copy: c.Copy, Index: i, c.Kind)).Where(c => c.Kind == kind).ToList();
            if (ofKind.Count == 0)
                continue;

            var store = kind == SyncItemKind.Skill ? await SkillFactsAsync(caller.UserId, ofKind.Select(c => c.Copy).ToList(), cancellationToken)
                : await AgentFactsAsync(caller.UserId, ofKind.Select(c => c.Copy).ToList(), cancellationToken);
            foreach (var (copy, index, _) in ofKind)
                answers[index] = SyncStateAnswer.From(kind, copy, SyncState.Decide(copy, store.FactsFor(copy)));
        }

        return SyncStateResult.Ok(answers);
    }

    // The copies of a well-formed request; null when anything in it is malformed (Problem says what).
    private static IReadOnlyList<(SyncItemKind Kind, SyncCopy Copy)>? Read(SyncStateRequest? request)
    {
        if (Problem(request) is not null)
            return null;
        return request!.Items!.Select(i => (i!.Kind!.Value, new SyncCopy(i.ProjectId, i.Name!, i.BaseVersion, i.ContentHash!.ToUpperInvariant(), i.FolderProjectId)))
            .ToList();
    }

    private static string? Problem(SyncStateRequest? request)
    {
        if (request?.Items is not { Count: > 0 } items)
            return "Name at least one copy in `items`.";
        if (items.Count > MaxItems)
            return $"At most {MaxItems} copies can be asked about at once; this request names {items.Count}.";
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (item is null)
                return $"items[{i}] is empty.";
            if (item.Kind is null)
                return $"items[{i}] has no `kind`: `skill` or `agent`.";
            if (string.IsNullOrWhiteSpace(item.Name))
                return $"items[{i}] has no `name`.";
            if (item.BaseVersion is < 0)
                return $"items[{i}] has `baseVersion` {item.BaseVersion}: give the version it last synced, 0 when none.";
            if (item.ContentHash is not { Length: 64 } hash || !hash.All(Uri.IsHexDigit))
                return $"items[{i}] needs `contentHash`: the copy's content hash as the registry computes it, 64 hex digits.";
        }

        return null;
    }

    private async Task<FactStore> SkillFactsAsync(Guid creatorId, IReadOnlyList<SyncCopy> copies, CancellationToken cancellationToken)
    {
        var names = copies.Select(c => c.Name).Distinct(StringComparer.Ordinal).ToList();
        var folders = FolderProjects(copies);

        var items = await _db.Skills.AsNoTracking()
            .Where(s => s.CreatorId == creatorId && s.CurrentVersionId != null && names.Contains(s.Name))
            .Select(s => new ItemRow(s.Id, s.ProjectId, s.Name))
            .ToListAsync(cancellationToken);
        var ids = items.Select(i => i.Id).ToList();
        var versions = await _db.SkillVersions.AsNoTracking()
            .Where(v => ids.Contains(v.SkillId))
            .Select(v => new VersionRow(v.SkillId, v.Id, v.VersionNumber, v.ContentHash.Value))
            .ToListAsync(cancellationToken);
        var tombstones = (await _db.SkillTombstones.AsNoTracking()
                .Where(t => t.CreatorId == creatorId && names.Contains(t.Name))
                .Select(t => new { t.ProjectId, t.Name, t.LastVersion, t.RenamedTo, t.Versions })
                .ToListAsync(cancellationToken))
            .Select(t => new TombstoneRow(t.ProjectId, t.Name, new SyncRemoval(t.LastVersion, t.RenamedTo, HashesOf(t.Versions.Select(v => (v.Number, v.ContentHash))))))
            .ToList();
        var folderNames = folders.Count == 0 ? [] : await _db.Skills.AsNoTracking()
            .Where(s => s.CreatorId == creatorId && s.CurrentVersionId != null && s.ProjectId != null && folders.Contains(s.ProjectId.Value))
            .Select(s => new FolderRow(s.ProjectId!.Value, s.Name))
            .ToListAsync(cancellationToken);

        return await AssembleAsync(copies, items, versions, tombstones, folderNames, SkillNamedHashesAsync, cancellationToken);
    }

    private async Task<FactStore> AgentFactsAsync(Guid creatorId, IReadOnlyList<SyncCopy> copies, CancellationToken cancellationToken)
    {
        var names = copies.Select(c => c.Name).Distinct(StringComparer.Ordinal).ToList();
        var folders = FolderProjects(copies);

        var items = await _db.Agents.AsNoTracking()
            .Where(a => a.CreatorId == creatorId && a.CurrentVersionId != null && names.Contains(a.Name))
            .Select(a => new ItemRow(a.Id, a.ProjectId, a.Name))
            .ToListAsync(cancellationToken);
        var ids = items.Select(i => i.Id).ToList();
        var versions = await _db.AgentVersions.AsNoTracking()
            .Where(v => ids.Contains(v.AgentId))
            .Select(v => new VersionRow(v.AgentId, v.Id, v.VersionNumber, v.ContentHash.Value))
            .ToListAsync(cancellationToken);
        var tombstones = (await _db.AgentTombstones.AsNoTracking()
                .Where(t => t.CreatorId == creatorId && names.Contains(t.Name))
                .Select(t => new { t.ProjectId, t.Name, t.LastVersion, t.RenamedTo, t.Versions })
                .ToListAsync(cancellationToken))
            .Select(t => new TombstoneRow(t.ProjectId, t.Name, new SyncRemoval(t.LastVersion, t.RenamedTo, HashesOf(t.Versions.Select(v => (v.Number, v.ContentHash))))))
            .ToList();
        var folderNames = folders.Count == 0 ? [] : await _db.Agents.AsNoTracking()
            .Where(a => a.CreatorId == creatorId && a.CurrentVersionId != null && a.ProjectId != null && folders.Contains(a.ProjectId.Value))
            .Select(a => new FolderRow(a.ProjectId!.Value, a.Name))
            .ToListAsync(cancellationToken);

        return await AssembleAsync(copies, items, versions, tombstones, folderNames, AgentNamedHashesAsync, cancellationToken);
    }

    // Builds each line with its version hashes, then works out the renamed-manifest hash only for the versions a copy synced
    // whose stored hash is not the copy's, so an up-to-date copy costs no file read.
    private async Task<FactStore> AssembleAsync(
        IReadOnlyList<SyncCopy> copies, IReadOnlyList<ItemRow> items, IReadOnlyList<VersionRow> versions, IReadOnlyList<TombstoneRow> tombstones,
        IReadOnlyList<FolderRow> folderNames, Func<IReadOnlyList<(Guid VersionId, string Name)>, CancellationToken, Task<Dictionary<Guid, string>>> namedHashes,
        CancellationToken cancellationToken)
    {
        var projectIds = items.Where(i => i.ProjectId is not null).Select(i => i.ProjectId!.Value).Distinct().ToList();
        var projectNames = projectIds.Count == 0 ? new Dictionary<Guid, string>() : await _db.Projects.AsNoTracking()
            .Where(p => projectIds.Contains(p.Id))
            .Select(p => new { p.Id, p.Name })
            .ToDictionaryAsync(p => p.Id, p => p.Name, cancellationToken);

        var byItem = versions.GroupBy(v => v.ItemId).ToDictionary(g => g.Key, g => g.ToList());
        var wanted = new List<(Guid VersionId, string Name)>();
        foreach (var copy in copies)
        {
            if (copy.BaseVersion is not { } based || based < 1)
                continue;
            foreach (var item in items.Where(i => i.Name == copy.Name))
            {
                if (byItem.GetValueOrDefault(item.Id)?.FirstOrDefault(v => v.Number == based) is { } version &&
                    !SyncHash.Same(version.Hash, copy.Hash) && !wanted.Contains((version.VersionId, item.Name)))
                {
                    wanted.Add((version.VersionId, item.Name));
                }
            }
        }

        var named = wanted.Count == 0 ? [] : await namedHashes(wanted, cancellationToken);
        var lines = items
            .Where(i => byItem.ContainsKey(i.Id))
            .Select(i =>
            {
                var rows = byItem[i.Id];
                var current = rows.MaxBy(v => v.Number)!;
                return new SyncLine(
                    i.Id, i.ProjectId, i.ProjectId is { } p ? projectNames.GetValueOrDefault(p) : null, i.Name, rows.Min(v => v.Number), current.Number, current.Hash,
                    rows.ToDictionary(v => v.Number, v => new SyncVersion(v.Hash, named.GetValueOrDefault(v.VersionId))));
            })
            .ToList();
        return new FactStore(lines, tombstones, folderNames);
    }

    // A skill version with its SKILL.md's name set to the skill's current name, hashed as the registry hashes a skill: only
    // SKILL.md is read, the other files count by their stored hashes.
    private async Task<Dictionary<Guid, string>> SkillNamedHashesAsync(IReadOnlyList<(Guid VersionId, string Name)> wanted, CancellationToken cancellationToken)
    {
        var versionIds = wanted.Select(w => w.VersionId).Distinct().ToList();
        var files = await _db.SkillFiles.AsNoTracking()
            .Where(f => versionIds.Contains(f.SkillVersionId))
            .Select(f => new { f.Id, f.SkillVersionId, Path = f.RelativePath.Value, Hash = f.Sha256.Value })
            .ToListAsync(cancellationToken);
        var manifestIds = files.Where(f => f.Path.Equals(SkillQueryService.SkillManifestPath, StringComparison.OrdinalIgnoreCase)).Select(f => f.Id).ToList();
        var manifests = await _db.SkillFiles.AsNoTracking()
            .Where(f => manifestIds.Contains(f.Id))
            .Select(f => new { f.Id, f.Content })
            .ToDictionaryAsync(f => f.Id, f => f.Content, cancellationToken);

        var hashes = new Dictionary<Guid, string>();
        foreach (var (versionId, name) in wanted)
        {
            var ofVersion = files.Where(f => f.SkillVersionId == versionId).ToList();
            var manifest = ofVersion.FirstOrDefault(f => manifests.ContainsKey(f.Id));
            if (manifest is null || FrontMatter.Named(manifests[manifest.Id], name) is not { } renamed)
                continue;
            var renamedHash = Convert.ToHexString(SHA256.HashData(renamed));
            hashes[versionId] = Sha256Hash.OfFileHashes(ofVersion.Select(f => (f.Path, f.Id == manifest.Id ? renamedHash : f.Hash))).Value;
        }

        return hashes;
    }

    // An agent version with its front matter's name set to the agent's current name, as a client writes a renamed agent.
    private async Task<Dictionary<Guid, string>> AgentNamedHashesAsync(IReadOnlyList<(Guid VersionId, string Name)> wanted, CancellationToken cancellationToken)
    {
        var versionIds = wanted.Select(w => w.VersionId).Distinct().ToList();
        var contents = await _db.AgentVersions.AsNoTracking()
            .Where(v => versionIds.Contains(v.Id))
            .Select(v => new { v.Id, v.Content })
            .ToDictionaryAsync(v => v.Id, v => v.Content, cancellationToken);

        var hashes = new Dictionary<Guid, string>();
        foreach (var (versionId, name) in wanted)
        {
            if (contents.TryGetValue(versionId, out var content) && FrontMatter.Named(content, name) is { } renamed)
                hashes[versionId] = Sha256Hash.Of(renamed).Value;
        }

        return hashes;
    }

    private static List<Guid> FolderProjects(IEnumerable<SyncCopy> copies) =>
        copies.Where(c => c.FolderProjectId is { } f && f != c.ProjectId).Select(c => c.FolderProjectId!.Value).Distinct().ToList();

    private static IReadOnlyDictionary<int, string> HashesOf(IEnumerable<(int Number, string Hash)> versions)
    {
        var hashes = new Dictionary<int, string>();
        foreach (var (number, hash) in versions)
            hashes[number] = hash;
        return hashes;
    }

    private sealed record ItemRow(Guid Id, Guid? ProjectId, string Name);

    private sealed record VersionRow(Guid ItemId, Guid VersionId, int Number, string Hash);

    private sealed record TombstoneRow(Guid? ProjectId, string Name, SyncRemoval Removal);

    private sealed record FolderRow(Guid ProjectId, string Name);

    // What was loaded for one kind, cut per copy.
    private sealed record FactStore(IReadOnlyList<SyncLine> Lines, IReadOnlyList<TombstoneRow> Tombstones, IReadOnlyList<FolderRow> FolderNames)
    {
        public SyncFacts FactsFor(SyncCopy copy) => new(
            Lines.FirstOrDefault(l => l.ProjectId == copy.ProjectId && l.Name == copy.Name),
            Tombstones.FirstOrDefault(t => t.ProjectId == copy.ProjectId && t.Name == copy.Name)?.Removal,
            Lines.Where(l => l.ProjectId != copy.ProjectId && l.Name == copy.Name).ToList(),
            copy.FolderProjectId is { } folder && FolderNames.Any(f => f.ProjectId == folder && string.Equals(f.Name, copy.Name, StringComparison.OrdinalIgnoreCase)));
    }
}

/// <summary>The outcome of a sync state request: an answer per copy, or why the request was refused.</summary>
public sealed record SyncStateResult(IReadOnlyList<SyncStateAnswer>? Answers, string? Error)
{
    public static SyncStateResult Ok(IReadOnlyList<SyncStateAnswer> answers) => new(answers, null);

    public static SyncStateResult Invalid(string? error) => new(null, error ?? "The request is malformed.");
}
