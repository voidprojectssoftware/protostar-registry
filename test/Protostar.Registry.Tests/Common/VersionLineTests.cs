using System.Text;
using Protostar.Registry.Api.Common;
using Protostar.Registry.Api.Skills;

namespace Protostar.Registry.Tests.Common;

/// <summary>Contract tests for <see cref="VersionLine"/>: unchanged, stale or the next number, and a lost race.</summary>
public sealed class VersionLineTests
{
    private static readonly Sha256Hash A = Sha256Hash.Of(Encoding.UTF8.GetBytes("a"));
    private static readonly Sha256Hash B = Sha256Hash.Of(Encoding.UTF8.GetBytes("b"));

    // ----- Decide: a line with no version yet -----

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    [InlineData(7)]
    public void A_line_with_no_version_takes_the_first_number_whatever_the_base(int? baseVersion)
    {
        Assert.Equal(VersionDecision.Next(1), VersionLine.Decide(null, null, A, baseVersion, firstNumber: 1));
    }

    [Fact]
    public void A_line_after_a_removed_name_starts_at_the_first_number_given()
    {
        Assert.Equal(VersionDecision.Next(4), VersionLine.Decide(null, null, A, baseVersion: 0, firstNumber: 4));
    }

    // ----- Decide: unchanged -----

    [Theory]
    [InlineData(null)]
    [InlineData(3)]
    [InlineData(1)]
    [InlineData(0)]
    public void Content_equal_to_the_current_version_is_unchanged_whatever_the_base(int? baseVersion)
    {
        Assert.Equal(VersionDecision.Unchanged(3), VersionLine.Decide(3, A, A, baseVersion, firstNumber: 1));
    }

    [Fact]
    public void Without_a_current_hash_equal_content_is_not_unchanged()
    {
        Assert.Equal(VersionDecision.Next(4), VersionLine.Decide(3, null, A, baseVersion: 3, firstNumber: 1));
    }

    // ----- Decide: stale -----

    [Theory]
    [InlineData(2)]
    [InlineData(0)]
    [InlineData(4)]
    public void New_content_based_on_any_version_but_the_current_one_is_stale_naming_the_current(int baseVersion)
    {
        Assert.Equal(VersionDecision.Stale(3), VersionLine.Decide(3, A, B, baseVersion, firstNumber: 1));
    }

    [Fact]
    public void Without_a_current_hash_a_wrong_base_is_still_stale()
    {
        Assert.Equal(VersionDecision.Stale(3), VersionLine.Decide(3, null, A, baseVersion: 2, firstNumber: 1));
    }

    // ----- Decide: next -----

    [Fact]
    public void New_content_based_on_the_current_version_takes_the_next_number()
    {
        Assert.Equal(VersionDecision.Next(4), VersionLine.Decide(3, A, B, baseVersion: 3, firstNumber: 1));
    }

    [Fact]
    public void New_content_from_a_pusher_that_names_no_base_takes_the_next_number()
    {
        Assert.Equal(VersionDecision.Next(4), VersionLine.Decide(3, A, B, baseVersion: null, firstNumber: 1));
    }

    [Fact]
    public void Once_a_version_exists_the_first_number_no_longer_counts()
    {
        Assert.Equal(VersionDecision.Next(4), VersionLine.Decide(3, A, B, baseVersion: 3, firstNumber: 9));
    }

    // ----- AfterLostRace -----

    [Fact]
    public void A_lost_race_with_the_same_content_is_unchanged_at_the_winners_version()
    {
        Assert.Equal(VersionDecision.Unchanged(5), VersionLine.AfterLostRace(5, A, A));
    }

    [Fact]
    public void A_lost_race_with_other_content_is_stale_at_the_winners_version()
    {
        Assert.Equal(VersionDecision.Stale(5), VersionLine.AfterLostRace(5, A, B));
    }
}
