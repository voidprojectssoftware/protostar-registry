using Protostar.Registry.Api.Identity;

namespace Protostar.Registry.Tests.Identity.Domain;

/// <summary>Contract tests for <see cref="User"/>: a GitHub sign-in makes and refreshes an account, and only its own.</summary>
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
}
