namespace Protostar.Registry.Api.Identity;

/// <summary>An external identity provider the registry offers on its sign-in page.</summary>
/// <param name="Scheme">The ASP.NET Core authentication scheme name.</param>
/// <param name="DisplayName">Label shown on the sign-in button.</param>
/// <param name="Hint">Short token a client passes (e.g. <c>identity_provider=github</c>) to skip the chooser.</param>
public sealed record AuthProvider(string Scheme, string DisplayName, string Hint);

/// <summary>The identity providers this host offers, registered once in DI.</summary>
/// <remarks>
/// To add a provider, register its authentication handler in <see cref="SignInRegistration"/> and add an
/// entry here; the sign-in page and the provider-hint shortcut pick it up automatically. The list depends on
/// <see cref="SignInSettings"/> and the host environment only, and <see cref="SignInRegistration"/> registers the Development sign-in scheme
/// from <see cref="OffersDevelopmentSignIn"/>, so the page and the schemes cannot disagree.
/// </remarks>
public sealed class AuthProviders
{
    private static readonly AuthProvider GitHub = new(AuthEndpoints.GitHubScheme, "GitHub", SignInSettings.GitHub);

    private static readonly AuthProvider Passkey = new(PasskeySignInHandler.SchemeName, "a passkey", SignInSettings.Passkey);

    private static readonly AuthProvider Password = new(PasswordSignInHandler.SchemeName, "a password", SignInSettings.Password);

    private static readonly AuthProvider DevelopmentLocal =
        new(DevelopmentSignInHandler.SchemeName, "Local dev user (Development only)", "dev");

    // What SignIn__Providers can name.
    private static readonly AuthProvider[] Configurable = [GitHub, Passkey, Password];

    private AuthProviders(IReadOnlyList<AuthProvider> all) => All = all;

    /// <summary>The providers <paramref name="settings"/> lists, in that order, then the dev sign-in in Development only.</summary>
    public static AuthProviders For(SignInSettings settings, IHostEnvironment environment)
    {
        var all = settings.Providers.Select(hint => Configurable.Single(p => p.Hint == hint)).ToList();
        if (environment.IsDevelopment())
            all.Add(DevelopmentLocal);
        return new AuthProviders(all);
    }

    /// <summary>The providers offered on the sign-in page, in display order.</summary>
    public IReadOnlyList<AuthProvider> All { get; }

    /// <summary>Whether the <see cref="DevelopmentSignInHandler"/> provider (hint <c>dev</c>) is offered.</summary>
    public bool OffersDevelopmentSignIn => All.Contains(DevelopmentLocal);

    /// <summary>Whether GitHub is offered, so an account that belongs to a GitHub account can sign in with it.</summary>
    public bool OffersGitHub => All.Contains(GitHub);

    /// <summary>Whether passkeys are offered.</summary>
    public bool OffersPasskeys => All.Contains(Passkey);

    /// <summary>Whether the password the registry makes is offered (ADR 0017 section 2).</summary>
    public bool OffersPassword => All.Contains(Password);

    /// <summary>Whether the registry has a way in of its own to get back to without email: recovery codes, operator's links and the account page (ADR 0017 section 4).</summary>
    /// <remarks>Passkeys and the password the registry makes. A registry with GitHub alone leaves recovery to GitHub.</remarks>
    public bool OffersRecovery => OffersPasskeys || OffersPassword;

    /// <summary>The provider to send a browser to without showing the chooser: the only one offered, or <see langword="null"/> when there is a choice.</summary>
    public AuthProvider? Sole => All.Count == 1 ? All[0] : null;

    /// <summary>Resolves a provider by its <see cref="AuthProvider.Hint"/> (case-insensitive).</summary>
    public AuthProvider? ByHint(string? hint) =>
        string.IsNullOrWhiteSpace(hint)
            ? null
            : All.FirstOrDefault(p => string.Equals(p.Hint, hint, StringComparison.OrdinalIgnoreCase));
}
