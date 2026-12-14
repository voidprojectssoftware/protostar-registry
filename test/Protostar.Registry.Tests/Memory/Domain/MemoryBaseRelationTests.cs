using Protostar.Registry.Api.Memory;

namespace Protostar.Registry.Tests.Memory.Domain;

/// <summary>Contract tests for <see cref="MemoryBaseRelation"/>: how a file's current version relates to a copy's base (registry#133).</summary>
public sealed class MemoryBaseRelationTests
{
    // 1 <- 2 <- 3 and, made in parallel from 1, 4. Version 5 was pushed with no base.
    private static readonly Dictionary<int, int?> Tree = new() { [1] = null, [2] = 1, [3] = 2, [4] = 1, [5] = null };

    [Fact]
    public void The_current_version_that_is_the_base_is_unchanged() =>
        Assert.Equal(MemoryBaseRelationKind.Unchanged, MemoryBaseRelation.Of(3, Tree, 3));

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void A_current_version_edited_from_the_base_through_later_versions_builds_on_it(int baseVersion) =>
        Assert.Equal(MemoryBaseRelationKind.BuildsOn, MemoryBaseRelation.Of(3, Tree, baseVersion));

    [Fact]
    public void A_current_version_the_base_was_edited_from_is_older() =>
        Assert.Equal(MemoryBaseRelationKind.Older, MemoryBaseRelation.Of(2, Tree, 3));

    [Fact]
    public void A_higher_number_made_without_the_base_is_parallel_not_newer() =>
        Assert.Equal(MemoryBaseRelationKind.Parallel, MemoryBaseRelation.Of(4, Tree, 3));

    [Fact]
    public void A_version_pushed_with_no_base_is_parallel_to_any_other() =>
        Assert.Equal(MemoryBaseRelationKind.Parallel, MemoryBaseRelation.Of(5, Tree, 3));

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    [InlineData(-1)]
    public void A_copy_with_no_base_is_parallel(int? baseVersion) =>
        Assert.Equal(MemoryBaseRelationKind.Parallel, MemoryBaseRelation.Of(3, Tree, baseVersion));

    [Fact]
    public void A_base_recorded_for_another_file_numbers_nothing_here() =>
        Assert.Equal(MemoryBaseRelationKind.Parallel, MemoryBaseRelation.Of(3, Tree, 3, sameFile: false));

    [Fact]
    public void A_base_the_file_never_had_is_parallel() =>
        Assert.Equal(MemoryBaseRelationKind.Parallel, MemoryBaseRelation.Of(3, Tree, 9));

    [Fact]
    public void A_cycle_in_the_bases_ends_the_walk_instead_of_looping()
    {
        var cycle = new Dictionary<int, int?> { [1] = 2, [2] = 1, [3] = null };

        Assert.Equal(MemoryBaseRelationKind.Parallel, MemoryBaseRelation.Of(3, cycle, 1));
    }
}
