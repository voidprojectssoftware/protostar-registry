using Microsoft.EntityFrameworkCore;
using Npgsql;
using Protostar.Registry.Api.Infrastructure;

namespace Protostar.Registry.Api.Identity;

/// <summary>Finds the registry account a sign-in is for, and makes one for a GitHub account that has none.</summary>
public sealed class AccountService
{
    private readonly RegistryDbContext _db;

    public AccountService(RegistryDbContext db) => _db = db;

    /// <summary>The account of a completed GitHub sign-in, with the names GitHub has now; a new one when the GitHub account has none.</summary>
    public async Task<User> SignInWithGitHubAsync(GitHubProfile profile, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<AccountService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Account);
        try
        {
            var (user, created) = await FindOrCreateAsync(profile, cancellationToken);
            activity.Owner(user.Id).Outcome(created ? ProtostarOutcome.Created : ProtostarOutcome.Ok);
            return user;
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    /// <summary>The account a signed-in browser acts as, or <c>null</c> when its cookie names none, so the browser has to sign in.</summary>
    /// <remarks>
    /// A cookie from before cookies named the account is handled as every cookie was then: the account is found by the GitHub id,
    /// takes the cookie's names, and is made when that sign-in never got as far as making it.
    /// </remarks>
    public async Task<User?> OfBrowserAsync(BrowserSignIn browser, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<AccountService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Account);
        try
        {
            var user = browser switch
            {
                { AccountId: { } id } => await _db.Users.FirstOrDefaultAsync(u => u.Id == id, cancellationToken),
                { GitHub: { } profile } => (await FindOrCreateAsync(profile, cancellationToken)).User,
                _ => null,
            };
            if (user is not null)
                activity.Owner(user.Id).Outcome(ProtostarOutcome.Ok);
            else
                activity.Outcome(ProtostarOutcome.Skipped);
            return user;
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
            var accounts = browser switch
            {
                { AccountId: { } id } => _db.Users.Where(u => u.Id == id),
                { GitHub: { Id: var gitHubId } } => _db.Users.Where(u => u.GitHubId == gitHubId),
                _ => null,
            };
            var found = accounts is null ? null : await accounts.Select(u => (Guid?)u.Id).FirstOrDefaultAsync(cancellationToken);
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

    private async Task<(User User, bool Created)> FindOrCreateAsync(GitHubProfile profile, CancellationToken cancellationToken)
    {
        if (await _db.Users.FirstOrDefaultAsync(u => u.GitHubId == profile.Id, cancellationToken) is { } known)
            return (await RefreshAsync(known), false);

        var user = User.FromGitHub(profile, DateTimeOffset.UtcNow);
        _db.Users.Add(user);
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
            return (user, true);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            // Another sign-in of the same GitHub account made it first, perhaps on another instance.
            _db.Entry(user).State = EntityState.Detached;
            return (await RefreshAsync(await _db.Users.SingleAsync(u => u.GitHubId == profile.Id, cancellationToken)), false);
        }

        async Task<User> RefreshAsync(User account)
        {
            account.RefreshFromGitHub(profile);
            await _db.SaveChangesAsync(cancellationToken);
            return account;
        }
    }
}
