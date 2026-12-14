using Microsoft.EntityFrameworkCore;
using Npgsql;
using Protostar.Registry.Api.Common;
using Protostar.Registry.Api.Infrastructure;
using Protostar.Registry.Api.Projects;

namespace Protostar.Registry.Api.Clusters;

/// <summary>Moves a stand-in project's cluster memberships to the project that replaced it (registry#107).</summary>
/// <remarks>
/// <para>
/// A shallow clone's stand-in is deleted once a full clone of the same repo takes its sessions, and the membership row's
/// foreign key would delete its memberships with it (ADR 0005). <see cref="ProjectReplaced"/> is dispatched before that
/// delete, so the memberships are re-pointed first and the cascade finds none.
/// </para>
/// <para>
/// A cluster that already holds the replacement keeps that one membership, and the stand-in's is dropped. Both statements
/// run in one transaction. Another request adding the replacement to the same cluster between them makes the update fail
/// on the key; the transaction is then tried again, and finds the replacement already there.
/// </para>
/// </remarks>
public sealed class FollowReplacedProject : IDomainEventHandler<ProjectReplaced>
{
    private const int Attempts = 3;

    private readonly RegistryDbContext _db;

    public FollowReplacedProject(RegistryDbContext db) => _db = db;

    public async Task HandleAsync(ProjectReplaced domainEvent, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartHandler<FollowReplacedProject>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Project, domainEvent.ReplacementId).Owner(domainEvent.OwnerId);
        try
        {
            await FollowAsync(domainEvent, cancellationToken);
            activity.Outcome(ProtostarOutcome.Ok);
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    private async Task FollowAsync(ProjectReplaced domainEvent, CancellationToken cancellationToken)
    {
        var (standIn, replacement) = (domainEvent.ProjectId, domainEvent.ReplacementId);
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await _db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
                {
                    await using var transaction = await _db.Database.BeginTransactionAsync(cancellationToken);
                    var members = _db.Set<ClusterMember>();
                    await members
                        .Where(m => m.ProjectId == standIn && members.Any(r => r.ClusterId == m.ClusterId && r.ItemId == replacement))
                        .ExecuteDeleteAsync(cancellationToken);
                    // Raw SQL because ItemId is part of the key, which EF does not update.
                    await _db.Database.ExecuteSqlAsync(
                        $"""UPDATE "ClusterMembers" SET "ProjectId" = {replacement}, "ItemId" = {replacement} WHERE "ProjectId" = {standIn}""",
                        cancellationToken);
                    await transaction.CommitAsync(cancellationToken);
                });
                return;
            }
            catch (PostgresException ex) when (attempt < Attempts && ex.SqlState == PostgresErrorCodes.UniqueViolation)
            {
                // Lost a race with an add of the replacement to one of these clusters: go round again.
            }
        }
    }
}
