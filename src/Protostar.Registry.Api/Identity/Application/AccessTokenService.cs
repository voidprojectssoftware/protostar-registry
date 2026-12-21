using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Protostar.Registry.Api.Infrastructure;

namespace Protostar.Registry.Api.Identity;

/// <summary>Creates, lists and revokes a user's <see cref="AccessToken"/>s.</summary>
public sealed class AccessTokenService
{
    private readonly RegistryDbContext _db;
    private readonly ProofTags _tags;

    public AccessTokenService(RegistryDbContext db, ProofTags tags) => (_db, _tags) = (db, tags);

    /// <summary>Creates a token for <paramref name="caller"/>, taking over the machine of their last token of the same name.</summary>
    /// <remarks>
    /// Refuses a caller who no longer exists (their sign-in outlives a database that was reset), a name or lifetime
    /// <see cref="AccessToken"/> does not allow, and a name a working token already has.
    /// </remarks>
    public async Task<AccessTokenCreateResult> CreateAsync(RegistryCaller caller, CreateAccessTokenRequest request, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<AccessTokenService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.AccessToken, name: request.Name).Caller(caller);
        try
        {
            var result = await CreateTokenAsync(caller, request, cancellationToken);
            Record(activity, result);
            return result;
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    private async Task<AccessTokenCreateResult> CreateTokenAsync(RegistryCaller caller, CreateAccessTokenRequest request, CancellationToken cancellationToken)
    {
        if (!await _db.Users.AnyAsync(u => u.Id == caller.UserId, cancellationToken))
            return new AccessTokenCreateResult(null, AccessTokenCreateFailure.UnknownOwner, null);

        // Bounded before it becomes a TimeSpan, which overflows on a large number of seconds.
        var lifetime = request.ExpiresInSeconds is { } seconds
            ? TimeSpan.FromSeconds(Math.Clamp(seconds, 0, (long)AccessToken.MaxLifetime.TotalSeconds + 1))
            : AccessToken.DefaultLifetime;
        if ((AccessToken.NameProblem(request.Name) ?? AccessToken.LifetimeProblem(lifetime)) is { } problem)
            return new AccessTokenCreateResult(null, AccessTokenCreateFailure.Invalid, problem);

        return await CreateAsync(caller.UserId, request.Name!, request.ReadOnly, lifetime, cancellationToken) is { } created
            ? new AccessTokenCreateResult(created, null, null)
            : new AccessTokenCreateResult(
                null, AccessTokenCreateFailure.NameTaken, $"You already have an access token named '{request.Name}'. Revoke it first, or choose another name.");
    }

    private async Task<(AccessToken Token, AccessTokenSecret Secret)?> CreateAsync(
        Guid ownerId, string name, bool readOnly, TimeSpan lifetime, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var earlier = await _db.AccessTokens.Where(t => t.OwnerId == ownerId && t.Name == name)
            .OrderByDescending(t => t.CreatedAt).FirstOrDefaultAsync(cancellationToken);
        if (earlier?.IsUsable(now) == true)
            return null;

        var created = AccessToken.Create(ownerId, name, readOnly, lifetime, earlier?.MachineId, now, _tags);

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
    public async Task<List<AccessToken>> ListAsync(RegistryCaller caller, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<AccessTokenService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.AccessToken).Caller(caller);
        try
        {
            var tokens = await _db.AccessTokens.AsNoTracking().Where(t => t.OwnerId == caller.UserId && t.RevokedAt == null).OrderBy(t => t.Name).ToListAsync(cancellationToken);
            activity.Items(tokens.Count).Outcome(ProtostarOutcome.Ok);
            return tokens;
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    /// <summary>Revokes one of the owner's tokens; <c>false</c> when they have no unrevoked token with that id.</summary>
    public async Task<bool> RevokeAsync(RegistryCaller caller, Guid id, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<AccessTokenService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.AccessToken, id: id).Caller(caller);
        try
        {
            var result = await RevokeTokenAsync(caller, id, cancellationToken);
            _ = result ? activity.Outcome(ProtostarOutcome.Ok) : activity.Refused("not-found");
            return result;
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    private async Task<bool> RevokeTokenAsync(RegistryCaller caller, Guid id, CancellationToken cancellationToken)
    {
        var ownerId = caller.UserId;
        var token = await _db.AccessTokens.SingleOrDefaultAsync(t => t.OwnerId == ownerId && t.Id == id && t.RevokedAt == null, cancellationToken);
        if (token is null)
            return false;
        token.Revoke(DateTimeOffset.UtcNow);
        await _db.SaveChangesAsync(cancellationToken);
        return true;
    }

    /// <summary>The token <paramref name="caller"/> sent the request with and its owner's login; <c>null</c> for a signed-in client.</summary>
    public async Task<(AccessToken Token, string Login)?> DescribeAsync(RegistryCaller caller, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<AccessTokenService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.AccessToken, id: caller.AccessTokenId).Caller(caller);
        try
        {
            var result = await DescribeTokenAsync(caller, cancellationToken);
            _ = result is null ? activity.Outcome(ProtostarOutcome.Skipped) : activity.Outcome(ProtostarOutcome.Ok);
            return result;
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    private async Task<(AccessToken Token, string Login)?> DescribeTokenAsync(RegistryCaller caller, CancellationToken cancellationToken)
    {
        if (caller.AccessTokenId is not { } id)
            return null;
        var token = await _db.AccessTokens.AsNoTracking().SingleAsync(t => t.Id == id, cancellationToken);
        var login = await _db.Users.Where(u => u.Id == token.OwnerId).Select(u => u.Login).SingleAsync(cancellationToken);
        return (token, login);
    }

    // Tags the span with the token created (its id, never its value), or why none was.
    private static void Record(Activity? activity, AccessTokenCreateResult result)
    {
        if (result.Created is { } created)
            activity.ResourceId(created.Token.Id).Outcome(ProtostarOutcome.Created);
        else if (result.Failure is { } failure)
            activity.Refused(failure);
    }
}

/// <summary>Why a token was not created.</summary>
public enum AccessTokenCreateFailure
{
    /// <summary>The signed-in user no longer exists.</summary>
    UnknownOwner,

    /// <summary>The name or the lifetime is not allowed.</summary>
    Invalid,

    /// <summary>A working token already has the name.</summary>
    NameTaken,
}

/// <summary>A token created with its value, or why none was.</summary>
/// <param name="Created">The token and its value; <c>null</c> on failure.</param>
/// <param name="Failure">Why none was created; <c>null</c> on success.</param>
/// <param name="Problem">The refusal in words, for <see cref="AccessTokenCreateFailure.Invalid"/> and <see cref="AccessTokenCreateFailure.NameTaken"/>.</param>
public sealed record AccessTokenCreateResult((AccessToken Token, AccessTokenSecret Secret)? Created, AccessTokenCreateFailure? Failure, string? Problem);
