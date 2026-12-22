using Microsoft.EntityFrameworkCore;
using Protostar.Registry.Api.Infrastructure;

namespace Protostar.Registry.Api.Identity;

/// <summary>Makes, lists and revokes <see cref="Invite"/>s, for administrators and for the operator's command, and says whether a code still works.</summary>
/// <remarks>An invite is used by <see cref="AccountService"/>, in the save that makes the account. No span or log line has a code.</remarks>
public sealed class InviteService
{
    // How far back an administrator sees invites that can no longer be used.
    private static readonly TimeSpan Remembered = TimeSpan.FromDays(30);

    private readonly RegistryDbContext _db;
    private readonly ProofTags _tags;

    public InviteService(RegistryDbContext db, ProofTags tags) => (_db, _tags) = (db, tags);

    /// <summary>The code in what a person typed or pasted, or why no account can be made with it.</summary>
    /// <remarks>
    /// A code this registry cannot have made is refused without a query (<see cref="InviteCode.Read"/>). Good now is not good later: whether the
    /// invite makes an account is decided when the account is made.
    /// </remarks>
    public async Task<(InviteCode? Code, JoinRefusal? Refusal)> CheckAsync(string? typed, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<InviteService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Invite);
        try
        {
            if (InviteCode.Read(typed, _tags) is not { } code)
            {
                activity.Refused(JoinRefusal.InviteUnknown);
                return (null, JoinRefusal.InviteUnknown);
            }

            var hash = code.Hash;
            var invite = await _db.Invites.AsNoTracking().SingleOrDefaultAsync(i => i.Hash == hash, cancellationToken);
            activity.ResourceId(invite?.Id);
            var refusal = invite is null ? JoinRefusal.InviteUnknown : invite.RefusalAt(DateTimeOffset.UtcNow);
            _ = refusal is { } refused ? activity.Refused(refused) : activity.Outcome(ProtostarOutcome.Ok);
            return (refusal is null ? code : null, refusal);
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    /// <summary>Makes an invite for <paramref name="caller"/> to pass on; <c>null</c> when they are not an administrator.</summary>
    public async Task<(Invite Invite, InviteCode Code)?> MakeAsync(RegistryCaller caller, bool forAdministrator, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<InviteService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Invite).Caller(caller);
        try
        {
            if (!await IsAdministratorAsync(caller, cancellationToken))
            {
                activity.Refused("not-an-administrator");
                return null;
            }

            var made = Invite.ByAdministrator(caller.UserId, forAdministrator, DateTimeOffset.UtcNow, _tags);
            await SaveAsync(made.Invite, cancellationToken);
            activity.ResourceId(made.Invite.Id).Outcome(ProtostarOutcome.Created);
            return made;
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    /// <summary>Makes an invite for whoever runs the registry, who needs no account.</summary>
    public async Task<(Invite Invite, InviteCode Code)> MakeForOperatorAsync(bool forAdministrator, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<InviteService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Invite);
        try
        {
            var made = Invite.ByOperator(forAdministrator, DateTimeOffset.UtcNow, _tags);
            await SaveAsync(made.Invite, cancellationToken);
            activity.ResourceId(made.Invite.Id).Outcome(ProtostarOutcome.Created);
            return made;
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    /// <summary>Every invite that can still be used, whoever made it, and those of the last 30 days that cannot, newest first; <c>null</c> when <paramref name="caller"/> is not an administrator.</summary>
    public async Task<IReadOnlyList<InviteView>?> ListAsync(RegistryCaller caller, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<InviteService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Invite).Caller(caller);
        try
        {
            if (!await IsAdministratorAsync(caller, cancellationToken))
            {
                activity.Refused("not-an-administrator");
                return null;
            }

            var now = DateTimeOffset.UtcNow;
            var since = now - Remembered;
            var invites = await _db.Invites.AsNoTracking()
                .Where(i => i.CreatedAt > since || (i.ExpiresAt > now && i.UsedAt == null && i.RevokedAt == null))
                .OrderByDescending(i => i.CreatedAt)
                .Select(i => new
                {
                    Invite = i,
                    CreatedBy = _db.Users.Where(u => u.Id == i.CreatedById).Select(u => u.Login).FirstOrDefault(),
                    UsedBy = _db.Users.Where(u => u.Id == i.UsedById).Select(u => u.Login).FirstOrDefault(),
                })
                .ToListAsync(cancellationToken);
            activity.Items(invites.Count).Outcome(ProtostarOutcome.Ok);
            return invites.Select(i => new InviteView(
                i.Invite.Id, i.Invite.ForAdministrator, i.Invite.CreatedAt, i.CreatedBy, i.Invite.ExpiresAt, i.Invite.RefusalAt(now), i.UsedBy)).ToList();
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    /// <summary>Revokes an invite, whoever made it.</summary>
    /// <returns>
    /// Whether it was revoked; not when it was used first, even at the same moment, when no invite has the id, or when <paramref name="caller"/> is
    /// not an administrator.
    /// </returns>
    public async Task<InviteRevocation> RevokeAsync(RegistryCaller caller, Guid id, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<InviteService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Invite, id: id).Caller(caller);
        try
        {
            if (!await IsAdministratorAsync(caller, cancellationToken))
            {
                activity.Refused("not-an-administrator");
                return InviteRevocation.NotAnAdministrator;
            }

            var invite = await _db.Invites.SingleOrDefaultAsync(i => i.Id == id, cancellationToken);
            if (invite is null)
            {
                activity.Refused("not-found");
                return InviteRevocation.NotFound;
            }

            if (!invite.Revoke(DateTimeOffset.UtcNow))
            {
                activity.Refused("invite-over");
                return InviteRevocation.Over;
            }

            await _db.SaveChangesAsync(cancellationToken);
            activity.Outcome(ProtostarOutcome.Ok);
            return InviteRevocation.Revoked;
        }
        catch (DbUpdateConcurrencyException)
        {
            // Someone joined with it, or another administrator revoked it, since it was read.
            activity.Refused("invite-over");
            return InviteRevocation.Over;
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    private Task<bool> IsAdministratorAsync(RegistryCaller caller, CancellationToken cancellationToken) =>
        _db.Users.AnyAsync(u => u.Id == caller.UserId && u.IsAdministrator, cancellationToken);

    private async Task SaveAsync(Invite invite, CancellationToken cancellationToken)
    {
        _db.Invites.Add(invite);
        await _db.SaveChangesAsync(cancellationToken);
    }
}

/// <summary>An invite as an administrator sees it.</summary>
/// <param name="Id">Its id.</param>
/// <param name="ForAdministrator">Whether it makes an administrator's account.</param>
/// <param name="CreatedAt">When it was made.</param>
/// <param name="CreatedBy">The administrator who made it, or <c>null</c> when an operator's command did.</param>
/// <param name="ExpiresAt">Until when it can be used.</param>
/// <param name="Over">Why it can no longer be used, or <c>null</c> while it can.</param>
/// <param name="UsedBy">Who joined with it, or <c>null</c>.</param>
public sealed record InviteView(
    Guid Id, bool ForAdministrator, DateTimeOffset CreatedAt, string? CreatedBy, DateTimeOffset ExpiresAt, JoinRefusal? Over, string? UsedBy);

/// <summary>What revoking an invite did.</summary>
public enum InviteRevocation
{
    /// <summary>Nobody can join with it now.</summary>
    Revoked,

    /// <summary>The caller is not an administrator; nothing changed.</summary>
    NotAnAdministrator,

    /// <summary>No invite has the id.</summary>
    NotFound,

    /// <summary>It was used, revoked or had expired already.</summary>
    Over,
}
