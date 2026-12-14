using Protostar.Registry.Api.Projects;
using Xunit;

namespace Protostar.Registry.Tests.Projects.Domain;

/// <summary>Contract tests for <see cref="HarnessFolder"/> and the stand-in it keys (ADR 0008).</summary>
public sealed class StandInProjectTests
{
    private static readonly Guid Laptop = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid Desktop = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly DateTimeOffset Now = new(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);

    private static HarnessFolder Folder(string name = "-home-me-src-zoe")
    {
        Assert.True(HarnessFolder.TryCreate("claude-code", name, out var folder));
        return folder;
    }

    [Theory]
    [InlineData("claude-code", "-home-me-src-zoe")]
    [InlineData("codex", "C--Users-me-src-zoe")]
    [InlineData("claude-code", "kirocrew-workspace-0a1b")]
    public void A_harness_id_and_one_folder_name_make_a_harness_folder(string harness, string name)
    {
        Assert.True(HarnessFolder.TryCreate(harness, name, out var folder));
        Assert.Equal((harness, name), (folder.Harness, folder.Name));
    }

    [Theory]
    [InlineData(null, "-x")]
    [InlineData("Claude Code", "-x")]
    [InlineData("claude-code", null)]
    [InlineData("claude-code", "")]
    [InlineData("claude-code", ".")]
    [InlineData("claude-code", "..")]
    [InlineData("claude-code", "../escape")]
    [InlineData("claude-code", "a\\b")]
    [InlineData("claude-code", "a\nb")]
    public void Anything_but_a_harness_id_and_one_folder_name_is_refused(string? harness, string? name) =>
        Assert.False(HarnessFolder.TryCreate(harness, name, out _));

    [Fact]
    public void A_name_longer_than_the_limit_is_refused() =>
        Assert.False(HarnessFolder.TryCreate("claude-code", new string('a', HarnessFolder.MaxNameLength + 1), out _));

    [Theory]
    [InlineData("-home-me-src-zoe", "home-me-src-zoe (folder not found)")]
    [InlineData("C--Users-me-my-repo", "C--Users-me-my-repo (folder not found)")]
    [InlineData("---", "--- (folder not found)")]
    public void A_stand_in_is_named_after_the_folder_as_written_never_split_on_its_dashes(string name, string expected) =>
        Assert.Equal(expected, Folder(name).DisplayName);

    [Fact]
    public void The_key_names_the_machine_the_harness_and_the_folder()
    {
        var folder = Folder();

        Assert.Equal($"{Laptop}:claude-code:-home-me-src-zoe", folder.KeyOn(Laptop));
        Assert.NotEqual(folder.KeyOn(Laptop), folder.KeyOn(Desktop));
    }

    [Fact]
    public void A_harness_folder_identity_is_filed_by_the_folder_name_and_named_for_its_stand_in()
    {
        var identity = ProjectIdentity.ForHarnessFolder(Laptop, Folder());

        Assert.Equal(Folder().KeyOn(Laptop), identity.HarnessFolderKey);
        Assert.Equal("-home-me-src-zoe", identity.Folder);
        Assert.Equal("home-me-src-zoe (folder not found)", identity.Name);
        Assert.Null(identity.RootCommit);
    }

    [Fact]
    public void A_harness_folder_is_matched_by_its_own_key_alone_and_attaches_only_that()
    {
        var identity = ProjectIdentity.ForHarnessFolder(Laptop, Folder());
        var key = (ProjectKeyKind.HarnessFolder, Folder().KeyOn(Laptop));

        Assert.Equal(key, Assert.Single(ProjectMatcher.CandidateKeys(identity)));
        Assert.Equal(key, Assert.Single(ProjectMatcher.KeysToAttach(identity, ProjectRecognition.New)));
        Assert.Equal(new ProjectMatch(null, ProjectRecognition.New), ProjectMatcher.Match(identity, [], []));

        var standIn = Project.Create(Guid.NewGuid(), ProjectName.DefaultFor(identity.Name), identity.Name, Now);
        standIn.Attach(key.Item1, key.Item2, Now);
        Assert.Equal(new ProjectMatch(standIn.Id, ProjectRecognition.HarnessFolder), ProjectMatcher.Match(identity, [.. standIn.Keys], []));
        Assert.False(ProjectMatcher.Renames(identity, ProjectRecognition.HarnessFolder));
    }

    [Fact]
    public void The_same_folder_name_from_another_machine_does_not_match_the_stand_in()
    {
        var standIn = Project.Create(Guid.NewGuid(), ProjectName.DefaultFor("zoe"), "zoe", Now);
        standIn.Attach(ProjectKeyKind.HarnessFolder, Folder().KeyOn(Laptop), Now);

        var desktop = ProjectIdentity.ForHarnessFolder(Desktop, Folder());

        Assert.Equal(ProjectRecognition.New, ProjectMatcher.Match(desktop, [.. standIn.Keys], []).RecognisedBy);
    }

    [Fact]
    public void A_project_keyed_only_by_harness_folders_stands_only_for_folders_and_can_be_replaced()
    {
        var standIn = Project.Create(Guid.NewGuid(), ProjectName.DefaultFor("zoe"), "zoe", Now);
        standIn.Attach(ProjectKeyKind.HarnessFolder, Folder().KeyOn(Laptop), Now);
        var replacement = Guid.NewGuid();

        Assert.True(standIn.StandsOnlyForFolders);
        standIn.ReplaceWith(replacement);

        Assert.Equal(new ProjectReplaced(standIn.OwnerId, standIn.Id, replacement), Assert.Single(standIn.DomainEvents));
    }

    [Fact]
    public void A_project_a_repo_or_a_link_also_resolves_to_does_not_stand_only_for_folders()
    {
        var repo = Project.Create(Guid.NewGuid(), ProjectName.DefaultFor("zoe"), "zoe", Now);
        repo.Attach(ProjectKeyKind.HarnessFolder, Folder().KeyOn(Laptop), Now);
        repo.Attach(ProjectKeyKind.RootCommit, new string('a', 40), Now);
        var linked = Project.Create(Guid.NewGuid(), ProjectName.DefaultFor("zoe"), "zoe", Now);
        linked.Attach(ProjectKeyKind.HarnessFolder, Folder().KeyOn(Laptop), Now);
        linked.Link($"{Laptop}:/home/me/zoe", Now);

        Assert.False(repo.StandsOnlyForFolders);
        Assert.False(linked.StandsOnlyForFolders);
        Assert.Throws<InvalidOperationException>(() => repo.ReplaceWith(Guid.NewGuid()));
    }
}
