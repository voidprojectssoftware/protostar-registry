using Microsoft.EntityFrameworkCore;
using OpenIddict.Abstractions;
using Protostar.Registry.Api.Infrastructure;

namespace Protostar.Registry.Api.Identity;

/// <summary>Ends every sign-in an account has: its browsers', its clients' with their codes and tokens, and its access tokens.</summary>
/// <remarks>
/// What the operator's <c>create-recovery-link --sign-out-everywhere</c> does for a stolen device, and what closing an account does when somebody
/// leaves (ADR 0022). The services that call it start the span.
/// </remarks>
public sealed class AccountSignOut
{
    private readonly RegistryDbContext _db;
    private readonly IOpenIddictAuthorizationManager _authorizations;
    private readonly IOpenIddictTokenManager _tokens;

    public AccountSignOut(RegistryDbContext db, IOpenIddictAuthorizationManager authorizations, IOpenIddictTokenManager tokens)
    {
        _db = db;
        _authorizations = authorizations;
        _tokens = tokens;
    }

    /// <summary>Ends every sign-in of <paramref name="user"/>, and saves what the unit of work holds with it.</summary>
    /// <param name="user">The account, tracked by the unit of work.</param>
    /// <param name="now">From when a browser's sign-in no longer counts.</param>
    /// <param name="cancellationToken">Cancels the queries.</param>
    /// <returns>How many access tokens, client sign-ins and client tokens were ended.</returns>
    /// <remarks>
    /// Browsers and access tokens first, in one save with whatever the caller changed: a cookie or an access token from before now is refused from
    /// the moment it commits. Then the clients: their sign-ins, and every code, refresh token and access token issued under them.
    /// </remarks>
    public async Task<SignedOut> EndEverywhereAsync(User user, DateTimeOffset now, CancellationToken cancellationToken)
    {
        user.EndSessions(now);
        var accessTokens = await _db.AccessTokens.Where(t => t.OwnerId == user.Id && t.RevokedAt == null).ToListAsync(cancellationToken);
        foreach (var token in accessTokens)
            token.Revoke(now);
        await _db.SaveChangesAsync(cancellationToken);

        var subject = user.Id.ToString();
        var clientSignIns = await _authorizations.RevokeBySubjectAsync(subject, cancellationToken);
        var clientTokens = await _tokens.RevokeBySubjectAsync(subject, cancellationToken);
        return new SignedOut(accessTokens.Count, clientSignIns, clientTokens);
    }
}
