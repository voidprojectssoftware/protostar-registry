using Microsoft.Extensions.Options;
using OpenIddict.Abstractions;
using OpenIddict.Server;
using static OpenIddict.Abstractions.OpenIddictConstants;
using static OpenIddict.Server.OpenIddictServerEvents;

namespace Protostar.Registry.Api.Identity;

/// <summary>Lets a client the registry did not seed sign in by naming its metadata document URL as its <c>client_id</c> (ADR 0007, #135).</summary>
/// <remarks>
/// <para>
/// OpenIddict knows clients only from its applications table, and its tokens and authorizations refer to a row there. So when an
/// authorization request names a URL, this handler fetches the document first and writes what it says into the client's row:
/// its name, its redirect URIs, and the fixed shape every such client gets (public, PKCE, the code flow, explicit consent, the
/// two registry scopes). OpenIddict's own checks then run unchanged against that row: the exact redirect URI match (a loopback
/// one with any port, RFC 8252), PKCE, the scopes. One row per client URL, not per sign-in: claude.ai is one row for every user.
/// </para>
/// <para>
/// The document is fetched only at the authorization endpoint. Codes and refresh tokens are exchanged against the row as it
/// stands, so a client whose server is down keeps its users signed in, and a document that changes takes effect at the next
/// sign-in. <c>ClientMetadataDocuments:Enabled</c> false turns all of this off: a URL is then an unknown client.
/// </para>
/// </remarks>
public sealed class ClientMetadataDocumentClients : IOpenIddictServerHandler<ValidateAuthorizationRequestContext>
{
    /// <summary>Runs after OpenIddict has checked that a <c>client_id</c> is present, before it looks the client up.</summary>
    public static OpenIddictServerHandlerDescriptor Descriptor { get; } =
        OpenIddictServerHandlerDescriptor.CreateBuilder<ValidateAuthorizationRequestContext>()
            .UseScopedHandler<ClientMetadataDocumentClients>()
            .SetOrder(OpenIddictServerHandlers.Authentication.ValidateClientIdParameter.Descriptor.Order + 1)
            .SetType(OpenIddictServerHandlerType.Custom)
            .Build();

    private readonly ClientMetadataDocumentFetcher _fetcher;
    private readonly IOpenIddictApplicationManager _applications;
    private readonly ClientMetadataDocumentOptions _options;

    public ClientMetadataDocumentClients(
        ClientMetadataDocumentFetcher fetcher, IOpenIddictApplicationManager applications, IOptions<ClientMetadataDocumentOptions> options)
    {
        _fetcher = fetcher;
        _applications = applications;
        _options = options.Value;
    }

    public async ValueTask HandleAsync(ValidateAuthorizationRequestContext context)
    {
        if (!ClientMetadataDocument.IsUrl(context.ClientId))
            return;

        if (!_options.Enabled)
        {
            context.Reject(Errors.InvalidClient, "This registry does not accept clients by metadata document URL.");
            return;
        }

        if (!ClientMetadataDocument.TryParseUrl(context.ClientId!, _options.AllowPrivateAddresses, out var url, out var problem))
        {
            context.Reject(Errors.InvalidClient, problem);
            return;
        }

        var (document, fetchProblem) = await _fetcher.FetchAsync(url, context.CancellationToken);
        if (document is null)
        {
            context.Reject(Errors.InvalidClient, fetchProblem);
            return;
        }

        await SaveAsync(document, context.CancellationToken);
    }

    private async Task SaveAsync(ClientMetadataDocument document, CancellationToken cancellationToken)
    {
        var clientId = document.ClientId.AbsoluteUri;
        var existing = await _applications.FindByClientIdAsync(clientId, cancellationToken);
        var descriptor = Describe(document);
        if (existing is not null)
        {
            await _applications.UpdateAsync(existing, descriptor, cancellationToken);
            return;
        }

        try
        {
            await _applications.CreateAsync(descriptor, cancellationToken);
        }
        catch (Exception)
        {
            // Another sign-in by the same client may have created the row first: bring it up to this document, or fail as before.
            var created = await _applications.FindByClientIdAsync(clientId, cancellationToken);
            if (created is null)
                throw;
            await _applications.UpdateAsync(created, descriptor, cancellationToken);
        }
    }

    // Native when it may be sent to a loopback address, so OpenIddict ignores that address's port (RFC 8252); an https redirect is
    // matched exactly either way.
    private static OpenIddictApplicationDescriptor Describe(ClientMetadataDocument document)
    {
        var descriptor = new OpenIddictApplicationDescriptor
        {
            ClientId = document.ClientId.AbsoluteUri,
            ClientType = ClientTypes.Public,
            ApplicationType = document.RedirectUris.Any(ClientMetadataDocument.IsLoopback) ? ApplicationTypes.Native : ApplicationTypes.Web,
            ConsentType = ConsentTypes.Explicit,
            DisplayName = document.Name,
            Permissions =
            {
                Permissions.Endpoints.Authorization,
                Permissions.Endpoints.Token,
                Permissions.GrantTypes.AuthorizationCode,
                Permissions.ResponseTypes.Code,
                Permissions.Prefixes.Scope + RegistryAuthorization.ReadScope,
                Permissions.Prefixes.Scope + RegistryAuthorization.FullScope,
            },
            Requirements = { Requirements.Features.ProofKeyForCodeExchange },
        };
        if (document.RefreshTokens)
            descriptor.Permissions.Add(Permissions.GrantTypes.RefreshToken);
        foreach (var uri in document.RedirectUris)
            descriptor.RedirectUris.Add(uri);
        return descriptor;
    }
}

/// <summary>Says in the authorization server metadata what MCP clients check before they sign in: metadata documents, public clients, S256.</summary>
/// <remarks>
/// claude.ai uses a metadata document only when the metadata lists both <c>client_id_metadata_document_supported: true</c> and
/// <c>none</c> among <c>token_endpoint_auth_methods_supported</c>, and otherwise falls back to Dynamic Client Registration,
/// which the registry does not offer. Every client of this registry is public, so <c>none</c> is the only method listed.
/// </remarks>
public sealed class ClientMetadataDocumentDiscovery : IOpenIddictServerHandler<HandleConfigurationRequestContext>
{
    public static OpenIddictServerHandlerDescriptor Descriptor { get; } =
        OpenIddictServerHandlerDescriptor.CreateBuilder<HandleConfigurationRequestContext>()
            .UseSingletonHandler<ClientMetadataDocumentDiscovery>()
            .SetOrder(OpenIddictServerHandlers.Discovery.AttachAdditionalMetadata.Descriptor.Order + 1)
            .SetType(OpenIddictServerHandlerType.Custom)
            .Build();

    private readonly ClientMetadataDocumentOptions _options;

    public ClientMetadataDocumentDiscovery(IOptions<ClientMetadataDocumentOptions> options) => _options = options.Value;

    public ValueTask HandleAsync(HandleConfigurationRequestContext context)
    {
        context.TokenEndpointAuthenticationMethods.Clear();
        context.TokenEndpointAuthenticationMethods.Add(ClientAuthenticationMethods.None);
        if (_options.Enabled)
            context.Metadata["client_id_metadata_document_supported"] = true;
        return default;
    }
}
