using Microsoft.EntityFrameworkCore;
using Npgsql;
using Protostar.Registry.Api.Infrastructure;

namespace Protostar.Registry.Api.Identity;

/// <summary>Creates, lists and revokes a user's <see cref="AccessToken"/>s.</summary>
public sealed class AccessTokenService
{
    private readonly RegistryDbContext _db;

    public AccessTokenService(RegistryDbContext db) => _db = db;

    /// <summary>Creates a token, taking over the machine of the owner's last token of the same name.</summary>
    /// <returns>The token and its value; <c>null</c> when a working token already has the name.</returns>
    /// <exception cref="ArgumentException">The name or the lifetime is not allowed.</exception>
    public async Task<(AccessToken Token, AccessTokenSecret Secret)?> CreateAsync(
        Guid ownerId, string name, bool readOnly, TimeSpan lifetime, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var earlier = await _db.AccessTokens.Where(t => t.OwnerId == ownerId && t.Name == name)
            .OrderByDescending(t => t.CreatedAt).FirstOrDefaultAsync(cancellationToken);
        if (earlier?.IsUsable(now) == true)
            return null;

        var created = AccessToken.Create(ownerId, name, readOnly, lifetime, earlier?.MachineId, now);

        // An expired token holds its name in the unique index until it is revoked. Saved first, so the insert finds it free.
        earlier?.Revoke(now);
        await _db.SaveChangesAsync(cancellationToken);

        _db.AccessTokens.Add(created.Token);
        try
        {
            await _db.SaveChangesRacingAsync(cancellationToken);
            return created;
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            // Another request created a token of this name first.
            return null;
        }
    }

    /// <summary>The owner's tokens that have not been revoked, expired ones included, by name.</summary>
    public Task<List<AccessToken>> ListAsync(Guid ownerId, CancellationToken cancellationToken) =>
        _db.AccessTokens.AsNoTracking().Where(t => t.OwnerId == ownerId && t.RevokedAt == null).OrderBy(t => t.Name).ToListAsync(cancellationToken);

    /// <summary>Revokes one of the owner's tokens; <c>false</c> when they have no unrevoked token with that id.</summary>
    public async Task<bool> RevokeAsync(Guid ownerId, Guid id, CancellationToken cancellationToken)
    {
        var token = await _db.AccessTokens.SingleOrDefaultAsync(t => t.OwnerId == ownerId && t.Id == id && t.RevokedAt == null, cancellationToken);
        if (token is null)
            return false;
        token.Revoke(DateTimeOffset.UtcNow);
        await _db.SaveChangesAsync(cancellationToken);
        return true;
    }

    /// <summary>The token with that id and its owner's login.</summary>
    public async Task<(AccessToken Token, string Login)> DescribeAsync(Guid id, CancellationToken cancellationToken)
    {
        var token = await _db.AccessTokens.AsNoTracking().SingleAsync(t => t.Id == id, cancellationToken);
        var login = await _db.Users.Where(u => u.Id == token.OwnerId).Select(u => u.Login).SingleAsync(cancellationToken);
        return (token, login);
    }

    /// <summary>Whether the signed-in user still exists: their sign-in outlives a database that was reset.</summary>
    public Task<bool> OwnerExistsAsync(Guid ownerId, CancellationToken cancellationToken) =>
        _db.Users.AnyAsync(u => u.Id == ownerId, cancellationToken);
}
