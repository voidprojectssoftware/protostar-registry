using Microsoft.Extensions.Configuration;
using Protostar.Registry.Api.Identity;

namespace Protostar.Registry.Tests.Identity;

/// <summary>Contract tests for <see cref="SignInSettings"/>: unset is GitHub as before, and what cannot be honored is refused by name.</summary>
public sealed class SignInSettingsTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void Unset_offers_GitHub(string? providers)
    {
        var settings = Read(providers);

        Assert.Equal(["github"], settings.Providers);
        Assert.Empty(settings.MissingGitHubSettings);
    }

    [Theory]
    [InlineData(null, null, new[] { "GitHub__ClientId", "GitHub__ClientSecret" })]
    [InlineData("", " ", new[] { "GitHub__ClientId", "GitHub__ClientSecret" })]
    [InlineData("id", null, new[] { "GitHub__ClientSecret" })]
    public void Unset_without_a_whole_GitHub_app_still_offers_GitHub_and_says_what_is_missing(string? id, string? secret, string[] missing)
    {
        var settings = Read(null, id: id, secret: secret);

        Assert.Equal(["github"], settings.Providers);
        Assert.Equal(missing, settings.MissingGitHubSettings);
    }

    [Theory]
    [InlineData(null, null, false)]
    [InlineData("", " ", false)]
    [InlineData(null, "open", false)]
    [InlineData(null, " Invite ", true)]
    [InlineData("github", null, true)]
    [InlineData("github", "", true)]
    [InlineData("github", "invite", true)]
    [InlineData("github", "open", false)]
    public void Joining_needs_an_invite_when_asked_for_and_once_the_providers_are_listed(string? providers, string? registration, bool inviteOnly) =>
        Assert.Equal(inviteOnly, Read(providers, registration).InviteOnly);

    [Theory]
    [InlineData("github", "open")]
    [InlineData(" GitHub ", " Open ")]
    public void GitHub_can_be_listed_when_it_is_open(string providers, string registration) =>
        Assert.Equal(["github"], Read(providers, registration).Providers);

    [Theory]
    [InlineData("passkey", "open", "SignIn__Providers lists passkey, which is not available in this release")]
    [InlineData("github,Password", "open", "SignIn__Providers lists password, which is not available in this release")]
    [InlineData("gitlab", "open", "SignIn__Providers has 'gitlab'")]
    [InlineData("github,", "open", "SignIn__Providers has 'github,'")]
    [InlineData("github,github", "open", "more than once")]
    [InlineData(null, "closed", "GitHub__Registration has 'closed'")]
    public void What_cannot_be_honored_is_refused_by_name(string? providers, string? registration, string message) =>
        Assert.Contains(message, Assert.Throws<InvalidOperationException>(() => Read(providers, registration)).Message);

    [Fact]
    public void Listed_GitHub_needs_its_app() =>
        Assert.Contains("needs GitHub__ClientSecret", Assert.Throws<InvalidOperationException>(() => Read("github", "open", secret: null)).Message);

    [Fact]
    public void A_list_of_settings_is_refused_rather_than_read_as_unset()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["SignIn:Providers:0"] = "passkey" }).Build();

        Assert.Contains("SignIn__Providers", Assert.Throws<InvalidOperationException>(() => SignInSettings.From(configuration)).Message);
    }

    private static SignInSettings Read(string? providers, string? registration = null, string? id = "id", string? secret = "secret") =>
        SignInSettings.From(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["SignIn:Providers"] = providers,
            ["GitHub:Registration"] = registration,
            ["GitHub:ClientId"] = id,
            ["GitHub:ClientSecret"] = secret,
        }).Build());
}
