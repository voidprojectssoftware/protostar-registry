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

    // A push to the stand-in or the replacement stored meanwhile refuses the save (ADR 0023) instead of being deleted with a merged
    // file. Only the memory is forgotten and moved again: the unit of work also holds the replace itself, which the caller saves.
    private async Task MoveFilesAsync(ProjectReplaced domainEvent, CancellationToken cancellationToken)
    {
        var (owner, standIn, replacement) = (domainEvent.OwnerId, domainEvent.ProjectId, domainEvent.ReplacementId);
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                var moving = await _db.MemoryFiles
                    .Where(f => f.OwnerId == owner && f.ProjectId == standIn)
                    .LoadWholeAsync(_db, cancellationToken);
                if (moving.Count == 0)
                    return;

                await MemoryFilesMove.IntoAsync(_db, owner, moving, replacement, cancellationToken);
                if (attempt < 3)
                    await _db.SaveChangesRacingAndDispatchAsync(_events, cancellationToken);
                else
                    await _db.SaveChangesAndDispatchAsync(_events, cancellationToken);
                return;
            }
            catch (Exception ex) when (attempt < 3 && MemoryRace.Lost(ex))
            {
                MemoryFileQueries.Forget(_db);
            }
        }
    }
}
