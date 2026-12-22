using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Protostar.Registry.Api.Identity;

/// <summary>The certificates OpenIddict signs and encrypts tokens with, loaded from PFX files or base64 PFX values in configuration.</summary>
/// <remarks>
/// <para>
/// Tokens outlive the process that issued them: a CLI keeps its access and refresh tokens across registry
/// restarts and image upgrades. So the keys must come from somewhere that outlives the container, here two
/// PFX files mounted read-only, with their passwords in configuration. The signing key signs access and
/// identity tokens; the encryption key protects authorization codes and refresh tokens. Losing either
/// signs every user out.
/// </para>
/// <para>
/// Configuration: <c>OpenIddict:SigningCertificate:Path</c> and <c>:Password</c>,
/// <c>OpenIddict:EncryptionCertificate:Path</c> and <c>:Password</c>. Instead of <c>:Path</c>, a certificate
/// may be given as <c>:Base64</c>, the PFX file's bytes in base64, for hosts with no volume to mount (AWS
/// Lambda reads it from Secrets Manager, ADR 0015). Each certificate takes one or the other, never both.
/// When neither certificate is set, Development uses OpenIddict's per-machine development certificates and
/// every other environment refuses to start; there is no silent fallback to development keys. Configured
/// certificates win in every environment.
/// </para>
/// <para>
/// A <c>:Base64</c> value is a private key. No message here ever includes it; errors name the setting only.
/// </para>
/// </remarks>
public sealed record TokenCertificates(X509Certificate2 Signing, X509Certificate2 Encryption)
{
    public const string SigningSection = "OpenIddict:SigningCertificate";
    public const string EncryptionSection = "OpenIddict:EncryptionCertificate";

    /// <summary>Loads both certificates, or returns <see langword="null"/> when Development should use the development certificates.</summary>
    /// <exception cref="InvalidOperationException">
    /// Outside Development with no certificates configured, when only one is configured, or when a file is missing,
    /// unreadable, the wrong password, or has no private key. The message names the setting to fix.
    /// </exception>
    public static TokenCertificates? Load(IConfiguration configuration, IHostEnvironment environment)
    {
        var signing = configuration.GetSection(SigningSection);
        var encryption = configuration.GetSection(EncryptionSection);

        if (!IsConfigured(signing) && !IsConfigured(encryption))
        {
            if (environment.IsDevelopment())
                return null;

            throw new InvalidOperationException(
                $"Token signing and encryption certificates are required in the {environment.EnvironmentName} environment, " +
                "and none are configured. Set OpenIddict__SigningCertificate__Path and OpenIddict__EncryptionCertificate__Path " +
                "to two PFX files (with OpenIddict__SigningCertificate__Password and OpenIddict__EncryptionCertificate__Password), " +
                "or give each PFX file in base64 as OpenIddict__SigningCertificate__Base64 and OpenIddict__EncryptionCertificate__Base64. " +
                "scripts/generate-token-certificates.sh creates them; see docs/self-hosting/operations/token-keys.md. " +
                "The development certificates are used only in Development.");
        }

        return new TokenCertificates(LoadPfx(signing, "signing"), LoadPfx(encryption, "encryption"));
    }

    private static bool IsConfigured(IConfigurationSection section) =>
        !string.IsNullOrWhiteSpace(section["Path"]) || !string.IsNullOrWhiteSpace(section["Base64"]);

    private static X509Certificate2 LoadPfx(IConfigurationSection section, string role)
    {
        var setting = section.Path.Replace(":", "__");
        var path = section["Path"];
        var base64 = section["Base64"];
        var hasPath = !string.IsNullOrWhiteSpace(path);
        var hasBase64 = !string.IsNullOrWhiteSpace(base64);

        if (hasPath && hasBase64)
            throw new InvalidOperationException(
                $"The token {role} certificate is configured twice: set either {setting}__Path or {setting}__Base64, not both.");

        if (!hasPath && !hasBase64)
            throw new InvalidOperationException(
                $"The token {role} certificate is not configured: set {setting}__Path (or {setting}__Base64). " +
                "Both certificates are required together.");

        // The source names the setting in messages; a base64 value is never echoed.
        string source;
        byte[] pfx;
        if (hasBase64)
        {
            source = $"in {setting}__Base64";
            try
            {
                pfx = Convert.FromBase64String(base64!.Trim());
            }
            catch (FormatException)
            {
                throw new InvalidOperationException(
                    $"The token {role} certificate {source} is not valid base64. Encode the PFX file's bytes, for example with base64 -w0.");
            }
        }
        else
        {
            source = $"file '{path}' ({setting}__Path)";
            if (!File.Exists(path))
                throw new InvalidOperationException($"The token {role} certificate file '{path}' ({setting}__Path) does not exist.");

            try
            {
                pfx = File.ReadAllBytes(path!);
            }
            catch (Exception e) when (e is UnauthorizedAccessException or IOException)
            {
                throw new InvalidOperationException(
                    $"The token {role} certificate {source} could not be read: {e.Message} " +
                    "Check that it is readable by the registry's user.", e);
            }
        }

        X509Certificate2 certificate;
        try
        {
            // EphemeralKeySet keeps the private key in memory instead of writing it to a key store on disk,
            // which a read-only, non-root container (or a Lambda function) may not have.
            certificate = X509CertificateLoader.LoadPkcs12(pfx, section["Password"], X509KeyStorageFlags.EphemeralKeySet);
        }
        catch (CryptographicException e)
        {
            throw new InvalidOperationException(
                $"The token {role} certificate {source} could not be loaded: {e.Message} " +
                $"Check that it is a PFX file and that {setting}__Password is its password.", e);
        }

        if (!certificate.HasPrivateKey)
            throw new InvalidOperationException(
                $"The token {role} certificate {source} has no private key. Export the PFX with its key.");

        return certificate;
    }
}
