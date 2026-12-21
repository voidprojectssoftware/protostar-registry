namespace Protostar.Registry.Api.Identity;

/// <summary>A passkey that signs in to one account: the public half of a key pair a person's device or password manager keeps (ADR 0017 sections 5 and 7).</summary>
/// <remarks>
/// <para>
/// The registry keeps what it needs to check a sign-in and nothing more: the credential id, the public key, the signature counter and the
/// backup flags. Not the attestation, which it does not check. A database backup that leaks lets nobody sign in.
/// </para>
/// <para>
/// <see cref="LastUsedAt"/> is when the last ceremony that used it began, and a concurrency token. A sign-in whose ceremony began no later
/// than that is refused (<see cref="Use"/>), so the browser's sealed state and the signed answer work once even for someone who copied both,
/// and of two sign-ins at the same moment only one is saved.
/// </para>
/// </remarks>
public sealed class Passkey
{
    private Passkey()
    {
    }

    public Guid Id { get; private set; }

    /// <summary>The account it signs in to.</summary>
    public Guid UserId { get; private set; }

    /// <summary>The id the authenticator gave the credential, unique in the registry.</summary>
    public byte[] CredentialId { get; private set; } = default!;

    /// <summary>The public key, COSE encoded, as the authenticator gave it.</summary>
    public byte[] PublicKey { get; private set; } = default!;

    /// <summary>The authenticator's signature counter as of the last sign-in; 0 for one that does not count.</summary>
    public long SignCount { get; private set; }

    /// <summary>How the browser said the authenticator can be reached (<c>internal</c>, <c>hybrid</c>, <c>usb</c>...).</summary>
    public string[] Transports { get; private set; } = [];

    /// <summary>Whether it may be copied to the person's other devices, as a synced passkey is. Fixed when it is made.</summary>
    public bool IsBackupEligible { get; private set; }

    /// <summary>Whether the authenticator said, last time, that it is copied.</summary>
    public bool IsBackedUp { get; private set; }

    /// <summary>What its owner called it, or <c>null</c> for one not named, which the account page calls by the day it was made.</summary>
    /// <remarks>An instance of the release before this column makes passkeys without one.</remarks>
    public string? Name { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    /// <summary>When the last ceremony that used it began, the one that made it included. Whole milliseconds, as the sealed state keeps it.</summary>
    public DateTimeOffset LastUsedAt { get; private set; }

    /// <summary>A passkey of <paramref name="account"/>, made in a ceremony that began at <paramref name="begunAt"/>.</summary>
    /// <remarks>Adding one to an account that has others goes through <see cref="AccountWaysIn.Add"/>, which keeps to the most an account may have.</remarks>
    public static Passkey Of(User account, VerifiedPasskey made, DateTimeOffset begunAt, DateTimeOffset now, PasskeyName? name = null) => new()
    {
        Name = name?.Value,
        Id = Guid.NewGuid(),
        UserId = account.Id,
        CredentialId = made.CredentialId,
        PublicKey = made.PublicKey,
        SignCount = made.SignCount,
        Transports = made.Transports,
        IsBackupEligible = made.IsBackupEligible,
        IsBackedUp = made.IsBackedUp,
        CreatedAt = now,
        LastUsedAt = begunAt,
    };

    /// <summary>Gives it the name its owner chose.</summary>
    public void Rename(PasskeyName name) => Name = name.Value;

    /// <summary>Records a sign-in whose answer verified, in a ceremony that began at <paramref name="begunAt"/>.</summary>
    /// <param name="signCount">The counter the authenticator signed. Already checked against <see cref="SignCount"/> by the verification.</param>
    /// <param name="isBackedUp">Whether the authenticator says it is copied now.</param>
    /// <param name="begunAt">When the ceremony began.</param>
    /// <returns>Whether it counts: not when a ceremony that began at the same time or later has used it already.</returns>
    public bool Use(uint signCount, bool isBackedUp, DateTimeOffset begunAt)
    {
        if (begunAt <= LastUsedAt)
            return false;
        SignCount = signCount;
        IsBackedUp = isBackedUp;
        LastUsedAt = begunAt;
        return true;
    }
}

/// <summary>A new passkey whose creation the registry has verified, to be stored with an account.</summary>
/// <param name="CredentialId">The credential id.</param>
/// <param name="PublicKey">The public key, COSE encoded.</param>
/// <param name="SignCount">The counter it started with.</param>
/// <param name="Transports">How it can be reached.</param>
/// <param name="IsBackupEligible">Whether it may be copied.</param>
/// <param name="IsBackedUp">Whether it is copied.</param>
public sealed record VerifiedPasskey(byte[] CredentialId, byte[] PublicKey, uint SignCount, string[] Transports, bool IsBackupEligible, bool IsBackedUp);
