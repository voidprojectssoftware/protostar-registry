using System.Security.Cryptography;
using Protostar.Registry.Api.Identity;

namespace Protostar.Registry.Tests.Identity.Domain;

/// <summary>
/// Contract tests for getting back in (ADR 0017 section 4): a <see cref="RecoverySecret"/> and the <see cref="RecoveryCode"/> that holds its hash,
/// the rules for changing an account's ways in (<see cref="AccountWaysIn"/>), a <see cref="PasskeyName"/>, a <see cref="RecentSignIn"/>, and the
/// time before which an account's browser sign-ins no longer count (<see cref="User.CountsSignInAt"/>).
/// </summary>
public sealed class RecoveryTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);
    private static readonly ProofTags Tags = new(RandomNumberGenerator.GetBytes(32), null);

    // ── the code ──────────────────────────────────────────────────────────────

    [Fact]
    public void A_code_is_100_random_bits_and_with_a_key_40_bits_of_tag_in_crockfords_base32()
    {
        Assert.Matches("^[0-9A-HJKMNP-TV-Z]{20}$", RecoverySecret.Generate(ProofTags.None).Value);
        Assert.Matches("^[0-9A-HJKMNP-TV-Z]{28}$", RecoverySecret.Generate(Tags).Value);
        Assert.NotEqual(RecoverySecret.Generate(Tags).Value, RecoverySecret.Generate(Tags).Value);
    }

    [Fact]
    public void A_code_is_shown_in_groups_of_four()
    {
        var code = RecoverySecret.Generate(Tags);

        Assert.Matches("^([0-9A-Z]{4}-){6}[0-9A-Z]{4}$", code.Grouped);
        Assert.Equal(code.Value, code.Grouped.Replace("-", ""));
    }

    [Fact]
    public void A_code_is_read_back_with_or_without_dashes_in_any_case_and_inside_a_link()
    {
        var code = RecoverySecret.Generate(Tags);

        foreach (var typed in new[]
        {
            code.Value, code.Grouped, code.Grouped.ToLowerInvariant(), $"  {code.Grouped.Replace("-", " ")}  ",
            $"https://registry.example.com/recover#{code.Value}",
        })
        {
            Assert.Equal(code.Value, RecoverySecret.Read(typed, Tags)!.Value);
        }
    }

    [Fact]
    public void Letters_that_look_like_digits_are_read_as_the_digits()
    {
        var code = RecoverySecret.Generate(ProofTags.None);
        var typed = code.Value.Replace('0', 'O').Replace('1', 'l');

        Assert.Equal(code.Value, RecoverySecret.Read(typed, ProofTags.None)!.Value);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not a code")]
    [InlineData("AAAA-AAAA-AAAA-AAAA-AAA")]
    [InlineData("AAAA-AAAA-AAAA-AAAA-AAAAU")]
    public void Text_that_is_not_a_code_is_refused(string? typed) => Assert.Null(RecoverySecret.Read(typed, ProofTags.None));

    [Fact]
    public void With_a_key_a_code_without_this_keys_tag_is_refused_without_a_lookup()
    {
        var untagged = RecoverySecret.Generate(ProofTags.None);
        var otherKey = RecoverySecret.Generate(new ProofTags(RandomNumberGenerator.GetBytes(32), null));
        var altered = RecoverySecret.Generate(Tags).Value;
        altered = altered[..^1] + (altered[^1] == '0' ? '1' : '0');

        Assert.Null(RecoverySecret.Read(untagged.Value, Tags));
        Assert.Null(RecoverySecret.Read(otherKey.Value, Tags));
        Assert.Null(RecoverySecret.Read(altered, Tags));
    }

    [Fact]
    public void A_tag_for_an_invite_proves_nothing_for_a_recovery_code()
    {
        var random = RandomNumberGenerator.GetString("0123456789ABCDEFGHJKMNPQRSTVWXYZ", RecoverySecret.RandomLength);
        var inviteTag = Tags.Make(ProofKind.Invite, System.Text.Encoding.ASCII.GetBytes(random))[..ProofKind.Recovery.TagLength];

        Assert.False(Tags.Proves(ProofKind.Recovery, System.Text.Encoding.ASCII.GetBytes(random), inviteTag));
    }

    [Fact]
    public void A_code_made_with_a_key_still_works_once_the_key_is_removed()
    {
        var code = RecoverySecret.Generate(Tags);

        Assert.Equal(code.Hash, RecoverySecret.Read(code.Value, ProofTags.None)!.Hash);
    }

    [Fact]
    public void A_code_says_nothing_of_itself_when_written_out()
    {
        var code = RecoverySecret.Generate(Tags);

        Assert.DoesNotContain(code.Value, $"{code}");
        Assert.DoesNotContain(code.Value, code.Hash.Value);
    }

    // ── what holds its hash ───────────────────────────────────────────────────

    [Fact]
    public void A_set_is_eight_codes_of_one_account_that_do_not_expire()
    {
        var account = Account();
        var set = RecoveryCode.NewSet(account, Now, Tags);

        Assert.Equal(8, set.Count);
        Assert.All(set, made =>
        {
            Assert.Equal(account.Id, made.Code.UserId);
            Assert.Equal(RecoveryKind.Code, made.Code.Kind);
            Assert.Equal(made.Secret.Hash, made.Code.Hash);
            Assert.Null(made.Code.RefusalAt(Now.AddYears(5)));
        });
        Assert.Equal(8, set.Select(made => made.Code.Hash).Distinct().Count());
    }

    [Fact]
    public void A_code_signs_in_once()
    {
        var (code, _) = RecoveryCode.NewSet(Account(), Now, Tags)[0];

        code.Use(Now);

        Assert.Equal(RecoveryRefusal.Used, code.RefusalAt(Now));
        Assert.Throws<InvalidOperationException>(() => code.Use(Now));
    }

    [Fact]
    public void An_operators_link_works_for_24_hours()
    {
        var (link, _) = RecoveryCode.LinkForOperator(Account(), Now, Tags);

        Assert.Equal(RecoveryKind.Link, link.Kind);
        Assert.Null(link.RefusalAt(Now.AddHours(24).AddTicks(-1)));
        Assert.Equal(RecoveryRefusal.Expired, link.RefusalAt(Now.AddHours(24)));
        Assert.Throws<InvalidOperationException>(() => link.Use(Now.AddHours(25)));
    }

    // ── the ways in ───────────────────────────────────────────────────────────

    [Fact]
    public void The_last_passkey_of_an_account_without_github_cannot_be_removed()
    {
        var account = Account();
        var only = PasskeyOf(account);
        var waysIn = new AccountWaysIn(account, [only]);

        Assert.True(waysIn.IsLastWayIn(only));
        Assert.Equal(WaysInRefusal.LastWayIn, waysIn.Remove(only.Id, out var removed));
        Assert.Null(removed);
        Assert.Null(account.WaysInVersion);
    }

    [Fact]
    public void An_account_with_github_may_remove_its_last_passkey()
    {
        var account = User.FromGitHub(new GitHubProfile("42", "alice", null, null), Now);
        var only = PasskeyOf(account);

        Assert.Null(new AccountWaysIn(account, [only]).Remove(only.Id, out var removed));
        Assert.Same(only, removed);
    }

    [Fact]
    public void A_github_account_is_no_way_in_on_a_registry_that_does_not_offer_github()
    {
        var account = User.FromGitHub(new GitHubProfile("42", "alice", null, null), Now);
        var only = PasskeyOf(account);
        var waysIn = new AccountWaysIn(account, [only], gitHubSignsIn: false);

        Assert.True(waysIn.IsLastWayIn(only));
        Assert.Equal(WaysInRefusal.LastWayIn, waysIn.Remove(only.Id, out _));
    }

    [Fact]
    public void Removing_one_of_two_changes_the_accounts_ways_in()
    {
        var account = Account();
        var (first, second) = (PasskeyOf(account), PasskeyOf(account));
        var waysIn = new AccountWaysIn(account, [first, second]);

        Assert.Null(waysIn.Remove(first.Id, out _));

        Assert.NotNull(account.WaysInVersion);
        Assert.Equal([second], waysIn.Passkeys);
        Assert.Equal(WaysInRefusal.LastWayIn, waysIn.Remove(second.Id, out _));
        Assert.Equal(WaysInRefusal.NotFound, waysIn.Remove(Guid.NewGuid(), out _));
    }

    [Fact]
    public void Each_change_gives_the_account_another_version()
    {
        var account = Account();
        var waysIn = new AccountWaysIn(account, [PasskeyOf(account)]);

        Assert.Null(waysIn.Add(PasskeyOf(account)));
        var afterAdding = account.WaysInVersion;
        waysIn.ReplaceRecoveryCodes(Now, Tags);

        Assert.NotNull(afterAdding);
        Assert.NotEqual(afterAdding, account.WaysInVersion);
    }

    [Fact]
    public void An_account_has_at_most_20_passkeys()
    {
        var account = Account();
        var waysIn = new AccountWaysIn(account, Enumerable.Range(0, 19).Select(_ => PasskeyOf(account)));

        Assert.True(waysIn.CanAdd);
        Assert.Null(waysIn.Add(PasskeyOf(account)));
        Assert.False(waysIn.CanAdd);
        var version = account.WaysInVersion;
        Assert.Equal(WaysInRefusal.TooManyPasskeys, waysIn.Add(PasskeyOf(account)));
        Assert.Equal(20, waysIn.Passkeys.Count);
        Assert.Equal(version, account.WaysInVersion);
    }

    [Fact]
    public void Removing_every_other_passkey_keeps_those_it_is_told_to_and_never_the_last_way_in()
    {
        var account = Account();
        var (old, lost, kept) = (PasskeyOf(account), PasskeyOf(account), PasskeyOf(account));

        Assert.Equal(WaysInRefusal.LastWayIn, new AccountWaysIn(account, [old, lost]).RemoveAllBut(_ => false, out var none));
        Assert.Empty(none);
        Assert.Equal(WaysInRefusal.NothingToRemove, new AccountWaysIn(account, [kept]).RemoveAllBut(_ => true, out _));

        var waysIn = new AccountWaysIn(account, [old, lost, kept]);
        Assert.Null(waysIn.RemoveAllBut(p => p == kept, out var removed));
        Assert.Equal([old, lost], removed.OrderBy(p => p == lost));
        Assert.Equal([kept], waysIn.Passkeys);
    }

    [Fact]
    public void Another_accounts_passkey_is_not_one_of_its_ways_in()
    {
        var account = Account();

        Assert.Throws<ArgumentException>(() => new AccountWaysIn(account, [PasskeyOf(Account())]));
        Assert.Throws<ArgumentException>(() => new AccountWaysIn(account, []).Add(PasskeyOf(Account())));
    }

    // ── a passkey's name ──────────────────────────────────────────────────────

    [Theory]
    [InlineData("Laptop", "Laptop")]
    [InlineData("  Pixel 7 (work) ", "Pixel 7 (work)")]
    [InlineData("Ключ — 1Password", "Ключ — 1Password")]
    public void A_name_is_any_text_without_the_spaces_around_it(string typed, string kept) => Assert.Equal(kept, PasskeyName.Read(typed)!.Value);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("a\nb")]
    [InlineData("a\u0000")]
    public void A_name_that_is_empty_or_has_control_characters_is_refused(string? typed) => Assert.Null(PasskeyName.Read(typed));

    [Fact]
    public void A_name_is_at_most_60_characters()
    {
        Assert.NotNull(PasskeyName.Read(new string('a', 60)));
        Assert.Null(PasskeyName.Read(new string('a', 61)));
    }

    // ── how old a sign-in is ──────────────────────────────────────────────────

    [Fact]
    public void A_sign_in_is_recent_for_ten_minutes()
    {
        Assert.True(RecentSignIn.IsRecent(Now, Now));
        Assert.True(RecentSignIn.IsRecent(Now, Now.AddMinutes(10).AddTicks(-1)));
        Assert.False(RecentSignIn.IsRecent(Now, Now.AddMinutes(10)));
        Assert.True(RecentSignIn.IsRecent(Now.AddSeconds(5), Now));
    }

    [Fact]
    public void A_cookie_that_does_not_say_when_it_signed_in_is_never_recent() => Assert.False(RecentSignIn.IsRecent(null, Now));

    // ── sessions the operator ended ───────────────────────────────────────────

    [Fact]
    public void Every_sign_in_counts_until_the_operator_ends_them()
    {
        var account = Account();

        Assert.True(account.CountsSignInAt(Now.AddYears(-1)));
        Assert.True(account.CountsSignInAt(null));
    }

    [Fact]
    public void Once_ended_only_a_sign_in_after_that_moment_counts()
    {
        var account = Account();
        account.EndSessions(Now);

        Assert.False(account.CountsSignInAt(Now.AddDays(-1)));
        Assert.False(account.CountsSignInAt(Now));
        Assert.False(account.CountsSignInAt(null));
        Assert.True(account.CountsSignInAt(Now.AddMilliseconds(1)));
    }

    private static User Account() => User.Named(Guid.NewGuid(), AccountName.Read("carol")!, Now);

    private static Passkey PasskeyOf(User account) => Passkey.Of(
        account, new VerifiedPasskey(RandomNumberGenerator.GetBytes(16), RandomNumberGenerator.GetBytes(77), 0, ["internal"], true, true), Now, Now);
}
