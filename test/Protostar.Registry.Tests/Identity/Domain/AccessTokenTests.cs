using Protostar.Registry.Api.Identity;

namespace Protostar.Registry.Tests.Identity.Domain;

public sealed class AccessTokenTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch;

    private static (AccessToken Token, AccessTokenSecret Secret) Create(string name = "ci", TimeSpan? lifetime = null, Guid? machineId = null) =>
        AccessToken.Create(Guid.NewGuid(), name, readOnly: false, lifetime ?? AccessToken.DefaultLifetime, machineId, Now, ProofTags.None);

    [Fact]
    public void A_value_has_the_prefix_and_43_random_letters_and_digits()
    {
        var (first, second) = (Create().Secret.Value, Create().Secret.Value);

        Assert.Matches("^protostar_pat_[A-Za-z0-9]{43}$", first);
        Assert.NotEqual(first, second);
    }

    [Fact]
    public void A_token_holds_the_hash_of_its_value_and_the_secret_does_not_print_it()
    {
        var (token, secret) = Create();

        Assert.Equal(AccessTokenSecret.HashOf(secret.Value), token.Hash);
        Assert.Equal("protostar_pat_...", $"{secret}");
    }

    [Fact]
    public void A_token_is_usable_until_the_moment_it_expires()
    {
        var token = Create(lifetime: TimeSpan.FromHours(1)).Token;

        Assert.True(token.IsUsable(Now.AddMinutes(59)));
        Assert.False(token.IsUsable(Now.AddHours(1)));
    }

    [Fact]
    public void A_revoked_token_is_not_usable_and_keeps_its_first_revocation()
    {
        var token = Create().Token;

        token.Revoke(Now.AddDays(1));
        token.Revoke(Now.AddDays(2));

        Assert.False(token.IsUsable(Now.AddDays(1)));
        Assert.Equal(Now.AddDays(1), token.RevokedAt);
    }

    [Fact]
    public void A_token_takes_over_the_machine_it_is_given_and_otherwise_gets_its_own()
    {
        var machine = Guid.NewGuid();

        Assert.Equal(machine, Create(machineId: machine).Token.MachineId);
        Assert.NotEqual(Guid.Empty, Create().Token.MachineId);
    }

    [Theory]
    [InlineData("")]
    [InlineData("-ci")]
    [InlineData("a b")]
    [InlineData("a/b")]
    [InlineData("../up")]
    [InlineData("café")]
    [InlineData("line\n")]
    [InlineData("01234567890123456789012345678901234567890123456789012345678901234")]
    public void A_name_that_is_not_plain_is_refused(string name)
    {
        Assert.NotNull(AccessToken.NameProblem(name));
        Assert.Throws<ArgumentException>(() => Create(name));
    }

    [Fact]
    public void A_lifetime_outside_one_minute_to_365_days_is_refused()
    {
        Assert.Null(AccessToken.LifetimeProblem(TimeSpan.FromMinutes(1)));
        Assert.Null(AccessToken.LifetimeProblem(TimeSpan.FromDays(365)));
        Assert.Throws<ArgumentException>(() => Create(lifetime: TimeSpan.FromSeconds(59)));
        Assert.Throws<ArgumentException>(() => Create(lifetime: TimeSpan.FromDays(366)));
    }
}
