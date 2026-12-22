using Microsoft.Extensions.Configuration;
using Protostar.Registry.Api.Identity;

namespace Protostar.Registry.Tests.Identity;

/// <summary>Contract tests for <see cref="SignInSettings"/>: unset is GitHub as before with a GitHub app, the built-in sign-in chosen by the address without one, and what cannot be honored is refused by name.</summary>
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

    [Fact]
    public void Unset_with_a_GitHub_client_id_and_no_secret_still_offers_GitHub_and_says_what_is_missing()
    {
        var settings = Read(null, id: "id", secret: null);

        Assert.Equal(["github"], settings.Providers);
        Assert.Equal(["GitHub__ClientSecret"], settings.MissingGitHubSettings);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("https://192.168.1.50:7443", null)]
    [InlineData("http://192.168.0.60", null)]
    [InlineData("http://registry.example.com", null)]
    [InlineData("https://[::1]", null)]
    [InlineData(null, "https://10.0.0.5/")]
    public void Unset_without_a_GitHub_app_offers_a_password_where_passkeys_cannot_work(string? publicOrigin, string? issuer)
    {
        foreach (var (id, secret) in new[] { ((string?)null, (string?)null), ("", " "), (null, "secret") })
        {
            var settings = Read(null, id: id, secret: secret, publicOrigin: publicOrigin, issuer: issuer);

            Assert.Equal(["password"], settings.Providers);
            Assert.Null(settings.Passkeys);
            Assert.Empty(settings.MissingGitHubSettings);
            Assert.True(settings.InviteOnly);
        }
    }

    [Theory]
    [InlineData("https://registry.example.com", null, "registry.example.com")]
    [InlineData("https://localhost:7443", null, "localhost")]
    [InlineData(null, "https://registry.example.com/", "registry.example.com")]
    [InlineData("https://lan.example.com", null, "lan.example.com")]
    public void Unset_without_a_GitHub_app_offers_passkeys_where_they_work(string? publicOrigin, string? issuer, string rpId)
    {
        var settings = Read(null, "open", id: null, secret: null, publicOrigin: publicOrigin, issuer: issuer);

        Assert.Equal(["passkey"], settings.Providers);
        Assert.Equal(rpId, settings.Passkeys!.RpId);
        Assert.True(settings.InviteOnly);
    }

    [Theory]
    [InlineData("https://registry.lan")]
    [InlineData("https://homeserver:7443")]
    [InlineData("https://Registry.Home.Arpa")]
    [InlineData("https://nas.local")]
    public void Unset_without_a_GitHub_app_offers_both_at_a_name_only_a_private_network_knows(string publicOrigin)
    {
        var settings = Read(null, id: null, secret: null, publicOrigin: publicOrigin);

        Assert.Equal(["passkey", "password"], settings.Providers);
        Assert.NotNull(settings.Passkeys);
        Assert.True(settings.InviteOnly);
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
    [InlineData("passkey", "open", "SignIn__Providers lists passkey, which needs the registry's fixed address: set PublicOrigin")]
    [InlineData("gitlab", "open", "SignIn__Providers has 'gitlab'")]
    [InlineData("github,", "open", "SignIn__Providers has 'github,'")]
    [InlineData("github,github", "open", "more than once")]
    [InlineData("passkey,Passkey", "open", "lists passkey more than once")]
    [InlineData(null, "closed", "GitHub__Registration has 'closed'")]
    public void What_cannot_be_honored_is_refused_by_name(string? providers, string? registration, string message) =>
        Assert.Contains(message, Assert.Throws<InvalidOperationException>(() => Read(providers, registration)).Message);

    [Theory]
    [InlineData("passkey", null, new[] { "passkey" })]
    [InlineData("passkey,github", "open", new[] { "passkey", "github" })]
    [InlineData(" GitHub , PASSKEY ", "invite", new[] { "github", "passkey" })]
    public void Passkeys_are_offered_at_the_fixed_host_name(string providers, string? registration, string[] offered)
    {
        var settings = Read(providers, registration, publicOrigin: "https://registry.example.com");

        Assert.Equal(offered, settings.Providers);
        Assert.Equal(new PasskeySite("registry.example.com", "https://registry.example.com"), settings.Passkeys);
    }

    [Theory]
    [InlineData("passkey", "open", true)]
    [InlineData("passkey,github", "open", false)]
    [InlineData("passkey,github", "invite", true)]
    [InlineData("passkey,github", null, true)]
    public void A_passkey_account_always_needs_an_invite_and_a_GitHub_one_when_asked(string providers, string? registration, bool inviteOnly) =>
        Assert.Equal(inviteOnly, Read(providers, registration, publicOrigin: "https://registry.example.com").InviteOnly);

    [Theory]
    [InlineData("password", null, new[] { "password" })]
    [InlineData("password,github", "open", new[] { "password", "github" })]
    [InlineData(" GitHub , PASSWORD ", null, new[] { "github", "password" })]
    public void A_password_can_be_listed_at_any_address(string providers, string? registration, string[] offered)
    {
        foreach (var origin in new[] { null, "https://192.168.1.50:7443", "https://registry.example.com" })
        {
            var settings = Read(providers, registration, publicOrigin: origin);

            Assert.Equal(offered, settings.Providers);
            Assert.Null(settings.Passkeys);
        }
    }

    [Theory]
    [InlineData("password", "open", true)]
    [InlineData("password,github", "open", false)]
    [InlineData("password,github", null, true)]
    public void A_password_account_always_needs_an_invite_and_a_GitHub_one_when_asked(string providers, string? registration, bool inviteOnly) =>
        Assert.Equal(inviteOnly, Read(providers, registration).InviteOnly);

    [Fact]
    public void Passkeys_and_a_password_can_be_listed_together_at_a_host_name() =>
        Assert.Equal(["passkey", "password"], Read("passkey,password", publicOrigin: "https://registry.example.com").Providers);

    [Fact]
    public void A_password_alone_needs_no_GitHub_app() => Assert.Empty(Read("password", id: null, secret: null).MissingGitHubSettings);

    [Fact]
    public void Passkeys_alone_need_no_GitHub_app()
    {
        var settings = Read("passkey", id: null, secret: null, publicOrigin: "https://registry.example.com");

        Assert.Empty(settings.MissingGitHubSettings);
        Assert.Null(Read("github", "open").Passkeys);
    }

    [Fact]
    public void Listed_GitHub_needs_its_app() =>
        Assert.Contains("needs GitHub__ClientSecret", Assert.Throws<InvalidOperationException>(() => Read("github", "open", secret: null)).Message);

    [Fact]
    public void A_list_of_settings_is_refused_rather_than_read_as_unset()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["SignIn:Providers:0"] = "passkey" }).Build();

        Assert.Contains("SignIn__Providers", Assert.Throws<InvalidOperationException>(() => SignInSettings.From(configuration)).Message);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("https://192.168.1.50")]
    [InlineData("https://registry.example.com")]
    public void In_Development_without_the_setting_or_a_GitHub_app_it_stays_GitHub_and_open_so_the_dev_sign_in_needs_no_invite(string? publicOrigin)
    {
        var settings = SignInSettings.From(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["PublicOrigin"] = publicOrigin,
        }).Build(), development: true);

        Assert.Equal([SignInSettings.GitHub], settings.Providers);
        Assert.False(settings.InviteOnly);
        Assert.Null(settings.Passkeys);
    }

    [Fact]
    public void In_Development_a_listed_password_is_offered()
    {
        var settings = SignInSettings.From(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["SignIn:Providers"] = "password",
        }).Build(), development: true);

        Assert.Equal([SignInSettings.Password], settings.Providers);
        Assert.True(settings.InviteOnly);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData(" ", true)]
    [InlineData("true", true)]
    [InlineData("True", true)]
    [InlineData("false", false)]
    [InlineData(" FALSE ", false)]
    public void The_first_account_is_an_administrators_unless_the_setting_says_false(string? value, bool expected)
    {
        foreach (var providers in new[] { null, "passkey,github", "github" })
        {
            var configuration = Configuration(providers, publicOrigin: "https://registry.example.com");
            configuration[SignInSettings.FirstAccountSetting] = value;

            Assert.Equal(expected, SignInSettings.From(configuration).FirstAccountIsAdministrator);
        }
    }

    [Theory]
    [InlineData("yes")]
    [InlineData("0")]
    [InlineData("off")]
    public void A_first_account_setting_that_is_neither_true_nor_false_stops_startup_naming_it(string value)
    {
        var configuration = Configuration(null);
        configuration[SignInSettings.FirstAccountSetting] = value;

        var refused = Assert.Throws<InvalidOperationException>(() => SignInSettings.From(configuration));
        Assert.Contains("SignIn__FirstAccountIsAdministrator", refused.Message);
    }

    private static IConfigurationRoot Configuration(string? providers, string? publicOrigin = null) =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["SignIn:Providers"] = providers,
            ["GitHub:ClientId"] = "id",
            ["GitHub:ClientSecret"] = "secret",
            ["PublicOrigin"] = publicOrigin,
        }).Build();

    private static SignInSettings Read(
        string? providers, string? registration = null, string? id = "id", string? secret = "secret", string? publicOrigin = null, string? issuer = null) =>
        SignInSettings.From(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["SignIn:Providers"] = providers,
            ["GitHub:Registration"] = registration,
            ["GitHub:ClientId"] = id,
            ["GitHub:ClientSecret"] = secret,
            ["PublicOrigin"] = publicOrigin,
            ["OpenIddict:Issuer"] = issuer,
        }).Build());
}
