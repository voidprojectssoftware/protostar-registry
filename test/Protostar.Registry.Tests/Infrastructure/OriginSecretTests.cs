using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Primitives;
using Protostar.Registry.Api.Infrastructure;

namespace Protostar.Registry.Tests.Infrastructure;

/// <summary>Contract tests for <see cref="OriginSecret"/>.</summary>
public sealed class OriginSecretTests
{
    [Fact]
    public void Unset_means_no_check() => Assert.Null(OriginSecret.From(Configuration()));

    [Theory]
    [InlineData("new-secret", true)]
    [InlineData("old-secret", true)]
    [InlineData("new-secreT", false)]
    [InlineData("new-secret-and-more", false)]
    [InlineData("new", false)]
    [InlineData("new-secret,old-secret", false)]
    [InlineData("", false)]
    public void Exactly_the_current_and_the_previous_value_are_accepted(string presented, bool accepted)
    {
        var secret = OriginSecret.From(Configuration(("Current", "new-secret"), ("Previous", "old-secret")))!;

        Assert.Equal(accepted, secret.Accepts(presented));
    }

    [Fact]
    public void Once_the_previous_value_is_removed_it_is_refused()
    {
        var secret = OriginSecret.From(Configuration(("Current", "new-secret")))!;

        Assert.True(secret.Accepts("new-secret"));
        Assert.False(secret.Accepts("old-secret"));
    }

    [Fact]
    public void A_missing_header_and_several_values_are_refused_even_when_each_is_right()
    {
        var secret = OriginSecret.From(Configuration(("Current", "new-secret"), ("Previous", "old-secret")))!;

        Assert.False(secret.Accepts(StringValues.Empty));
        Assert.False(secret.Accepts(new StringValues((string?)null)));
        Assert.False(secret.Accepts(new StringValues(["new-secret", "new-secret"])));
        Assert.False(secret.Accepts(new StringValues(["new-secret", "old-secret"])));
    }

    [Theory]
    [InlineData("Current", null)]
    [InlineData("Current", "")]
    [InlineData("Current", "   ")]
    [InlineData("Current", "canary-value\n")]
    [InlineData("Current", " canary-value")]
    [InlineData("Current", "canary value")]
    [InlineData("Current", "canary-välue")]
    [InlineData("Previous", "")]
    [InlineData("Previous", "  ")]
    [InlineData("Previous", "canary-value\n")]
    public void A_value_that_is_set_but_could_not_work_stops_startup_without_being_repeated(string key, string? value)
    {
        var settings = key == "Current" ? new[] { (key, value) } : [("Current", "new-secret"), (key, value)];

        var error = Assert.Throws<InvalidOperationException>(() => OriginSecret.From(Configuration(settings)));

        Assert.Contains($"OriginSecret__{key}", error.Message);
        Assert.DoesNotContain("canary", error.Message);
        Assert.DoesNotContain("new-secret", error.Message);
    }

    [Theory]
    [InlineData("OriginSecret:Previous")]
    [InlineData("OriginSecret:Curent")]
    [InlineData("OriginSecret:0")]
    [InlineData("OriginSecret")]
    public void A_setting_that_would_leave_the_check_off_stops_startup_without_its_value_being_repeated(string key)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection([new KeyValuePair<string, string?>(key, "canary-value")])
            .Build();

        var error = Assert.Throws<InvalidOperationException>(() => OriginSecret.From(configuration));

        Assert.Contains("OriginSecret__Current", error.Message);
        Assert.DoesNotContain("canary-value", error.Message);
    }

    [Fact]
    public void The_bare_section_name_set_to_nothing_stops_startup() =>
        Assert.Throws<InvalidOperationException>(() => OriginSecret.From(
            new ConfigurationBuilder().AddInMemoryCollection([new KeyValuePair<string, string?>(OriginSecret.Section, "")]).Build()));

    private static IConfiguration Configuration(params (string Key, string? Value)[] settings) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(settings.Select(s => new KeyValuePair<string, string?>($"{OriginSecret.Section}:{s.Key}", s.Value)))
            .Build();
}
