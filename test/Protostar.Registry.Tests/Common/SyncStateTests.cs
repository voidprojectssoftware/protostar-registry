using Protostar.Registry.Api.Common;

namespace Protostar.Registry.Tests.Common;

/// <summary>Contract tests for <see cref="SyncState"/>: how a local copy of a skill or agent stands against the registry.</summary>
/// <remarks>
/// Each state the CLI's <c>Classify</c>, <c>RemovalOf</c>, <c>CopiesOf</c>, <c>StillInRegistry</c>, move following and
/// <c>FateOf</c> decide today has a case here, with the registry's answer for it (ADR 0007, registry#132).
/// </remarks>
public sealed class SyncStateTests
{
    private static readonly Guid Here = Guid.NewGuid();
    private static readonly Guid There = Guid.NewGuid();
    private static readonly Guid Elsewhere = Guid.NewGuid();

    private static string H(char c) => new(c, 64);

    // A line at versions first..current, version n hashing to H('0' + n).
    private static SyncLine Line(Guid? project, int current, int first = 1, string name = "tidy", IReadOnlyDictionary<int, string>? named = null) =>
        new(Guid.Empty, project, project is null ? null : "proj", name, first, current, H((char)('0' + current)),
            Enumerable.Range(first, current - first + 1).ToDictionary(n => n, n => new SyncVersion(H((char)('0' + n)), named?.GetValueOrDefault(n))));

    private static SyncFacts Facts(SyncLine? live = null, SyncRemoval? removal = null, IReadOnlyList<SyncLine>? elsewhere = null, bool folderHasOwn = false) =>
        new(live, removal, elsewhere ?? [], folderHasOwn);

    private static SyncCopy Copy(int? baseVersion, string hash, Guid? project = null, Guid? folder = null) => new(project, "tidy", baseVersion, hash, folder);

    // ----- Classify -----

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(3)]
    public void A_copy_whose_content_is_the_current_version_is_up_to_date_whatever_its_base(int? baseVersion)
    {
        var answer = SyncState.Decide(Copy(baseVersion, H('3')), Facts(Line(null, current: 3)));

        Assert.Equal(SyncStateKind.UpToDate, answer.State);
        Assert.Equal(3, answer.Line!.CurrentVersion);
    }

    [Fact]
    public void A_copy_unedited_since_an_earlier_version_has_an_update_available()
    {
        var answer = SyncState.Decide(Copy(1, H('1')), Facts(Line(null, current: 3)));

        Assert.Equal(SyncStateKind.UpdateAvailable, answer.State);
        Assert.False(answer.Edited);
    }

    [Fact]
    public void A_copy_edited_since_the_current_version_is_edited()
    {
        var answer = SyncState.Decide(Copy(3, H('e')), Facts(Line(null, current: 3)));

        Assert.Equal(SyncStateKind.Edited, answer.State);
        Assert.True(answer.Edited);
    }

    [Fact]
    public void A_copy_edited_since_an_earlier_version_is_stale()
    {
        var answer = SyncState.Decide(Copy(2, H('e')), Facts(Line(null, current: 3)));

        Assert.Equal(SyncStateKind.Stale, answer.State);
        Assert.True(answer.Edited);
        Assert.Equal(3, answer.Line!.CurrentVersion);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    public void A_copy_that_never_synced_and_differs_is_edited_since_nothing_rules_out_a_change_here(int? baseVersion)
    {
        var answer = SyncState.Decide(Copy(baseVersion, H('1')), Facts(Line(null, current: 3)));

        Assert.Equal(SyncStateKind.Edited, answer.State);
        Assert.Null(answer.Edited);
    }

    [Fact]
    public void Hashes_compare_ignoring_case()
    {
        var line = Line(null, current: 1) with { CurrentHash = "ABCDEF" + new string('0', 58) };

        Assert.Equal(SyncStateKind.UpToDate, SyncState.Decide(Copy(1, "abcdef" + new string('0', 58)), Facts(line)).State);
    }

    [Fact]
    public void A_copy_of_the_current_version_with_its_name_set_to_the_items_current_name_is_up_to_date()
    {
        // An agent renamed in the registry keeps its stored file's old name line; a pull writes the new one.
        var line = Line(null, current: 3, named: new Dictionary<int, string> { [3] = H('n') });

        var answer = SyncState.Decide(Copy(3, H('n')), Facts(line));

        Assert.Equal(SyncStateKind.UpToDate, answer.State);
        Assert.False(answer.Edited);
    }

    [Fact]
    public void A_renamed_copy_of_an_earlier_version_has_an_update_available()
    {
        var line = Line(null, current: 3, named: new Dictionary<int, string> { [2] = H('n') });

        Assert.Equal(SyncStateKind.UpdateAvailable, SyncState.Decide(Copy(2, H('n')), Facts(line)).State);
    }

    // ----- RemovalOf, Replaced -----

    [Fact]
    public void A_copy_synced_below_the_live_items_first_version_is_of_a_removed_item_whose_name_was_reused()
    {
        var answer = SyncState.Decide(Copy(2, H('2')), Facts(Line(null, current: 4, first: 3)));

        Assert.Equal(SyncStateKind.Replaced, answer.State);
        Assert.Equal(2, answer.LastVersion);
        Assert.Equal(3, answer.Line!.FirstVersion);
    }

    [Fact]
    public void A_copy_of_a_deleted_item_is_removed_and_says_whether_it_was_edited()
    {
        var removal = new SyncRemoval(3, null, new Dictionary<int, string> { [1] = H('1'), [2] = H('2'), [3] = H('3') });

        var unedited = SyncState.Decide(Copy(2, H('2')), Facts(removal: removal));
        var edited = SyncState.Decide(Copy(2, H('e')), Facts(removal: removal));

        Assert.Equal(SyncStateKind.Removed, unedited.State);
        Assert.Equal(3, unedited.LastVersion);
        Assert.Null(unedited.RenamedTo);
        Assert.False(unedited.Edited);
        Assert.True(edited.Edited);
    }

    [Fact]
    public void A_copy_of_a_renamed_item_is_removed_and_names_the_new_name()
    {
        var answer = SyncState.Decide(Copy(1, H('1')), Facts(removal: new SyncRemoval(1, "neat", new Dictionary<int, string>())));

        Assert.Equal(SyncStateKind.Removed, answer.State);
        Assert.Equal("neat", answer.RenamedTo);
        Assert.Null(answer.Edited);
    }

    // ----- CopiesOf -----

    [Fact]
    public void A_copy_that_never_synced_whose_content_is_a_removed_version_is_a_copy_of_it_the_latest_such_version()
    {
        var removal = new SyncRemoval(3, "neat", new Dictionary<int, string> { [1] = H('a'), [2] = H('b'), [3] = H('a') });

        var answer = SyncState.Decide(Copy(0, H('a')), Facts(removal: removal));

        Assert.Equal(SyncStateKind.CopyOfRemoved, answer.State);
        Assert.Equal(3, answer.CopyOfVersion);
        Assert.Equal("neat", answer.RenamedTo);
    }

    [Fact]
    public void A_copy_that_never_synced_and_is_no_removed_version_is_not_in_the_registry()
    {
        var removal = new SyncRemoval(3, null, new Dictionary<int, string> { [1] = H('a') });

        Assert.Equal(SyncStateKind.NotInRegistry, SyncState.Decide(Copy(null, H('z')), Facts(removal: removal)).State);
    }

    [Fact]
    public void Nothing_of_that_name_is_not_in_the_registry()
    {
        Assert.Equal(SyncStateKind.NotInRegistry, SyncState.Decide(Copy(2, H('2')), Facts()).State);
    }

    // ----- StillInRegistry, MovedSkillLedger -----

    [Fact]
    public void A_project_copy_whose_item_a_link_moved_is_moved_to_that_project_proven_by_its_content()
    {
        var moved = Line(There, current: 3);
        var decoy = Line(Elsewhere, current: 3) with { Versions = new Dictionary<int, SyncVersion> { [2] = new(H('x')), [3] = new(H('3')) } };

        var answer = SyncState.Decide(Copy(2, H('2'), Here), Facts(elsewhere: [moved, decoy]));

        Assert.Equal(SyncStateKind.MovedToProject, answer.State);
        Assert.Equal(There, answer.Line!.ProjectId);
        Assert.False(answer.Edited);
    }

    [Fact]
    public void An_edited_copy_follows_a_move_only_when_one_project_could_hold_its_version()
    {
        var one = SyncState.Decide(Copy(2, H('e'), Here), Facts(elsewhere: [Line(There, current: 3)]));
        var two = SyncState.Decide(Copy(2, H('e'), Here), Facts(elsewhere: [Line(There, current: 3), Line(Elsewhere, current: 2)]));

        Assert.Equal(SyncStateKind.MovedToProject, one.State);
        Assert.True(one.Edited);
        Assert.Equal(SyncStateKind.NotInRegistry, two.State);
    }

    [Fact]
    public void A_global_copy_never_moves_and_a_project_item_that_does_not_cover_the_base_is_not_it()
    {
        Assert.Equal(SyncStateKind.NotInRegistry, SyncState.Decide(Copy(2, H('2')), Facts(elsewhere: [Line(There, current: 3)])).State);
        Assert.Equal(SyncStateKind.NotInRegistry, SyncState.Decide(Copy(2, H('2'), Here), Facts(elsewhere: [Line(There, current: 5, first: 3)])).State);
    }

    [Fact]
    public void A_tombstone_in_the_copys_scope_wins_over_a_same_named_item_elsewhere()
    {
        var removal = new SyncRemoval(3, null, new Dictionary<int, string>());

        Assert.Equal(SyncStateKind.Removed, SyncState.Decide(Copy(2, H('2'), Here), Facts(removal: removal, elsewhere: [Line(There, current: 3)])).State);
    }

    // ----- LinkedSkillCopy.FateOf -----

    [Fact]
    public void An_unedited_copy_left_in_a_folder_now_in_another_project_stays_linked()
    {
        var answer = SyncState.Decide(Copy(2, H('2'), Here, folder: There), Facts(Line(Here, current: 3)));

        Assert.Equal(SyncStateKind.UpdateAvailable, answer.State);
        Assert.Equal(LeftBehindFate.StillLinked, answer.LeftBehind);
    }

    [Fact]
    public void A_left_copy_whose_folder_project_has_its_own_item_counts_as_that_one()
    {
        var answer = SyncState.Decide(Copy(2, H('2'), Here, folder: There), Facts(Line(Here, current: 3), folderHasOwn: true));

        Assert.Equal(LeftBehindFate.FolderHasOwn, answer.LeftBehind);
    }

    [Fact]
    public void An_edited_left_copy_is_changed_here()
    {
        Assert.Equal(LeftBehindFate.ChangedHere, SyncState.Decide(Copy(3, H('e'), Here, folder: There), Facts(Line(Here, current: 3))).LeftBehind);
    }

    [Fact]
    public void A_left_copy_whose_project_no_longer_has_it_is_gone_from_project()
    {
        Assert.Equal(LeftBehindFate.GoneFromProject, SyncState.Decide(Copy(3, H('3'), Here, folder: There), Facts()).LeftBehind);
    }

    [Fact]
    public void A_left_copy_of_a_removed_item_is_removed_first()
    {
        var removal = new SyncRemoval(3, null, new Dictionary<int, string>());

        Assert.Equal(LeftBehindFate.Removed, SyncState.Decide(Copy(3, H('3'), Here, folder: There), Facts(removal: removal, folderHasOwn: true)).LeftBehind);
    }

    [Fact]
    public void No_fate_is_given_without_a_folder_project_or_when_the_item_moved_into_the_folders_project()
    {
        Assert.Null(SyncState.Decide(Copy(3, H('3'), Here), Facts(Line(Here, current: 3))).LeftBehind);
        Assert.Null(SyncState.Decide(Copy(3, H('3'), Here, folder: Here), Facts(Line(Here, current: 3))).LeftBehind);

        var moved = SyncState.Decide(Copy(3, H('3'), Here, folder: There), Facts(elsewhere: [Line(There, current: 3)]));
        Assert.Equal(SyncStateKind.MovedToProject, moved.State);
        Assert.Null(moved.LeftBehind);
    }
}
