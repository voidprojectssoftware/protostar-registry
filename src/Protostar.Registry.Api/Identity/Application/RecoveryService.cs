using Microsoft.EntityFrameworkCore;
using OpenIddict.Abstractions;
using Protostar.Registry.Api.Infrastructure;

namespace Protostar.Registry.Api.Identity;

/// <summary>Gets a person back into their account without email: with a recovery code, or with a link the operator makes (ADR 0017 section 4).</summary>
/// <remarks>
/// <para>
/// A code this registry cannot have made is refused without a query (<see cref="RecoverySecret.Read"/>). One it may have made is looked up by
/// its hash, and used up in the save that finds it unused, so of two sign-ins with one code only one is made.
/// </para>
/// <para>No span or log line has a code, a link or the name an operator typed: ids and counts only.</para>
/// </remarks>
public sealed class RecoveryService
{
    private readonly RegistryDbContext _db;
    private readonly AccountService _accounts;
    private readonly IOpenIddictAuthorizationManager _authorizations;
    private readonly IOpenIddictTokenManager _tokens;
    private readonly ProofTags _tags;
    private readonly TimeProvider _time;
    private readonly ILogger<RecoveryService> _logger;

    public RecoveryService(
        RegistryDbContext db, AccountService accounts, IOpenIddictAuthorizationManager authorizations, IOpenIddictTokenManager tokens, ProofTags tags,
        IServiceProvider services, ILogger<RecoveryService> logger)
    {
        _db = db;
        _accounts = accounts;
        _authorizations = authorizations;
        _tokens = tokens;
        _tags = tags;
        _time = services.GetService<TimeProvider>() ?? TimeProvider.System;
        _logger = logger;
    }

    /// <summary>Signs in with a recovery code or an operator's link: the account it is for, which it used up, or why nobody is signed in.</summary>
    /// <param name="typed">What the person typed or pasted: a code with or without dashes, or the whole link.</param>
    /// <param name="cancellationToken">Cancels the queries.</param>
    public async Task<(User? Account, RecoveryRefusal? Refusal)> SignInAsync(string? typed, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<RecoveryService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.RecoveryCode);
        try
        {
            if (RecoverySecret.Read(typed, _tags) is not { } secret)
                return Refused(RecoveryRefusal.Unknown);

            var hash = secret.Hash;
            var found = await _db.RecoveryCodes
                .Where(c => c.Hash == hash)
                .Join(_db.Users, c => c.UserId, u => u.Id, (code, account) => new { Code = code, Account = account })
                .SingleOrDefaultAsync(cancellationToken);
            if (found is null)
                return Refused(RecoveryRefusal.Unknown);
            activity.ResourceId(found.Code.Id).Owner(found.Account.Id);

            var now = _time.GetUtcNow();
            if (found.Code.RefusalAt(now) is { } refusal)
                return Refused(refusal);
            found.Code.Use(now);
            try
            {
                await _db.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateConcurrencyException)
            {
                // Another sign-in used it first, or a new set or link replaced it just now.
                _db.ChangeTracker.Clear();
                return Refused(await _db.RecoveryCodes.AnyAsync(c => c.Hash == hash, cancellationToken) ? RecoveryRefusal.Used : RecoveryRefusal.Unknown);
            }

            _logger.SignedInWithRecovery(found.Account.Id, found.Code.Kind);
            activity.Outcome(ProtostarOutcome.Ok);
            return (found.Account, null);
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }

        (User?, RecoveryRefusal?) Refused(RecoveryRefusal refusal)
        {
            activity.Refused(refusal);
            _logger.RecoverySignInRefused(refusal);
            return (null, refusal);
        }
    }

    /// <summary>Makes a recovery link for the operator to pass on, replacing any earlier one; and with <paramref name="signOutEverywhere"/> ends every sign-in of the account.</summary>
    /// <param name="account">The account's id, or the name it is known by in any case. A name two accounts have changes nothing.</param>
    /// <param name="signOutEverywhere">
    /// Whether to end, too, every browser sign-in (<see cref="User.EndSessions"/>), every client's sign-in with its refresh and access tokens
    /// (OpenIddict's authorizations and tokens) and every access token of the account. For a stolen device.
    /// </param>
    /// <param name="cancellationToken">Cancels the queries.</param>
    public async Task<RecoveryLink> MakeLinkForOperatorAsync(string account, bool signOutEverywhere, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<RecoveryService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.RecoveryCode);
        try
        {
            var named = await _accounts.NamedAsync(account, cancellationToken);
            if (named is not [var user])
            {
                activity.Refused(named.Count == 0 ? "not-found" : "ambiguous");
                return new RecoveryLink(named, null, null, null);
            }

            activity.Owner(user.Id);
            var now = _time.GetUtcNow();
            // Only the newest link works: one made earlier, used or not, is deleted in the save that stores this one.
            _db.RecoveryCodes.RemoveRange(await _db.RecoveryCodes.Where(c => c.UserId == user.Id && c.Kind == RecoveryKind.Link).ToListAsync(cancellationToken));
            var (link, secret) = RecoveryCode.LinkForOperator(user, now, _tags);
            _db.RecoveryCodes.Add(link);

            SignedOut? signedOut = null;
            if (signOutEverywhere)
            {
                // Browsers first, in the save with the link: a cookie from before now names no account from the moment it commits.
                user.EndSessions(now);
                var accessTokens = await _db.AccessTokens.Where(t => t.OwnerId == user.Id && t.RevokedAt == null).ToListAsync(cancellationToken);
                foreach (var token in accessTokens)
                    token.Revoke(now);
                await _db.SaveChangesAsync(cancellationToken);

                // Then the clients: their sign-ins, and every code, refresh token and access token issued under them.
                var subject = user.Id.ToString();
                var clientSignIns = await _authorizations.RevokeBySubjectAsync(subject, cancellationToken);
                var clientTokens = await _tokens.RevokeBySubjectAsync(subject, cancellationToken);
                signedOut = new SignedOut(accessTokens.Count, clientSignIns, clientTokens);
            }
            else
            {
                await _db.SaveChangesAsync(cancellationToken);
            }

            _logger.RecoveryLinkMade(user.Id, signOutEverywhere);
            activity.ResourceId(link.Id).Outcome(ProtostarOutcome.Created);
            return new RecoveryLink(named, secret, link.ExpiresAt, signedOut);
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }
}

/// <summary>What <c>create-recovery-link</c> made.</summary>
/// <param name="Named">The accounts the command named. A link is made only when it named one.</param>
/// <param name="Secret">The link's code, to print once; <c>null</c> when none was made.</param>
/// <param name="ExpiresAt">When the link stops working.</param>
/// <param name="SignedOut">What <c>--sign-out-everywhere</c> ended, or <c>null</c> without it.</param>
public sealed record RecoveryLink(IReadOnlyList<User> Named, RecoverySecret? Secret, DateTimeOffset? ExpiresAt, SignedOut? SignedOut);

/// <summary>What ending every sign-in of an account ended, besides its browsers'.</summary>
/// <param name="AccessTokens">The access tokens revoked.</param>
/// <param name="ClientSignIns">The clients' sign-ins (OpenIddict authorizations) revoked.</param>
/// <param name="ClientTokens">The codes, refresh tokens and access tokens issued to clients that were revoked.</param>
public sealed record SignedOut(int AccessTokens, long ClientSignIns, long ClientTokens);
