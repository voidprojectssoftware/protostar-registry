using Microsoft.EntityFrameworkCore;
using Protostar.Registry.Api.Infrastructure;

namespace Protostar.Registry.Api.Identity;

/// <summary>What an administrator does to accounts from a client: lists them, makes and removes administrators, and makes recovery links (ADR 0021).</summary>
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
    private readonly ILogger<AdministrationService> _logger;

    public AdministrationService(
        RegistryDbContext db, AccountService accounts, RecoveryService recovery, AuthProviders providers, ILogger<AdministrationService> logger)
    {
        _db = db;
        _accounts = accounts;
        _recovery = recovery;
        _providers = providers;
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
    /// The administrators' rows are locked for the transaction (<c>FOR UPDATE</c>), so of two administrators removing each other at once the
    /// second waits, then counts again without the first, and is refused when it would leave none (<see cref="User.RemoveAdministrator"/>).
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
                var administrators = await _db.Users.FromSql($"""SELECT * FROM "Users" WHERE "IsAdministrator" FOR UPDATE""").ToListAsync(cancellationToken);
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
                return (null, Refused(activity, AdministrationRefusal.NotFound).Refusal);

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

    private Task<bool> IsAdministratorAsync(RegistryCaller caller, CancellationToken cancellationToken) =>
        _db.Users.AnyAsync(u => u.Id == caller.UserId && u.IsAdministrator, cancellationToken);

    private async Task<AdministeredAccount> ViewAsync(Guid accountId, CancellationToken cancellationToken) =>
        await Views(_db.Users.AsNoTracking().Where(u => u.Id == accountId)).SingleAsync(cancellationToken);

    private static IQueryable<AdministeredAccount> Views(IQueryable<User> users) =>
        users.AsNoTracking().Select(u => new AdministeredAccount(
            u.Id, u.Login, u.GitHubId == null ? null : u.GitHubLogin ?? u.Login, u.IsAdministrator, u.CreatedAt));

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
public sealed record AdministeredAccount(Guid Id, string Name, string? GitHubLogin, bool IsAdministrator, DateTimeOffset JoinedAt);

/// <summary>What a change to an account did: the account as it is now, or why nothing changed.</summary>
public sealed record AdministrationResult(AdministeredAccount? Account, AdministrationRefusal? Refusal);

/// <summary>Why an administrator's request changed nothing.</summary>
public enum AdministrationRefusal
{
    /// <summary>The caller's account is not an administrator's.</summary>
    NotAnAdministrator,

    /// <summary>No account, or no invite, has the id.</summary>
    NotFound,

    /// <summary>The account is the last administrator's, and a registry always keeps one.</summary>
    LastAdministrator,

    /// <summary>The registry offers neither passkeys nor a password, so a recovery link would sign in to nothing that lasts.</summary>
    RecoveryNotOffered,

    /// <summary>The invite was used, revoked or had expired already.</summary>
    InviteOver,
}
