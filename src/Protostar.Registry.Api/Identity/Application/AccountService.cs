using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Protostar.Registry.Api.Infrastructure;

namespace Protostar.Registry.Api.Identity;

/// <summary>Finds the registry account a sign-in is for, and makes one for a GitHub account that has none and may join, or for someone with an invite and a passkey or a password.</summary>
/// <remarks>
/// The one place an account is made (ADR 0017 section 3). When joining needs an invite, someone without an account and without an invite that
/// works gets a <see cref="JoinRefusal"/> and nothing is saved, whichever way their sign-in got here. Joining with a passkey or a password always needs one.
/// </remarks>
public sealed class AccountService
{
    private readonly RegistryDbContext _db;
    private readonly SignInSettings _settings;
    private readonly ProofTags _tags;

    public AccountService(RegistryDbContext db, SignInSettings settings, ProofTags tags) => (_db, _settings, _tags) = (db, settings, tags);

    /// <summary>The account of a completed GitHub sign-in, with the names GitHub has now; a new one when the GitHub account has none and may join.</summary>
    /// <param name="profile">Who signed in at GitHub.</param>
    /// <param name="inviteCode">
    /// The invite they brought, or <c>null</c>. It is used up only when it makes the account; someone who has one keeps the invite. One that does
    /// not work makes no account even where joining needs none, because whoever brought it expects what it gives.
    /// </param>
    /// <param name="cancellationToken">Cancels the queries.</param>
    public async Task<AccountResult> SignInWithGitHubAsync(GitHubProfile profile, string? inviteCode, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<AccountService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Account);
        try
        {
            var (result, created) = await FindOrCreateAsync(profile, inviteCode, cancellationToken);
            Record(activity, result, created);
            return result;
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    /// <summary>Makes an account named <paramref name="name"/> with its first passkey, with an invite; or says why none was made, and then stores nothing.</summary>
    /// <param name="accountId">The id the passkey holds as its user handle, which the account gets.</param>
    /// <param name="name">The name its owner chose.</param>
    /// <param name="inviteCode">The invite. It is used up in the same save that stores the account and the passkey, or none of the three is stored.</param>
    /// <param name="passkey">The passkey the browser made, verified.</param>
    /// <param name="begunAt">When the ceremony that made it began.</param>
    /// <param name="cancellationToken">Cancels the queries.</param>
    /// <returns>The account with its <see cref="RecoveryCode.SetSize"/> recovery codes, saved with it, to show once; or why none was made.</returns>
    public async Task<AccountResult> JoinWithPasskeyAsync(
        Guid accountId, AccountName name, string inviteCode, VerifiedPasskey passkey, DateTimeOffset begunAt, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<AccountService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Account);
        try
        {
            var (result, created) = await JoinAsync(accountId, name, inviteCode, (user, now) =>
            {
                var first = Passkey.Of(user, passkey, begunAt, now);
                _db.Passkeys.Add(first);
                return (first.Id, null);
            }, cancellationToken);
            Record(activity, result, created);
            return result;
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    /// <summary>Makes an account named <paramref name="name"/> with a password the registry makes, with an invite; or says why none was made, and then stores nothing (ADR 0017 section 2).</summary>
    /// <param name="name">What its owner typed as its name, read here.</param>
    /// <param name="inviteCode">The invite. It is used up in the same save that stores the account and its password, or none of them is stored.</param>
    /// <param name="cancellationToken">Cancels the queries.</param>
    /// <returns>The account with its password and its <see cref="RecoveryCode.SetSize"/> recovery codes, saved with it, to show once; or why none was made.</returns>
    public async Task<AccountResult> JoinWithPasswordAsync(string? name, string? inviteCode, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<AccountService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Account);
        try
        {
            // The invite first, which a made-up one fails without a query, then the name, which a bad one fails without a query.
            var (result, created) = InviteCode.Read(inviteCode, _tags) is null ? (new AccountResult(null, JoinRefusal.InviteUnknown), false)
                : AccountName.Read(name) is not { } chosen ? (new AccountResult(null, JoinRefusal.NameInvalid), false)
                : await JoinAsync(Guid.NewGuid(), chosen, inviteCode!, (user, now) =>
                {
                    var (password, secret) = Password.For(user, now, _tags);
                    _db.Passwords.Add(password);
                    return (null, secret);
                }, cancellationToken);
            Record(activity, result, created);
            return result;
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    // Makes a built-in account with an invite: the account, its first way in (which addWayIn adds), its recovery codes and the invite's used
    // mark in one save, or none of them.
    private async Task<(AccountResult, bool)> JoinAsync(
        Guid accountId, AccountName name, string inviteCode, Func<User, DateTimeOffset, (Guid? PasskeyId, GeneratedPassword? Password)> addWayIn,
        CancellationToken cancellationToken)
    {
        if (InviteCode.Read(inviteCode, _tags)?.Hash is not { } hash || await _db.Invites.SingleOrDefaultAsync(i => i.Hash == hash, cancellationToken) is not { } invite)
            return Refused(JoinRefusal.InviteUnknown);
        var now = DateTimeOffset.UtcNow;
        if (invite.RefusalAt(now) is { } refusal)
            return Refused(refusal);
        if (await IsTakenAsync(name, cancellationToken))
            return Refused(JoinRefusal.NameTaken);

        // One save, so one transaction: the account, its way in, its recovery codes and the invite's used mark are all stored or none is.
        var user = User.Named(accountId, name, now);
        _db.Users.Add(user);
        var (passkeyId, password) = addWayIn(user, now);
        var codes = RecoveryCode.NewSet(user, now, _tags);
        _db.RecoveryCodes.AddRange(codes.Select(c => c.Code));
        invite.Use(user, now);
        try
        {
            await _db.SaveChangesRacingAsync(cancellationToken);
            return (new AccountResult(user, null, [.. codes.Select(c => c.Secret)], passkeyId, password), true);
        }
        catch (DbUpdateException ex) when (ex is DbUpdateConcurrencyException || ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            _db.ChangeTracker.Clear();
            if (ex is DbUpdateConcurrencyException)
            {
                // Someone else used the invite first, or it was revoked just now.
                var after = await _db.Invites.AsNoTracking().SingleOrDefaultAsync(i => i.Id == invite.Id, cancellationToken);
                return Refused(after?.RefusalAt(DateTimeOffset.UtcNow) ?? JoinRefusal.InviteUsed);
            }

            // Someone took the name at the same moment, or the passkey (or the whole answer, sent twice) is stored already.
            return Refused(ex.InnerException is PostgresException { ConstraintName: var constraint } && constraint?.Contains(nameof(User.ChosenName), StringComparison.Ordinal) == true
                ? JoinRefusal.NameTaken
                : JoinRefusal.PasskeyKnown);
        }

        static (AccountResult, bool) Refused(JoinRefusal refusal) => (new AccountResult(null, refusal), false);
    }

    /// <summary>Whether an account is called <paramref name="name"/>, in any case: one whose owner chose it, or one GitHub named so.</summary>
    public async Task<bool> IsNameTakenAsync(AccountName name, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<AccountService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Account);
        try
        {
            var taken = await IsTakenAsync(name, cancellationToken);
            activity.Outcome(ProtostarOutcome.Ok);
            return taken;
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    /// <summary>The account a signed-in browser acts as, or neither an account nor a refusal when its cookie names none, so the browser has to sign in.</summary>
    /// <remarks>
    /// A cookie from before the account's sessions were ended (<see cref="User.SessionsEndedAt"/>) names no account.
    /// A cookie from before cookies named the account is handled as every cookie was then: the account is found by the GitHub id,
    /// takes the cookie's names, and is made when that sign-in never got as far as making it. Unless joining needs an invite: such a
    /// cookie carries none.
    /// </remarks>
    public async Task<AccountResult> OfBrowserAsync(BrowserSignIn browser, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<AccountService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Account);
        try
        {
            var result = browser switch
            {
                { AccountId: { } id } => new AccountResult(await _db.Users.FirstOrDefaultAsync(u => u.Id == id, cancellationToken), null),
                { GitHub: { } profile } => (await FindOrCreateAsync(profile, null, cancellationToken)).Result,
                _ => new AccountResult(null, null),
            };
            // A cookie from before the operator ended the account's sessions is a browser that has to sign in again.
            if (result.User is { } user && !user.CountsSignInAt(browser.SignedInAt))
                result = new AccountResult(null, null);
            Record(activity, result, created: false);
            return result;
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    /// <summary>The id of the account a signed-in browser acts as, without making or changing one; <c>null</c> when there is none.</summary>
    public async Task<Guid?> FindIdAsync(BrowserSignIn browser, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<AccountService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Account);
        try
        {
            var found = Of(browser) is { } accounts ? await accounts.Select(u => (Guid?)u.Id).FirstOrDefaultAsync(cancellationToken) : null;
            if (found is { } known)
                activity.Owner(known).Outcome(ProtostarOutcome.Ok);
            else
                activity.Outcome(ProtostarOutcome.Skipped);
            return found;
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    /// <summary>The account a signed-in browser acts as, for a page to name, without making or changing one; <c>null</c> when there is none.</summary>
    public async Task<BrowserAccount?> DescribeAsync(BrowserSignIn browser, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<AccountService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Account);
        try
        {
            var found = Of(browser) is { } accounts
                ? await accounts.Select(u => new BrowserAccount(u.Id, u.Login, u.IsAdministrator)).FirstOrDefaultAsync(cancellationToken)
                : null;
            _ = found is null ? activity.Outcome(ProtostarOutcome.Skipped) : activity.Owner(found.Id).Outcome(ProtostarOutcome.Ok);
            return found;
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    /// <summary>Makes the account <paramref name="account"/> names an administrator's, for whoever runs the registry.</summary>
    /// <param name="account">The account's id, or the name it is known by in any case. A name can be two accounts' (someone renamed themselves on GitHub, and another took the name): then none is changed.</param>
    /// <param name="cancellationToken">Cancels the queries.</param>
    /// <returns>The accounts it names, and whether there was exactly one and it is an administrator's now.</returns>
    public async Task<(bool Made, IReadOnlyList<User> Named)> MakeAdministratorAsync(string account, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<AccountService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Account);
        try
        {
            var named = await NamedAsync(account, cancellationToken);
            if (named is not [var user])
            {
                activity.Refused(named.Count == 0 ? "not-found" : "ambiguous");
                return (false, named);
            }

            user.MakeAdministrator();
            var changed = await _db.SaveChangesAsync(cancellationToken) > 0;
            activity.ResourceId(user.Id).Outcome(changed ? ProtostarOutcome.Ok : ProtostarOutcome.Unchanged);
            return (true, named);
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    /// <summary>The accounts an operator's command names: by id, or by the name they are known by in any case, oldest first.</summary>
    internal async Task<List<User>> NamedAsync(string account, CancellationToken cancellationToken)
    {
        var name = account.ToLowerInvariant();
        return Guid.TryParse(account, out var id)
            ? await _db.Users.Where(u => u.Id == id).ToListAsync(cancellationToken)
            : await _db.Users.Where(u => u.Login.ToLower() == name).OrderBy(u => u.CreatedAt).ToListAsync(cancellationToken);
    }

    // A GitHub login that is the same is taken too, so make-admin can tell the two apart; only a chosen name is unique in the database.
    private Task<bool> IsTakenAsync(AccountName name, CancellationToken cancellationToken)
    {
        var key = name.Key;
        return _db.Users.AnyAsync(u => u.ChosenName == key || u.Login.ToLower() == key, cancellationToken);
    }

    // The account a cookie names, unless the operator ended its sessions after the cookie's sign-in (User.CountsSignInAt, in SQL).
    private IQueryable<User>? Of(BrowserSignIn browser)
    {
        var accounts = browser switch
        {
            { AccountId: { } id } => _db.Users.Where(u => u.Id == id),
            { GitHub: { Id: var gitHubId } } => _db.Users.Where(u => u.GitHubId == gitHubId),
            _ => null,
        };
        var signedInAt = browser.SignedInAt;
        return accounts?.Where(u => u.SessionsEndedAt == null || (signedInAt != null && u.SessionsEndedAt < signedInAt));
    }

    private async Task<(AccountResult Result, bool Created)> FindOrCreateAsync(GitHubProfile profile, string? inviteCode, CancellationToken cancellationToken)
    {
        if (await FindAsync() is { } known)
            return (known, false);

        Invite? invite = null;
        if (inviteCode is not null)
        {
            if (InviteCode.Read(inviteCode, _tags)?.Hash is not { } hash)
                return Refused(JoinRefusal.InviteUnknown);
            invite = await _db.Invites.SingleOrDefaultAsync(i => i.Hash == hash, cancellationToken);
            if (invite is null)
                return Refused(JoinRefusal.InviteUnknown);
            // It may have been used by this same person, in another browser, since the account was looked for.
            if (invite.RefusalAt(DateTimeOffset.UtcNow) is { } refusal)
                return await FindAsync() is { } justMade ? (justMade, false) : Refused(refusal);
        }
        else if (_settings.InviteOnly)
        {
            return Refused(JoinRefusal.InviteRequired);
        }

        // One save, so one transaction: the account and the invite's used mark are both stored or neither is.
        var now = DateTimeOffset.UtcNow;
        var user = User.FromGitHub(profile, now);
        _db.Users.Add(user);
        invite?.Use(user, now);
        try
        {
            await _db.SaveChangesRacingAsync(cancellationToken);
            return (new AccountResult(user, null), true);
        }
        catch (DbUpdateException ex) when (ex is DbUpdateConcurrencyException || ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            // Another sign-in of the same GitHub account made it first, perhaps on another instance: then this is that account, and an
            // invite brought here is not used up. Otherwise someone else used the invite first, or it was revoked just now.
            _db.Entry(user).State = EntityState.Detached;
            if (invite is not null)
                _db.Entry(invite).State = EntityState.Detached;
            if (await FindAsync() is { } made)
                return (made, false);
            if (ex is not DbUpdateConcurrencyException)
                throw;
            var after = await _db.Invites.AsNoTracking().SingleOrDefaultAsync(i => i.Id == invite!.Id, cancellationToken);
            return Refused(after?.RefusalAt(DateTimeOffset.UtcNow) ?? JoinRefusal.InviteUsed);
        }

        async Task<AccountResult?> FindAsync()
        {
            if (await _db.Users.FirstOrDefaultAsync(u => u.GitHubId == profile.Id, cancellationToken) is not { } account)
                return null;
            account.RefreshFromGitHub(profile);
            await _db.SaveChangesAsync(cancellationToken);
            return new AccountResult(account, null);
        }

        static (AccountResult, bool) Refused(JoinRefusal refusal) => (new AccountResult(null, refusal), false);
    }

    private static void Record(Activity? activity, AccountResult result, bool created)
    {
        if (result.User is { } user)
            activity.Owner(user.Id).Outcome(created ? ProtostarOutcome.Created : ProtostarOutcome.Ok);
        else if (result.Refusal is { } refusal)
            activity.Refused(refusal);
        else
            activity.Outcome(ProtostarOutcome.Skipped);
    }
}

/// <summary>The account a sign-in is for, or why it was given none.</summary>
/// <param name="User">The account, or <c>null</c>.</param>
/// <param name="Refusal">Why no account was made for them, or <c>null</c>.</param>
/// <param name="RecoveryCodes">The recovery codes of an account made just now with a passkey, to show once; otherwise <c>null</c>.</param>
/// <param name="PasskeyId">The passkey an account was made with just now, or <c>null</c>.</param>
/// <param name="Password">The password an account was made with just now, to show once; otherwise <c>null</c>.</param>
public sealed record AccountResult(
    User? User, JoinRefusal? Refusal, IReadOnlyList<RecoverySecret>? RecoveryCodes = null, Guid? PasskeyId = null, GeneratedPassword? Password = null);

/// <summary>The account a browser is signed in to.</summary>
/// <param name="Id">The account.</param>
/// <param name="Login">The name it is known by.</param>
/// <param name="IsAdministrator">Whether it may invite others.</param>
public sealed record BrowserAccount(Guid Id, string Login, bool IsAdministrator);
