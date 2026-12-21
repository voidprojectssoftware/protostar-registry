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

    [Theory]
    [InlineData("Production", true, "Information: Sign-in offers github. Registration is open: any account these providers sign in may join.")]
    [InlineData("Production", false, "Information: Sign-in offers github. Registration is open: any account these providers sign in may join.",
        "Warning: Nobody can sign in: GitHub is the only sign-in this registry offers, and it needs GitHub__ClientId and GitHub__ClientSecret.")]
    [InlineData("Development", false, "Information: Sign-in offers github, dev. Registration is open: any account these providers sign in may join.")]
    public async Task Startup_says_what_is_offered_and_who_may_join(string environmentName, bool gitHubApp, params string[] expected)
    {
        var lines = new Lines();
        using var services = Compose(environmentName, gitHubApp ? new() { ["GitHub:ClientId"] = "id", ["GitHub:ClientSecret"] = "secret" } : null, lines);

        // Only the registry's own: Data Protection's would write a key to this machine's profile.
        foreach (var service in services.GetServices<IHostedService>().Where(s => s.GetType().Assembly == typeof(SignInRegistration).Assembly))
            await service.StartAsync(CancellationToken.None);

        Assert.Equal(expected, lines.Written);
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

    private static ServiceProvider Compose(string environmentName, Dictionary<string, string?>? settings = null, ILoggerProvider? logs = null)
    {
        var services = new ServiceCollection();
        services.AddLogging(logging =>
        {
            if (logs is not null)
                logging.AddProvider(logs);
        });
        services.AddRegistrySignIn(new ConfigurationBuilder().AddInMemoryCollection(settings ?? []).Build(), new HostingEnvironment { EnvironmentName = environmentName });
        return services.BuildServiceProvider();
    }
}
