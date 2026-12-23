using System.Security.Claims;
using System.Text.Json;
using AspNet.Security.OAuth.GitHub;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OAuth;

namespace Protostar.Registry.Api.Identity;

/// <summary>Registers the interactive sign-in: the cookie, GitHub, and in Development only the local dev user.</summary>
/// <remarks>
/// Kept apart from Program.cs so a test can compose it for a given environment and prove that a
/// non-Development host never offers the dev sign-in, which would let anyone sign in as the local user.
/// </remarks>
public static class SignInRegistration
{
    /// <summary>Adds authentication schemes and the <see cref="AuthProviders"/> the sign-in page offers.</summary>
    /// <remarks>
    /// GitHub falls back to placeholder credentials so the app boots without them (tests, plain
    /// <c>dotnet run</c>); only real <c>GitHub:ClientId</c> and <c>GitHub:ClientSecret</c> make the GitHub leg
    /// work. GitHub calls back to <c>/signin-github</c> (<see cref="GitHubCallback"/>, which answers a failed one with a page) on the
    /// request's scheme and host, so behind a proxy that is the public origin once forwarded headers apply, or
    /// <c>PublicOrigin</c> when it is set (<see cref="Infrastructure.PublicOrigin"/>).
    /// </remarks>
    /// <exception cref="InvalidOperationException">The sign-in settings cannot be honored (<see cref="SignInSettings.From"/>, <see cref="SignInKey.From"/>).</exception>
    public static IServiceCollection AddRegistrySignIn(
        this IServiceCollection services, IConfiguration configuration, IHostEnvironment environment)
    {
        var settings = SignInSettings.From(configuration, environment.IsDevelopment());
        var providers = AuthProviders.For(settings, environment);
        services.AddSingleton(settings);
        services.AddSingleton(SignInKey.From(configuration)?.Tags ?? ProofTags.None);
        services.AddSingleton(providers);
        services.AddScoped<AccountService>();
        services.AddScoped<InviteService>();
        services.AddSingleton<PasskeyCeremonies>();
        services.AddScoped<PasskeyService>();
        services.AddScoped<RecoveryService>();
        services.AddScoped<AccountSignOut>();
        services.AddScoped<PasswordService>();
        services.AddScoped<AccountWaysInService>();
        services.AddHostedService<SignInStartupLog>();

        var authentication = services.AddAuthentication(options =>
        {
            options.DefaultScheme = CookieAuthenticationDefaults.AuthenticationScheme;
            options.DefaultSignInScheme = CookieAuthenticationDefaults.AuthenticationScheme;
            options.DefaultChallengeScheme = AuthEndpoints.GitHubScheme;
        })
        .AddCookie(BrowserSession.Configure)
        .AddGitHub(AuthEndpoints.GitHubScheme, options =>
        {
            options.ClientId = ValueOrPlaceholder("GitHub:ClientId");
            options.ClientSecret = ValueOrPlaceholder("GitHub:ClientSecret");
            options.Scope.Add("read:user");
            options.Scope.Add("user:email");
            options.SaveTokens = true;

            // GitHub's default claim mapping covers id + login; capture display name and avatar too.
            options.Events.OnCreatingTicket = context =>
            {
                // GitHub took the code its sealed state came back with: the request is someone GitHub knows, and may look them up (ADR 0017 section 8).
                Infrastructure.RequestProof.Establish(context.HttpContext);
                AddJsonClaim(context, "urn:github:name", "name");
                AddJsonClaim(context, "urn:github:avatar", "avatar_url");
                return Task.CompletedTask;
            };

            options.Events.OnTicketReceived = context =>
            {
                context.Properties?.Items[JoinRefusals.ReturnUrlItem] = context.ReturnUri;
                return Task.CompletedTask;
            };

            GitHubCallback.AnswerFailuresWithPages(options);
        });

        // At Information the GitHub handler logs a failed callback's message, which is made of text anyone can put in its address.
        // GitHubCallback logs what an operator needs of it.
        services.AddLogging(logging => logging.AddFilter(typeof(GitHubAuthenticationHandler).FullName, LogLevel.Warning));

        if (providers.OffersPasskeys)
            authentication.AddScheme<AuthenticationSchemeOptions, PasskeySignInHandler>(PasskeySignInHandler.SchemeName, null);

        if (providers.OffersPassword)
            authentication.AddScheme<AuthenticationSchemeOptions, PasswordSignInHandler>(PasswordSignInHandler.SchemeName, null);

        if (providers.OffersDevelopmentSignIn)
            authentication.AddScheme<AuthenticationSchemeOptions, DevelopmentSignInHandler>(DevelopmentSignInHandler.SchemeName, null);

        return services;

        string ValueOrPlaceholder(string key) => configuration[key] is { } value && !string.IsNullOrWhiteSpace(value) ? value : "placeholder";
    }

    private static void AddJsonClaim(OAuthCreatingTicketContext context, string claimType, string jsonKey)
    {
        if (context.User.TryGetProperty(jsonKey, out var value) &&
            value.ValueKind == JsonValueKind.String &&
            value.GetString() is { Length: > 0 } text)
        {
            context.Identity?.AddClaim(new Claim(claimType, text));
        }
    }
}
