using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;
using Protostar.Registry.Api.Infrastructure;

namespace Protostar.Registry.Api.Identity;

/// <summary>What a passkey ceremony is for. Its state is sealed for that purpose and opens for no other.</summary>
public enum PasskeyPurpose
{
    /// <summary>Making an account and its first passkey, with an invite.</summary>
    Join,

    /// <summary>Signing in with a passkey the registry knows.</summary>
    SignIn,

    /// <summary>Adding a passkey to the account a browser is signed in to, on its account page.</summary>
    Add,
}

/// <summary>A ceremony whose sealed state this browser brought back, within its lifetime.</summary>
/// <param name="BegunAt">When it began, in whole milliseconds.</param>
/// <param name="State">ASP.NET Core's own state: the challenge, and for joining the user handle.</param>
/// <param name="Invite">The invite's code, when joining; empty for the registry's first account, which needs none (ADR 0020).</param>
/// <param name="Name">The name chosen, when joining.</param>
/// <param name="Account">The account the passkey is for, when adding one.</param>
public sealed record PasskeyCeremony(DateTimeOffset BegunAt, string State, string? Invite, string? Name, Guid? Account = null);

/// <summary>Runs ASP.NET Core Identity's passkey checks (<see cref="IPasskeyHandler{TUser}"/>) and keeps their state sealed in the browser (ADR 0017 section 7).</summary>
/// <remarks>
/// <para>
/// The handler leaves its state to the caller, and Microsoft warns that whoever can change it can attach their passkey to another account.
/// So it goes to the browser sealed with Data Protection, for one <see cref="PasskeyPurpose"/>, in an <c>HttpOnly</c>, <c>Secure</c>,
/// <c>SameSite=Strict</c> cookie of a name only this host can set (<c>__Host-</c>), which lasts <see cref="Lifetime"/>. The time it began is
/// sealed with it and checked here, not by the cookie's expiry, which the browser keeps. The cookie is removed as the answer arrives, whatever
/// the answer is. Nothing is kept on the server, so any instance finishes what another began, and beginning reads no database: with
/// <see cref="SignInKey"/> not even the Data Protection keys.
/// </para>
/// <para>
/// The handler is given a store of its own for each ceremony (<see cref="CeremonyUserStore"/>), holding only what the caller looked up, so it
/// never reads the database itself. It would otherwise turn a failure of the database into a refused passkey.
/// </para>
/// </remarks>
public sealed class PasskeyCeremonies
{
    /// <summary>How long a ceremony's state opens after it began.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);

    // Shorter than the state's lifetime, so a browser gives up on the prompt before its state could no longer open.
    private static readonly TimeSpan PromptTimeout = TimeSpan.FromMinutes(4);

    private readonly IDataProtectionProvider _protection;
    private readonly TimeProvider _time;
    private readonly IOptions<IdentityPasskeyOptions>? _options;
    private readonly IServiceProvider _services;

    /// <param name="protection">What seals the state.</param>
    /// <param name="settings">Where passkeys belong. On a registry that does not offer them, every ceremony throws.</param>
    /// <param name="services">The host's services, for a <see cref="TimeProvider"/> if there is one.</param>
    public PasskeyCeremonies(IDataProtectionProvider protection, SignInSettings settings, IServiceProvider services)
    {
        _protection = protection;
        _services = services;
        _time = services.GetService<TimeProvider>() ?? TimeProvider.System;
        if (settings.Passkeys is not { } site)
            return;
        _options = Options.Create(new IdentityPasskeyOptions
        {
            ServerDomain = site.RpId,
            UserVerificationRequirement = "required",
            ResidentKeyRequirement = "required",
            AuthenticatorTimeout = PromptTimeout,
            // Only the registry's own pages, at its own address, and not inside another site's frame.
            ValidateOrigin = context => ValueTask.FromResult(
                !context.CrossOrigin && context.TopOrigin is null && string.Equals(context.Origin, site.Origin, StringComparison.Ordinal)),
        });
    }

    /// <summary>The name of the cookie a purpose's state travels in.</summary>
    public static string CookieName(PasskeyPurpose purpose) => purpose switch
    {
        PasskeyPurpose.Join => "__Host-protostar.passkey-join",
        PasskeyPurpose.Add => "__Host-protostar.passkey-add",
        _ => "__Host-protostar.passkey-sign-in",
    };

    /// <summary>Begins making a passkey whose user handle is <paramref name="handle"/>, and gives the browser its sealed state.</summary>
    /// <param name="context">The request.</param>
    /// <param name="handle">The passkey's user handle.</param>
    /// <param name="name">The name chosen.</param>
    /// <param name="invite">The invite, or <c>null</c> for the registry's first account, sealed as an empty one.</param>
    /// <returns>The options to pass to <c>navigator.credentials.create</c>, as JSON.</returns>
    public async Task<string> BeginJoinAsync(HttpContext context, string handle, AccountName name, InviteCode? invite)
    {
        using var manager = Manager(new CeremonyUserStore(null, null, []));
        var options = await Handler(manager).MakeCreationOptionsAsync(new PasskeyUserEntity { Id = handle, Name = name.Value, DisplayName = name.Value }, context);
        Seal(context, PasskeyPurpose.Join, options.AttestationState, invite?.Value ?? "", name.Value);
        return options.CreationOptionsJson;
    }

    /// <summary>Begins making another passkey for <paramref name="account"/>, which has <paramref name="passkeys"/>, and gives the browser its sealed state.</summary>
    /// <returns>The options to pass to <c>navigator.credentials.create</c>, as JSON. They name the passkeys it has, so a device that holds one makes none.</returns>
    public async Task<string> BeginAddAsync(HttpContext context, string handle, User account, IReadOnlyList<Passkey> passkeys)
    {
        using var manager = Manager(new CeremonyUserStore(handle, account, passkeys));
        var options = await Handler(manager).MakeCreationOptionsAsync(new PasskeyUserEntity { Id = handle, Name = account.Login, DisplayName = account.Login }, context);
        Seal(context, PasskeyPurpose.Add, options.AttestationState, null, null, account.Id);
        return options.CreationOptionsJson;
    }

    /// <summary>Begins a sign-in with any passkey of the registry's, and gives the browser its sealed state.</summary>
    /// <returns>The options to pass to <c>navigator.credentials.get</c>, as JSON.</returns>
    public async Task<string> BeginSignInAsync(HttpContext context)
    {
        using var manager = Manager(new CeremonyUserStore(null, null, []));
        var options = await Handler(manager).MakeRequestOptionsAsync(null, context);
        Seal(context, PasskeyPurpose.SignIn, options.AssertionState, null, null);
        return options.RequestOptionsJson;
    }

    /// <summary>The ceremony for <paramref name="purpose"/> this browser began, and removes its state from the browser; <c>null</c> when there is none that opens.</summary>
    /// <remarks>None: never begun here, begun for the other purpose, by another registry, too long ago, used already, or changed.</remarks>
    public PasskeyCeremony? Open(HttpContext context, PasskeyPurpose purpose)
    {
        var name = CookieName(purpose);
        var sealedState = context.Request.Cookies[name];
        context.Response.Cookies.Delete(name, CookieOptions());
        if (string.IsNullOrEmpty(sealedState))
            return null;

        Sealed? opened;
        try
        {
            opened = JsonSerializer.Deserialize<Sealed>(Protector(purpose).Unprotect(sealedState));
        }
        catch (Exception exception) when (exception is CryptographicException or FormatException or JsonException)
        {
            // The keys could not be read, so whether it opens is not known: StartupGate answers, as it does for a cookie.
            if (context.Features.Get<StartupRefusal>() is { } refusal)
                throw new StartupRefusedException(refusal);
            return null;
        }

        if (opened is null)
            return null;
        var begunAt = DateTimeOffset.FromUnixTimeMilliseconds(opened.BegunAt);
        var age = _time.GetUtcNow() - begunAt;
        return age < TimeSpan.Zero || age > Lifetime ? null : new PasskeyCeremony(begunAt, opened.State, opened.Invite, opened.Name, opened.Account);
    }

    /// <summary>Checks the browser's answer to a join ceremony: a new passkey, made for the handle and challenge of <paramref name="ceremony"/>, here.</summary>
    public async Task<PasskeyAttestationResult> VerifyCreationAsync(HttpContext context, PasskeyCeremony ceremony, string credentialJson)
    {
        // Nobody has it: whether anybody does is decided by the save, which the credential id is unique in.
        using var manager = Manager(new CeremonyUserStore(null, null, []));
        return await Handler(manager).PerformAttestationAsync(new PasskeyAttestationContext
        {
            HttpContext = context,
            CredentialJson = credentialJson,
            AttestationState = ceremony.State,
        });
    }

    /// <summary>Checks the browser's answer to a sign-in ceremony against the passkey of <paramref name="account"/> it names.</summary>
    public async Task<PasskeyAssertionResult<User>> VerifySignInAsync(
        HttpContext context, PasskeyCeremony ceremony, string credentialJson, string handle, User account, Passkey passkey)
    {
        using var manager = Manager(new CeremonyUserStore(handle, account, [passkey]));
        return await Handler(manager).PerformAssertionAsync(new PasskeyAssertionContext
        {
            HttpContext = context,
            CredentialJson = credentialJson,
            AssertionState = ceremony.State,
        });
    }

    private PasskeyHandler<User> Handler(UserManager<User> manager) =>
        new(manager, _options ?? throw new InvalidOperationException("This registry does not offer passkeys."));

    private UserManager<User> Manager(CeremonyUserStore store) => new(
        store, Options.Create(new IdentityOptions()), new PasswordHasher<User>(), [], [], new UpperInvariantLookupNormalizer(), new IdentityErrorDescriber(),
        _services, Microsoft.Extensions.Logging.Abstractions.NullLogger<UserManager<User>>.Instance);

    private void Seal(HttpContext context, PasskeyPurpose purpose, string state, string? invite, string? name, Guid? account = null)
    {
        var begunAt = _time.GetUtcNow().ToUnixTimeMilliseconds();
        var value = Protector(purpose).Protect(JsonSerializer.Serialize(new Sealed(begunAt, state, invite, name, account)));
        var options = CookieOptions();
        options.MaxAge = Lifetime;
        context.Response.Cookies.Append(CookieName(purpose), value, options);
    }

    // The purpose is part of what seals it: a join's state does not open as a sign-in's, nor the other way round.
    private IDataProtector Protector(PasskeyPurpose purpose) => _protection.CreateProtector("Protostar.Registry.Passkeys", purpose.ToString(), "v1");

    private static CookieOptions CookieOptions() => new() { HttpOnly = true, Secure = true, SameSite = SameSiteMode.Strict, Path = "/", IsEssential = true };

    private sealed record Sealed(long BegunAt, string State, string? Invite, string? Name, Guid? Account = null);
}
