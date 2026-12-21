using System.Security.Cryptography;
using Protostar.Registry.Api.Identity;

namespace Protostar.Registry.Tests.Identity.Domain;

/// <summary>Contract tests for <see cref="Invite"/> and <see cref="InviteCode"/>: one use, an end, and a code that survives being typed.</summary>
public sealed class InviteTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);
    private static readonly ProofTags Tags = new(RandomNumberGenerator.GetBytes(32), null);

    private static User Someone(string id = "1") => User.FromGitHub(new GitHubProfile(id, "octocat", null, null), Now);

    [Fact]
    public void An_invite_from_the_page_lasts_7_days_and_one_from_the_command_24_hours()
    {
        var administrator = Guid.NewGuid();
        var page = Invite.ByAdministrator(administrator, forAdministrator: false, Now, ProofTags.None).Invite;
        var command = Invite.ByOperator(forAdministrator: true, Now, ProofTags.None).Invite;

        Assert.Equal((administrator, false, Now.AddDays(7)), (page.CreatedById, page.ForAdministrator, page.ExpiresAt));
        Assert.Equal((null, true, Now.AddHours(24)), (command.CreatedById, command.ForAdministrator, command.ExpiresAt));
        Assert.Null(command.RefusalAt(Now.AddHours(24).AddTicks(-1)));
        Assert.Equal(JoinRefusal.InviteExpired, command.RefusalAt(Now.AddHours(24)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void It_makes_one_account_an_administrators_only_when_it_says_so(bool forAdministrator)
    {
        var (invite, _) = Invite.ByOperator(forAdministrator, Now, ProofTags.None);
        var first = Someone();

        invite.Use(first, Now);

        Assert.Equal((first.Id, Now, forAdministrator), (invite.UsedById, invite.UsedAt, first.IsAdministrator));
        Assert.Equal(JoinRefusal.InviteUsed, invite.RefusalAt(Now));
        var second = Someone("2");
        Assert.Throws<InvalidOperationException>(() => invite.Use(second, Now));
        Assert.Equal((first.Id, false), (invite.UsedById, second.IsAdministrator));
    }

    [Fact]
    public void A_revoked_one_cannot_be_used_and_a_used_one_cannot_be_revoked()
    {
        var (revoked, _) = Invite.ByOperator(false, Now, ProofTags.None);
        Assert.True(revoked.Revoke(Now));
        Assert.False(revoked.Revoke(Now.AddHours(1)));
        Assert.Equal((JoinRefusal.InviteRevoked, Now), (revoked.RefusalAt(Now), revoked.RevokedAt));
        Assert.Throws<InvalidOperationException>(() => revoked.Use(Someone(), Now));

        var (used, _) = Invite.ByOperator(false, Now, ProofTags.None);
        used.Use(Someone(), Now);
        Assert.False(used.Revoke(Now));
        Assert.Null(used.RevokedAt);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_code_is_read_however_it_was_typed(bool tagged)
    {
        var tags = tagged ? Tags : ProofTags.None;
        var code = InviteCode.Generate(tags);
        var dashed = string.Join('-', code.Value.Chunk(5).Select(part => new string(part)));

        Assert.Matches("^[0-9A-HJKMNP-TV-Z]+$", code.Value);
        Assert.All(
            [code.Value, code.Value.ToLowerInvariant(), dashed, $"  {dashed}\n", $"https://registry.example.com/join#{code.Value}",
                code.Value.Replace('0', 'o').Replace('1', 'l')],
            typed => Assert.Equal(code.Hash, InviteCode.Read(typed, tags)?.Hash));
        Assert.DoesNotContain(code.Value, code.ToString());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("#")]
    [InlineData("hello")]
    [InlineData("0123456789ABCDEFGHJKMNPQR")]
    [InlineData("0123456789ABCDEFGHJKMNPQRSTU")]
    [InlineData("0123456789ABCDEFGHJKMNPQR!")]
    public void What_is_no_code_is_not_read(string? typed) => Assert.Null(InviteCode.Read(typed, ProofTags.None));

    [Fact]
    public void With_a_key_only_a_code_made_with_it_is_worth_looking_up()
    {
        var code = InviteCode.Generate(Tags).Value;
        var otherKey = new ProofTags(RandomNumberGenerator.GetBytes(32), null);

        Assert.Null(InviteCode.Read(InviteCode.Generate(ProofTags.None).Value, Tags));
        Assert.Null(InviteCode.Read(new string('A', code.Length), Tags));
        Assert.Null(InviteCode.Read(code[..^1] + (code[^1] == 'A' ? 'B' : 'A'), Tags));
        Assert.Null(InviteCode.Read((code[0] == 'A' ? 'B' : 'A') + code[1..], Tags));
        Assert.Null(InviteCode.Read(code, otherKey));
        Assert.NotNull(InviteCode.Read(code, ProofTags.None));
    }

    [Fact]
    public void No_two_codes_are_alike() =>
        Assert.Equal(1000, Enumerable.Range(0, 1000).Select(_ => InviteCode.Generate(ProofTags.None).Value).Distinct().Count());
}
