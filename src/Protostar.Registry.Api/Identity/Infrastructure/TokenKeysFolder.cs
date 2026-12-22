using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Protostar.Registry.Api.Infrastructure;

namespace Protostar.Registry.Api.Identity;

/// <summary>The folder a registry keeps its own token keys in (<c>OpenIddict__KeysFolder</c>), made on its first start (ADR 0019).</summary>
/// <remarks>
/// <para>
/// The two certificates are <c>current/signing.pfx</c> and <c>current/encryption.pfx</c>, without a password: a password kept beside them would
/// protect nothing. Only the registry's user can read them.
/// </para>
/// <para>
/// Both are written to a folder of their own, which is then renamed to <c>current</c>. A rename onto a folder with files in it fails, so of
/// several instances that start together on one folder exactly one makes the keys and the rest load those, and a crash never leaves half a set.
/// (<c>File.Move</c> without overwriting looks first and renames after, so it does not decide this.)
/// </para>
/// <para>
/// New keys sign everybody out. So keys are only made for a database without accounts. An empty folder beside a database that has some means
/// that the keys were lost or the volume is not mounted, and the registry refuses to start until they are back, or until its operator gives
/// them up with <see cref="MakeCommand"/>.
/// </para>
/// </remarks>
public static class TokenKeysFolder
{
    /// <summary>The setting that names the folder.</summary>
    public const string Setting = "OpenIddict:KeysFolder";

    /// <summary>Makes new keys where the old ones are lost for good: <c>make-token-keys</c>. It signs everybody out.</summary>
    public const string MakeCommand = "make-token-keys";

    private const string Current = "current";
    private const string SigningFile = "signing.pfx";
    private const string EncryptionFile = "encryption.pfx";

    /// <summary>Loads the keys in <paramref name="folder"/>, or makes them when there are none and that signs nobody out.</summary>
    /// <param name="folder">The folder, which is made if it does not exist.</param>
    /// <param name="hasAccounts">Whether the registry's database has accounts. Asked only when there are no keys.</param>
    /// <exception cref="InvalidOperationException">The keys are missing although there are accounts, cannot be read, or cannot be written.</exception>
    public static TokenCertificates LoadOrMake(string folder, Func<bool> hasAccounts)
    {
        var current = Path.Combine(folder, Current);

        // Looked for again after the database was asked: another instance may have made the keys, and somebody joined, in between.
        if (!Directory.Exists(current) && hasAccounts() && !Directory.Exists(current))
            throw new InvalidOperationException(
                $"The folder '{folder}' (OpenIddict__KeysFolder) has no token keys, but the database has accounts, so this registry had keys. " +
                "New ones would sign everybody out. Check that the volume with the keys is mounted there, or restore the folder from a backup. " +
                $"If the keys are lost for good, run the command {MakeCommand}: it makes new ones, and everybody signs in again.");

        var made = !Directory.Exists(current) && TryMake(folder, current);
        return new TokenCertificates(Load(Path.Combine(current, SigningFile)), Load(Path.Combine(current, EncryptionFile))) { Made = made };
    }

    /// <summary>Whether the registry's database has any account. A database without the registry's tables has none, and neither has one that does not exist yet.</summary>
    /// <exception cref="InvalidOperationException">The database cannot be asked, so it is not known whether new keys would sign people out.</exception>
    public static bool DatabaseHasAccounts(IConfiguration configuration)
    {
        try
        {
            // Not from the pool, and not the host's own context: it is one question, asked before the host is built and only while there are no keys.
            var settings = new NpgsqlConnectionStringBuilder(configuration.GetConnectionString("registrydb")) { Pooling = false };
            using var context = new RegistryDbContext(new DbContextOptionsBuilder<RegistryDbContext>().UseNpgsql(settings.ConnectionString).Options);
            return context.Database.SqlQuery<bool>($"""SELECT to_regclass('"Users"') IS NOT NULL AS "Value" """).Single() && context.Users.Any();
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.InvalidCatalogName)
        {
            // The database itself does not exist yet, for example because Postgres was stopped in its own first start. The migrations make it.
            return false;
        }
        catch (Exception e) when (e is NpgsqlException or ArgumentException or InvalidOperationException)
        {
            throw new InvalidOperationException(
                "The token keys folder (OpenIddict__KeysFolder) is empty, and the database (ConnectionStrings__registrydb) could not be asked whether " +
                $"it already has accounts, so no keys were made: {(e is NpgsqlException ? e.Message : e.GetType().Name)}", e);
        }
    }

    private static bool TryMake(string folder, string current)
    {
        var making = Path.Combine(folder, $".new-{Guid.NewGuid():N}");
        try
        {
            MakeDirectory(folder);
            MakeDirectory(making);
            Write(Path.Combine(making, SigningFile), "signing", X509KeyUsageFlags.DigitalSignature);
            Write(Path.Combine(making, EncryptionFile), "encryption", X509KeyUsageFlags.KeyEncipherment);
            try
            {
                Directory.Move(making, current);
                return true;
            }
            catch (IOException) when (Directory.Exists(current))
            {
                // Another instance was first. Its keys are the registry's.
                Directory.Delete(making, recursive: true);
                return false;
            }
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException)
        {
            throw new InvalidOperationException(
                $"The token keys could not be written to the folder '{folder}' (OpenIddict__KeysFolder): {e.Message} " +
                "Check that the registry's user, UID 1654 in the image, can write there.", e);
        }
    }

    private static void MakeDirectory(string path)
    {
        if (OperatingSystem.IsWindows())
            Directory.CreateDirectory(path);
        else
            Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    /// <summary>Writes a self-signed RSA 3072 certificate that lasts ten years, as <c>scripts/generate-token-certificates.sh</c> does.</summary>
    /// <remarks>Nobody validates the chain, so self-signed is right. OpenIddict refuses a certificate whose key usage does not match its role.</remarks>
    private static void Write(string path, string role, X509KeyUsageFlags usage)
    {
        using var key = RSA.Create(3072);
        var request = new CertificateRequest($"CN=protostar-registry token {role}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(usage, critical: true));
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(10));

        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using var file = new FileStream(path, options);
        file.Write(certificate.Export(X509ContentType.Pkcs12));
        file.Flush(flushToDisk: true);
    }

    private static X509Certificate2 Load(string path)
    {
        try
        {
            var certificate = X509CertificateLoader.LoadPkcs12(File.ReadAllBytes(path), password: null, X509KeyStorageFlags.EphemeralKeySet);
            return certificate.HasPrivateKey ? certificate : throw new CryptographicException("It has no private key.");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException)
        {
            throw new InvalidOperationException(
                $"The token key file '{path}' (OpenIddict__KeysFolder) could not be read: {e.Message} " +
                "Restore the whole folder from a backup, readable by the registry's user (UID 1654 in the image).", e);
        }
    }
}
