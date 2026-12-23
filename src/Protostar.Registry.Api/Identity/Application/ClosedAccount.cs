using Microsoft.EntityFrameworkCore;
using Protostar.Registry.Api.Infrastructure;

namespace Protostar.Registry.Api.Identity;

/// <summary>What the registry says to someone whose account is closed, and the check every credential goes through on each request (ADR 0022).</summary>
/// <remarks>
/// A token that has not run out is a signed JWT, good until it expires unless something is looked up. So each handler that turns a token into an
/// account asks <see cref="IsOpenAsync"/> on every request, after the token has proved itself (with <c>SignIn__Key</c>, that is what lets the request
/// open a database connection, ADR 0017 section 8): closing an account stops what it holds from the next request, not when it runs out.
/// </remarks>
public static class ClosedAccount
{
    /// <summary>The heading of a page that refuses a closed account's sign-in.</summary>
    public const string Title = "This account is closed";

    /// <summary>Why a way in signed nobody in, on any page that refuses a closed account's sign-in.</summary>
    public const string Explanation =
        "An administrator of this registry closed this account, so nothing signs in to it. Everything it holds is kept. " +
        "Ask an administrator if it should be opened again.";

    /// <summary>What a refused token is told, in <c>WWW-Authenticate</c>'s <c>error_description</c>; no quotes.</summary>
    public const string TokenRefusal = "The account this token signs in to is closed.";

    /// <summary>Whether the account <paramref name="subject"/> names exists and is open; <c>false</c> for a subject that is not an account's id.</summary>
    public static async Task<bool> IsOpenAsync(RegistryDbContext db, string? subject, CancellationToken cancellationToken) =>
        Guid.TryParse(subject, out var id) && await db.Users.AnyAsync(u => u.Id == id && u.ClosedAt == null, cancellationToken);
}
