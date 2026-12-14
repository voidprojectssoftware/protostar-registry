using System.Security.Claims;
using Protostar.Registry.Api.Identity;

namespace Protostar.Registry.Tests.Identity;

/// <summary>Contract tests for <see cref="DevelopmentSignInHandler"/>'s users: the fixed <c>dev</c>, or a named dev user (registry#215).</summary>
/// <remarks>The registry keys a user by the external id, so two different ids are two different users.</remarks>
public sealed class DevelopmentSignInHandlerTests
{
    private static (string? Id, string? Login, string? Name) Read(IReadOnlyList<Claim> claims) => (
        claims.FirstOrDefault(c => c.Type == ClaimTypes.NameIdentifier)?.Value,
        claims.FirstOrDefault(c => c.Type == ClaimTypes.Name)?.Value,
        claims.FirstOrDefault(c => c.Type == "urn:github:name")?.Value);

    [Fact]
    public void With_no_user_it_signs_in_the_fixed_dev_user_as_before()
    {
        Assert.Equal(("dev-local", "dev", "Local dev user"), Read(DevelopmentSignInHandler.ClaimsFor(null)));
    }

    [Fact]
    public void A_named_user_signs_in_as_their_own_user()
    {
        Assert.Equal(("dev-priya", "priya", "priya (dev)"), Read(DevelopmentSignInHandler.ClaimsFor("priya")));
    }

    [Fact]
    public void A_named_user_and_no_user_are_different_users()
    {
        Assert.NotEqual(Read(DevelopmentSignInHandler.ClaimsFor(null)).Id, Read(DevelopmentSignInHandler.ClaimsFor("priya")).Id);
    }

    [Theory]
    [InlineData("priya")]
    [InlineData("tester-3")]
    [InlineData("0")]
    [InlineData("abcdefghijklmnopqrstuvwxyz012345")]
    public void Lower_case_letters_digits_and_hyphens_up_to_32_name_a_dev_user(string user)
    {
        Assert.Null(DevelopmentSignInHandler.UserProblem(user));
    }

    [Theory]
    [InlineData("")]
    [InlineData("Priya")]
    [InlineData("priya sharma")]
    [InlineData("priya_s")]
    [InlineData("../admin")]
    [InlineData("abcdefghijklmnopqrstuvwxyz0123456")]
    [InlineData("local")]
    public void Anything_else_is_refused(string user)
    {
        Assert.NotNull(DevelopmentSignInHandler.UserProblem(user));
    }
}
