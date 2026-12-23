using Protostar.Registry.Api.Skills;

namespace Protostar.Registry.Api.Identity;

/// <summary>The password the registry made for an account, where passkeys cannot work (ADR 0017 section 2). An account has at most one.</summary>
/// <remarks>
/// Holds the hash of its <see cref="GeneratedPassword"/>, never the password. A new one replaces it in place (<see cref="Renew"/>), in the save
/// that marks the account's ways in changed, so from that save on the old password is found nowhere.
/// </remarks>
public sealed class Password
{
    private Password()
    {
    }

    public Guid Id { get; private set; }

    /// <summary>The account it signs in to.</summary>
    public Guid UserId { get; private set; }

    /// <summary>The hash of the password.</summary>
    public Sha256Hash Hash { get; private set; } = default!;

    /// <summary>When this password was made: when the account was, or when its owner last asked for a new one.</summary>
    public DateTimeOffset CreatedAt { get; private set; }

    /// <summary>A new password for <paramref name="account"/>, and the password to show its owner once.</summary>
    public static (Password Password, GeneratedPassword Secret) For(User account, DateTimeOffset now, ProofTags tags)
    {
        var secret = GeneratedPassword.Generate(tags);
        return (new Password { Id = Guid.NewGuid(), UserId = account.Id, Hash = secret.Hash, CreatedAt = now }, secret);
    }

    /// <summary>Replaces the password with a new one, which is returned to show once. The old one stops working when this is saved.</summary>
    internal GeneratedPassword Renew(DateTimeOffset now, ProofTags tags)
    {
        var secret = GeneratedPassword.Generate(tags);
        Hash = secret.Hash;
        CreatedAt = now;
        return secret;
    }
}

/// <summary>Why a password signed nobody in.</summary>
public enum PasswordRefusal
{
    /// <summary>It is not a password this registry has: made up, mistyped, or replaced by a newer one.</summary>
    Unknown,

    /// <summary>It is an account's password, and an administrator closed the account (ADR 0022).</summary>
    AccountClosed,
}
