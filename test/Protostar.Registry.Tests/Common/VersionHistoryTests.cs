using Protostar.Registry.Api.Common;

namespace Protostar.Registry.Tests.Common;

/// <summary>Contract tests for <see cref="VersionHistory"/>: a live item's versions and renames, and what a delete leaves.</summary>
public sealed class VersionHistoryTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);
    private static readonly Guid Laptop = Guid.NewGuid();

    private static PushedVersion Pushed(int number, int minute) => new(number, T0.AddMinutes(minute), $"HASH{number}", Laptop);

    private static string Describe(VersionHistoryEntry e) =>
        $"{e.Change} {e.Version}{(e.From is null ? "" : $" {e.From}->{e.To}")}";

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
    }

    [Fact]
    public void An_item_that_reused_a_removed_name_is_created_at_its_first_number()
    {
        var history = VersionHistory.OfLive("alpha", [Pushed(3, 0), Pushed(4, 1)], []);

        Assert.Equal(["Edited 4", "Created 3"], history.Select(Describe));
    }

    [Fact]
    public void Renames_chain_from_each_old_name_to_the_next_and_the_last_to_the_name_now()
    {
        var history = VersionHistory.OfLive(
            "gamma",
            [Pushed(1, 0), Pushed(2, 2)],
            [new RemovedName("beta", 2, T0.AddMinutes(3)), new RemovedName("alpha", 1, T0.AddMinutes(1))]);

        Assert.Equal(["Renamed 2 beta->gamma", "Edited 2", "Renamed 1 alpha->beta", "Created 1"], history.Select(Describe));
    }

    [Fact]
    public void A_rename_at_the_same_instant_as_a_push_is_listed_as_newer()
    {
        var history = VersionHistory.OfLive("beta", [Pushed(1, 0)], [new RemovedName("alpha", 1, T0)]);

        Assert.Equal(["Renamed 1 alpha->beta", "Created 1"], history.Select(Describe));
    }

    // ----- OfDeleted -----

    [Fact]
    public void A_deleted_item_lists_its_delete_then_the_kept_versions_with_no_time_machine_or_content()
    {
        var history = VersionHistory.OfDeleted(new RemovedName("alpha", 2, T0), [(2, "HASH2"), (1, "HASH1")]);

        Assert.Equal(["Deleted 2", "Edited 2", "Created 1"], history.Select(Describe));
        Assert.Equal(T0, history[0].At);
        Assert.All(history.Skip(1), e => Assert.Equal((null, null, false), (e.At, e.MachineId, e.ContentKept)));
        Assert.Equal("HASH2", history[1].ContentHash);
    }

    [Fact]
    public void A_delete_from_before_versions_were_kept_lists_only_the_delete()
    {
        var history = VersionHistory.OfDeleted(new RemovedName("alpha", 5, T0), []);

        Assert.Equal(["Deleted 5"], history.Select(Describe));
    }
}
