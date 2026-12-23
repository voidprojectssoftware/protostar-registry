using Protostar.Registry.Api.Skills;

namespace Protostar.Registry.Api.Identity;

/// <summary>What lets one person make one account on a registry that needs an invite (ADR 0017 section 3).</summary>
/// <remarks>
/// <para>
/// Holds the hash of its <see cref="InviteCode"/>, never the code. One that was used, revoked or has expired is kept, so an administrator can
/// see who joined with it.
/// </para>
/// <para>
/// It is saved together with the account it makes, and <see cref="UsedAt"/> and <see cref="RevokedAt"/> are concurrency tokens: of
/// two people using one invite at the same moment, or one using it as it is revoked, only one save succeeds.
/// </para>
/// </remarks>
public sealed class Invite
{
    /// <summary>How long an invite an administrator makes can be used.</summary>
    public static readonly TimeSpan PageLifetime = TimeSpan.FromDays(7);

    /// <summary>How long an invite an operator's command makes can be used. Shorter, because its link stays in the command's output.</summary>
    public static readonly TimeSpan CommandLifetime = TimeSpan.FromHours(24);

    private Invite()
    {
    }

    public Guid Id { get; private set; }

    /// <summary>The hash of the code.</summary>
    public Sha256Hash Hash { get; private set; } = default!;

    /// <summary>Whether the account it makes is an administrator's.</summary>
    public bool ForAdministrator { get; private set; }

    /// <summary>The administrator who made it, or <c>null</c> when an operator's command did.</summary>
    public Guid? CreatedById { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset ExpiresAt { get; private set; }

    /// <summary>When an account was made with it; <c>null</c> while none has been.</summary>
    public DateTimeOffset? UsedAt { get; private set; }

    /// <summary>The account made with it.</summary>
    public Guid? UsedById { get; private set; }

    /// <summary>When it was revoked; <c>null</c> while it has not been.</summary>
    public DateTimeOffset? RevokedAt { get; private set; }

    /// <summary>An administrator's invite, good for <see cref="PageLifetime"/>, and the code to show them once.</summary>
    public static (Invite Invite, InviteCode Code) ByAdministrator(Guid administratorId, bool forAdministrator, DateTimeOffset now, ProofTags tags) =>
        Create(administratorId, forAdministrator, PageLifetime, now, tags);

    /// <summary>An operator's invite, good for <see cref="CommandLifetime"/>, and the code to print once.</summary>
    public static (Invite Invite, InviteCode Code) ByOperator(bool forAdministrator, DateTimeOffset now, ProofTags tags) =>
        Create(null, forAdministrator, CommandLifetime, now, tags);

    /// <summary>Why no account can be made with it at <paramref name="now"/>, or <c>null</c> when one can.</summary>
    public JoinRefusal? RefusalAt(DateTimeOffset now) =>
        UsedAt is not null ? JoinRefusal.InviteUsed
        : RevokedAt is not null ? JoinRefusal.InviteRevoked
        : now >= ExpiresAt ? JoinRefusal.InviteExpired
        : null;

    /// <summary>Uses the invite up for <paramref name="account"/>, which is new and is saved with it, and makes it an administrator's when the invite says so.</summary>
    /// <exception cref="InvalidOperationException">It cannot be used (<see cref="RefusalAt"/>).</exception>
    public void Use(User account, DateTimeOffset now)
    {
        if (RefusalAt(now) is { } refusal)
            throw new InvalidOperationException($"The invite cannot be used: {refusal}.");

        UsedAt = now;
        UsedById = account.Id;
        if (ForAdministrator)
            account.MakeAdministrator();
    }

    /// <summary>Stops the invite from being used. Does nothing to one that was used or revoked already.</summary>
    /// <returns>Whether it can no longer be used because of this call.</returns>
    public bool Revoke(DateTimeOffset now)
    {
        if (UsedAt is not null || RevokedAt is not null)
            return false;
        RevokedAt = now;
        return true;
    }

    private static (Invite, InviteCode) Create(Guid? createdById, bool forAdministrator, TimeSpan lifetime, DateTimeOffset now, ProofTags tags)
    {
        var code = InviteCode.Generate(tags);
        return (new Invite
        {
            Id = Guid.NewGuid(),
            Hash = code.Hash,
            ForAdministrator = forAdministrator,
            CreatedById = createdById,
            CreatedAt = now,
            ExpiresAt = now + lifetime,
        }, code);
    }
}

/// <summary>Why a person who signed in was given no account.</summary>
public enum JoinRefusal
{
    /// <summary>The registry makes an account only with an invite, and they brought none.</summary>
    InviteRequired,

    /// <summary>The invite they brought is not one this registry made.</summary>
    InviteUnknown,

    /// <summary>An account was already made with the invite.</summary>
    InviteUsed,

    /// <summary>An administrator revoked the invite.</summary>
    InviteRevoked,

    /// <summary>The invite is too old.</summary>
    InviteExpired,

    /// <summary>The name they chose for an account without GitHub breaks <see cref="AccountName"/>'s rules.</summary>
    NameInvalid,

    /// <summary>Another account has chosen the name.</summary>
    NameTaken,

    /// <summary>The passkey they made is one the registry has already: it signs in to an account that exists.</summary>
    PasskeyKnown,

    /// <summary>They have an account, and an administrator closed it (ADR 0022): nothing signs in to it, and no other account is made for them.</summary>
    AccountClosed,
}
