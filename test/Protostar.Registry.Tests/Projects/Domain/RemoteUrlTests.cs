using Protostar.Registry.Api.Projects;
using Xunit;

namespace Protostar.Registry.Tests.Projects.Domain;

/// <summary>Contract tests for <see cref="RemoteUrl.Normalise"/>, from ADR 0002's rule, and <see cref="RemoteUrl.WithoutUserInfo"/> (registry#312).</summary>
public sealed class RemoteUrlTests
{
    [Theory]
    [InlineData("https://github.com/Owner/Repo.git")]
    [InlineData("https://github.com/Owner/Repo")]
    [InlineData("https://user@GitHub.com/Owner/Repo.git")]
    [InlineData("git@github.com:Owner/Repo.git")]
    [InlineData("ssh://git@github.com:22/Owner/Repo.git")]
    [InlineData("ssh://git@GITHUB.COM/Owner/Repo/")]
    public void The_https_and_ssh_forms_of_one_repo_are_equal(string url) =>
        Assert.Equal("github.com/Owner/Repo", RemoteUrl.Normalise(url));

    [Fact]
    public void The_path_keeps_its_case() =>
        Assert.NotEqual(RemoteUrl.Normalise("https://github.com/owner/repo"), RemoteUrl.Normalise("https://github.com/Owner/Repo"));

    [Theory]
    [InlineData("/srv/git/upstream.git", "/srv/git/upstream")]
    [InlineData("file:///srv/git/upstream.git", "/srv/git/upstream")]
    [InlineData(@"C:\repos\upstream.git", @"C:\repos\upstream")]
    public void A_local_path_stays_a_path_without_dot_git(string url, string expected) =>
        Assert.Equal(expected, RemoteUrl.Normalise(url));

    // registry#312: the user part is dropped, and with it any password or token, without changing the project an address matches.
    [Theory]
    [InlineData("https://alice:ghp_secretToken123@github.com/Owner/Repo.git", "https://github.com/Owner/Repo.git")]
    [InlineData("https://alice@github.com/Owner/Repo.git", "https://github.com/Owner/Repo.git")]
    [InlineData("https://x-access-token:tok@GitHub.com:443/Owner/Repo", "https://GitHub.com:443/Owner/Repo")]
    [InlineData("ssh://git@github.com:22/Owner/Repo.git", "ssh://github.com:22/Owner/Repo.git")]
    [InlineData("ssh://deploy:hunter2@github.com/Owner/Repo.git", "ssh://github.com/Owner/Repo.git")]
    [InlineData("git@github.com:Owner/Repo.git", "github.com:Owner/Repo.git")]
    [InlineData("https://github.com/Owner/Repo.git", "https://github.com/Owner/Repo.git")]
    [InlineData("github.com:Owner/Repo.git", "github.com:Owner/Repo.git")]
    [InlineData("/srv/git/upstream.git", "/srv/git/upstream.git")]
    [InlineData(@"C:\repos\upstream.git", @"C:\repos\upstream.git")]
    [InlineData("file:///srv/git/upstream.git", "file:///srv/git/upstream.git")]
    public void The_user_part_is_dropped_and_nothing_else(string url, string expected) =>
        Assert.Equal(expected, RemoteUrl.WithoutUserInfo(url));

    [Theory]
    [InlineData("https://alice:ghp_secretToken123@github.com/Owner/Repo.git")]
    [InlineData("https://alice@github.com/Owner/Repo.git")]
    [InlineData("https://x-access-token:tok@GitHub.com:443/Owner/Repo")]
    [InlineData("ssh://git@github.com:22/Owner/Repo.git")]
    [InlineData("ssh://deploy:hunter2@github.com/Owner/Repo.git")]
    [InlineData("git@github.com:Owner/Repo.git")]
    [InlineData("deploy@gitlab.example.com:group/sub/repo")]
    [InlineData("https://github.com/Owner/Repo.git")]
    [InlineData("/srv/git/upstream.git")]
    [InlineData(@"C:\repos\upstream.git")]
    [InlineData("git@c:repo")]
    [InlineData("  https://alice:tok@github.com/Owner/Repo  ")]
    public void Without_the_user_part_an_address_normalises_as_before(string url) =>
        Assert.Equal(RemoteUrl.Normalise(url), RemoteUrl.Normalise(RemoteUrl.WithoutUserInfo(url)));

    [Fact]
    public void An_address_with_no_user_part_comes_back_as_it_was_even_with_spaces()
    {
        const string url = " https://github.com/Owner/Repo.git ";
        Assert.Same(url, RemoteUrl.WithoutUserInfo(url));
    }
}
