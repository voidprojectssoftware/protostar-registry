namespace Protostar.Registry.Api.Identity;

/// <summary>The ways into one account, and the rules for changing them: at most 20 passkeys, and never none at all (ADR 0017 sections 2, 4 and 5).</summary>
/// <remarks>
/// <para>
/// A way in is a passkey, the password the registry made for the account, or the GitHub account the account belongs to, each only while the
/// registry offers it. Recovery codes are a way back, not a way in: they sign in to a page that asks for a new passkey or password, so they
/// do not let the last passkey go.
/// </para>
/// <para>
/// Every change marks the account (<see cref="User.ChangeWaysIn"/>), whose <see cref="User.WaysInVersion"/> is a concurrency token. Two tabs
/// that each remove one of the last two passkeys both pass these rules on what they read; the second save finds the account changed and
/// stores nothing.
/// </para>
/// </remarks>
public sealed class AccountWaysIn
{
    /// <summary>The most passkeys an account may have.</summary>
    public const int MaxPasskeys = 20;

    private readonly User _account;
    private readonly List<Passkey> _passkeys;
    private readonly bool _gitHubSignsIn;
    private Password? _password;

    /// <param name="account">The account.</param>
    /// <param name="passkeys">All of its passkeys, as read with it.</param>
    /// <param name="gitHubSignsIn">Whether the registry offers GitHub. Without it, an account's GitHub account is no way in.</param>
    /// <param name="password">Its password, as read with it; <c>null</c> when it has none, or the registry does not offer passwords.</param>
    public AccountWaysIn(User account, IEnumerable<Passkey> passkeys, bool gitHubSignsIn = true, Password? password = null)
    {
        _account = account;
        _passkeys = [.. passkeys];
        _gitHubSignsIn = gitHubSignsIn;
        _password = password;
        if (_passkeys.Any(p => p.UserId != account.Id))
            throw new ArgumentException("A passkey of another account was given.", nameof(passkeys));
        if (password is not null && password.UserId != account.Id)
            throw new ArgumentException("The password of another account was given.", nameof(password));
    }

    /// <summary>The account's passkeys, oldest first.</summary>
    public IReadOnlyList<Passkey> Passkeys => [.. _passkeys.OrderBy(p => p.CreatedAt)];

    /// <summary>Whether the account can be signed in to with GitHub: it belongs to a GitHub account, and the registry offers GitHub.</summary>
    public bool HasGitHub => _gitHubSignsIn && _account.GitHubId is not null;

    /// <summary>Whether the account has a password that signs in to it.</summary>
    public bool HasPassword => _password is not null;

    /// <summary>When the account's password was made, or <c>null</c> when it has none.</summary>
    public DateTimeOffset? PasswordMadeAt => _password?.CreatedAt;

    /// <summary>Whether another passkey may be added.</summary>
    public bool CanAdd => _passkeys.Count < MaxPasskeys;

    /// <summary>Whether <paramref name="passkey"/> is the account's last way in, and so cannot be removed.</summary>
    public bool IsLastWayIn(Passkey passkey) => !HasGitHub && !HasPassword && _passkeys.Count == 1 && _passkeys[0].Id == passkey.Id;

    /// <summary>Takes a new passkey into the account; or why not, and then nothing changed.</summary>
    public WaysInRefusal? Add(Passkey passkey)
    {
        if (passkey.UserId != _account.Id)
            throw new ArgumentException("The passkey is another account's.", nameof(passkey));
        if (!CanAdd)
            return WaysInRefusal.TooManyPasskeys;
        _passkeys.Add(passkey);
        _account.ChangeWaysIn();
        return null;
    }

    /// <summary>Removes the passkey <paramref name="passkeyId"/>; or why not, and then nothing changed.</summary>
    /// <param name="passkeyId">The passkey.</param>
    /// <param name="removed">The passkey to delete, or <c>null</c>.</param>
    public WaysInRefusal? Remove(Guid passkeyId, out Passkey? removed)
    {
        removed = _passkeys.SingleOrDefault(p => p.Id == passkeyId);
        if (removed is null)
            return WaysInRefusal.NotFound;
        if (IsLastWayIn(removed))
        {
            removed = null;
            return WaysInRefusal.LastWayIn;
        }

        _passkeys.Remove(removed);
        _account.ChangeWaysIn();
        return null;
    }

    /// <summary>Removes every passkey but those <paramref name="keep"/> says to keep; or why not, and then nothing changed.</summary>
    /// <param name="keep">Whether to keep a passkey: the one the browser signed in with, and any made since it signed in.</param>
    /// <param name="removed">The passkeys to delete; empty when none is.</param>
    public WaysInRefusal? RemoveAllBut(Func<Passkey, bool> keep, out IReadOnlyList<Passkey> removed)
    {
        var going = _passkeys.Where(p => !keep(p)).ToList();
        removed = [];
        if (going.Count == 0)
            return WaysInRefusal.NothingToRemove;
        if (going.Count == _passkeys.Count && !HasGitHub && !HasPassword)
            return WaysInRefusal.LastWayIn;

        _passkeys.RemoveAll(going.Contains);
        _account.ChangeWaysIn();
        removed = going;
        return null;
    }

    /// <summary>Gives the account a new password, which replaces the one it had, and returns it to show once.</summary>
    /// <param name="now">When it is made.</param>
    /// <param name="tags">What to tag it with.</param>
    /// <param name="added">A password to store, when the account had none; otherwise <c>null</c>, and the one it had is changed in place.</param>
    public GeneratedPassword ReplacePassword(DateTimeOffset now, ProofTags tags, out Password? added)
    {
        _account.ChangeWaysIn();
        if (_password is { } known)
        {
            added = null;
            return known.Renew(now, tags);
        }

        (added, var secret) = Password.For(_account, now, tags);
        _password = added;
        return secret;
    }

    /// <summary>Gives the account a new set of recovery codes. The set it replaces is deleted in the same save.</summary>
    public IReadOnlyList<(RecoveryCode Code, RecoverySecret Secret)> ReplaceRecoveryCodes(DateTimeOffset now, ProofTags tags)
    {
        _account.ChangeWaysIn();
        return RecoveryCode.NewSet(_account, now, tags);
    }
}

/// <summary>Why a change to an account's ways in was not made.</summary>
public enum WaysInRefusal
{
    /// <summary>The browser is not signed in, or its sign-in was ended.</summary>
    SignedOut,

    /// <summary>The browser signed in more than <see cref="RecentSignIn.Window"/> ago: it has to sign in again first.</summary>
    NotRecent,

    /// <summary>The account has no such passkey.</summary>
    NotFound,

    /// <summary>It would leave the account with no way in.</summary>
    LastWayIn,

    /// <summary>The account has <see cref="AccountWaysIn.MaxPasskeys"/> passkeys already.</summary>
    TooManyPasskeys,

    /// <summary>Every passkey is one to keep, so there is nothing to remove.</summary>
    NothingToRemove,

    /// <summary>A passkey's name breaks <see cref="PasskeyName.Rule"/>.</summary>
    NameInvalid,

    /// <summary>The ways in changed in another tab or browser since this one read them: look again.</summary>
    Changed,

    /// <summary>The browser brought no state of a ceremony that adds a passkey to this account, or one too old or used.</summary>
    CeremonyOver,

    /// <summary>The new passkey did not verify against the ceremony.</summary>
    NotVerified,

    /// <summary>The new passkey is one the registry has already.</summary>
    PasskeyKnown,

    /// <summary>The registry does not offer that way in.</summary>
    NotOffered,
}
