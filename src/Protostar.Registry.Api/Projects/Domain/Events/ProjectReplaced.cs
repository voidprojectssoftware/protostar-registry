using Protostar.Registry.Api.Common;

namespace Protostar.Registry.Api.Projects;

/// <summary>A stand-in project is being deleted because <paramref name="ReplacementId"/> now holds everything it held.</summary>
/// <remarks>
/// A shallow clone is filed under a stand-in until a full clone of the same repo is seen; its sessions then move to the repo's
/// project and the stand-in is deleted (ADR 0002, ADR 0005). A harness memory folder nobody could place is filed under a
/// stand-in until a push places it; its memory then moves to the folder's project (ADR 0008). This is dispatched before the delete, so whatever refers to the
/// stand-in can follow it to the replacement first. Projects does not know what those are.
/// </remarks>
/// <param name="OwnerId">The owner of both projects.</param>
/// <param name="ProjectId">The stand-in, about to be deleted.</param>
/// <param name="ReplacementId">The project its sessions, or its memory folder, moved to.</param>
public sealed record ProjectReplaced(Guid OwnerId, Guid ProjectId, Guid ReplacementId) : IDomainEvent;
