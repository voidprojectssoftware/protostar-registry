using Microsoft.EntityFrameworkCore;
using Protostar.Registry.Api.Infrastructure;

namespace Protostar.Registry.Api.Identity;

/// <summary>What an administrator does to accounts from a client: lists them, makes and removes administrators, makes recovery links, and closes and opens accounts (ADR 0021, ADR 0022).</summary>
/// <remarks>
/// <para>
/// Each method asks whether the caller is an administrator now, so an account that stopped being one is refused from its next request, whatever
/// its token says. Making an administrator and making a recovery link go through the services the operator's commands use
/// (<see cref="AccountService"/>, <see cref="RecoveryService"/>); invites go through <see cref="InviteService"/>, which asks the same.
/// </para>
/// <para>No span or log line has a recovery link: ids and outcomes only.</para>
/// </remarks>
public sealed class AdministrationService
{
    private readonly RegistryDbContext _db;
    private readonly AccountService _accounts;
    private readonly RecoveryService _recovery;
    private readonly AuthProviders _providers;
    private readonly AccountSignOut _signOut;
    private readonly TimeProvider _time;
    private readonly ILogger<AdministrationService> _logger;

    public AdministrationService(
        RegistryDbContext db, AccountService accounts, RecoveryService recovery, AuthProviders providers, AccountSignOut signOut, IServiceProvider services,
        ILogger<AdministrationService> logger)
    {
        _db = db;
        _accounts = accounts;
        _recovery = recovery;
        _providers = providers;
        _signOut = signOut;
        _time = services.GetService<TimeProvider>() ?? TimeProvider.System;
        _logger = logger;
    }

    /// <summary>The caller's own account, and whether it is an administrator's; <c>null</c> when the account is gone.</summary>
    public async Task<AdministeredAccount?> DescribeCallerAsync(RegistryCaller caller, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<AdministrationService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Account).Caller(caller);
        try
        {
            var account = await Views(_db.Users.Where(u => u.Id == caller.UserId)).FirstOrDefaultAsync(cancellationToken);
            _ = account is null ? activity.Refused("not-found") : activity.Outcome(ProtostarOutcome.Ok);
            return account;
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    /// <summary>Every account, oldest first; <c>null</c> when the caller is not an administrator.</summary>
    public async Task<IReadOnlyList<AdministeredAccount>?> ListAccountsAsync(RegistryCaller caller, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<AdministrationService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Account).Caller(caller);
        try
        {
            if (!await IsAdministratorAsync(caller, cancellationToken))
            {
                activity.Refused(AdministrationRefusal.NotAnAdministrator);
                return null;
            }

            var accounts = await Views(_db.Users.OrderBy(u => u.CreatedAt).ThenBy(u => u.Id)).ToListAsync(cancellationToken);
            activity.Items(accounts.Count).Outcome(ProtostarOutcome.Ok);
            return accounts;
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    /// <summary>Makes the account <paramref name="accountId"/> an administrator's.</summary>
    /// <returns>The account as it is now, or why nothing changed.</returns>
    public async Task<AdministrationResult> MakeAdministratorAsync(RegistryCaller caller, Guid accountId, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<AdministrationService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Account, id: accountId).Caller(caller);
        try
        {
            if (!await IsAdministratorAsync(caller, cancellationToken))
                return Refused(activity, AdministrationRefusal.NotAnAdministrator);

            // The operator's make-admin, by id, so a name two accounts have cannot get in the way.
            var (made, _) = await _accounts.MakeAdministratorAsync(accountId.ToString(), cancellationToken);
            if (!made)
                return Refused(activity, AdministrationRefusal.NotFound);

            _logger.AdministratorMade(accountId, caller.UserId);
            activity.Outcome(ProtostarOutcome.Ok);
            return new AdministrationResult(await ViewAsync(accountId, cancellationToken), null);
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    /// <summary>Takes administering away from the account <paramref name="accountId"/>, unless it is the last administrator's.</summary>
    /// <remarks>
    /// The open administrators' rows are locked for the transaction (<c>FOR UPDATE</c>), so of two administrators removing each other at once the
    /// second waits, then counts again without the first, and is refused when it would leave none (<see cref="User.RemoveAdministrator"/>). Closing an
    /// account takes the same lock.
    /// </remarks>
    /// <returns>The account as it is now, or why nothing changed.</returns>
    public async Task<AdministrationResult> RemoveAdministratorAsync(RegistryCaller caller, Guid accountId, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<AdministrationService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Account, id: accountId).Caller(caller);
        try
        {
            var refusal = await _db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                _db.ChangeTracker.Clear();
                await using var transaction = await _db.Database.BeginTransactionAsync(cancellationToken);
                var administrators = await LockOpenAdministratorsAsync(cancellationToken);
                if (!administrators.Any(u => u.Id == caller.UserId))
                    return AdministrationRefusal.NotAnAdministrator;

                var account = administrators.FirstOrDefault(u => u.Id == accountId)
                    ?? await _db.Users.FirstOrDefaultAsync(u => u.Id == accountId, cancellationToken);
                if (account is null)
                    return AdministrationRefusal.NotFound;
                if (!account.RemoveAdministrator(administrators.Count))
                    return AdministrationRefusal.LastAdministrator;

                await _db.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                return (AdministrationRefusal?)null;
            });
            if (refusal is { } refused)
                return Refused(activity, refused);

            _logger.AdministratorRemoved(accountId, caller.UserId);
            activity.Outcome(ProtostarOutcome.Ok);
            return new AdministrationResult(await ViewAsync(accountId, cancellationToken), null);
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    /// <summary>Makes a recovery link for the account <paramref name="accountId"/>, as the operator's <c>create-recovery-link</c> does, for the caller to pass on.</summary>
    /// <param name="caller">Who asks: an administrator.</param>
    /// <param name="accountId">The account the link signs in to.</param>
    /// <param name="signOutEverywhere">Whether to end every sign-in of the account too, as <c>--sign-out-everywhere</c> does.</param>
    /// <param name="cancellationToken">Cancels the queries.</param>
    /// <returns>The link's code, shown once, or why none was made.</returns>
    public async Task<(RecoveryLink? Link, AdministrationRefusal? Refusal)> MakeRecoveryLinkAsync(
        RegistryCaller caller, Guid accountId, bool signOutEverywhere, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<AdministrationService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.RecoveryCode).Owner(accountId).Caller(caller);
        try
        {
            if (!await IsAdministratorAsync(caller, cancellationToken))
                return (null, Refused(activity, AdministrationRefusal.NotAnAdministrator).Refusal);
            if (!_providers.OffersRecovery)
                return (null, Refused(activity, AdministrationRefusal.RecoveryNotOffered).Refusal);

            var link = await _recovery.MakeLinkForOperatorAsync(accountId.ToString(), signOutEverywhere, cancellationToken);
            if (link.Secret is null)
                return (null, Refused(activity, link.AccountClosed ? AdministrationRefusal.AccountClosed : AdministrationRefusal.NotFound).Refusal);

            _logger.RecoveryLinkMadeByAdministrator(accountId, caller.UserId);
            activity.Outcome(ProtostarOutcome.Created);
            return (link, null);
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    /// <summary>Closes the account <paramref name="accountId"/> when somebody leaves, unless it is the last open administrator's, and ends every sign-in it has (ADR 0022).</summary>
    /// <remarks>
    /// <para>
    /// Its data stays, and so do its ways in, for when it is opened again. Nothing signs in to it from the moment the transaction commits: every
    /// credential's account is looked up on each request (<see cref="ClosedAccount"/>). Its browsers' sign-ins, access tokens and clients' sign-ins
    /// and tokens are ended in the same transaction too (<see cref="AccountSignOut"/>), so opening it again brings none of them back.
    /// </para>
    /// <para>
    /// The open administrators' rows are locked as <see cref="RemoveAdministratorAsync"/> locks them, so of two administrators closing each other at
    /// once, or one closing while another is removed, the second counts again and is refused when it would leave no open administrator.
    /// </para>
    /// </remarks>
    /// <returns>The account as it is now, or why nothing changed. Closing a closed account changes nothing.</returns>
    public async Task<AdministrationResult> CloseAccountAsync(RegistryCaller caller, Guid accountId, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<AdministrationService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Account, id: accountId).Caller(caller);
        try
        {
            var outcome = await CloseAsync(caller.UserId, accountId, cancellationToken);
            if (outcome.Refusal is { } refused)
                return Refused(activity, refused);

            if (outcome.Changed)
                _logger.AccountClosed(accountId, caller.UserId);
            activity.Outcome(outcome.Changed ? ProtostarOutcome.Ok : ProtostarOutcome.Unchanged);
            return new AdministrationResult(await ViewAsync(accountId, cancellationToken), null);
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    /// <summary>Opens the closed account <paramref name="accountId"/> again: its ways in sign in to it as before (ADR 0022).</summary>
    /// <remarks>Its sign-ins and tokens from before it was closed stay ended. Opening an open account changes nothing.</remarks>
    /// <returns>The account as it is now, or why nothing changed.</returns>
    public async Task<AdministrationResult> ReopenAccountAsync(RegistryCaller caller, Guid accountId, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<AdministrationService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Account, id: accountId).Caller(caller);
        try
        {
            if (!await IsAdministratorAsync(caller, cancellationToken))
                return Refused(activity, AdministrationRefusal.NotAnAdministrator);
            if (await _db.Users.FirstOrDefaultAsync(u => u.Id == accountId, cancellationToken) is not { } account)
                return Refused(activity, AdministrationRefusal.NotFound);

            var changed = account.IsClosed;
            account.Reopen();
            await _db.SaveChangesAsync(cancellationToken);
            if (changed)
                _logger.AccountReopened(accountId, caller.UserId);
            activity.Outcome(changed ? ProtostarOutcome.Ok : ProtostarOutcome.Unchanged);
            return new AdministrationResult(await ViewAsync(accountId, cancellationToken), null);
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    /// <summary>Closes the account <paramref name="account"/> names, for whoever runs the registry, as <see cref="CloseAccountAsync"/> does for an administrator.</summary>
    /// <param name="account">The account's id, or the name it is known by in any case. A name two accounts have changes nothing.</param>
    /// <param name="cancellationToken">Cancels the queries.</param>
    /// <returns>The accounts it names, and when it named one, why it was not closed, or whether closing it changed anything.</returns>
    /// <remarks>The last open administrator cannot be closed this way either: <c>make-admin</c> another account first.</remarks>
    public async Task<OperatorAccountChange> CloseForOperatorAsync(string account, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<AdministrationService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Account);
        try
        {
            var named = await _accounts.NamedAsync(account, cancellationToken);
            if (named is not [var user])
            {
                activity.Refused(named.Count == 0 ? "not-found" : "ambiguous");
                return new OperatorAccountChange(named, null, false);
            }

            activity.ResourceId(user.Id);
            var (refusal, changed) = await CloseAsync(null, user.Id, cancellationToken);
            if (refusal is { } refused)
            {
                activity.Refused(refused);
                return new OperatorAccountChange(named, refused, false);
            }

            if (changed)
                _logger.AccountClosedByOperator(user.Id);
            activity.Outcome(changed ? ProtostarOutcome.Ok : ProtostarOutcome.Unchanged);
            return new OperatorAccountChange(named, null, changed);
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    /// <summary>Opens the closed account <paramref name="account"/> names again, for whoever runs the registry.</summary>
    /// <param name="account">The account's id, or the name it is known by in any case. A name two accounts have changes nothing.</param>
    /// <param name="cancellationToken">Cancels the queries.</param>
    /// <returns>The accounts it names, and whether opening the one it named changed anything.</returns>
    public async Task<OperatorAccountChange> ReopenForOperatorAsync(string account, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<AdministrationService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Account);
        try
        {
            var named = await _accounts.NamedAsync(account, cancellationToken);
            if (named is not [var user])
            {
                activity.Refused(named.Count == 0 ? "not-found" : "ambiguous");
                return new OperatorAccountChange(named, null, false);
            }

            activity.ResourceId(user.Id);
            var changed = user.IsClosed;
            user.Reopen();
            await _db.SaveChangesAsync(cancellationToken);
            if (changed)
                _logger.AccountReopenedByOperator(user.Id);
            activity.Outcome(changed ? ProtostarOutcome.Ok : ProtostarOutcome.Unchanged);
            return new OperatorAccountChange(named, null, changed);
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    // Closes the account in one transaction with the open administrators locked, and ends its sign-ins in it. An administrator's request names its
    // caller, who has to be an open administrator when the lock is taken; the operator's command names none.
    private Task<(AdministrationRefusal? Refusal, bool Changed)> CloseAsync(Guid? callerId, Guid accountId, CancellationToken cancellationToken) =>
        _db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            _db.ChangeTracker.Clear();
            await using var transaction = await _db.Database.BeginTransactionAsync(cancellationToken);
            var administrators = await LockOpenAdministratorsAsync(cancellationToken);
            if (callerId is { } caller && !administrators.Any(u => u.Id == caller))
                return (Refusal: (AdministrationRefusal?)AdministrationRefusal.NotAnAdministrator, Changed: false);

            var account = administrators.FirstOrDefault(u => u.Id == accountId)
                ?? await _db.Users.FirstOrDefaultAsync(u => u.Id == accountId, cancellationToken);
            if (account is null)
                return (AdministrationRefusal.NotFound, false);
            if (account.IsClosed)
                return (null, false);

            var now = _time.GetUtcNow();
            if (!account.Close(administrators.Count, now))
                return (AdministrationRefusal.LastAdministrator, false);

            await _signOut.EndEverywhereAsync(account, now, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return ((AdministrationRefusal?)null, true);
        });

    // The open administrators, their rows locked until the transaction ends: whatever could leave a registry with no open administrator takes this lock.
    private Task<List<User>> LockOpenAdministratorsAsync(CancellationToken cancellationToken) =>
        _db.Users.FromSql($"""SELECT * FROM "Users" WHERE "IsAdministrator" AND "ClosedAt" IS NULL FOR UPDATE""").ToListAsync(cancellationToken);

    // A closed account is refused before it gets here (ClosedAccount); asked again so that no path can administer from one.
    private Task<bool> IsAdministratorAsync(RegistryCaller caller, CancellationToken cancellationToken) =>
        _db.Users.AnyAsync(u => u.Id == caller.UserId && u.IsAdministrator && u.ClosedAt == null, cancellationToken);

    private async Task<AdministeredAccount> ViewAsync(Guid accountId, CancellationToken cancellationToken) =>
        await Views(_db.Users.AsNoTracking().Where(u => u.Id == accountId)).SingleAsync(cancellationToken);

    private static IQueryable<AdministeredAccount> Views(IQueryable<User> users) =>
        users.AsNoTracking().Select(u => new AdministeredAccount(
            u.Id, u.Login, u.GitHubId == null ? null : u.GitHubLogin ?? u.Login, u.IsAdministrator, u.CreatedAt, u.ClosedAt));

    private static AdministrationResult Refused(System.Diagnostics.Activity? activity, AdministrationRefusal refusal)
    {
        activity.Refused(refusal);
        return new AdministrationResult(null, refusal);
    }
}

/// <summary>An account as an administrator, or its owner, sees it.</summary>
/// <param name="Id">Its id, which never changes.</param>
/// <param name="Name">The name it is known by.</param>
/// <param name="GitHubLogin">Its GitHub login, or <c>null</c> for an account without GitHub.</param>
/// <param name="IsAdministrator">Whether it administers the registry.</param>
/// <param name="JoinedAt">When it was made.</param>
/// <param name="ClosedAt">When an administrator closed it, or <c>null</c> while it is open.</param>
public sealed record AdministeredAccount(Guid Id, string Name, string? GitHubLogin, bool IsAdministrator, DateTimeOffset JoinedAt, DateTimeOffset? ClosedAt);

/// <summary>What an operator's command did to the account it named.</summary>
/// <param name="Named">The accounts the command named. Only one is changed, when it named one.</param>
/// <param name="Refusal">Why the one it named was not changed, or <c>null</c>.</param>
/// <param name="Changed">Whether anything changed: <c>false</c> too when it was as asked already.</param>
public sealed record OperatorAccountChange(IReadOnlyList<User> Named, AdministrationRefusal? Refusal, bool Changed);

/// <summary>What a change to an account did: the account as it is now, or why nothing changed.</summary>
public sealed record AdministrationResult(AdministeredAccount? Account, AdministrationRefusal? Refusal);

/// <summary>Why an administrator's request changed nothing.</summary>
public enum AdministrationRefusal
{
    /// <summary>The caller's account is not an administrator's.</summary>
    NotAnAdministrator,

    /// <summary>No account, or no invite, has the id.</summary>
    NotFound,

    /// <summary>The account is the last open administrator's, and a registry always keeps one.</summary>
    LastAdministrator,

    /// <summary>The registry offers neither passkeys nor a password, so a recovery link would sign in to nothing that lasts.</summary>
    RecoveryNotOffered,

    /// <summary>The invite was used, revoked or had expired already.</summary>
    InviteOver,

    /// <summary>The account is closed, so a recovery link would sign in to nothing (ADR 0022).</summary>
    AccountClosed,
}
