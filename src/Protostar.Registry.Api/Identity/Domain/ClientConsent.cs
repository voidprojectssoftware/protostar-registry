using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Protostar.Registry.Api.Identity;

/// <summary>The rules of a user's consent to a client the registry did not seed: when it is needed, and what each scope means.</summary>
/// <remarks>
/// A consent is remembered per user and client, as the scopes the user approved. A sign-in is let through without the page only
/// when one remembered consent covers every scope it asks for, so a client that asks for more (a read-only client stepping up to
/// <c>registry</c>) is shown the page again, and a client never approved always is.
/// </remarks>
public static class ClientConsent
{
    /// <summary>Whether a sign-in asking for <paramref name="requested"/> must be shown the consent page.</summary>
    /// <param name="approved">The scopes of each consent the user gave this client and has not revoked.</param>
    /// <param name="requested">The scopes the sign-in asks for.</param>
    /// <param name="promptConsent">Whether the client asked for the page with <c>prompt=consent</c>.</param>
    public static bool Required(IEnumerable<IReadOnlyCollection<string>> approved, IReadOnlyCollection<string> requested, bool promptConsent) =>
        promptConsent || !approved.Any(scopes => requested.All(scopes.Contains));

    /// <summary>The scopes a new consent records: what is asked now and what was approved before, so the newest consent covers both.</summary>
    public static IReadOnlyList<string> Approve(IEnumerable<IReadOnlyCollection<string>> approved, IEnumerable<string> requested) =>
        [.. approved.SelectMany(s => s).Concat(requested).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];

    /// <summary>What <paramref name="scope"/> lets a client do, in words for the consent page.</summary>
    public static string Describe(string scope) => scope switch
    {
        RegistryAuthorization.ReadScope => "Read your skills, agents, memory, sessions, clusters and configuration, with secrets redacted.",
        RegistryAuthorization.FullScope => "Read and change everything in your registry, including deleting skills, agents, memory and sessions.",
        Scopes.OfflineAccess => "Stay signed in: renew its access without asking you again, until you revoke it here.",
        Scopes.OpenId => "Learn which registry account you are.",
        Scopes.Profile => "See your name and login.",
        Scopes.Email => "See your email address.",
        _ => scope,
    };
}
