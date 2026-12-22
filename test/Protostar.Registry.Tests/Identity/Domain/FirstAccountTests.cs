using Protostar.Registry.Api.Identity;

namespace Protostar.Registry.Tests.Identity.Domain;

/// <summary>Contract tests for <see cref="FirstAccount"/>: the first account is an administrator's and needs no invite; every later one is as the registration setting says.</summary>
public sealed class FirstAccountTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void The_first_account_is_an_administrators_with_or_without_an_invite(bool hasInvite, bool inviteOnly)
    {
        var account = NewAccount();

        Assert.Null(FirstAccount.Admit(account, registryHasAccounts: false, hasInvite, inviteOnly));
        Assert.True(account.IsAdministrator);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public void A_later_account_may_join_as_the_setting_says_and_is_not_an_administrators(bool hasInvite, bool inviteOnly)
    {
        var account = NewAccount();

        Assert.Null(FirstAccount.Admit(account, registryHasAccounts: true, hasInvite, inviteOnly));
        Assert.False(account.IsAdministrator);
    }

    [Fact]
    public void A_later_account_without_an_invite_where_joining_needs_one_is_refused()
    {
        var account = NewAccount();

        Assert.Equal(JoinRefusal.InviteRequired, FirstAccount.Admit(account, registryHasAccounts: true, hasInvite: false, inviteOnly: true));
        Assert.False(account.IsAdministrator);
    }

    private static User NewAccount() => User.Named(Guid.NewGuid(), AccountName.Read("ada")!, DateTimeOffset.UtcNow);
}
