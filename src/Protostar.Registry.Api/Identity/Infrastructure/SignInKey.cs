using System.Security.Cryptography;
using System.Text;

namespace Protostar.Registry.Api.Identity;

/// <summary>The key a registry can be given to recognise what it made itself, without its database (<c>SignIn__Key</c>, ADR 0017 section 8).</summary>
/// <remarks>
/// <para>
/// Set, it seals the browser's cookies and the GitHub sign-in's state in place of the Data Protection keys in Postgres
/// (<see cref="Infrastructure.SignInKeyRing"/>), and tags the access tokens the registry makes (<see cref="ProofTags"/>). Unset,
/// which is the default, the registry does neither.
/// </para>
/// <para>
/// <c>SignIn__PreviousKey</c> is for replacing the key. Tags made with it are still accepted, but nothing sealed with it is, because the
/// two are not alike: whoever has a key can make a cookie for any user, and with a tag can only make the registry look something up. So a leaked key
/// is replaced at once, and people sign in again in their browsers while their tokens go on working.
/// </para>
/// <para>The configured key is not kept, only keys derived from it, one for each use. No message holds a value.</para>
/// </remarks>
public sealed class SignInKey
{
    /// <summary>The configuration key of the key in use: 32 random bytes in base64.</summary>
    public const string Setting = "SignIn:Key";

    /// <summary>The configuration key of the key before it, in the same form.</summary>
    public const string PreviousSetting = "SignIn:PreviousKey";

    /// <summary>The length of a key, in bytes.</summary>
    public const int Length = 32;

    private SignInKey(byte[] key, byte[]? previous)
    {
        SealingKeyId = new Guid(Derive(key, "sealing-key-id", 16));
        SealingKey = Derive(key, "sealing", 64);
        Tags = new ProofTags(Derive(key, "tags", 32), previous is null ? null : Derive(previous, "tags", 32));
    }

    /// <summary>The Data Protection key's id, which every sealed value starts with in the clear. The same on every instance, and another for another key.</summary>
    internal Guid SealingKeyId { get; }

    /// <summary>The Data Protection key's 512 bits of key material.</summary>
    internal byte[] SealingKey { get; }

    /// <summary>The tags made with this key.</summary>
    public ProofTags Tags { get; }

    /// <summary>The configured key, or <c>null</c> when none is.</summary>
    /// <exception cref="InvalidOperationException">A setting is present and is not a key, or the two cannot go together. The message names the setting, never its value.</exception>
    public static SignInKey? From(IConfiguration configuration)
    {
        var key = Read(configuration, Setting);
        var previous = Read(configuration, PreviousSetting);
        if (key is null)
            return previous is null ? null : throw new InvalidOperationException($"{Variable(PreviousSetting)} is set without {Variable(Setting)}.");
        if (previous is not null && CryptographicOperations.FixedTimeEquals(key, previous))
            throw new InvalidOperationException($"{Variable(PreviousSetting)} is the same key as {Variable(Setting)}. Give the new key as {Variable(Setting)}, or remove {Variable(PreviousSetting)}.");
        return new SignInKey(key, previous);
    }

    // Set but empty stops startup too: a secret that did not arrive must not turn the protection off unseen.
    private static byte[]? Read(IConfiguration configuration, string setting)
    {
        var section = configuration.GetSection(setting);
        if (section.GetChildren().Any())
            throw new InvalidOperationException($"{Variable(setting)} is one value, not a group of settings.");
        if (section.Value is not { } text)
            return null;

        var bytes = new byte[text.Length];
        if (!Convert.TryFromBase64String(text, bytes, out var length) || length != Length)
            throw new InvalidOperationException(
                $"{Variable(setting)} is set but is not {Length} bytes in base64. Make one with `openssl rand -base64 {Length}`, or remove the setting.");
        return bytes[..length];
    }

    private static string Variable(string setting) => setting.Replace(":", "__");

    // The use is part of what each key is derived with, so none of them says anything about another. Changing a name here changes that key.
    private static byte[] Derive(byte[] key, string use, int length) =>
        HKDF.DeriveKey(HashAlgorithmName.SHA256, key, length, info: Encoding.ASCII.GetBytes($"protostar-registry sign-in key v1 {use}"));
}
