using Protostar.Registry.Api.Identity;

namespace Protostar.Registry.Tests.Identity.Domain;

/// <summary>
/// Contract tests for <see cref="User"/>: a GitHub sign-in makes and refreshes an account, and only its own; administrators come and go, never the
/// last; and an account closes and opens again, never the last open administrator's (ADR 0022).
/// </summary>
public sealed class UserTests
{
    private static readonly GitHubProfile Alice = new("583231", "alice", "Alice A.", "https://avatars.example/583231");

    [Fact]
    public void A_GitHub_account_makes_an_account_named_after_it()
    {
        var now = DateTimeOffset.UtcNow;
        var user = User.FromGitHub(Alice, now);

        Assert.NotEqual(Guid.Empty, user.Id);
        Assert.Equal(("583231", "alice", "alice", "alice", "Alice A.", now),
            (user.GitHubId, user.GitHubLogin, user.GitHubName, user.Login, user.Name, user.CreatedAt));
    }

    [Fact]
    public void A_later_sign_in_takes_the_new_names_and_keeps_the_id()
    {
        var user = User.FromGitHub(Alice, DateTimeOffset.UtcNow);
        var id = user.Id;

        user.RefreshFromGitHub(Alice with { Login = "alice-new", Name = null });

        Assert.Equal((id, "alice-new", "alice-new", (string?)null), (user.Id, user.Login, user.GitHubLogin, user.Name));
    }

    [Fact]
    public void Another_GitHub_account_cannot_refresh_it()
    {
        var user = User.FromGitHub(Alice, DateTimeOffset.UtcNow);

        Assert.Throws<InvalidOperationException>(() => user.RefreshFromGitHub(Alice with { Id = "1" }));
        Assert.Equal("alice", user.Login);
    }

    [Fact]
    public void An_administrator_stops_being_one_while_another_is_left()
    {
        var user = User.FromGitHub(Alice, DateTimeOffset.UtcNow);
        user.MakeAdministrator();

        Assert.True(user.RemoveAdministrator(administrators: 2));
        Assert.False(user.IsAdministrator);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(0)]
    public void The_last_administrator_stays_one(int administrators)
    {
        var user = User.FromGitHub(Alice, DateTimeOffset.UtcNow);
        user.MakeAdministrator();

        Assert.False(user.RemoveAdministrator(administrators));
        Assert.True(user.IsAdministrator);
    }

    [Fact]
    public void Removing_administering_from_an_account_that_has_none_changes_nothing_and_is_done()
    {
        var user = User.FromGitHub(Alice, DateTimeOffset.UtcNow);

        Assert.True(user.RemoveAdministrator(administrators: 1));
        Assert.False(user.IsAdministrator);
    }

    // ── closing ───────────────────────────────────────────────────────────────

    private static readonly DateTimeOffset Now = new(2026, 12, 22, 9, 30, 0, 123, TimeSpan.Zero);

    [Fact]
    public void An_account_is_open_until_it_is_closed()
    {
        var user = User.FromGitHub(Alice, Now);

        Assert.Equal((false, (DateTimeOffset?)null), (user.IsClosed, user.ClosedAt));
    }

    [Fact]
    public void Closing_an_account_marks_when_and_ends_every_browser_sign_in_until_then()
    {
        var user = User.FromGitHub(Alice, Now);

        Assert.True(user.Close(openAdministrators: 1, Now.AddTicks(4567)));

        Assert.Equal((true, Now, Now), (user.IsClosed, user.ClosedAt, user.SessionsEndedAt));
    }

    [Fact]
    public void A_closed_account_counts_no_browser_sign_in_however_new()
    {
        var user = User.FromGitHub(Alice, Now);
        user.Close(openAdministrators: 0, Now);

        Assert.False(user.CountsSignInAt(Now.AddDays(1)));
        Assert.False(user.CountsSignInAt(null));
    }

    [Fact]
    public void An_administrator_is_closed_while_another_open_one_is_left()
    {
        var user = User.FromGitHub(Alice, Now);
        user.MakeAdministrator();

        Assert.True(user.Close(openAdministrators: 2, Now));
        Assert.True(user.IsClosed);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(0)]
    public void The_last_open_administrator_is_not_closed_and_nothing_changes(int openAdministrators)
    {
        var user = User.FromGitHub(Alice, Now);
        user.MakeAdministrator();

        Assert.False(user.Close(openAdministrators, Now));
        Assert.Equal((false, (DateTimeOffset?)null, true), (user.IsClosed, user.SessionsEndedAt, user.IsAdministrator));
    }

    [Fact]
    public void Closing_a_closed_account_keeps_when_it_was_closed()
    {
        var user = User.FromGitHub(Alice, Now);
        user.Close(openAdministrators: 0, Now);

        Assert.True(user.Close(openAdministrators: 0, Now.AddHours(1)));
        Assert.Equal((Now, Now), (user.ClosedAt, user.SessionsEndedAt));
    }

    [Fact]
    public void A_closed_administrator_keeps_administering_for_when_it_is_opened_again()
    {
        var user = User.FromGitHub(Alice, Now);
        user.MakeAdministrator();
        user.Close(openAdministrators: 2, Now);

        Assert.True(user.IsAdministrator);
    }

    [Fact]
    public void Administering_is_taken_from_a_closed_administrator_even_with_one_open_administrator_left()
    {
        var user = User.FromGitHub(Alice, Now);
        user.MakeAdministrator();
        user.Close(openAdministrators: 2, Now);

        Assert.True(user.RemoveAdministrator(administrators: 1));
        Assert.False(user.IsAdministrator);
    }

    [Fact]
    public void Opening_it_again_counts_only_browser_sign_ins_made_after_it_was_closed()
    {
        var user = User.FromGitHub(Alice, Now);
        user.Close(openAdministrators: 0, Now);

        user.Reopen();

        Assert.Equal((false, (DateTimeOffset?)null), (user.IsClosed, user.ClosedAt));
        Assert.False(user.CountsSignInAt(Now.AddMinutes(-1)));
        Assert.True(user.CountsSignInAt(Now.AddMinutes(1)));
    }

    [Fact]
    public void Opening_an_open_account_changes_nothing()
    {
        var user = User.FromGitHub(Alice, Now);

        user.Reopen();

        Assert.Equal((false, (DateTimeOffset?)null, (DateTimeOffset?)null), (user.IsClosed, user.ClosedAt, user.SessionsEndedAt));
    }
}
