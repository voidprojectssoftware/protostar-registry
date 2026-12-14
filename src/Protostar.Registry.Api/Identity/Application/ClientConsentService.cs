using System.Collections.Immutable;
using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using OpenIddict.Abstractions;
using Protostar.Registry.Api.Infrastructure;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Protostar.Registry.Api.Identity;

/// <summary>A user's consents to the clients the registry did not seed: whether one is needed, giving one, listing and revoking them.</summary>
/// <remarks>
/// A consent is an OpenIddict permanent authorization for the user and the client, holding the approved scopes. Codes and refresh
/// tokens issued after the page are tied to it, so revoking it revokes them, and <c>/mcp</c> refuses an access token whose
/// authorization was revoked (<c>McpTokenHandler</c>). The seeded clients (<c>protostar-cli</c>, <c>protostar-mcp</c>) keep
/// implicit consent and never appear here.
/// </remarks>
public sealed class ClientConsentService
{
    private readonly IOpenIddictApplicationManager _applications;
    private readonly IOpenIddictAuthorizationManager _authorizations;
    private readonly IOpenIddictTokenManager _tokens;
    private readonly RegistryDbContext _db;

    public ClientConsentService(
        IOpenIddictApplicationManager applications, IOpenIddictAuthorizationManager authorizations, IOpenIddictTokenManager tokens, RegistryDbContext db)
    {
        _applications = applications;
        _authorizations = authorizations;
        _tokens = tokens;
        _db = db;
    }

    /// <summary>The client a sign-in names, as the consent page shows it; <c>null</c> for a seeded client, which needs no consent.</summary>
    public async Task<ConsentClient?> ClientNeedingConsentAsync(string clientId, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<ClientConsentService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.ClientConsent);
        try
        {
            var result = await FindClientNeedingConsentAsync(clientId, cancellationToken);
            activity.Outcome(result is null ? ProtostarOutcome.Skipped : ProtostarOutcome.Ok);
            return result;
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    private async Task<ConsentClient?> FindClientNeedingConsentAsync(string clientId, CancellationToken cancellationToken)
    {
        if (await _applications.FindByClientIdAsync(clientId, cancellationToken) is not { } application ||
            await _applications.GetConsentTypeAsync(application, cancellationToken) != ConsentTypes.Explicit)
            return null;

        var redirects = await _applications.GetRedirectUrisAsync(application, cancellationToken);
        return new ConsentClient(
            (await _applications.GetIdAsync(application, cancellationToken))!,
            clientId,
            await _applications.GetDisplayNameAsync(application, cancellationToken) ?? clientId,
            new Uri(clientId).IdnHost,
            redirects.All(r => ClientMetadataDocument.IsLoopback(new Uri(r))));
    }

    /// <summary>The consent that already covers <paramref name="requested"/>, or <c>null</c> when the page must be shown.</summary>
    public async Task<string?> CoveringConsentAsync(
        Guid userId, ConsentClient client, IReadOnlyCollection<string> requested, bool promptConsent, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<ClientConsentService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.ClientConsent).Owner(userId);
        try
        {
            var result = await FindCoveringConsentAsync(userId, client, requested, promptConsent, cancellationToken);
            activity.Outcome(result is null ? ProtostarOutcome.Skipped : ProtostarOutcome.Ok);
            return result;
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    private async Task<string?> FindCoveringConsentAsync(
        Guid userId, ConsentClient client, IReadOnlyCollection<string> requested, bool promptConsent, CancellationToken cancellationToken)
    {
        var approved = await ApprovedAsync(userId, client, cancellationToken);
        if (ClientConsent.Required(approved.Select(a => a.Scopes), requested, promptConsent))
            return null;
        return approved.First(a => requested.All(a.Scopes.Contains)).Id;
    }

    /// <summary>Records that the user approved <paramref name="requested"/> for the client, and returns the consent the sign-in is tied to.</summary>
    public async Task<string> ApproveAsync(
        Guid userId, ConsentClient client, IReadOnlyCollection<string> requested, ClaimsIdentity identity, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<ClientConsentService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.ClientConsent).Owner(userId);
        try
        {
            var result = await ApproveConsentAsync(userId, client, requested, identity, cancellationToken);
            activity.Outcome(ProtostarOutcome.Created);
            return result;
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    private async Task<string> ApproveConsentAsync(
        Guid userId, ConsentClient client, IReadOnlyCollection<string> requested, ClaimsIdentity identity, CancellationToken cancellationToken)
    {
        var approved = await ApprovedAsync(userId, client, cancellationToken);
        var scopes = ClientConsent.Approve(approved.Select(a => a.Scopes), requested);
        var authorization = await _authorizations.CreateAsync(
            identity, userId.ToString(), client.ApplicationId, AuthorizationTypes.Permanent, [.. scopes], cancellationToken);
        return (await _authorizations.GetIdAsync(authorization, cancellationToken))!;
    }

    /// <summary>The clients <paramref name="caller"/> has approved and not revoked, newest approval first.</summary>
    public async Task<IReadOnlyList<ClientConsentView>> ListAsync(RegistryCaller caller, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<ClientConsentService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.ClientConsent).Caller(caller);
        try
        {
            var result = await ListConsentsAsync(caller, cancellationToken);
            activity.Items(result.Count).Outcome(ProtostarOutcome.Ok);
            return result;
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    private async Task<IReadOnlyList<ClientConsentView>> ListConsentsAsync(RegistryCaller caller, CancellationToken cancellationToken)
    {
        var byClient = new Dictionary<string, (List<string> Scopes, DateTimeOffset? At)>(StringComparer.Ordinal);
        await foreach (var authorization in _authorizations.FindBySubjectAsync(caller.UserId.ToString(), cancellationToken))
        {
            if (!await _authorizations.HasTypeAsync(authorization, AuthorizationTypes.Permanent, cancellationToken) ||
                !await _authorizations.HasStatusAsync(authorization, Statuses.Valid, cancellationToken) ||
                await _authorizations.GetApplicationIdAsync(authorization, cancellationToken) is not { } applicationId)
                continue;

            var at = await _authorizations.GetCreationDateAsync(authorization, cancellationToken);
            var scopes = await _authorizations.GetScopesAsync(authorization, cancellationToken);
            var entry = byClient.GetValueOrDefault(applicationId, ([], null));
            entry.Scopes.AddRange(scopes.Except(entry.Scopes));
            byClient[applicationId] = (entry.Scopes, entry.At is { } seen && seen > at ? seen : at);
        }

        var views = new List<ClientConsentView>();
        foreach (var (applicationId, (scopes, at)) in byClient)
        {
            if (await _applications.FindByIdAsync(applicationId, cancellationToken) is not { } application ||
                await _applications.GetClientIdAsync(application, cancellationToken) is not { } clientId)
                continue;
            views.Add(new ClientConsentView(
                applicationId, clientId, await _applications.GetDisplayNameAsync(application, cancellationToken) ?? clientId,
                Uri.TryCreate(clientId, UriKind.Absolute, out var url) ? url.IdnHost : clientId,
                [.. scopes.Order(StringComparer.Ordinal)], at));
        }

        return [.. views.OrderByDescending(v => v.ApprovedAt)];
    }

    /// <summary>Revokes every consent <paramref name="caller"/> gave the client <paramref name="applicationId"/> (an id <see cref="ListAsync"/> gives) and every token issued under them; false when there was none.</summary>
    public async Task<bool> RevokeAsync(RegistryCaller caller, string applicationId, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<ClientConsentService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.ClientConsent, id: Guid.TryParse(applicationId, out var id) ? id : null).Caller(caller);
        try
        {
            var result = await RevokeConsentsAsync(caller, applicationId, cancellationToken);
            _ = result ? activity.Outcome(ProtostarOutcome.Ok) : activity.Refused("not-found");
            return result;
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    private async Task<bool> RevokeConsentsAsync(RegistryCaller caller, string applicationId, CancellationToken cancellationToken)
    {
        var revoked = false;
        var consents = new List<object>();
        await foreach (var authorization in _authorizations.FindAsync(
            caller.UserId.ToString(), applicationId, Statuses.Valid, AuthorizationTypes.Permanent, scopes: null, cancellationToken))
            consents.Add(authorization);

        foreach (var authorization in consents)
        {
            revoked |= await _authorizations.TryRevokeAsync(authorization, cancellationToken);
            await _tokens.RevokeByAuthorizationIdAsync((await _authorizations.GetIdAsync(authorization, cancellationToken))!, cancellationToken);
        }

        return revoked;
    }

    /// <summary>The registry user a browser signed in as, by the GitHub id its sign-in carries; <c>null</c> before their first sign-in to a client.</summary>
    public async Task<Guid?> UserForBrowserAsync(string gitHubId, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<ClientConsentService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.ClientConsent);
        try
        {
            var userId = await _db.Users.Where(u => u.GitHubId == gitHubId).Select(u => (Guid?)u.Id).FirstOrDefaultAsync(cancellationToken);
            if (userId is { } known)
                activity.Owner(known).Outcome(ProtostarOutcome.Ok);
            else
                activity.Outcome(ProtostarOutcome.Skipped);
            return userId;
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    private async Task<List<(string Id, IReadOnlyCollection<string> Scopes)>> ApprovedAsync(
        Guid userId, ConsentClient client, CancellationToken cancellationToken)
    {
        var approved = new List<(string, IReadOnlyCollection<string>)>();
        await foreach (var authorization in _authorizations.FindAsync(
            userId.ToString(), client.ApplicationId, Statuses.Valid, AuthorizationTypes.Permanent, scopes: null, cancellationToken))
        {
            approved.Add(((await _authorizations.GetIdAsync(authorization, cancellationToken))!,
                (await _authorizations.GetScopesAsync(authorization, cancellationToken)).ToHashSet(StringComparer.Ordinal)));
        }

        return approved;
    }
}

/// <summary>A client the user must approve before it signs in: what the consent page names.</summary>
/// <param name="ApplicationId">The client's row in the applications table.</param>
/// <param name="ClientId">Its metadata document URL.</param>
/// <param name="Name">The name it gives itself. Self-asserted.</param>
/// <param name="Host">The host of its URL: who it is, as far as anyone can check.</param>
/// <param name="LoopbackOnly">Whether it is only ever sent to the user's computer, so any local program could claim to be it.</param>
public sealed record ConsentClient(string ApplicationId, string ClientId, string Name, string Host, bool LoopbackOnly);

/// <summary>A client the user approved.</summary>
/// <param name="Id">The client's id here, to revoke it by.</param>
/// <param name="ClientId">Its metadata document URL.</param>
/// <param name="Name">The name it gives itself.</param>
/// <param name="Host">The host of its URL.</param>
/// <param name="Scopes">Every scope approved for it.</param>
/// <param name="ApprovedAt">When it was last approved.</param>
public sealed record ClientConsentView(string Id, string ClientId, string Name, string Host, IReadOnlyList<string> Scopes, DateTimeOffset? ApprovedAt);
