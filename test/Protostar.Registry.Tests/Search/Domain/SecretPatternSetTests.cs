using System.Text.RegularExpressions;
using Protostar.Registry.Api.Search;

namespace Protostar.Registry.Tests.Search.Domain;

/// <summary>Contract tests for <see cref="SecretPatternSet"/> and the set <see cref="SecretRedactor.Served"/> serves.</summary>
/// <remarks>That the served patterns redact exactly as <see cref="SecretRedactor.Redact"/> does is checked on every sample, through <see cref="PrefilterCheck"/>.</remarks>
public sealed class SecretPatternSetTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    [Fact]
    public void The_served_set_names_every_pattern_in_the_order_they_run()
    {
        Assert.Equal(SecretRedactor.Types, SecretRedactor.Served.Patterns.Select(p => p.Type));
        Assert.Equal((int)SecretRedactor.MatchTimeout.TotalMilliseconds, SecretRedactor.Served.MatchTimeoutMilliseconds);
    }

    [Fact]
    public void Every_served_pattern_compiles_from_its_data_alone()
    {
        foreach (var pattern in SecretRedactor.Served.Patterns)
        {
            var options = pattern.Options.Aggregate(RegexOptions.None, (all, o) => all | Enum.Parse<RegexOptions>(o));
            var regex = new Regex(pattern.Regex, options);
            if (pattern.SecretGroup is { } group)
                Assert.Contains(group, regex.GetGroupNames());
        }
    }

    [Fact]
    public void Options_are_named_and_only_those_that_change_a_match()
    {
        var set = SecretPatternSet.Of([("t", new Regex("a", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled), null)], Timeout);

        Assert.Equal(new[] { "IgnoreCase", "CultureInvariant" }, set.Patterns.Single().Options);
    }

    [Fact]
    public void The_same_patterns_give_the_same_version()
    {
        var one = SecretPatternSet.Of([("t", new Regex("a+"), null)], Timeout);
        var two = SecretPatternSet.Of([("t", new Regex("a+"), null)], Timeout);

        Assert.Equal(one.Version, two.Version);
        Assert.False(string.IsNullOrWhiteSpace(one.Version));
    }

    [Theory]
    [InlineData("u", "a+", "None", null)]
    [InlineData("t", "a*", "None", null)]
    [InlineData("t", "a+", "IgnoreCase", null)]
    [InlineData("t", "(?<s>a+)", "None", "s")]
    public void A_change_to_any_part_of_a_pattern_changes_the_version(string type, string regex, string options, string? group)
    {
        var before = SecretPatternSet.Of([("t", new Regex("a+"), null)], Timeout);
        var after = SecretPatternSet.Of([(type, new Regex(regex, Enum.Parse<RegexOptions>(options)), group)], Timeout);

        Assert.NotEqual(before.Version, after.Version);
    }

    [Fact]
    public void Order_and_timeout_change_the_version()
    {
        (string, Regex, string?) a = ("a", new Regex("a"), null);
        (string, Regex, string?) b = ("b", new Regex("b"), null);

        Assert.NotEqual(SecretPatternSet.Of([a, b], Timeout).Version, SecretPatternSet.Of([b, a], Timeout).Version);
        Assert.NotEqual(SecretPatternSet.Of([a], Timeout).Version, SecretPatternSet.Of([a], TimeSpan.FromSeconds(1)).Version);
    }
}
