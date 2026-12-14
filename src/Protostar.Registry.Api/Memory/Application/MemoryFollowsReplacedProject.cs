using Microsoft.EntityFrameworkCore;
using Protostar.Registry.Api.Common;
using Protostar.Registry.Api.Infrastructure;
using Protostar.Registry.Api.Projects;

namespace Protostar.Registry.Api.Memory;

/// <summary>Moves a stand-in project's memory files to the project that replaced it (ADR 0008).</summary>
/// <remarks>
/// A memory file references its project with a restricting foreign key, so the stand-in cannot be deleted while it holds
/// any. <see cref="ProjectReplaced"/> is dispatched before that delete, so the files move first, by the rules of
/// <see cref="MemoryFilesMove"/>, in one transaction.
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

        await MemoryFilesMove.IntoAsync(_db, owner, moving, replacement, cancellationToken);
        await _db.SaveChangesAndDispatchAsync(_events, cancellationToken);
    }
}
