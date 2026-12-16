using Microsoft.AspNetCore.DataProtection;
using Protostar.Registry.Api.Identity;

namespace Protostar.Registry.Api.Infrastructure;

/// <summary>Registers ASP.NET Core Data Protection with its key ring in the registry's database.</summary>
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
/// </remarks>
public static class DataProtectionRegistration
{
    /// <summary>The application name every instance protects data under.</summary>
    public const string ApplicationName = "protostar-registry";

    /// <summary>Adds Data Protection, keeping its keys in <see cref="RegistryDbContext.DataProtectionKeys"/>, encrypted with the token encryption certificate when there is one.</summary>
    public static IServiceCollection AddRegistryDataProtection(this IServiceCollection services, TokenCertificates? tokenCertificates)
    {
        var dataProtection = services.AddDataProtection()
            .SetApplicationName(ApplicationName)
            .PersistKeysToDbContext<RegistryDbContext>();

        if (tokenCertificates is not null)
            dataProtection.ProtectKeysWithCertificate(tokenCertificates.Encryption);

        return services;
    }
}
