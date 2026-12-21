using System.Buffers.Text;
using System.Security.Cryptography;
using Protostar.Registry.Api.Identity;

namespace Protostar.Registry.Tests.Identity.Domain;

/// <summary>Contract tests for what a passkey account is made of: its chosen <see cref="AccountName"/>, its <see cref="PasskeyHandle"/>, and <see cref="Passkey.Use"/>.</summary>
public sealed class PasskeyTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);
    private static readonly ProofTags Tags = new(RandomNumberGenerator.GetBytes(32), null);

    [Theory]
    [InlineData("carol", "carol")]
    [InlineData(" Carol ", "Carol")]
    [InlineData("c", "c")]
    [InlineData("carol-ann.o_neil", "carol-ann.o_neil")]
    [InlineData("C4r0l", "C4r0l")]
    [InlineData("abcdefghijklmnopqrstuvwxyzabcdefghijklm", "abcdefghijklmnopqrstuvwxyzabcdefghijklm")]
    public void A_name_of_letters_and_digits_is_kept_as_typed_without_the_spaces_around_it(string typed, string kept) =>
        Assert.Equal(kept, AccountName.Read(typed)!.Value);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("abcdefghijklmnopqrstuvwxyzabcdefghijklmn")]
    [InlineData("-carol")]
    [InlineData("carol-")]
    [InlineData("car--ol")]
    [InlineData("car ol")]
    [InlineData("carol@example.com")]
    [InlineData("Ϲarol")]
    [InlineData("саrol")]
    [InlineData("carol\u200b")]
    [InlineData("carolé")]
    [InlineData("<carol>")]
    [InlineData("3f2504e0-4f89-11d3-9a0c-0305e82c3301")]
    [InlineData("3f2504e04f8911d39a0c0305e82c3301")]
    public void Any_other_name_is_refused(string? typed) => Assert.Null(AccountName.Read(typed));

    [Fact]
    public void Names_that_differ_only_in_case_have_one_key() =>
        Assert.Equal(AccountName.Read("Carol")!.Key, AccountName.Read("cAROL")!.Key);

    [Fact]
    public void A_handle_names_the_account_it_was_made_for()
    {
        var id = Guid.NewGuid();

        Assert.Equal(id, PasskeyHandle.Read(PasskeyHandle.Of(id, ProofTags.None), ProofTags.None));
        Assert.Equal(id, PasskeyHandle.Read(PasskeyHandle.Of(id, Tags), Tags));
    }

    [Fact]
    public void With_a_key_a_handle_the_key_did_not_tag_is_refused()
    {
        var id = Guid.NewGuid();
        var tagged = Base64Url.DecodeFromChars(PasskeyHandle.Of(id, Tags));
        tagged[^1] ^= 1;

        Assert.Null(PasskeyHandle.Read(PasskeyHandle.Of(id, ProofTags.None), Tags));
        Assert.Null(PasskeyHandle.Read(Base64Url.EncodeToString(tagged), Tags));
        Assert.Null(PasskeyHandle.Read(PasskeyHandle.Of(id, new ProofTags(RandomNumberGenerator.GetBytes(32), null)), Tags));
    }

    [Fact]
    public void A_handle_made_with_a_key_still_names_its_account_after_the_key_is_removed()
    {
        var id = Guid.NewGuid();

        Assert.Equal(id, PasskeyHandle.Read(PasskeyHandle.Of(id, Tags), ProofTags.None));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not base64url!")]
    [InlineData("�����")]
    [InlineData("AAAA")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    public void A_handle_that_is_not_one_is_refused(string? handle)
    {
        Assert.Null(PasskeyHandle.Read(handle, ProofTags.None));
        Assert.Null(PasskeyHandle.Read(handle, Tags));
    }

    [Fact]
    public void A_ceremony_uses_a_passkey_once()
    {
        var passkey = Made();

        Assert.True(passkey.Use(3, isBackedUp: true, Now.AddMinutes(1)));
        Assert.Equal((3, true, Now.AddMinutes(1)), (passkey.SignCount, passkey.IsBackedUp, passkey.LastUsedAt));
        Assert.False(passkey.Use(4, isBackedUp: false, Now.AddMinutes(1)));
        Assert.Equal((3, true, Now.AddMinutes(1)), (passkey.SignCount, passkey.IsBackedUp, passkey.LastUsedAt));
    }

    [Fact]
    public void A_ceremony_that_began_before_the_last_use_is_refused()
    {
        var passkey = Made();
        Assert.True(passkey.Use(1, false, Now.AddMinutes(2)));

        Assert.False(passkey.Use(2, false, Now.AddMinutes(1)));
    }

    [Fact]
    public void The_ceremony_that_made_a_passkey_cannot_sign_in_with_it() => Assert.False(Made().Use(1, false, Now));

    private static Passkey Made() => Passkey.Of(
        User.Named(Guid.NewGuid(), AccountName.Read("carol")!, Now), new VerifiedPasskey([1, 2, 3], [4, 5, 6], 0, ["internal"], true, false), Now, Now);
}
