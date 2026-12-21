using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Protostar.Registry.Api.Identity;
using Protostar.Registry.Api.Infrastructure;
using Protostar.Registry.Api.Search;

namespace Protostar.Registry.Tests.Identity;

/// <summary>Contract tests for <see cref="SignInKey"/>, <see cref="ProofTags"/> and <see cref="SignInKeyRing"/>.</summary>
public sealed class SignInKeyTests
{
    private static readonly string Key = Base64(1);
    private static readonly string Other = Base64(2);
    private static readonly byte[] Value = Encoding.UTF8.GetBytes("a value");

    [Fact]
    public void Unset_there_is_no_key_and_everything_counts_as_proven()
    {
        Assert.Null(SignInKey.From(Configuration()));
        Assert.False(ProofTags.None.Required);
        Assert.True(ProofTags.None.Proves(ProofKind.AccessToken, Value, []));
        Assert.Throws<InvalidOperationException>(() => ProofTags.None.Make(ProofKind.AccessToken, Value));
    }

    [Fact]
    public void A_line_break_at_the_end_does_not_matter()
    {
        var tag = From(Key).Tags.Make(ProofKind.AccessToken, Value);

        Assert.Equal(tag, From(Key + "\n").Tags.Make(ProofKind.AccessToken, Value));
    }

    public static TheoryData<string, string?, string?> Unusable => new()
    {
        { "SignIn__Key", "", null },
        { "SignIn__Key", " ", null },
        { "SignIn__Key", "not base64, canary", null },
        { "SignIn__Key", Convert.ToBase64String(new byte[31]), null },
        { "SignIn__Key", Convert.ToBase64String(new byte[33]), null },
        { "SignIn__Key", Convert.ToHexStringLower(new byte[32]), null },
        { "SignIn__PreviousKey", Base64(1), "" },
        { "SignIn__PreviousKey", Base64(1), "canary" },
        { "SignIn__PreviousKey", Base64(1), Base64(1) },
        { "SignIn__PreviousKey", null, Base64(1) },
    };

    [Theory]
    [MemberData(nameof(Unusable))]
    public void A_setting_that_cannot_work_is_refused_by_name_and_without_its_value(string named, string? key, string? previous)
    {
        var error = Assert.Throws<InvalidOperationException>(() => SignInKey.From(Configuration(key, previous)));

        Assert.Contains(named, error.Message);
        foreach (var value in new[] { key, previous }.Where(v => !string.IsNullOrWhiteSpace(v)))
            Assert.DoesNotContain(value!, error.ToString());
    }

    [Fact]
    public void A_group_of_settings_under_the_name_is_refused_instead_of_leaving_the_key_off() =>
        Assert.Throws<InvalidOperationException>(() => SignInKey.From(
            new ConfigurationBuilder().AddInMemoryCollection([new("SignIn:Key:Current", Key)]).Build()));

    [Fact]
    public void A_tag_proves_only_its_own_value_whole_and_with_its_own_key()
    {
        var tags = From(Key).Tags;
        var tag = tags.Make(ProofKind.AccessToken, Value);

        Assert.True(tags.Proves(ProofKind.AccessToken, Value, tag));
        Assert.True(From(Key).Tags.Proves(ProofKind.AccessToken, Value, tag));
        Assert.False(tags.Proves(ProofKind.AccessToken, Encoding.UTF8.GetBytes("a value!"), tag));
        Assert.False(tags.Proves(ProofKind.AccessToken, Value, tag[..^1]));
        Assert.False(tags.Proves(ProofKind.AccessToken, Value, []));
        Assert.False(From(Other).Tags.Proves(ProofKind.AccessToken, Value, tag));
    }

    [Fact]
    public void The_previous_keys_tags_are_accepted_and_none_are_made_with_it()
    {
        var old = From(Key).Tags.Make(ProofKind.AccessToken, Value);
        var rotated = From(Other, previous: Key).Tags;

        Assert.True(rotated.Proves(ProofKind.AccessToken, Value, old));
        Assert.Equal(From(Other).Tags.Make(ProofKind.AccessToken, Value), rotated.Make(ProofKind.AccessToken, Value));
    }

    [Fact]
    public void A_tagged_access_token_is_letters_and_digits_and_any_change_to_it_is_noticed()
    {
        var tags = From(Key).Tags;
        var token = AccessTokenSecret.Generate(tags).Value;

        // What every released CLI sends, and what it and SecretRedactor redact.
        Assert.Matches("^protostar_pat_[A-Za-z0-9]{75}$", token);
        Assert.DoesNotContain(token[^8..], SecretRedactor.Redact($"token={token} and more"));
        Assert.True(AccessTokenSecret.IsProven(token, tags));
        Assert.True(AccessTokenSecret.IsProven(token, ProofTags.None));
        for (var i = AccessTokenSecret.Prefix.Length; i < token.Length; i++)
            Assert.False(AccessTokenSecret.IsProven(token[..i] + (token[i] == '0' ? '1' : '0') + token[(i + 1)..], tags), $"A change at {i} was not noticed.");
        foreach (var other in new[] { token + "0", token[..^1], AccessTokenSecret.Prefix, token[..^1] + "é", AccessTokenSecret.Generate(ProofTags.None).Value })
            Assert.False(AccessTokenSecret.IsProven(other, tags));
    }

    [Fact]
    public void What_one_instance_seals_every_other_with_the_key_opens_and_none_with_another_key()
    {
        var sealedText = Protector(From(Key)).Protect("alice");

        Assert.Equal("alice", Protector(From(Key)).Unprotect(sealedText));
        Assert.Throws<CryptographicException>(() => Protector(From(Other)).Unprotect(sealedText));
        // Unlike a tag: whoever has a leaked key could seal a cookie for anyone.
        Assert.Throws<CryptographicException>(() => Protector(From(Other, previous: Key)).Unprotect(sealedText));
    }

    // A change to how keys are derived would sign everybody out and refuse every token, and later every passkey, on an upgrade.
    [Fact]
    public void What_an_earlier_release_made_with_a_key_is_still_accepted()
    {
        Assert.Equal("ddcce32ea6b3532eaf1820b4261ca125", Convert.ToHexStringLower(From(Key).Tags.Make(ProofKind.AccessToken, Value)));
        Assert.Equal("alice", Protector(From(Key)).Unprotect(
            "CfDJ8Otgl8dhwSWZ3BvvgMGusqlwgB1ZOXpkjQK8dDS0aJx4_QEz8FAj0w9LjGDX53XAMBkJ0ESae61v1IZyEJ_sh0o8c_M8pzy-W16hpd8d6N-TXGa9E4VyUaqpsMBREgbinw"));
    }

    [Fact]
    public void The_key_ring_makes_no_keys()
    {
        var keys = Services(From(Key)).GetRequiredService<IKeyManager>();

        Assert.Throws<InvalidOperationException>(() => keys.CreateNewKey(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(90)));
        Assert.True(Assert.Single(keys.GetAllKeys()).ExpirationDate > DateTimeOffset.UtcNow.AddYears(1000));
    }

    private static IDataProtector Protector(SignInKey key) => Services(key).GetRequiredService<IDataProtectionProvider>().CreateProtector("test");

    private static ServiceProvider Services(SignInKey key) =>
        new ServiceCollection().AddLogging().AddRegistryDataProtection(tokenCertificates: null, key).BuildServiceProvider();

    private static SignInKey From(string key, string? previous = null) => SignInKey.From(Configuration(key, previous))!;

    private static string Base64(byte fill) => Convert.ToBase64String(Enumerable.Repeat(fill, 32).ToArray());

    private static IConfiguration Configuration(string? key = null, string? previous = null)
    {
        var settings = new Dictionary<string, string?>();
        if (key is not null)
            settings[SignInKey.Setting] = key;
        if (previous is not null)
            settings[SignInKey.PreviousSetting] = previous;
        return new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
    }
}
