using System.Security.Cryptography;
using System.Text;
using Protostar.Registry.Api.Identity;

namespace Protostar.Registry.Tests.Identity.Domain;

/// <summary>
/// Contract tests for the password the registry makes (ADR 0017 section 2): a <see cref="GeneratedPassword"/>, the <see cref="Password"/> that holds
/// its hash, and what it changes in an account's ways in (<see cref="AccountWaysIn"/>).
/// </summary>
public sealed class PasswordTests
{
    private const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
    private static readonly DateTimeOffset Now = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);
    private static readonly ProofTags Tags = new(RandomNumberGenerator.GetBytes(32), null);

    // ── the password ──────────────────────────────────────────────────────────

    [Fact]
    public void A_password_is_128_random_bits_and_with_a_key_40_bits_of_tag_in_crockfords_base32()
    {
        var untagged = GeneratedPassword.Generate(ProofTags.None).Value;
        Assert.Matches("^[0-9A-HJKMNP-TV-Z]{26}$", untagged);
        // 128 bits fill 25 characters and three bits of the 26th, whose last two bits are always zero.
        Assert.Equal(16, Crockford(untagged).Length);
        Assert.Equal(0, Alphabet.IndexOf(untagged[^1]) & 0b11);
        Assert.Matches("^[0-9A-HJKMNP-TV-Z]{34}$", GeneratedPassword.Generate(Tags).Value);
    }

    [Fact]
    public void No_two_passwords_are_the_same() =>
        Assert.Equal(1000, Enumerable.Range(0, 1000).Select(_ => GeneratedPassword.Generate(ProofTags.None).Value).Distinct().Count());

    [Fact]
    public void A_password_is_shown_in_groups_of_four()
    {
        var password = GeneratedPassword.Generate(Tags);

        Assert.Matches("^([0-9A-Z]{4}-){8}[0-9A-Z]{2}$", password.Grouped);
        Assert.Equal(password.Value, password.Grouped.Replace("-", ""));
    }

    [Fact]
    public void A_password_is_read_back_with_or_without_dashes_and_in_small_letters()
    {
        var password = GeneratedPassword.Generate(Tags);

        foreach (var typed in new[] { password.Value, password.Grouped, password.Value.ToLowerInvariant(), $" {password.Grouped.Replace("-", " ")} " })
            Assert.Equal(password.Hash, GeneratedPassword.Read(typed, Tags)!.Hash);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("hunter2")]
    [InlineData("AAAA-AAAA-AAAA-AAAA-AAAA-AAAA-A")]
    [InlineData("AAAA-AAAA-AAAA-AAAA-AAAA-AAAA-AAU")]
    public void Text_that_is_not_a_password_is_refused(string? typed) => Assert.Null(GeneratedPassword.Read(typed, ProofTags.None));

    [Fact]
    public void With_a_key_a_password_without_this_keys_tag_is_refused_without_a_lookup()
    {
        var untagged = GeneratedPassword.Generate(ProofTags.None);
        var otherKey = GeneratedPassword.Generate(new ProofTags(RandomNumberGenerator.GetBytes(32), null));
        var altered = GeneratedPassword.Generate(Tags).Value;
        altered = altered[..^1] + (altered[^1] == '0' ? '1' : '0');
        var madeUp = RandomNumberGenerator.GetString(Alphabet, GeneratedPassword.RandomLength + 8);

        Assert.Null(GeneratedPassword.Read(untagged.Value, Tags));
        Assert.Null(GeneratedPassword.Read(otherKey.Value, Tags));
        Assert.Null(GeneratedPassword.Read(altered, Tags));
        Assert.Null(GeneratedPassword.Read(madeUp, Tags));
    }

    [Fact]
    public void A_tag_for_a_recovery_code_proves_nothing_for_a_password()
    {
        var random = Encoding.ASCII.GetBytes(RandomNumberGenerator.GetString(Alphabet, GeneratedPassword.RandomLength));

        Assert.False(Tags.Proves(ProofKind.Password, random, Tags.Make(ProofKind.Recovery, random)));
        Assert.True(Tags.Proves(ProofKind.Password, random, Tags.Make(ProofKind.Password, random)));
    }

    [Fact]
    public void A_recovery_code_or_an_invite_is_not_a_password()
    {
        Assert.Null(GeneratedPassword.Read(RecoverySecret.Generate(Tags).Value, Tags));
        Assert.Null(GeneratedPassword.Read(InviteCode.Generate(Tags).Value, Tags));
    }

    [Fact]
    public void A_password_made_with_a_key_still_works_once_the_key_is_removed()
    {
        var password = GeneratedPassword.Generate(Tags);

        Assert.Equal(password.Hash, GeneratedPassword.Read(password.Value, ProofTags.None)!.Hash);
    }

    [Fact]
    public void What_is_kept_is_the_sha256_of_the_password_and_nothing_else_of_it()
    {
        var password = GeneratedPassword.Generate(Tags);

        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(password.Value))), password.Hash.Value.ToLowerInvariant());
        Assert.DoesNotContain(password.Value, $"{password}");
    }

    // ── what holds its hash ───────────────────────────────────────────────────

    [Fact]
    public void A_new_password_replaces_the_old_one_and_changes_the_accounts_ways_in()
    {
        var account = Account();
        var (stored, first) = Password.For(account, Now, Tags);
        var waysIn = new AccountWaysIn(account, [], gitHubSignsIn: false, stored);

        var second = waysIn.ReplacePassword(Now.AddDays(1), Tags, out var added);

        Assert.Null(added);
        Assert.Equal(second.Hash, stored.Hash);
        Assert.NotEqual(first.Hash, stored.Hash);
        Assert.Equal(Now.AddDays(1), stored.CreatedAt);
        Assert.NotNull(account.WaysInVersion);
    }

    [Fact]
    public void An_account_without_a_password_is_given_one_to_store()
    {
        var account = Account();
        var waysIn = new AccountWaysIn(account, []);

        var password = waysIn.ReplacePassword(Now, Tags, out var added);

        Assert.Equal(password.Hash, added!.Hash);
        Assert.Equal(account.Id, added.UserId);
        Assert.True(waysIn.HasPassword);
    }

    [Fact]
    public void With_a_password_the_last_passkey_may_go()
    {
        var account = Account();
        var only = Passkey.Of(account, new VerifiedPasskey(RandomNumberGenerator.GetBytes(16), RandomNumberGenerator.GetBytes(77), 0, [], true, true), Now, Now);
        var waysIn = new AccountWaysIn(account, [only], gitHubSignsIn: false, Password.For(account, Now, Tags).Password);

        Assert.False(waysIn.IsLastWayIn(only));
        Assert.Null(waysIn.Remove(only.Id, out var removed));
        Assert.Same(only, removed);
    }

    [Fact]
    public void Another_accounts_password_is_not_one_of_its_ways_in() =>
        Assert.Throws<ArgumentException>(() => new AccountWaysIn(Account(), [], password: Password.For(Account(), Now, Tags).Password));

    private static User Account() => User.Named(Guid.NewGuid(), AccountName.Read("carol")!, Now);

    private static byte[] Crockford(string text)
    {
        var bytes = new List<byte>();
        var (pending, bits) = (0, 0);
        foreach (var character in text)
        {
            (pending, bits) = ((pending << 5) | Alphabet.IndexOf(character), bits + 5);
            if (bits < 8)
                continue;
            bits -= 8;
            bytes.Add((byte)(pending >> bits));
            pending &= (1 << bits) - 1;
        }

        return [.. bytes];
    }
}
