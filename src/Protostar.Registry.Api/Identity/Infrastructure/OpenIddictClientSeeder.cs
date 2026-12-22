using Microsoft.EntityFrameworkCore;
using Npgsql;
using OpenIddict.Abstractions;
using Protostar.Registry.Api.Infrastructure;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Protostar.Registry.Api.Identity;

/// <summary>Seeds the registry's own public OAuth clients on startup, each only if it is absent.</summary>
/// <remarks>
/// <para>
/// Both are native, public clients (no secret) that sign in with Authorization Code + PKCE over a loopback redirect (RFC 8252).
/// OpenIddict special-cases loopback redirect URIs and ignores the port at validation time, so a client may listen on any
/// ephemeral port of <c>127.0.0.1</c> or <c>localhost</c>. Consent is implicit: the user signs in to their own registry.
/// </para>
/// <para>
/// <c>protostar-cli</c> is the CLI. <c>protostar-mcp</c> is for an MCP client that signs in to <c>/mcp</c> with the browser
/// (ADR 0007), such as <c>claude mcp add --transport http --client-id protostar-mcp</c>. It may ask for <c>registry:read</c> as
/// well as <c>registry</c>, and its tokens are for <c>/mcp</c> because the client sends <c>resource</c>. A client the registry
/// did not seed (claude.ai, with an <c>https</c> redirect) signs in by its Client ID Metadata Document and is shown the consent page
/// (<see cref="ClientMetadataDocumentClients"/>, story 10.13).
/// </para>
/// </remarks>
public sealed class OpenIddictClientSeeder : IHostedService
{
    public const string CliClientId = "protostar-cli";

    public const string McpClientId = "protostar-mcp";

    private readonly IServiceProvider _services;

    public OpenIddictClientSeeder(IServiceProvider services) => _services = services;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        using var scope = _services.CreateScope();
        await SeedAsync(scope.ServiceProvider, cancellationToken);
    }

    /// <summary>Seeds the clients that are absent, and gives a seeded one a permission it lacks: one read each, and nothing written once they are as they should be.</summary>
    /// <remarks>A registry from before ADR 0021 has <c>protostar-cli</c> without <see cref="RegistryAuthorization.AdminScope"/>; its next start adds it.</remarks>
    /// <remarks>Also run by <see cref="Infrastructure.StartupGate"/>, in place of the hosted service, when the startup checks wait for the first use.</remarks>
    /// <param name="scope">The services of a scope: its application manager and the <see cref="RegistryDbContext"/> the manager writes through.</param>
    internal static async Task SeedAsync(IServiceProvider scope, CancellationToken cancellationToken)
    {
        var manager = scope.GetRequiredService<IOpenIddictApplicationManager>();
        var db = scope.GetRequiredService<RegistryDbContext>();
        await SeedAsync(manager, db, LoopbackClient(CliClientId, "protostar CLI", RegistryAuthorization.FullScope, RegistryAuthorization.AdminScope),
            cancellationToken);
        await SeedAsync(manager, db,
            LoopbackClient(McpClientId, "MCP client (Claude Code and others)", RegistryAuthorization.FullScope, RegistryAuthorization.ReadScope),
            cancellationToken);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private static async Task SeedAsync(
        IOpenIddictApplicationManager manager, RegistryDbContext db, OpenIddictApplicationDescriptor client, CancellationToken cancellationToken)
    {
        if (await manager.FindByClientIdAsync(client.ClientId!, cancellationToken) is not { } existing)
        {
            // Another instance, starting at the same moment, may create it first (registry#317). It seeds it as this build does, or as an
            // older build did, which the next start completes.
            try
            {
                await db.RacingAsync(async () => await manager.CreateAsync(client, cancellationToken));
            }
            catch (OpenIddictExceptions.ValidationException)
            {
                // OpenIddict found the client id taken. The descriptors here are fixed and otherwise valid, so that is the only check they fail.
            }
            catch (DbUpdateException exception) when (exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
            {
                // The unique index on the client id found it taken. The client that failed is still tracked as added; forget it, so the next
                // save does not try to insert it again.
                db.ChangeTracker.Clear();
            }

            return;
        }

        var seeded = new OpenIddictApplicationDescriptor();
        await manager.PopulateAsync(seeded, existing, cancellationToken);
        var missing = client.Permissions.Except(seeded.Permissions, StringComparer.Ordinal).ToList();
        if (missing.Count == 0)
            return;

        seeded.Permissions.UnionWith(missing);
        try
        {
            await manager.UpdateAsync(existing, seeded, cancellationToken);
        }
        catch (OpenIddictExceptions.ConcurrencyException)
        {
            // Another instance, starting at the same moment, changed it first, with the same permissions.
        }
    }

    private static OpenIddictApplicationDescriptor LoopbackClient(string clientId, string displayName, params string[] registryScopes)
    {
        var client = new OpenIddictApplicationDescriptor
        {
            ClientId = clientId,
            ClientType = ClientTypes.Public,
            ApplicationType = ApplicationTypes.Native,
            ConsentType = ConsentTypes.Implicit,
            DisplayName = displayName,
            RedirectUris =
            {
                new Uri("http://127.0.0.1/callback"),
                new Uri("http://localhost/callback"),
            },
            Permissions =
            {
                Permissions.Endpoints.Authorization,
                Permissions.Endpoints.Token,
                Permissions.Endpoints.EndSession,
                Permissions.GrantTypes.AuthorizationCode,
                Permissions.GrantTypes.RefreshToken,
                Permissions.ResponseTypes.Code,
                Permissions.Scopes.Email,
                Permissions.Scopes.Profile,
            },
            Requirements =
            {
                Requirements.Features.ProofKeyForCodeExchange,
            },
        };
        foreach (var scope in registryScopes)
            client.Permissions.Add(Permissions.Prefixes.Scope + scope);
        return client;
    }
}
