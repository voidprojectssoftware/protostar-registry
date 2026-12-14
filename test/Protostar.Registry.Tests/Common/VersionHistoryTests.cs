using Protostar.Registry.Api.Common;

namespace Protostar.Registry.Tests.Common;

/// <summary>Contract tests for <see cref="VersionHistory"/>: one entry per version, with the renames and the delete as events on them.</summary>
public sealed class VersionHistoryTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);
    private static readonly Guid Laptop = Guid.NewGuid();

    private static PushedVersion Pushed(int number, int minute) => new(number, T0.AddMinutes(minute), $"HASH{number}", Laptop);

    private static string Describe(VersionHistoryEntry e) =>
        $"{e.Change} {e.Version}{(e.From is null ? "" : $" {e.From}->{e.To}")}" +
        string.Concat((e.Events ?? []).Select(v => $" +{v.Change}{(v.From is null ? "" : $" {v.From}->{v.To}")}"));

    // ----- OfLive -----

    [Fact]
    public void Versions_are_listed_newest_first_and_only_the_first_is_created()
    {
        var history = VersionHistory.OfLive("alpha", [Pushed(1, 0), Pushed(3, 2), Pushed(2, 1)], []);

        Assert.Equal(["Edited 3", "Edited 2", "Created 1"], history.Select(Describe));
    }

    [Fact]
    public void A_version_keeps_its_time_hash_and_machine_and_can_be_downloaded()
    {
        var entry = Assert.Single(VersionHistory.OfLive("alpha", [Pushed(1, 0)], []));

        Assert.Equal((T0, "HASH1", Laptop, true), (entry.At, entry.ContentHash, entry.MachineId, entry.ContentKept));
        Assert.Null(entry.Events);
    }

    [Fact]
    public void An_item_that_reused_a_removed_name_is_created_at_its_first_number()
    {
        var history = VersionHistory.OfLive("alpha", [Pushed(3, 0), Pushed(4, 1)], []);

        Assert.Equal(["Edited 4", "Created 3"], history.Select(Describe));
    }

    [Fact]
    public void A_rename_that_stored_no_version_is_an_event_on_the_version_current_then()
    {
        var history = VersionHistory.OfLive(
            "gamma",
            [Pushed(1, 0), Pushed(2, 2)],
            [new RemovedName("beta", 2, T0.AddMinutes(3)), new RemovedName("alpha", 1, T0.AddMinutes(1))]);

        Assert.Equal(["Edited 2 +Renamed beta->gamma", "Created 1 +Renamed alpha->beta"], history.Select(Describe));
        Assert.Equal(T0.AddMinutes(3), history[0].Events![0].At);
    }

    [Fact]
    public void The_version_a_rename_stored_to_set_its_name_line_is_the_rename()
    {
        // registry#181: the rename stores version 2 in its transaction, a moment before its tombstone, which records version 1.
        var history = VersionHistory.OfLive("sql-reviewer", [Pushed(1, 0), Pushed(2, 5)], [new RemovedName("reviewer", 1, T0.AddMinutes(5))]);

        Assert.Equal(["Renamed 2 reviewer->sql-reviewer", "Created 1"], history.Select(Describe));
        Assert.Equal(("HASH2", true), (history[0].ContentHash, history[0].ContentKept));
    }

    [Fact]
    public void A_push_after_a_rename_is_an_edit_and_the_rename_stays_on_the_version_before()
    {
        var history = VersionHistory.OfLive("beta", [Pushed(1, 0), Pushed(2, 6)], [new RemovedName("alpha", 1, T0.AddMinutes(5))]);

        Assert.Equal(["Edited 2", "Created 1 +Renamed alpha->beta"], history.Select(Describe));
    }

    [Fact]
    public void Two_renames_each_storing_a_version_are_two_versions()
    {
        var history = VersionHistory.OfLive(
            "gamma",
            [Pushed(1, 0), Pushed(2, 1), Pushed(3, 2)],
            [new RemovedName("alpha", 1, T0.AddMinutes(1)), new RemovedName("beta", 2, T0.AddMinutes(2))]);

        Assert.Equal(["Renamed 3 beta->gamma", "Renamed 2 alpha->beta", "Created 1"], history.Select(Describe));
    }

    [Fact]
    public void There_is_one_entry_per_version_whatever_the_renames()
    {
        var history = VersionHistory.OfLive(
            "delta",
            [Pushed(1, 0), Pushed(2, 1)],
            [new RemovedName("alpha", 1, T0.AddMinutes(1)), new RemovedName("beta", 2, T0.AddMinutes(3)), new RemovedName("gamma", 2, T0.AddMinutes(4))]);

        Assert.Equal(["Renamed 2 alpha->beta +Renamed beta->gamma +Renamed gamma->delta", "Created 1"], history.Select(Describe));
    }

    [Fact]
    public void A_rename_that_says_which_version_it_stored_is_that_version_whatever_the_times()
    {
        // registry#224: the tombstone records the version the rename stored, so the history need not infer it from push times.
        var history = VersionHistory.OfLive("sql-reviewer", [Pushed(1, 0), Pushed(2, 9)], [new RemovedName("reviewer", 1, T0.AddMinutes(5), StoredVersion: 2)]);

        Assert.Equal(["Renamed 2 reviewer->sql-reviewer", "Created 1"], history.Select(Describe));
    }

    // ----- OfDeleted -----

    [Fact]
    public void A_deleted_item_lists_the_kept_versions_with_the_delete_on_the_last()
    {
        var history = VersionHistory.OfDeleted(new RemovedName("alpha", 2, T0), [(2, "HASH2"), (1, "HASH1")], []);

        Assert.Equal(["Edited 2 +Deleted", "Created 1"], history.Select(Describe));
        Assert.Equal(T0, history[0].Events![0].At);
        Assert.All(history, e => Assert.Equal((null, null, false), (e.At, e.MachineId, e.ContentKept)));
        Assert.Equal("HASH2", history[0].ContentHash);
    }

    [Fact]
    public void A_delete_from_before_versions_were_kept_lists_no_versions()
    {
        var history = VersionHistory.OfDeleted(new RemovedName("alpha", 5, T0), [], []);

        Assert.Empty(history);
    }

    [Fact]
    public void A_deleted_item_keeps_the_version_its_rename_stored_as_the_rename()
    {
        // registry#224: create, rename (storing v2 to set the name line), delete. The history still says v2 was the rename.
        var history = VersionHistory.OfDeleted(
            new RemovedName("sql-reviewer", 2, T0.AddMinutes(9)), [(1, "HASH1"), (2, "HASH2")],
            [new RemovedName("reviewer", 1, T0.AddMinutes(5), StoredVersion: 2)]);

        Assert.Equal(["Renamed 2 reviewer->sql-reviewer +Deleted", "Created 1"], history.Select(Describe));
    }

    [Fact]
    public void A_deleted_item_lists_its_renames_in_order_each_to_the_next_name()
    {
        var history = VersionHistory.OfDeleted(
            new RemovedName("gamma", 3, T0.AddMinutes(9)), [(1, "HASH1"), (2, "HASH2"), (3, "HASH3")],
            [new RemovedName("beta", 2, T0.AddMinutes(4), StoredVersion: 3), new RemovedName("alpha", 1, T0.AddMinutes(2), StoredVersion: 2)]);

        Assert.Equal(["Renamed 3 beta->gamma +Deleted", "Renamed 2 alpha->beta", "Created 1"], history.Select(Describe));
    }

    [Fact]
    public void A_deleted_item_shows_a_rename_that_stored_no_version_as_an_event_on_the_version_current_then()
    {
        // Also how a rename from before the stored version was kept reads: with no push times, nothing says which version it made.
        var history = VersionHistory.OfDeleted(
            new RemovedName("beta", 2, T0.AddMinutes(9)), [(1, "HASH1"), (2, "HASH2")], [new RemovedName("alpha", 1, T0.AddMinutes(5))]);

        Assert.Equal(["Edited 2 +Deleted", "Created 1 +Renamed alpha->beta"], history.Select(Describe));
    }
}
