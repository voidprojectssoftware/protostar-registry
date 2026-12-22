namespace Protostar.Registry.Api.Identity;

/// <summary>The rule for an account made while the registry has none: it needs no invite, and is an administrator's (ADR 0020).</summary>
/// <remarks>
/// Applied only where <c>SignIn__FirstAccountIsAdministrator</c> is on, which is the default, to every account as it is saved, whichever way in
/// made it. Whether the registry has an account is asked in the transaction that saves this one, under a lock every such save takes, so of two
/// accounts made at the same moment only one finds none.
/// </remarks>
public static class FirstAccount
{
    /// <summary>Applies the rule to <paramref name="account"/>, which is new and not saved yet; or says why it may not be made.</summary>
    /// <param name="account">The account about to be saved. It becomes an administrator's when it is the first.</param>
    /// <param name="registryHasAccounts">Whether the registry had an account when this one was about to be saved.</param>
    /// <param name="hasInvite">Whether an invite that works came with it.</param>
    /// <param name="inviteOnly">Whether the registry makes an account only with an invite. Always, for a passkey or a password.</param>
    /// <returns><c>null</c> when it may be made; otherwise <see cref="JoinRefusal.InviteRequired"/>.</returns>
    public static JoinRefusal? Admit(User account, bool registryHasAccounts, bool hasInvite, bool inviteOnly)
    {
        if (!registryHasAccounts)
        {
            account.MakeAdministrator();
            return null;
        }

        return hasInvite || !inviteOnly ? null : JoinRefusal.InviteRequired;
    }
}
