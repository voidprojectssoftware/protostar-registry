using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Protostar.Registry.Api.Identity;

namespace Protostar.Registry.Api.Infrastructure;

/// <summary>Registers ASP.NET Core Data Protection with its key ring in the registry's database, or with the one key <c>SignIn__Key</c> gives.</summary>
/// <remarks>
/// <para>
/// Data Protection keys protect the browser's sign-in cookie, the GitHub sign-in's state and correlation cookie, and the
/// consent forms' antiforgery tokens. Left alone, ASP.NET Core keeps them under the user's home, so every instance of the
/// registry has its own key ring: on AWS Lambda (ADR 0015) a GitHub callback that lands on another instance fails, and
/// every recycle signs browsers out. In the database, every instance and every restart reads the same keys, and the
/// keys are backed up with everything else.
/// </para>
/// <para>
/// Each key is encrypted at rest with the token encryption certificate, which every instance already holds. In
/// Development without configured certificates there is none, and the keys are stored in the clear (Data Protection
/// warns once); nothing outside Development runs without certificates (<see cref="TokenCertificates.Load"/>).
/// </para>
/// <para>
/// The application name is fixed so the keys do not depend on the content root, which differs between a container, a
/// Lambda function and a test host. Two instances starting together on an empty table may each create a key; both are
/// kept and both are read, which is harmless.
/// </para>
/// <para>
/// With a <see cref="SignInKey"/> none of that applies: every instance has the key from its configuration, and the table is neither read nor
/// written (<see cref="SignInKeyRing"/>). It stays, for a registry that removes the setting again.
/// </para>
/// </remarks>
public static class DataProtectionRegistration
{
    /// <summary>The application name every instance protects data under.</summary>
    public const string ApplicationName = "protostar-registry";

    /// <summary>Adds Data Protection, keeping its keys in <see cref="RegistryDbContext.DataProtectionKeys"/>, encrypted with the token encryption certificate when there is one, or using <paramref name="signInKey"/> instead when there is one.</summary>
    public static IServiceCollection AddRegistryDataProtection(this IServiceCollection services, TokenCertificates? tokenCertificates, SignInKey? signInKey)
    {
        var dataProtection = services.AddDataProtection().SetApplicationName(ApplicationName);
        if (signInKey is not null)
        {
            dataProtection.DisableAutomaticKeyGeneration();
            services.Replace(ServiceDescriptor.Singleton<IKeyManager>(provider => new SignInKeyRing(signInKey, provider.GetRequiredService<ILoggerFactory>())));
            return services;
        }

        dataProtection.PersistKeysToDbContext<RegistryDbContext>();

        if (tokenCertificates is not null)
            dataProtection.ProtectKeysWithCertificate(tokenCertificates.Encryption);

        return services;
    }
}
