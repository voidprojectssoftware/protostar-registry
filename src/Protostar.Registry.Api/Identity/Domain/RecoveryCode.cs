using Protostar.Registry.Api.Skills;

namespace Protostar.Registry.Api.Identity;

/// <summary>A way back into one account without its passkeys: one of the codes its owner keeps, or a link its operator made (ADR 0017 section 4).</summary>
/// <remarks>
/// <para>
/// Holds the hash of its <see cref="RecoverySecret"/>, never the code. It signs in once: <see cref="UsedAt"/> is a concurrency token, so of two
/// sign-ins with one code at the same moment only one is saved. A set replaced by a new one, and a link replaced by a newer link, are deleted,
/// so what was replaced is not found at all.
/// </para>
/// <para>
/// Signing in with one removes no passkey: the person may only have forgotten a device. The page it signs in to asks for a new passkey and
/// shows the old ones, with a button that removes them.
/// </para>
/// </remarks>
public sealed class RecoveryCode
{
    /// <summary>How many codes a set has.</summary>
    public const int SetSize = 8;

    /// <summary>How long an operator's link signs in. A set of codes does not expire.</summary>
    public static readonly TimeSpan LinkLifetime = TimeSpan.FromHours(24);

    private RecoveryCode()
    {
    }

    public Guid Id { get; private set; }

    /// <summary>The account it signs in to.</summary>
    public Guid UserId { get; private set; }

    /// <summary>The hash of the code.</summary>
    public Sha256Hash Hash { get; private set; } = default!;

    /// <summary>Whether it is one of its owner's set, or an operator's link.</summary>
    public RecoveryKind Kind { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    /// <summary>When it stops signing in; <c>null</c> for one of a set, which lasts until it is used or replaced.</summary>
    public DateTimeOffset? ExpiresAt { get; private set; }

    /// <summary>When it signed in; <c>null</c> while it has not.</summary>
    public DateTimeOffset? UsedAt { get; private set; }

    /// <summary>A new set of <see cref="SetSize"/> codes for <paramref name="account"/>, and the codes to show its owner once.</summary>
    /// <remarks>The set it replaces is deleted in the same save, by whoever saves this one.</remarks>
    public static IReadOnlyList<(RecoveryCode Code, RecoverySecret Secret)> NewSet(User account, DateTimeOffset now, ProofTags tags) =>
        [.. Enumerable.Range(0, SetSize).Select(_ => Create(account.Id, RecoveryKind.Code, null, now, tags))];

    /// <summary>An operator's link for <paramref name="account"/>, good for <see cref="LinkLifetime"/>, and the code to print once.</summary>
    public static (RecoveryCode Code, RecoverySecret Secret) LinkForOperator(User account, DateTimeOffset now, ProofTags tags) =>
        Create(account.Id, RecoveryKind.Link, now + LinkLifetime, now, tags);

    /// <summary>Why it cannot sign in at <paramref name="now"/>, or <c>null</c> when it can.</summary>
    public RecoveryRefusal? RefusalAt(DateTimeOffset now) =>
        UsedAt is not null ? RecoveryRefusal.Used
        : ExpiresAt is { } expires && now >= expires ? RecoveryRefusal.Expired
        : null;

    /// <summary>Uses it up, for the one sign-in it gives.</summary>
    /// <exception cref="InvalidOperationException">It cannot sign in (<see cref="RefusalAt"/>).</exception>
    public void Use(DateTimeOffset now)
    {
        if (RefusalAt(now) is { } refusal)
            throw new InvalidOperationException($"The recovery code cannot be used: {refusal}.");
        UsedAt = now;
    }

    private static (RecoveryCode, RecoverySecret) Create(Guid userId, RecoveryKind kind, DateTimeOffset? expiresAt, DateTimeOffset now, ProofTags tags)
    {
        var secret = RecoverySecret.Generate(tags);
        return (new RecoveryCode
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            Hash = secret.Hash,
            Kind = kind,
            CreatedAt = now,
            ExpiresAt = expiresAt,
        }, secret);
    }
}

/// <summary>What a <see cref="RecoveryCode"/> is.</summary>
public enum RecoveryKind
{
    /// <summary>One of the codes its owner was shown, when the account was made or later on its page.</summary>
    Code,

    /// <summary>A link the operator made with <c>create-recovery-link</c>.</summary>
    Link,
}

/// <summary>Why a recovery code signed nobody in.</summary>
public enum RecoveryRefusal
{
    /// <summary>It is not a code this registry has: made up, mistyped, or replaced by a newer set or link.</summary>
    Unknown,

    /// <summary>It signed in once already.</summary>
    Used,

    /// <summary>It is an operator's link more than <see cref="RecoveryCode.LinkLifetime"/> old.</summary>
    Expired,

    /// <summary>It works, but an administrator closed its account (ADR 0022). It is not used up.</summary>
    AccountClosed,
}
