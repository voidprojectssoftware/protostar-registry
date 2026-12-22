using Microsoft.EntityFrameworkCore;
using Npgsql;
using Protostar.Registry.Api.Infrastructure;

namespace Protostar.Registry.Api.Identity;

/// <summary>The account page's changes: a signed-in browser's passkeys, password and recovery codes (ADR 0017 sections 2, 4 and 5).</summary>
/// <remarks>
/// <para>
/// Every change asks for a browser whose sign-in counts (<see cref="User.CountsSignInAt"/>) and is recent (<see cref="RecentSignIn"/>), and keeps
/// to <see cref="AccountWaysIn"/>'s rules. Two changes at the same moment cannot together break them: the second save finds the account's ways in
/// changed (<see cref="User.WaysInVersion"/>) and stores nothing.
/// </para>
/// <para>No span or log line has a passkey's name, a credential id, a public key, a password or a recovery code: ids and counts only.</para>
/// </remarks>
public sealed class AccountWaysInService
{
    private readonly RegistryDbContext _db;
    private readonly PasskeyCeremonies _ceremonies;
    private readonly ProofTags _tags;
    private readonly TimeProvider _time;
    private readonly bool _gitHubSignsIn;
    private readonly bool _passwordSignsIn;
    private readonly ILogger<AccountWaysInService> _logger;

    public AccountWaysInService(
        RegistryDbContext db, PasskeyCeremonies ceremonies, ProofTags tags, AuthProviders providers, IServiceProvider services, ILogger<AccountWaysInService> logger)
    {
        _gitHubSignsIn = providers.OffersGitHub;
        _passwordSignsIn = providers.OffersPassword;
        _logger = logger;
        _db = db;
        _ceremonies = ceremonies;
        _tags = tags;
        _time = services.GetService<TimeProvider>() ?? TimeProvider.System;
    }

    /// <summary>What the account page shows a browser; <c>null</c> when it is not signed in, or its sign-in was ended.</summary>
    public async Task<AccountView?> ViewAsync(BrowserSignIn browser, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<AccountWaysInService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Account);
        try
        {
            if (await LoadAsync(browser, cancellationToken) is not { } loaded)
            {
                activity.Outcome(ProtostarOutcome.Skipped);
                return null;
            }

            var (account, waysIn) = loaded;
            var codes = await _db.RecoveryCodes.AsNoTracking().Where(c => c.UserId == account.Id && c.Kind == RecoveryKind.Code)
                .Select(c => new { c.CreatedAt, c.UsedAt }).ToListAsync(cancellationToken);
            var signedInAt = browser.SignedInAt;
            var passkeys = waysIn.Passkeys.Select(p => new PasskeyView(
                p.Id, p.Name, p.CreatedAt, p.LastUsedAt, waysIn.IsLastWayIn(p), Keeps(browser, p))).ToList();
            activity.Owner(account.Id).Items(passkeys.Count).Outcome(ProtostarOutcome.Ok);
            return new AccountView(
                account.Id, account.Login, account.GitHubName, passkeys, waysIn.CanAdd,
                codes.Count(c => c.UsedAt is null), codes.Count == 0 ? null : codes.Max(c => c.CreatedAt),
                RecentSignIn.IsRecent(signedInAt, _time.GetUtcNow()), waysIn.PasswordMadeAt);
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    /// <summary>Begins adding a passkey to the account, sealing the ceremony into the browser; or why not.</summary>
    /// <returns>The options for <c>navigator.credentials.create</c>, as JSON, or the refusal.</returns>
    public async Task<(string? Options, WaysInRefusal? Refusal)> BeginAddAsync(HttpContext context, BrowserSignIn browser)
    {
        using var activity = ProtostarTelemetry.StartService<AccountWaysInService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Passkey);
        try
        {
            var (loaded, refusal) = await LoadForChangeAsync(browser, context.RequestAborted);
            if (loaded is not var (account, waysIn))
                return (null, Refused(activity, refusal!.Value));
            activity.Owner(account.Id);
            if (!waysIn.CanAdd)
                return (null, Refused(activity, WaysInRefusal.TooManyPasskeys));

            var options = await _ceremonies.BeginAddAsync(context, PasskeyHandle.Of(account.Id, _tags), account, waysIn.Passkeys);
            activity.Outcome(ProtostarOutcome.Ok);
            return (options, null);
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    /// <summary>Finishes adding a passkey: stores it with the name given, or says why nothing was stored.</summary>
    /// <param name="context">The request, which brings the ceremony's sealed state.</param>
    /// <param name="browser">The browser's sign-in, which the ceremony has to have begun for.</param>
    /// <param name="credentialJson">The browser's answer, the <c>PublicKeyCredential</c> as JSON.</param>
    /// <param name="typedName">What the person called it; empty for no name.</param>
    public async Task<WaysInRefusal?> FinishAddAsync(HttpContext context, BrowserSignIn browser, string? credentialJson, string? typedName)
    {
        using var activity = ProtostarTelemetry.StartService<AccountWaysInService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Passkey);
        try
        {
            var ceremony = _ceremonies.Open(context, PasskeyPurpose.Add);
            var (loaded, refusal) = await LoadForChangeAsync(browser, context.RequestAborted);
            if (loaded is not var (account, waysIn))
                return Refused(activity, refusal!.Value);
            activity.Owner(account.Id);
            // Only a ceremony this browser began for this account: another account's state, sealed by the same registry, does not open here.
            if (ceremony is null || ceremony.Account != account.Id)
                return Refused(activity, WaysInRefusal.CeremonyOver);
            PasskeyName? name = null;
            if (!string.IsNullOrWhiteSpace(typedName) && (name = PasskeyName.Read(typedName)) is null)
                return Refused(activity, WaysInRefusal.NameInvalid);

            var made = credentialJson is { Length: <= PasskeyAnswer.LongestJson } ? await _ceremonies.VerifyCreationAsync(context, ceremony, credentialJson) : null;
            if (made is not { Succeeded: true } || PasskeyHandle.Read(made.UserEntity.Id, _tags) != account.Id)
                return Refused(activity, WaysInRefusal.NotVerified);

            var now = _time.GetUtcNow();
            var passkey = Passkey.Of(account, new VerifiedPasskey(made.Passkey.CredentialId, made.Passkey.PublicKey, made.Passkey.SignCount,
                made.Passkey.Transports ?? [], made.Passkey.IsBackupEligible, made.Passkey.IsBackedUp), ceremony.BegunAt, now, name);
            if (waysIn.Add(passkey) is { } refused)
                return Refused(activity, refused);
            _db.Passkeys.Add(passkey);
            if (await SaveAsync(context.RequestAborted) is { } lost)
                return Refused(activity, lost);

            activity.ResourceId(passkey.Id).Outcome(ProtostarOutcome.Created);
            return null;
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    /// <summary>Gives one of the account's passkeys the name typed; or says why not.</summary>
    public async Task<WaysInRefusal?> RenameAsync(BrowserSignIn browser, Guid passkeyId, string? typedName, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<AccountWaysInService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Passkey, id: passkeyId);
        try
        {
            var (loaded, refusal) = await LoadForChangeAsync(browser, cancellationToken);
            if (loaded is not var (account, waysIn))
                return Refused(activity, refusal!.Value);
            activity.Owner(account.Id);
            if (waysIn.Passkeys.SingleOrDefault(p => p.Id == passkeyId) is not { } passkey)
                return Refused(activity, WaysInRefusal.NotFound);
            if (PasskeyName.Read(typedName) is not { } name)
                return Refused(activity, WaysInRefusal.NameInvalid);

            passkey.Rename(name);
            // A passkey removed in another tab meanwhile is not there to rename.
            if (await SaveAsync(cancellationToken) is { } lost)
                return Refused(activity, lost);
            activity.Outcome(ProtostarOutcome.Ok);
            return null;
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    /// <summary>Removes one of the account's passkeys, unless it is the last way in; or says why not.</summary>
    public async Task<WaysInRefusal?> RemoveAsync(BrowserSignIn browser, Guid passkeyId, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<AccountWaysInService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Passkey, id: passkeyId);
        try
        {
            var (loaded, refusal) = await LoadForChangeAsync(browser, cancellationToken);
            if (loaded is not var (account, waysIn))
                return Refused(activity, refusal!.Value);
            activity.Owner(account.Id);
            if (waysIn.Remove(passkeyId, out var removed) is { } refused)
                return Refused(activity, refused);

            _db.Passkeys.Remove(removed!);
            if (await SaveAsync(cancellationToken) is { } lost)
                return Refused(activity, lost);
            activity.Outcome(ProtostarOutcome.Ok);
            return null;
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    /// <summary>
    /// Removes every passkey of the account but the one the browser signed in with and those made since it signed in: after a recovery code,
    /// every passkey from before it. Or says why not, and removes none.
    /// </summary>
    /// <returns>How many it removed, or the refusal.</returns>
    public async Task<(int Removed, WaysInRefusal? Refusal)> RemoveOthersAsync(BrowserSignIn browser, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<AccountWaysInService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Passkey);
        try
        {
            var (loaded, refusal) = await LoadForChangeAsync(browser, cancellationToken);
            if (loaded is not var (account, waysIn))
                return (0, Refused(activity, refusal!.Value));
            activity.Owner(account.Id);
            if (waysIn.RemoveAllBut(passkey => Keeps(browser, passkey), out var removed) is { } refused)
                return (0, Refused(activity, refused));

            _db.Passkeys.RemoveRange(removed);
            if (await SaveAsync(cancellationToken) is { } lost)
                return (0, Refused(activity, lost));
            activity.Items(removed.Count).Outcome(ProtostarOutcome.Ok);
            return (removed.Count, null);
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    /// <summary>Gives the account a new password, which replaces the one it had in the same save; or says why not.</summary>
    /// <returns>The new password, to show once, and the name of the account, for a password manager to save it under; or the refusal.</returns>
    /// <remarks>After a recovery code this is how someone on a registry without passkeys gets back in: the password they lost stops working.</remarks>
    public async Task<(GeneratedPassword? Password, string? Login, WaysInRefusal? Refusal)> ReplacePasswordAsync(BrowserSignIn browser, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<AccountWaysInService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Password);
        try
        {
            if (!_passwordSignsIn)
                return (null, null, Refused(activity, WaysInRefusal.NotOffered));
            var (loaded, refusal) = await LoadForChangeAsync(browser, cancellationToken);
            if (loaded is not var (account, waysIn))
                return (null, null, Refused(activity, refusal!.Value));
            activity.Owner(account.Id);

            var password = waysIn.ReplacePassword(_time.GetUtcNow(), _tags, out var added);
            if (added is not null)
                _db.Passwords.Add(added);
            if (await SaveAsync(cancellationToken) is { } lost)
                return (null, null, Refused(activity, lost));
            _logger.PasswordReplaced(account.Id);
            activity.Outcome(ProtostarOutcome.Created);
            return (password, account.Login, null);
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    /// <summary>Gives the account a new set of recovery codes, which replaces the set it had; or says why not.</summary>
    /// <returns>The new codes, to show once, or the refusal.</returns>
    public async Task<(IReadOnlyList<RecoverySecret>? Codes, WaysInRefusal? Refusal)> ReplaceRecoveryCodesAsync(BrowserSignIn browser, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<AccountWaysInService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.RecoveryCode);
        try
        {
            var (loaded, refusal) = await LoadForChangeAsync(browser, cancellationToken);
            if (loaded is not var (account, waysIn))
                return (null, Refused(activity, refusal!.Value));
            activity.Owner(account.Id);

            // One save: the old set is deleted and the new one stored, or neither. A code of the old set being used at the same moment is
            // either used first, and then deleted, or deleted first, and then not found.
            _db.RecoveryCodes.RemoveRange(await _db.RecoveryCodes.Where(c => c.UserId == account.Id && c.Kind == RecoveryKind.Code).ToListAsync(cancellationToken));
            var codes = waysIn.ReplaceRecoveryCodes(_time.GetUtcNow(), _tags);
            _db.RecoveryCodes.AddRange(codes.Select(c => c.Code));
            if (await SaveAsync(cancellationToken) is { } lost)
                return (null, Refused(activity, lost));
            activity.Items(codes.Count).Outcome(ProtostarOutcome.Created);
            return ([.. codes.Select(c => c.Secret)], null);
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    // A passkey that "remove every other" keeps: the one the browser signed in with, and one made after it signed in.
    private static bool Keeps(BrowserSignIn browser, Passkey passkey) =>
        passkey.Id == browser.PasskeyId || browser.SignedInAt is { } at && passkey.CreatedAt >= at;

    // The account a browser is signed in to and its passkeys, tracked for a change; or why it may change nothing.
    private async Task<((User Account, AccountWaysIn WaysIn)? Loaded, WaysInRefusal? Refusal)> LoadForChangeAsync(
        BrowserSignIn browser, CancellationToken cancellationToken)
    {
        if (await LoadAsync(browser, cancellationToken) is not { } loaded)
            return (null, WaysInRefusal.SignedOut);
        return RecentSignIn.IsRecent(browser.SignedInAt, _time.GetUtcNow()) ? (loaded, null) : (null, WaysInRefusal.NotRecent);
    }

    private async Task<(User Account, AccountWaysIn WaysIn)?> LoadAsync(BrowserSignIn browser, CancellationToken cancellationToken)
    {
        var accounts = browser switch
        {
            { AccountId: { } id } => _db.Users.Where(u => u.Id == id),
            { GitHub: { Id: var gitHubId } } => _db.Users.Where(u => u.GitHubId == gitHubId),
            _ => null,
        };
        if (accounts is null || await accounts.SingleOrDefaultAsync(cancellationToken) is not { } account || !account.CountsSignInAt(browser.SignedInAt))
            return null;
        var passkeys = await _db.Passkeys.Where(p => p.UserId == account.Id).ToListAsync(cancellationToken);
        var password = _passwordSignsIn ? await _db.Passwords.SingleOrDefaultAsync(p => p.UserId == account.Id, cancellationToken) : null;
        return (account, new AccountWaysIn(account, passkeys, _gitHubSignsIn, password));
    }

    // The save of a change to the ways in, or Changed when another tab or browser changed them since they were read.
    private async Task<WaysInRefusal?> SaveAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _db.SaveChangesRacingAsync(cancellationToken);
            return null;
        }
        catch (DbUpdateConcurrencyException)
        {
            _db.ChangeTracker.Clear();
            return WaysInRefusal.Changed;
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            // The new passkey's credential id is stored already, for this account or another.
            _db.ChangeTracker.Clear();
            return WaysInRefusal.PasskeyKnown;
        }
    }

    private static WaysInRefusal Refused(System.Diagnostics.Activity? activity, WaysInRefusal refusal)
    {
        activity.Refused(refusal);
        return refusal;
    }
}

/// <summary>What the account page shows.</summary>
/// <param name="Id">The account.</param>
/// <param name="Login">The name it is known by.</param>
/// <param name="GitHubLogin">The GitHub account it belongs to, or <c>null</c>.</param>
/// <param name="Passkeys">Its passkeys, oldest first.</param>
/// <param name="CanAddPasskey">Whether it may have another.</param>
/// <param name="RecoveryCodesLeft">How many of its recovery codes have not been used.</param>
/// <param name="RecoveryCodesMadeAt">When its set of codes was made, or <c>null</c> when it has none.</param>
/// <param name="SignedInRecently">Whether the browser may change anything without signing in again.</param>
/// <param name="PasswordMadeAt">When its password was made, or <c>null</c> when it has none, or the registry offers no password.</param>
public sealed record AccountView(
    Guid Id, string Login, string? GitHubLogin, IReadOnlyList<PasskeyView> Passkeys, bool CanAddPasskey, int RecoveryCodesLeft,
    DateTimeOffset? RecoveryCodesMadeAt, bool SignedInRecently, DateTimeOffset? PasswordMadeAt = null);

/// <summary>One passkey, as the account page shows it.</summary>
/// <param name="Id">The passkey.</param>
/// <param name="Name">What its owner called it, or <c>null</c>.</param>
/// <param name="CreatedAt">When it was made.</param>
/// <param name="LastUsedAt">When it was last used to sign in, or made.</param>
/// <param name="IsLastWayIn">Whether it is the account's last way in, so cannot be removed.</param>
/// <param name="KeptByRemoveOthers">Whether "remove every other passkey" keeps it.</param>
public sealed record PasskeyView(Guid Id, string? Name, DateTimeOffset CreatedAt, DateTimeOffset LastUsedAt, bool IsLastWayIn, bool KeptByRemoveOthers);
