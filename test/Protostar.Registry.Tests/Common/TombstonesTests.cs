using Protostar.Registry.Api.Common;

namespace Protostar.Registry.Tests.Common;

/// <summary>Contract tests for <see cref="Tombstones"/>: refusing a removed item's copy, numbering after it, and rename chains.</summary>
public sealed class TombstonesTests
{
    private sealed class Removed(string name, int lastVersion, string? renamedTo) : ITombstone
    {
        public string Name { get; } = name;

        public int LastVersion { get; } = lastVersion;

        public string? RenamedTo { get; private set; } = renamedTo;

        public void FollowRename(string newName) => RenamedTo = newName;

        public void TargetDeleted() => RenamedTo = null;
    }

    // ----- Refuses -----

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void A_base_from_the_removed_items_versions_is_refused(int baseVersion)
    {
        Assert.True(Tombstones.Refuses(lastVersion: 3, baseVersion));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    [InlineData(4)]
    public void No_base_a_base_of_0_or_one_past_the_last_version_is_not_refused(int? baseVersion)
    {
        Assert.False(Tombstones.Refuses(lastVersion: 3, baseVersion));
    }

    // ----- FirstNumberAfter -----

    [Fact]
    public void A_name_never_removed_starts_at_1()
    {
        Assert.Equal(1, Tombstones.FirstNumberAfter(null));
    }

    [Fact]
    public void A_reused_name_starts_after_the_removed_items_last_version()
    {
        Assert.Equal(4, Tombstones.FirstNumberAfter(3));
    }

    // ----- Renamed -----

    [Fact]
    public void A_rename_drops_the_tombstone_of_the_name_it_takes()
    {
        var taken = new Removed("new", 2, null);
        var other = new Removed("other", 1, null);

        var dropped = Tombstones.Renamed([taken, other], "old", "new");

        Assert.Equal([taken], dropped);
    }

    [Fact]
    public void Names_renamed_to_the_old_name_follow_it_to_the_new_one()
    {
        var first = new Removed("first", 2, "old");
        var unrelated = new Removed("unrelated", 1, "elsewhere");

        Tombstones.Renamed([first, unrelated], "old", "new");

        Assert.Equal(("new", "elsewhere"), (first.RenamedTo, unrelated.RenamedTo));
    }

    [Fact]
    public void A_rename_back_to_an_earlier_name_drops_that_tombstone_rather_than_pointing_it_at_itself()
    {
        var earlier = new Removed("a", 2, "b");

        var dropped = Tombstones.Renamed([earlier], "b", "a");

        Assert.Equal([earlier], dropped);
        Assert.Equal("b", earlier.RenamedTo);
    }

    // ----- Deleted -----

    [Fact]
    public void Names_renamed_to_a_deleted_item_read_as_deleted()
    {
        var renamedHere = new Removed("first", 2, "gone");
        var unrelated = new Removed("unrelated", 1, "live");

        Tombstones.Deleted([renamedHere, unrelated], "gone");

        Assert.Equal((null, "live"), (renamedHere.RenamedTo, unrelated.RenamedTo));
    }
}
