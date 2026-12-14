using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Protostar.Registry.Api.Common;
using Protostar.Registry.Api.Identity;
using Protostar.Registry.Api.Infrastructure;

namespace Protostar.Registry.Api.Clusters;

/// <summary>Application service for a user's clusters: reading them, and changing their names and members (ADR 0005).</summary>
/// <remarks>Everything is scoped to the owner, so another user's cluster or item answers as missing.</remarks>
public sealed class ClusterService
{
    // A request retries when another one changed the same members, or deleted what it was adding, between its read and its save.
    private const int Attempts = 3;

    // How many projects to name when an item is not found.
    private const int MaxSuggestions = 5;

    private readonly RegistryDbContext _db;

    public ClusterService(RegistryDbContext db) => _db = db;

    /// <summary>The owner's clusters with their members, by name.</summary>
    public async Task<IReadOnlyList<ClusterView>> ListAsync(RegistryCaller caller, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<ClusterService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Cluster).Caller(caller);
        try
        {
            var ownerId = caller.UserId;
            var clusters = await _db.Clusters.AsNoTracking().Include(c => c.Members).Where(c => c.OwnerId == ownerId).ToListAsync(cancellationToken);
            var items = await ItemsAsync(ownerId, cancellationToken);
            activity.Items(clusters.Count).Outcome(ProtostarOutcome.Ok);
            return clusters.OrderBy(c => c.Name, StringComparer.Ordinal).Select(c => ClusterView.Of(c, items)).ToList();
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    /// <summary>One cluster with its members.</summary>
    public async Task<ClusterResult> GetAsync(RegistryCaller caller, string name, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<ClusterService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Cluster, name: name).Caller(caller);
        try
        {
            return Record(activity, await _db.Clusters.AsNoTracking().Include(c => c.Members).SingleOrDefaultAsync(c => c.OwnerId == caller.UserId && c.Name == name, cancellationToken) is { } cluster
                ? ClusterResult.Ok(ClusterView.Of(cluster, await ItemsAsync(caller.UserId, cancellationToken)))
                : ClusterResult.NotFound(name));
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    /// <summary>Every item one cluster covers, by id: its personal skills and agents, the skills and agents of its projects, its projects and its configuration.</summary>
    /// <remarks>
    /// <see cref="ClusterCoverage"/> decides; this loads the owner's skills and agents and names the projects (registry#133). A machine's own
    /// choices, such as items it leaves alone, are the machine's and not part of the answer.
    /// </remarks>
    public async Task<ClusterCoverageResult> CoverageAsync(RegistryCaller caller, string name, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<ClusterService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Cluster, name: name).Caller(caller);
        try
        {
            var ownerId = caller.UserId;
            if (await _db.Clusters.AsNoTracking().Include(c => c.Members).SingleOrDefaultAsync(c => c.OwnerId == ownerId && c.Name == name, cancellationToken) is not { } cluster)
            {
                var missing = ClusterResult.NotFound(name);
                activity.Refused(missing.Error!.Value);
                return new ClusterCoverageResult(null, missing);
            }

            var skills = await _db.Skills.AsNoTracking().Where(s => s.CreatorId == ownerId)
                .Select(s => new CoverableItem(ClusterItemKind.Skill, s.Id, s.Name, s.ProjectId)).ToListAsync(cancellationToken);
            var agents = await _db.Agents.AsNoTracking().Where(a => a.CreatorId == ownerId)
                .Select(a => new CoverableItem(ClusterItemKind.Agent, a.Id, a.Name, a.ProjectId)).ToListAsync(cancellationToken);
            var members = ClusterView.Of(cluster, await ItemsAsync(ownerId, cancellationToken)).Members;
            var projectNames = await _db.Projects.AsNoTracking().Where(p => p.OwnerId == ownerId).ToDictionaryAsync(p => p.Id, p => p.Name, cancellationToken);
            var covered = ClusterCoverage.Of(cluster, skills.Concat(agents))
                .OrderBy(c => c.Item.ProjectId is null ? "" : projectNames.GetValueOrDefault(c.Item.ProjectId.Value) ?? "", StringComparer.Ordinal)
                .ThenBy(c => c.Item.Name, StringComparer.Ordinal).ThenBy(c => c.Item.Id)
                .Select(c => new ClusterCoveredItem(c.Item.Kind, c.Item.Id, c.Item.Name, c.Item.ProjectId,
                    c.Item.ProjectId is { } project ? projectNames.GetValueOrDefault(project) : null, c.Via))
                .ToList();
            var view = new ClusterCoverageView(
                cluster.Id, cluster.Name,
                [.. covered.Where(c => c.Kind == ClusterItemKind.Skill)], [.. covered.Where(c => c.Kind == ClusterItemKind.Agent)],
                [.. members.Where(m => m.Kind == ClusterItemKind.Project)], members.FirstOrDefault(m => m.Kind == ClusterItemKind.Configuration));
            activity.ResourceId(cluster.Id).Items(covered.Count).Outcome(ProtostarOutcome.Ok);
            return new ClusterCoverageResult(view, null);
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    /// <summary>Creates an empty cluster.</summary>
    public async Task<ClusterResult> CreateAsync(RegistryCaller caller, string? name, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<ClusterService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Cluster, name: name).Caller(caller);
        try
        {
            var ownerId = caller.UserId;
            if (Cluster.NameProblem(name) is { } problem)
                return Record(activity, ClusterResult.Fail(ClusterError.Invalid, problem));
            // A sign-in outlives a database that was reset.
            if (!await _db.Users.AnyAsync(u => u.Id == ownerId, cancellationToken))
                return Record(activity, ClusterResult.Fail(ClusterError.UnknownOwner, "The signed-in user no longer exists."));

            var cluster = _db.Clusters.Add(Cluster.Create(ownerId, name!, DateTimeOffset.UtcNow)).Entity;
            return Record(activity, await SaveNameAsync(cluster, cancellationToken) ?? ClusterResult.Ok(ClusterView.Of(cluster, [])), ProtostarOutcome.Created);
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    /// <summary>Renames a cluster. Its members stay.</summary>
    public async Task<ClusterResult> RenameAsync(RegistryCaller caller, string name, string? newName, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<ClusterService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Cluster, name: name).Caller(caller);
        try
        {
            var ownerId = caller.UserId;
            if (Cluster.NameProblem(newName) is { } problem)
                return Record(activity, ClusterResult.Fail(ClusterError.Invalid, problem));
            if (await LoadAsync(ownerId, name, cancellationToken) is not { } cluster)
                return Record(activity, ClusterResult.NotFound(name));

            cluster.Rename(newName!);
            return Record(activity, await SaveNameAsync(cluster, cancellationToken) ?? ClusterResult.Ok(ClusterView.Of(cluster, await ItemsAsync(ownerId, cancellationToken))));
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    /// <summary>Deletes a cluster and none of its members.</summary>
    /// <remarks>On success the result has no error and no cluster.</remarks>
    public async Task<ClusterResult> DeleteAsync(RegistryCaller caller, string name, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<ClusterService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Cluster, name: name).Caller(caller);
        try
        {
            return Record(activity, await _db.Clusters.Where(c => c.OwnerId == caller.UserId && c.Name == name).ExecuteDeleteAsync(cancellationToken) > 0
                ? ClusterResult.Deleted()
                : ClusterResult.NotFound(name));
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    /// <summary>What deleting the cluster <paramref name="name"/> removes: the cluster alone, and which members stay.</summary>
    /// <remarks>The one source of these facts for the CLI's question and the MCP tool (ADR 0007).</remarks>
    public async Task<DeleteStep<ClusterResult, ClusterDeletePreview>> PreviewDeleteAsync(RegistryCaller caller, string? name, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<ClusterService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Cluster, name: name).Caller(caller);
        try
        {
            var found = await GetAsync(caller, name ?? "", cancellationToken);
            return Record(activity, found.Cluster is { } cluster
                ? new(found, ClusterDeletePreview.Of(cluster))
                : DeleteStep<ClusterResult, ClusterDeletePreview>.NotFound(found));
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    /// <summary>Deletes the cluster <paramref name="name"/> when <paramref name="confirm"/> is its name in full; answers what went.</summary>
    public async Task<DeleteStep<ClusterResult, ClusterDeletePreview>> DeleteAsync(
        RegistryCaller caller, string? name, string? confirm, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<ClusterService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Cluster, name: name).Caller(caller);
        try
        {
            var preview = await PreviewDeleteAsync(caller, name, cancellationToken);
            if (preview.Preview is not { } goes)
                return Record(activity, preview);
            if (DeleteConfirmation.Problem(goes.Confirm, confirm) is { } problem)
                return Record(activity, DeleteStep<ClusterResult, ClusterDeletePreview>.Refused(preview.Find, DeleteRefusal.NotConfirmed, problem));

            var deleted = await DeleteAsync(caller, goes.Name, cancellationToken);
            return Record(activity, deleted.Error is null ? preview : DeleteStep<ClusterResult, ClusterDeletePreview>.NotFound(deleted));
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    /// <summary>The names of the owner's clusters that hold the item <paramref name="itemId"/>, which it leaves when it is deleted.</summary>
    /// <remarks>For the delete preview of a skill or agent; the item itself does not know its clusters (ADR 0005).</remarks>
    public async Task<IReadOnlyList<string>> HoldingAsync(RegistryCaller caller, Guid itemId, CancellationToken cancellationToken) =>
        await _db.Clusters.AsNoTracking()
            .Where(c => c.OwnerId == caller.UserId && c.Members.Any(m => m.ItemId == itemId))
            .Select(c => c.Name)
            .OrderBy(n => n)
            .ToListAsync(cancellationToken);

    /// <summary>Adds every item <paramref name="requested"/> names, or none when one of them cannot be added.</summary>
    /// <remarks>An item that is a member already is reported as unchanged.</remarks>
    public async Task<ClusterResult> AddAsync(RegistryCaller caller, string name, IReadOnlyList<ClusterItemRequest?>? requested, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<ClusterService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Cluster, name: name).Caller(caller);
        try
        {
            if (References(requested) is not { } references)
                return Record(activity, NoItems);
            var ownerId = caller.UserId;
            return Record(activity, await ChangeMembersAsync(ownerId, name, async (cluster, items) =>
            {
                var chosen = new List<ClusterItem>();
                foreach (var reference in references)
                {
                    var matches = reference.Pick(items).ToList();
                    if (matches.Count != 1)
                        return matches.Count > 1 ? ClusterResult.Ambiguous(reference, matches, items) : await MissingAsync(ownerId, reference, items, cancellationToken);
                    chosen.Add(matches[0]);
                }

                var (added, unchanged) = (new List<ClusterItem>(), new List<ClusterItemReference>());
                foreach (var item in chosen.DistinctBy(i => i.Id))
                {
                    // Nothing is saved on a refusal, so a configuration added earlier in this request is not kept either.
                    if (cluster.ConfigurationTaken(item.Kind, item.Id) is { } heldId)
                        return ConfigurationTaken(cluster.Name, item, items.Single(i => i.Id == heldId));
                    if (cluster.Add(item.Kind, item.Id))
                        added.Add(item);
                    else
                        unchanged.Add(new ClusterItemReference(item.Kind, item.Name));
                }

                return ClusterResult.Ok(ClusterView.Of(cluster, items), added, unchanged);
            }, cancellationToken));
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    /// <summary>Removes every item <paramref name="requested"/> names, or none when one of them is ambiguous.</summary>
    /// <remarks>
    /// Names are looked up among the members only. One that names no member is reported as unchanged, whether or not such
    /// an item exists: a deleted item left the cluster by itself.
    /// </remarks>
    public async Task<ClusterResult> RemoveAsync(RegistryCaller caller, string name, IReadOnlyList<ClusterItemRequest?>? requested, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<ClusterService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Cluster, name: name).Caller(caller);
        try
        {
            if (References(requested) is not { } references)
                return Record(activity, NoItems);
            return Record(activity, await ChangeMembersAsync(caller.UserId, name, (cluster, items) =>
            {
                var members = items.Where(i => cluster.Contains(i.Id)).ToList();
                var (removed, unchanged) = (new List<ClusterItem>(), new List<ClusterItemReference>());
                foreach (var reference in references.Distinct())
                {
                    var matches = reference.Pick(members).ToList();
                    if (matches.Count > 1)
                        return Task.FromResult(ClusterResult.Ambiguous(reference, matches, members));
                    if (matches.Count == 0)
                        unchanged.Add(reference);
                    else if (cluster.Remove(matches[0].Id))
                        removed.Add(matches[0]);
                }

                return Task.FromResult(ClusterResult.Ok(ClusterView.Of(cluster, items), removed, unchanged));
            }, cancellationToken));
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    /// <summary>Adds the items an agent named, each with its kind in words; as <see cref="AddAsync(RegistryCaller, string, IReadOnlyList{ClusterItemRequest?}?, CancellationToken)"/>.</summary>
    /// <remarks>A kind other than <c>skill</c>, <c>agent</c>, <c>project</c> or <c>configuration</c> (any case) is refused before anything is looked up.</remarks>
    public async Task<ClusterResult> AddAsync(RegistryCaller caller, string? name, IReadOnlyList<ClusterItemText?>? items, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<ClusterService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Cluster, name: name).Caller(caller);
        try
        {
            return Record(activity, Named(name, items, out var requests) is { } refused ? refused : await AddAsync(caller, name!, requests, cancellationToken));
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    /// <summary>Removes the items an agent named, each with its kind in words; as <see cref="RemoveAsync(RegistryCaller, string, IReadOnlyList{ClusterItemRequest?}?, CancellationToken)"/>.</summary>
    public async Task<ClusterResult> RemoveAsync(RegistryCaller caller, string? name, IReadOnlyList<ClusterItemText?>? items, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<ClusterService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Cluster, name: name).Caller(caller);
        try
        {
            return Record(activity, Named(name, items, out var requests) is { } refused ? refused : await RemoveAsync(caller, name!, requests, cancellationToken));
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    // Tags the span with the cluster a request acted on and how it ended: a refusal by its error, else success.
    private static ClusterResult Record(Activity? activity, ClusterResult result, string success = ProtostarOutcome.Ok)
    {
        if (result.Cluster is { } cluster)
            activity.ResourceId(cluster.Id).ResourceName(cluster.Name);
        if (result.Error is { } error)
            activity.Refused(error);
        else
            activity.Items(result.Changed.Count).Outcome(result.Changed.Count == 0 && result.Unchanged.Count > 0 ? ProtostarOutcome.Unchanged : success);
        return result;
    }

    // Tags a delete step: refused by the confirmation, refused by the lookup, or what goes.
    private static DeleteStep<ClusterResult, ClusterDeletePreview> Record(Activity? activity, DeleteStep<ClusterResult, ClusterDeletePreview> step)
    {
        if (step.Refusal != DeleteRefusal.None)
            activity.Refused(step.Refusal);
        else if (step.Preview is null)
            Record(activity, step.Find);
        else
            activity.ResourceId(step.Find.Cluster?.Id).ResourceName(step.Preview.Name).Outcome(ProtostarOutcome.Ok);
        return step;
    }

    // A second configuration, refused naming the one the cluster carries (which may have been named earlier in the same request).
    private static ClusterResult ConfigurationTaken(string cluster, ClusterItem adding, ClusterItem held) =>
        ClusterResult.Fail(
            ClusterError.ConfigurationTaken,
            $"The cluster '{cluster}' carries the configuration '{held.Name}', and a cluster carries only one. Remove '{held.Name}' from it first to carry '{adding.Name}' instead.",
            new ClusterItemReference(adding.Kind, adding.Name),
            carried: held);

    private static readonly ClusterResult NoItems = ClusterResult.Fail(ClusterError.Invalid, "Name at least one item, each with a name.");

    // A cluster name and items in words, read as a request; the refusal when the cluster is unnamed or a kind is not one.
    private static ClusterResult? Named(string? name, IReadOnlyList<ClusterItemText?>? items, out List<ClusterItemRequest?> requests)
    {
        requests = [];
        if (string.IsNullOrWhiteSpace(name))
            return ClusterResult.Fail(ClusterError.Invalid, "Name the cluster.");
        foreach (var item in items ?? [])
        {
            ClusterItemKind? kind = null;
            if (!string.IsNullOrWhiteSpace(item?.Kind))
            {
                var known = Enum.GetValues<ClusterItemKind>().Where(k => k.ToString().Equals(item.Kind.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
                if (known.Count != 1)
                    return ClusterResult.Fail(ClusterError.Invalid, $"'{item.Kind}' is not a kind: give skill, agent, project or configuration, or leave it out.");
                kind = known[0];
            }

            requests.Add(item is null ? null : new ClusterItemRequest(item.Name, kind));
        }

        return null;
    }

    // A change names at least one item, and every item has a name; otherwise nothing is looked up.
    private static List<ClusterItemReference>? References(IReadOnlyList<ClusterItemRequest?>? requested) =>
        requested is { Count: > 0 } items && items.All(i => !string.IsNullOrWhiteSpace(i?.Name))
            ? items.Select(i => new ClusterItemReference(i!.Kind, i.Name!)).ToList()
            : null;

    /// <summary>Runs <paramref name="change"/> on the loaded cluster and the owner's items, and saves it unless it failed.</summary>
    private async Task<ClusterResult> ChangeMembersAsync(
        Guid ownerId, string name, Func<Cluster, IReadOnlyList<ClusterItem>, Task<ClusterResult>> change, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            if (await LoadAsync(ownerId, name, cancellationToken) is not { } cluster)
                return ClusterResult.NotFound(name);

            var result = await change(cluster, await ItemsAsync(ownerId, cancellationToken));
            if (result.Error is not null)
                return result;

            try
            {
                await _db.SaveChangesRacingAsync(cancellationToken);
                return result;
            }
            catch (DbUpdateException ex) when (attempt < Attempts && (ex is DbUpdateConcurrencyException ||
                ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation or PostgresErrorCodes.ForeignKeyViolation }))
            {
                // Another request added or removed the same member first, or deleted the cluster or the item. Look again.
                _db.ChangeTracker.Clear();
            }
        }
    }

    /// <summary>Saves a new or renamed cluster; the failure when its name was taken or it was deleted meanwhile, else <c>null</c>.</summary>
    private async Task<ClusterResult?> SaveNameAsync(Cluster cluster, CancellationToken cancellationToken)
    {
        try
        {
            await _db.SaveChangesRacingAsync(cancellationToken);
            return null;
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            return ClusterResult.Fail(ClusterError.NameTaken, $"You already have a cluster named '{cluster.Name}'.");
        }
        catch (DbUpdateConcurrencyException)
        {
            return ClusterResult.Fail(ClusterError.NotFound, "The cluster was deleted meanwhile.");
        }
    }

    /// <summary>Why nothing that can be a member fits <paramref name="reference"/>: it is in a project, or the user has no such item.</summary>
    private async Task<ClusterResult> MissingAsync(Guid ownerId, ClusterItemReference reference, IReadOnlyList<ClusterItem> items, CancellationToken cancellationToken)
    {
        var (kind, name) = reference;
        var inProjects = new HashSet<Guid>();
        if (kind is null or ClusterItemKind.Skill)
            inProjects.UnionWith(await _db.Skills.Where(s => s.CreatorId == ownerId && s.Name == name && s.ProjectId != null).Select(s => s.ProjectId!.Value).ToListAsync(cancellationToken));
        if (kind is null or ClusterItemKind.Agent)
            inProjects.UnionWith(await _db.Agents.Where(a => a.CreatorId == ownerId && a.Name == name && a.ProjectId != null).Select(a => a.ProjectId!.Value).ToListAsync(cancellationToken));

        var projects = items.Where(i => i.Kind == ClusterItemKind.Project).ToList();
        var holding = projects.Where(p => inProjects.Contains(p.Id)).ToList();
        if (holding.Count > 0)
        {
            return ClusterResult.Fail(
                ClusterError.ItemInProject,
                $"'{name}' belongs to the project {string.Join(" and the project ", holding.Select(p => p.Name))}. A project's skills and agents come with it, so add the project instead.",
                reference, ClusterCandidate.Of(holding, items));
        }

        var what = kind switch
        {
            ClusterItemKind.Skill => "personal skill",
            ClusterItemKind.Agent => "personal agent",
            ClusterItemKind.Project => "project",
            ClusterItemKind.Configuration => "configuration",
            _ => "personal skill, personal agent, project or configuration",
        };
        // A project's origin is often a whole remote URL, so someone who typed part of it, or of the name, is told the name.
        var close = kind is null or ClusterItemKind.Project
            ? projects.Where(p => p.Name.Contains(name, StringComparison.OrdinalIgnoreCase) || p.Origin!.Contains(name, StringComparison.OrdinalIgnoreCase)).Take(MaxSuggestions).ToList()
            : [];
        return ClusterResult.Fail(ClusterError.ItemNotFound, $"You have no {what} named '{name}'.", reference, ClusterCandidate.Of(close, items));
    }

    private Task<Cluster?> LoadAsync(Guid ownerId, string name, CancellationToken cancellationToken) =>
        _db.Clusters.Include(c => c.Members).SingleOrDefaultAsync(c => c.OwnerId == ownerId && c.Name == name, cancellationToken);

    /// <summary>Everything of the owner's that can be a member, by kind and then name.</summary>
    private async Task<IReadOnlyList<ClusterItem>> ItemsAsync(Guid ownerId, CancellationToken cancellationToken)
    {
        var skills = await _db.Skills.Where(s => s.CreatorId == ownerId && s.ProjectId == null)
            .Select(s => new ClusterItem(ClusterItemKind.Skill, s.Id, s.Name)).ToListAsync(cancellationToken);
        var agents = await _db.Agents.Where(a => a.CreatorId == ownerId && a.ProjectId == null)
            .Select(a => new ClusterItem(ClusterItemKind.Agent, a.Id, a.Name)).ToListAsync(cancellationToken);
        var projects = await _db.Projects.Where(p => p.OwnerId == ownerId)
            .Select(p => new ClusterItem(ClusterItemKind.Project, p.Id, p.Name, p.Origin)).ToListAsync(cancellationToken);
        var configurations = await _db.Configurations.Where(c => c.CreatorId == ownerId)
            .Select(c => new ClusterItem(ClusterItemKind.Configuration, c.Id, c.Name)).ToListAsync(cancellationToken);
        return [.. skills.Concat(agents).Concat(projects).Concat(configurations).OrderBy(i => i.Kind).ThenBy(i => i.Name, StringComparer.Ordinal).ThenBy(i => i.Id)];
    }
}

/// <summary>An item as an agent names it to add or remove: a name, and its kind in words.</summary>
/// <param name="Name">A personal skill's, agent's or configuration's exact name, a project's name ignoring case, or a project's or configuration's id.</param>
/// <param name="Kind"><c>skill</c>, <c>agent</c>, <c>project</c> or <c>configuration</c> in any case; <c>null</c> when only one item has the name.</param>
public sealed record ClusterItemText(
    [property: System.ComponentModel.Description("A personal skill's, agent's or configuration's exact name, a project's name (any case), or a project's or configuration's id.")] string? Name,
    [property: System.ComponentModel.Description("skill, agent, project or configuration. Needed only when the name fits more than one item.")] string? Kind = null);

/// <summary>A cluster and its members under their current names.</summary>
public sealed record ClusterView(Guid Id, string Name, DateTimeOffset CreatedAt, IReadOnlyList<ClusterItem> Members)
{
    /// <summary><paramref name="cluster"/> with its members named from <paramref name="items"/>, in that order.</summary>
    internal static ClusterView Of(Cluster cluster, IReadOnlyList<ClusterItem> items) =>
        new(cluster.Id, cluster.Name, cluster.CreatedAt, items.Where(i => cluster.Contains(i.Id)).ToList());
}

/// <summary>Why a cluster request failed, so the endpoint can map it to a status code.</summary>
public enum ClusterError
{
    /// <summary>The caller has no cluster of that name.</summary>
    NotFound,

    /// <summary>The name is not allowed.</summary>
    Invalid,

    /// <summary>The caller already has a cluster of that name.</summary>
    NameTaken,

    /// <summary>The caller's sign-in is for a user that does not exist.</summary>
    UnknownOwner,

    /// <summary>The name fits more than one item.</summary>
    ItemAmbiguous,

    /// <summary>Nothing fits the name.</summary>
    ItemNotFound,

    /// <summary>The name is a project's skill or agent, which is a member only through its project.</summary>
    ItemInProject,

    /// <summary>The item is a configuration, and the cluster carries another one.</summary>
    ConfigurationTaken,
}

/// <summary>An item a failed request may have meant.</summary>
/// <param name="Item">The item.</param>
/// <param name="NameIsUnique">Whether its kind and name are enough to name it; when not, a project needs its id.</param>
public sealed record ClusterCandidate(ClusterItem Item, bool NameIsUnique)
{
    internal static IReadOnlyList<ClusterCandidate> Of(IReadOnlyList<ClusterItem> candidates, IReadOnlyList<ClusterItem> among) =>
        candidates.Select(c => new ClusterCandidate(c, among.Count(new ClusterItemReference(c.Kind, c.Name).Matches) == 1)).ToList();
}

/// <summary>The outcome of a cluster request: the cluster afterwards and what changed, or why nothing did.</summary>
/// <param name="Cluster">The cluster; <c>null</c> on failure.</param>
/// <param name="Changed">The items added or removed.</param>
/// <param name="Unchanged">What was asked for and already so.</param>
/// <param name="Error">Why it failed; <c>null</c> on success.</param>
/// <param name="Message">The failure in words.</param>
/// <param name="Item">For an item's failure, the item as the request named it.</param>
/// <param name="Candidates">For an item's failure, what may have been meant.</param>
/// <param name="Carried">For <see cref="ClusterError.ConfigurationTaken"/>, the configuration the cluster carries.</param>
public sealed record ClusterResult(
    ClusterView? Cluster, IReadOnlyList<ClusterItem> Changed, IReadOnlyList<ClusterItemReference> Unchanged,
    ClusterError? Error, string? Message, ClusterItemReference? Item, IReadOnlyList<ClusterCandidate> Candidates, ClusterItem? Carried = null)
{
    internal static ClusterResult Ok(ClusterView cluster, IReadOnlyList<ClusterItem>? changed = null, IReadOnlyList<ClusterItemReference>? unchanged = null) =>
        new(cluster, changed ?? [], unchanged ?? [], null, null, null, []);

    internal static ClusterResult Fail(
        ClusterError error, string message, ClusterItemReference? item = null, IReadOnlyList<ClusterCandidate>? candidates = null, ClusterItem? carried = null) =>
        new(null, [], [], error, message, item, candidates ?? [], carried);

    internal static ClusterResult Deleted() => new(null, [], [], null, null, null, []);

    internal static ClusterResult NotFound(string name) => Fail(ClusterError.NotFound, $"You have no cluster named '{name}'.");

    internal static ClusterResult Ambiguous(ClusterItemReference item, IReadOnlyList<ClusterItem> matches, IReadOnlyList<ClusterItem> among) =>
        Fail(
            ClusterError.ItemAmbiguous,
            $"'{item.Name}' fits more than one item: {string.Join(", ", matches.Select(m => $"the {m.Kind.ToString().ToLowerInvariant()} {m.Name}"))}. Say which.",
            item, ClusterCandidate.Of(matches, among));
}

/// <summary>What deleting a cluster removes and what stays: the delete preview the CLI's question and <c>delete_cluster</c> share.</summary>
/// <param name="Id">The cluster's id (ADR 0009).</param>
/// <param name="Name">The cluster's name.</param>
/// <param name="Confirm">What <c>confirm</c> must be to delete it: its name.</param>
/// <param name="Members">Its members, which stay in the registry: only the cluster goes.</param>
/// <param name="Goes">What the delete removes, in a sentence.</param>
/// <param name="Stays">What it leaves, in a sentence.</param>
public sealed record ClusterDeletePreview(Guid Id, string Name, string Confirm, IReadOnlyList<ClusterItem> Members, string Goes, string Stays)
{
    internal static ClusterDeletePreview Of(ClusterView cluster) => new(
        cluster.Id,
        cluster.Name,
        cluster.Name,
        cluster.Members,
        $"The cluster {cluster.Name} goes; it cannot be undone. A machine that keeps to it is told at its next sync that it is gone.",
        cluster.Members.Count switch
        {
            0 => "It is empty, so no member is affected.",
            1 => "Its one member stays in the registry, untouched.",
            var n => $"Its {n} members stay in the registry, untouched.",
        });
}

/// <summary>One skill or agent a cluster covers.</summary>
/// <param name="Kind">Skill or agent.</param>
/// <param name="Id">The item's id (ADR 0009).</param>
/// <param name="Name">Its current name.</param>
/// <param name="ProjectId">Its project; <c>null</c> for a personal one.</param>
/// <param name="Project">That project's short name.</param>
/// <param name="Via">Why the cluster covers it: as a member itself, or through its project.</param>
public sealed record ClusterCoveredItem(ClusterItemKind Kind, Guid Id, string Name, Guid? ProjectId, string? Project, CoverageReason Via);

/// <summary>What a cluster covers, by id.</summary>
/// <param name="Id">The cluster's id.</param>
/// <param name="Name">The cluster's name.</param>
/// <param name="Skills">Every skill it covers, personal ones first, then by project and name.</param>
/// <param name="Agents">Every agent it covers, in the same order.</param>
/// <param name="Projects">Its member projects, whose memory and sessions it covers too.</param>
/// <param name="Configuration">The configuration it carries, if any.</param>
public sealed record ClusterCoverageView(
    Guid Id, string Name, IReadOnlyList<ClusterCoveredItem> Skills, IReadOnlyList<ClusterCoveredItem> Agents, IReadOnlyList<ClusterItem> Projects,
    ClusterItem? Configuration);

/// <summary>A cluster's coverage, or why there is none.</summary>
public sealed record ClusterCoverageResult(ClusterCoverageView? Coverage, ClusterResult? Refused);
