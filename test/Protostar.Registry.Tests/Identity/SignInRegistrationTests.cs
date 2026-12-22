using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Protostar.Registry.Api.Identity;

namespace Protostar.Registry.Tests.Identity;

/// <summary>Contract tests for <see cref="SignInRegistration"/>: the dev sign-in exists in Development and nowhere else.</summary>
/// <remarks>The dev sign-in signs anyone in as the local user, so offering it outside Development would be an open door.</remarks>
public sealed class SignInRegistrationTests
{
    [Theory]
    [InlineData("Production")]
    [InlineData("Staging")]
    [InlineData("Testing")]
    public async Task Outside_Development_the_dev_sign_in_is_neither_offered_nor_registered(string environmentName)
    {
        using var services = Compose(environmentName);

        var providers = services.GetRequiredService<AuthProviders>();
        Assert.False(providers.OffersDevelopmentSignIn);
        Assert.Null(providers.ByHint("dev"));
        Assert.DoesNotContain(providers.All, p => p.Scheme == DevelopmentSignInHandler.SchemeName);

        var schemes = await services.GetRequiredService<IAuthenticationSchemeProvider>().GetAllSchemesAsync();
        Assert.DoesNotContain(schemes, s => s.Name == DevelopmentSignInHandler.SchemeName);
        Assert.Contains(schemes, s => s.Name == AuthEndpoints.GitHubScheme);
    }

    [Fact]
    public async Task In_Development_the_dev_sign_in_is_offered_and_registered()
    {
        using var services = Compose(Environments.Development);

        Assert.NotNull(services.GetRequiredService<AuthProviders>().ByHint("dev"));
        var schemes = await services.GetRequiredService<IAuthenticationSchemeProvider>().GetAllSchemesAsync();
        Assert.Contains(schemes, s => s.Name == DevelopmentSignInHandler.SchemeName);
    }

    [Theory]
    [InlineData("Production")]
    [InlineData("Staging")]
    public void Outside_Development_GitHub_is_the_sole_provider_so_the_chooser_is_skipped(string environmentName)
    {
        using var services = Compose(environmentName);

        Assert.Equal(AuthEndpoints.GitHubScheme, services.GetRequiredService<AuthProviders>().Sole?.Scheme);
    }

    [Fact]
    public void In_Development_there_is_a_choice_so_there_is_no_sole_provider()
    {
        using var services = Compose(Environments.Development);

        Assert.Null(services.GetRequiredService<AuthProviders>().Sole);
    }

    [Fact]
    public void In_Development_the_dev_sign_in_comes_after_the_listed_providers()
    {
        using var services = Compose(Environments.Development, new()
        {
            ["SignIn:Providers"] = "github",
            ["GitHub:Registration"] = "open",
            ["GitHub:ClientId"] = "id",
            ["GitHub:ClientSecret"] = "secret",
        });

        Assert.Equal(["github", "dev"], services.GetRequiredService<AuthProviders>().All.Select(p => p.Hint));
    }

    [Fact]
    public async Task Without_a_GitHub_app_or_a_fixed_host_name_the_password_is_the_sole_provider_and_registered()
    {
        using var services = Compose("Production", []);

        var providers = services.GetRequiredService<AuthProviders>();
        Assert.Equal(PasswordSignInHandler.SchemeName, providers.Sole?.Scheme);
        Assert.True(providers.OffersPassword);
        Assert.True(providers.OffersRecovery);
        Assert.False(providers.OffersPasskeys);
        var schemes = await services.GetRequiredService<IAuthenticationSchemeProvider>().GetAllSchemesAsync();
        Assert.Contains(schemes, s => s.Name == PasswordSignInHandler.SchemeName);
        Assert.DoesNotContain(schemes, s => s.Name == PasskeySignInHandler.SchemeName);
    }

    [Fact]
    public async Task Without_a_GitHub_app_at_an_https_host_name_passkeys_are_the_sole_provider_and_no_password_is_registered()
    {
        using var services = Compose("Production", new() { ["PublicOrigin"] = "https://registry.example.com" });

        var providers = services.GetRequiredService<AuthProviders>();
        Assert.Equal(PasskeySignInHandler.SchemeName, providers.Sole?.Scheme);
        Assert.False(providers.OffersPassword);
        var schemes = await services.GetRequiredService<IAuthenticationSchemeProvider>().GetAllSchemesAsync();
        Assert.DoesNotContain(schemes, s => s.Name == PasswordSignInHandler.SchemeName);
    }

    private const string FirstAccountLine = "Information: While this registry has no account, the first to join needs no invite and becomes its administrator. " +
        "Sign in to it now, with protostar auth login. SignIn__FirstAccountIsAdministrator=false turns this off.";

    [Theory]
    [InlineData("Production", true, "Information: Sign-in offers github. Registration is open: any account these providers sign in may join.", FirstAccountLine)]
    [InlineData("Production", false, "Information: Sign-in offers password. Registration is invite: a new account needs an invite. " +
        "Administrators make them at /invites. The command `create-invite --admin` makes one for the first administrator.", FirstAccountLine)]
    // Development without an app stays as before the built-in sign-in, so a local run signs in as dev without an invite.
    [InlineData("Development", false, "Information: Sign-in offers github, dev. Registration is open: any account these providers sign in may join.", FirstAccountLine)]
    public async Task Startup_says_what_is_offered_and_who_may_join(string environmentName, bool gitHubApp, params string[] expected)
    {
        var lines = new Lines();
        using var services = Compose(environmentName, gitHubApp ? new() { ["GitHub:ClientId"] = "id", ["GitHub:ClientSecret"] = "secret" } : [], lines);

        // Only the registry's own: Data Protection's would write a key to this machine's profile.
        foreach (var service in services.GetServices<IHostedService>().Where(s => s.GetType().Assembly == typeof(SignInRegistration).Assembly))
            await service.StartAsync(CancellationToken.None);

        Assert.Equal(expected, lines.Written);
    }

    [Fact]
    public async Task A_GitHub_client_id_without_its_secret_offers_GitHub_and_warns_that_nobody_can_sign_in()
    {
        var lines = new Lines();
        using var services = Compose("Production", new() { ["GitHub:ClientId"] = "id" }, lines);
        foreach (var service in services.GetServices<IHostedService>().Where(s => s.GetType().Assembly == typeof(SignInRegistration).Assembly))
            await service.StartAsync(CancellationToken.None);

        Assert.Equal(
        [
            "Information: Sign-in offers github. Registration is open: any account these providers sign in may join.",
            FirstAccountLine,
            "Warning: Nobody can sign in: GitHub is the only sign-in this registry offers, and it needs GitHub__ClientSecret.",
        ], lines.Written);
    }

    [Fact]
    public async Task Startup_says_nothing_about_the_first_account_when_it_is_an_ordinary_one()
    {
        var lines = new Lines();
        using var services = Compose("Production", new() { ["SignIn:FirstAccountIsAdministrator"] = "false" }, lines);
        foreach (var service in services.GetServices<IHostedService>().Where(s => s.GetType().Assembly == typeof(SignInRegistration).Assembly))
            await service.StartAsync(CancellationToken.None);

        Assert.DoesNotContain(lines.Written, line => line.Contains("first to join", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Startup_with_a_sign_in_key_says_that_only_GitHub_makes_the_first_account_without_an_invite()
    {
        var lines = new Lines();
        using var services = Compose("Production", new() { ["SignIn:Key"] = Convert.ToBase64String(new byte[32]) }, lines);
        foreach (var service in services.GetServices<IHostedService>().Where(s => s.GetType().Assembly == typeof(SignInRegistration).Assembly))
            await service.StartAsync(CancellationToken.None);

        Assert.Contains("Information: While this registry has no account, the first to join becomes its administrator. With SignIn__Key, only a GitHub " +
            "sign-in makes it without an invite; a passkey or a password needs one from `create-invite --admin`. SignIn__FirstAccountIsAdministrator=false turns this off.",
            lines.Written);
        Assert.DoesNotContain(FirstAccountLine, lines.Written);
    }

    private sealed class Lines : ILoggerProvider, ILogger
    {
        public List<string> Written { get; } = [];

        public ILogger CreateLogger(string categoryName) =>
            categoryName.StartsWith("Protostar.", StringComparison.Ordinal) ? this : NullLogger.Instance;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Written.Add($"{logLevel}: {formatter(state, exception)}");

        public void Dispose()
        {
        }
    }

    // Without settings, a registry with a GitHub app, which offers GitHub as every release before the built-in sign-in did.
    private static ServiceProvider Compose(string environmentName, Dictionary<string, string?>? settings = null, ILoggerProvider? logs = null)
    {
        settings ??= new() { ["GitHub:ClientId"] = "id", ["GitHub:ClientSecret"] = "secret" };
        var services = new ServiceCollection();
        services.AddLogging(logging =>
        {
            if (logs is not null)
                logging.AddProvider(logs);
        });
        services.AddRegistrySignIn(new ConfigurationBuilder().AddInMemoryCollection(settings).Build(), new HostingEnvironment { EnvironmentName = environmentName });
        return services.BuildServiceProvider();
    }
}
