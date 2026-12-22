using Protostar.Registry.Api.Projects;
using Xunit;

namespace Protostar.Registry.Tests.Projects.Domain;

/// <summary>Contract tests for how <see cref="ProjectFacts"/> are stored: never with a remote's user part (registry#312).</summary>
public sealed class ProjectFactsTests
{
    private const string Token = "ghp_secretToken123";

    private static ProjectFacts Checkout(params GitRemote[] remotes) => new()
    {
        WorkingDirectory = "/home/alice/src/demo",
        Directory = "/home/alice/src/demo",
        IsGit = true,
        RootCommit = new string('a', 40),
        Roots = [new string('a', 40)],
        Remotes = remotes,
        TopLevel = "/home/alice/src/demo",
        MainWorktree = "/home/alice/src/demo",
    };

    [Fact]
    public void Stored_facts_hold_no_remote_password_and_keep_every_remote()
    {
        var facts = Checkout(
            new GitRemote("origin", $"https://alice:{Token}@github.com/Owner/Repo.git"),
            new GitRemote("mirror", "git@gitlab.com:Owner/Repo.git"));

        var stored = ProjectFacts.FromJson(facts.ToJson());

        Assert.DoesNotContain(Token, facts.ToJson());
        Assert.Equal(
            [new GitRemote("origin", "https://github.com/Owner/Repo.git"), new GitRemote("mirror", "gitlab.com:Owner/Repo.git")],
            stored.Remotes);
    }

    [Fact]
    public void Stored_facts_resolve_to_the_same_identity_as_the_facts_sent()
    {
        var machine = Guid.NewGuid();
        var facts = Checkout(new GitRemote("origin", $"https://alice:{Token}@github.com/Owner/Repo.git"), new GitRemote("up", "git@github.com:Up/Repo.git"));

        var sent = ProjectIdentity.From(machine, facts);
        var stored = ProjectIdentity.From(machine, ProjectFacts.FromJson(facts.ToJson()));

        Assert.Equal(sent.Remotes, stored.Remotes);
        Assert.Equal(sent.Name, stored.Name);
        Assert.Equal(sent.FolderKey, stored.FolderKey);
    }

    [Fact]
    public void Facts_with_no_user_part_are_stored_exactly_as_before()
    {
        var facts = Checkout(new GitRemote("origin", "https://github.com/Owner/Repo.git"));
        Assert.Equal(facts.Remotes, ProjectFacts.FromJson(facts.ToJson()).Remotes);
    }
}
