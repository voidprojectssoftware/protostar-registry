using Microsoft.EntityFrameworkCore;
using Protostar.Registry.Api.Infrastructure;

namespace Protostar.Registry.Api.Identity;

/// <summary>Joins with a passkey and signs in with one (ADR 0017 sections 5 to 8).</summary>
/// <remarks>
/// <para>
/// Beginning a ceremony reads no database. Finishing one reads it only for an answer that carries something the registry made: the state it
/// sealed into this browser, and for a sign-in a user handle with its tag when the registry has a <see cref="SignInKey"/>
/// (<see cref="PasskeyHandle"/>). The account a join makes is made by <see cref="AccountService"/>, which makes every account.
/// </para>
/// <para>No span or log line has a credential id, a public key, a challenge, a name typed by someone who has no account, or an invite's code.</para>
/// </remarks>
public sealed class PasskeyService
{
    private readonly RegistryDbContext _db;
    private readonly PasskeyCeremonies _ceremonies;
    private readonly AccountService _accounts;
    private readonly InviteService _invites;
    private readonly ProofTags _tags;
    private readonly ILogger<PasskeyService> _logger;

    public PasskeyService(
        RegistryDbContext db, PasskeyCeremonies ceremonies, AccountService accounts, InviteService invites, ProofTags tags, ILogger<PasskeyService> logger)
    {
        _db = db;
        _ceremonies = ceremonies;
        _accounts = accounts;
        _invites = invites;
        _tags = tags;
        _logger = logger;
    }

    /// <summary>Begins a sign-in with any of the registry's passkeys, sealing its state into the browser.</summary>
    /// <returns>The options for <c>navigator.credentials.get</c>, as JSON.</returns>
    public async Task<string> BeginSignInAsync(HttpContext context)
    {
        using var activity = ProtostarTelemetry.StartService<PasskeyService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Passkey);
        try
        {
            var options = await _ceremonies.BeginSignInAsync(context);
            activity.Outcome(ProtostarOutcome.Ok);
            return options;
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    /// <summary>Finishes a sign-in: the account whose passkey answered and the passkey, or why nobody is signed in.</summary>
    /// <param name="context">The request, which brings the ceremony's sealed state.</param>
    /// <param name="credentialJson">The browser's answer, the <c>PublicKeyCredential</c> as JSON.</param>
    public async Task<(User? Account, Guid? PasskeyId, PasskeyRefusal? Refusal)> FinishSignInAsync(HttpContext context, string? credentialJson)
    {
        using var activity = ProtostarTelemetry.StartService<PasskeyService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Passkey);
        try
        {
            if (_ceremonies.Open(context, PasskeyPurpose.SignIn) is not { } ceremony)
                return Refused(PasskeyRefusal.CeremonyOver);
            if (PasskeyAnswer.Read(credentialJson) is not { } answer || PasskeyHandle.Read(answer.Handle, _tags) is not { } accountId)
                return Refused(PasskeyRefusal.Unknown);

            var found = await _db.Passkeys
                .Where(p => p.UserId == accountId && p.CredentialId == answer.CredentialId)
                .Join(_db.Users, p => p.UserId, u => u.Id, (passkey, account) => new { Passkey = passkey, Account = account })
                .SingleOrDefaultAsync(context.RequestAborted);
            if (found is null)
                return Refused(PasskeyRefusal.Unknown);
            activity.Owner(found.Account.Id).ResourceId(found.Passkey.Id);

            var verified = await _ceremonies.VerifySignInAsync(context, ceremony, credentialJson!, answer.Handle, found.Account, found.Passkey);
            if (!verified.Succeeded)
            {
                // The answer named a real passkey and did not verify: a wrong origin or challenge, a signature that does not match, or a
                // counter that went back, which can mean the passkey was copied. The handler's message can hold the origin it was given.
                _logger.PasskeyAnswerNotVerified(found.Account.Id, found.Passkey.Id);
                return Refused(PasskeyRefusal.NotVerified);
            }

            // Said only to whoever holds the passkey, once it verified. Nothing is saved: the passkey signs in again when the account is opened (ADR 0022).
            if (found.Account.IsClosed)
                return Refused(PasskeyRefusal.AccountClosed);

            if (!found.Passkey.Use(verified.Passkey.SignCount, verified.Passkey.IsBackedUp, ceremony.BegunAt))
                return Refused(PasskeyRefusal.CeremonyOver);
            try
            {
                await _db.SaveChangesAsync(context.RequestAborted);
            }
            catch (DbUpdateConcurrencyException)
            {
                // Another sign-in with this passkey, from a ceremony that began at the same time or later, was saved first.
                return Refused(PasskeyRefusal.CeremonyOver);
            }

            activity.Outcome(ProtostarOutcome.Ok);
            return (found.Account, found.Passkey.Id, null);
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }

        (User?, Guid?, PasskeyRefusal?) Refused(PasskeyRefusal refusal)
        {
            activity.Refused(refusal);
            _logger.PasskeySignInRefused(refusal);
            return (null, null, refusal);
        }
    }

    /// <summary>Checks the invite and the name of someone about to make a passkey, before their device makes one.</summary>
    /// <returns>
    /// The two, or why they cannot join with them. Good now is not good later: the save decides. No invite and no refusal is the registry's first
    /// account, which needs none (ADR 0020).
    /// </returns>
    public async Task<(InviteCode? Invite, AccountName? Name, JoinRefusal? Refusal)> CheckJoinAsync(string? invite, string? name, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<PasskeyService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Account);
        try
        {
            InviteCode? code = null;
            if (!(_accounts.MayJoinWithoutInvite(invite) && await _accounts.AwaitsFirstAccountAsync(cancellationToken)))
            {
                (code, var refusal) = await _invites.CheckAsync(invite, cancellationToken);
                if (code is null)
                    return Refused(null, refusal!.Value);
            }
            if (AccountName.Read(name) is not { } chosen)
                return Refused(code, JoinRefusal.NameInvalid);
            if (await _accounts.IsNameTakenAsync(chosen, cancellationToken))
                return Refused(code, JoinRefusal.NameTaken);
            activity.Outcome(ProtostarOutcome.Ok);
            return (code, chosen, null);
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }

        (InviteCode?, AccountName?, JoinRefusal?) Refused(InviteCode? code, JoinRefusal refusal)
        {
            activity.Refused(refusal);
            return (code, null, refusal);
        }
    }

    /// <summary>Begins making a passkey for a new account, sealing the invite and the name into the browser with the ceremony. Reads no database.</summary>
    /// <returns>The options for <c>navigator.credentials.create</c>, as JSON, or why it cannot begin: an invite or a name this registry cannot take.</returns>
    public async Task<(string? Options, JoinRefusal? Refusal)> BeginJoinAsync(HttpContext context, string? invite, string? name)
    {
        using var activity = ProtostarTelemetry.StartService<PasskeyService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Passkey);
        try
        {
            // No invite at all goes on for the registry's first account, which the save decides.
            var code = InviteCode.Read(invite, _tags);
            JoinRefusal? refusal = code is null && !_accounts.MayJoinWithoutInvite(invite) ? JoinRefusal.InviteUnknown
                : AccountName.Read(name) is null ? JoinRefusal.NameInvalid
                : null;
            if (refusal is { } refused)
            {
                activity.Refused(refused);
                return (null, refused);
            }

            // The account's id is chosen now, sealed into the state as the passkey's user handle, and is the id the account gets.
            var handle = PasskeyHandle.Of(Guid.NewGuid(), _tags);
            var options = await _ceremonies.BeginJoinAsync(context, handle, AccountName.Read(name)!, code);
            activity.Outcome(ProtostarOutcome.Ok);
            return (options, null);
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    /// <summary>Finishes joining: the new account with its first passkey, or why none was made, with what to try again with.</summary>
    /// <param name="context">The request, which brings the ceremony's sealed state.</param>
    /// <param name="credentialJson">The browser's answer, the <c>PublicKeyCredential</c> as JSON.</param>
    public async Task<PasskeyJoin> FinishJoinAsync(HttpContext context, string? credentialJson)
    {
        using var activity = ProtostarTelemetry.StartService<PasskeyService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Account);
        try
        {
            if (_ceremonies.Open(context, PasskeyPurpose.Join) is not { Invite: { } invite, Name: { } typed } ceremony || AccountName.Read(typed) is not { } name)
                return Refused(new PasskeyJoin(null, PasskeyRefusal.CeremonyOver, null, null, null));

            var made = credentialJson is { Length: <= PasskeyAnswer.LongestJson }
                ? await _ceremonies.VerifyCreationAsync(context, ceremony, credentialJson)
                : null;
            if (made is not { Succeeded: true })
                return Refused(new PasskeyJoin(null, PasskeyRefusal.NotVerified, null, invite, name.Value));

            // The handle came from the sealed state, which only this registry makes.
            var accountId = PasskeyHandle.Read(made.UserEntity.Id, _tags) ?? throw new InvalidOperationException("The sealed state holds a handle the registry did not make.");
            var passkey = new VerifiedPasskey(made.Passkey.CredentialId, made.Passkey.PublicKey, made.Passkey.SignCount, made.Passkey.Transports ?? [],
                made.Passkey.IsBackupEligible, made.Passkey.IsBackedUp);
            var joined = await _accounts.JoinWithPasskeyAsync(accountId, name, invite, passkey, ceremony.BegunAt, context.RequestAborted);
            if (joined.User is not { } account)
                return Refused(new PasskeyJoin(null, null, joined.Refusal, invite, name.Value));

            activity.Owner(account.Id).Outcome(ProtostarOutcome.Created);
            return new PasskeyJoin(account, null, null, null, null, joined.RecoveryCodes, joined.PasskeyId);
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }

        PasskeyJoin Refused(PasskeyJoin refused)
        {
            _ = refused.Refusal is { } refusal ? activity.Refused(refusal) : activity.Refused(refused.JoinRefusal!.Value);
            _logger.PasskeyJoinRefused(refused.Refusal?.ToString() ?? refused.JoinRefusal!.Value.ToString());
            return refused;
        }
    }
}

/// <summary>Why a passkey ceremony signed nobody in and made no account.</summary>
public enum PasskeyRefusal
{
    /// <summary>The browser brought no state of a ceremony for this, or one that is too old, was used, or was changed.</summary>
    CeremonyOver,

    /// <summary>The answer names no passkey this registry has.</summary>
    Unknown,

    /// <summary>The answer did not verify against the ceremony and the passkey.</summary>
    NotVerified,

    /// <summary>The passkey verified, and an administrator closed its account (ADR 0022).</summary>
    AccountClosed,
}

/// <summary>How joining with a passkey ended.</summary>
/// <param name="Account">The new account, or <c>null</c>.</param>
/// <param name="Refusal">Why the ceremony failed, or <c>null</c>.</param>
/// <param name="JoinRefusal">Why the ceremony's passkey made no account, or <c>null</c>.</param>
/// <param name="Invite">The invite, to try again with when the ceremony's state was read.</param>
/// <param name="Name">The name, likewise.</param>
/// <param name="RecoveryCodes">The new account's recovery codes, to show once, or <c>null</c>.</param>
/// <param name="PasskeyId">The new account's passkey, or <c>null</c>.</param>
public sealed record PasskeyJoin(
    User? Account, PasskeyRefusal? Refusal, JoinRefusal? JoinRefusal, string? Invite, string? Name,
    IReadOnlyList<RecoverySecret>? RecoveryCodes = null, Guid? PasskeyId = null);
