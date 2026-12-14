using Microsoft.EntityFrameworkCore;
using Protostar.Registry.Api.Common;
using Protostar.Registry.Api.Infrastructure;
using Protostar.Registry.Api.Projects;

namespace Protostar.Registry.Api.Memory;

/// <summary>Moves a stand-in project's memory files to the project that replaced it (ADR 0008).</summary>
/// <remarks>
/// <para>
/// A memory file references its project with a restricting foreign key, so the stand-in cannot be deleted while it holds
/// any. <see cref="ProjectReplaced"/> is dispatched before that delete, so the files move first.
/// </para>
/// <para>
/// A path the replacement has no file at is moved as it is (<see cref="MemoryFile.MoveTo"/>). A path it already has, such as
/// <c>MEMORY.md</c> backed up from another machine, cannot be a second file: the unique (owner, project, path) index says so.
/// The replacement's file takes the stand-in's in (<see cref="MemoryFile.Absorb"/>), keeping every version of both, and the
/// stand-in's file is deleted with its search entries. Everything is saved in one transaction.
/// </para>
/// </remarks>
public sealed class MemoryFollowsReplacedProject : IDomainEventHandler<ProjectReplaced>
{
    private readonly RegistryDbContext _db;
    private readonly IDomainEventDispatcher _events;

    public MemoryFollowsReplacedProject(RegistryDbContext db, IDomainEventDispatcher events)
    {
        _db = db;
        _events = events;
    }

    public async Task HandleAsync(ProjectReplaced domainEvent, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartHandler<MemoryFollowsReplacedProject>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Project, domainEvent.ReplacementId).Owner(domainEvent.OwnerId);
        try
        {
            await MoveFilesAsync(domainEvent, cancellationToken);
            activity.Outcome(ProtostarOutcome.Ok);
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    private async Task MoveFilesAsync(ProjectReplaced domainEvent, CancellationToken cancellationToken)
    {
        var (owner, standIn, replacement) = (domainEvent.OwnerId, domainEvent.ProjectId, domainEvent.ReplacementId);
        var moving = await _db.MemoryFiles.Include(f => f.Versions).Include(f => f.Copies)
            .Where(f => f.OwnerId == owner && f.ProjectId == standIn)
            .ToListAsync(cancellationToken);
        if (moving.Count == 0)
            return;

        var paths = moving.Select(f => f.Path).ToList();
        var there = await _db.MemoryFiles.Include(f => f.Versions).Include(f => f.Copies)
            .Where(f => f.OwnerId == owner && f.ProjectId == replacement && paths.Contains(f.Path))
            .ToDictionaryAsync(f => f.Path.Value, StringComparer.Ordinal, cancellationToken);

        var now = DateTimeOffset.UtcNow;
        foreach (var file in moving)
        {
            if (there.TryGetValue(file.Path.Value, out var existing))
            {
                existing.Absorb(file, now);
                _db.MemoryFiles.Remove(file);
            }
            else
            {
                file.MoveTo(replacement, now);
            }
        }

        await _db.SaveChangesAndDispatchAsync(_events, cancellationToken);
    }
}
