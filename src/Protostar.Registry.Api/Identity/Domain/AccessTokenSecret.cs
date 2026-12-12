using System.Security.Cryptography;
using System.Text;
using Protostar.Registry.Api.Skills;

namespace Protostar.Registry.Api.Identity;

/// <summary>The secret value of an <see cref="AccessToken"/>: a fixed prefix and 256 random bits.</summary>
/// <remarks>
/// Not a record, and <see cref="ToString"/> gives only the prefix, so a value that ends up in a log template or an
/// exception message by mistake does not show. Read <see cref="Value"/> only to hand it to its owner once.
/// </remarks>
public sealed class AccessTokenSecret
{
    /// <summary>What every value starts with, so people, secret scanners and <c>SecretRedactor</c> recognise one.</summary>
    public const string Prefix = "protostar_pat_";

    // 62^43 is just over 2^256.
    private const int RandomLength = 43;
    private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";

    private AccessTokenSecret(string value) => Value = value;

    /// <summary>The whole value, as a client sends it.</summary>
    public string Value { get; }

    /// <summary>What the registry keeps, and looks a presented value up by.</summary>
    /// <remarks>Unsalted and fast on purpose: the value is random, so there is nothing to guess (ADR 0006).</remarks>
    public Sha256Hash Hash => HashOf(Value);

    /// <summary>Makes a new value from the system's random number generator.</summary>
    public static AccessTokenSecret Generate() => new(Prefix + RandomNumberGenerator.GetString(Alphabet, RandomLength));

    /// <summary>The hash a presented value is looked up by.</summary>
    public static Sha256Hash HashOf(string presented) => Sha256Hash.Of(Encoding.UTF8.GetBytes(presented));

    /// <inheritdoc />
    public override string ToString() => Prefix + "...";
}
