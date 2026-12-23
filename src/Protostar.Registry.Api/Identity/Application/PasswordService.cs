using Microsoft.EntityFrameworkCore;
using Protostar.Registry.Api.Infrastructure;

namespace Protostar.Registry.Api.Identity;

/// <summary>Signs in with the password the registry made, where passkeys cannot work (ADR 0017 section 2).</summary>
/// <remarks>
/// <para>
/// A password this registry cannot have made is refused without a query (<see cref="GeneratedPassword.Read"/>): with a <see cref="SignInKey"/>
/// its tag has to prove, which is also what lets the request open a database connection. One it may have made is looked up by its SHA-256
/// alone. There is no user name, so nobody can learn who has an account, and nobody to lock out; nothing is counted, because 128 random bits
/// cannot be tried out. The account it makes is made by <see cref="AccountService"/>, which makes every account.
/// </para>
/// <para>No span or log line has a password or anything typed: ids only.</para>
/// </remarks>
public sealed class PasswordService
{
    private readonly RegistryDbContext _db;
    private readonly ProofTags _tags;
    private readonly ILogger<PasswordService> _logger;

    public PasswordService(RegistryDbContext db, ProofTags tags, ILogger<PasswordService> logger)
    {
        _db = db;
        _tags = tags;
        _logger = logger;
    }

    /// <summary>Signs in with a password: the account it belongs to, or why nobody is signed in.</summary>
    /// <param name="typed">What the person typed, or what their password manager filled in.</param>
    /// <param name="cancellationToken">Cancels the query.</param>
    public async Task<(User? Account, PasswordRefusal? Refusal)> SignInAsync(string? typed, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<PasswordService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Password);
        try
        {
            if (GeneratedPassword.Read(typed, _tags) is not { } password)
                return Refused(PasswordRefusal.Unknown);

            var hash = password.Hash;
            var found = await _db.Passwords
                .Where(p => p.Hash == hash)
                .Join(_db.Users, p => p.UserId, u => u.Id, (_, account) => account)
                .SingleOrDefaultAsync(cancellationToken);
            if (found is null)
                return Refused(PasswordRefusal.Unknown);
            // Said only to whoever has the password (ADR 0022).
            if (found.IsClosed)
            {
                activity.Owner(found.Id);
                return Refused(PasswordRefusal.AccountClosed);
            }

            _logger.SignedInWithPassword(found.Id);
            activity.Owner(found.Id).Outcome(ProtostarOutcome.Ok);
            return (found, null);
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }

        (User?, PasswordRefusal?) Refused(PasswordRefusal refusal)
        {
            activity.Refused(refusal);
            _logger.PasswordSignInRefused(refusal);
            return (null, refusal);
        }
    }
}
