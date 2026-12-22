using System.Security.Cryptography;
using System.Text;
using Protostar.Registry.Api.Skills;

namespace Protostar.Registry.Api.Identity;

/// <summary>A password the registry made for an account: 128 random bits, and a tag when the registry has a <see cref="SignInKey"/> (ADR 0017 section 2).</summary>
/// <remarks>
/// <para>
/// Nobody chooses one, so there is nothing to guess: no lockout, no failure counter and no slow hash. It is written in Crockford's base32
/// (<see cref="Crockford"/>), 26 characters, 34 with the tag, and shown in groups of four with dashes (<see cref="Grouped"/>). <see cref="Read"/>
/// takes it with or without the dashes and in small letters, as a person types it on a phone.
/// </para>
/// <para>
/// Only its SHA-256 is stored, and it is looked up by that, as an access token is. No salt: a salt protects people's chosen passwords from a
/// table made in advance, and nobody can make a table of 2^128 random values. For the same reason the hash is fast.
/// </para>
/// <para>
/// Not a record, and <see cref="ToString"/> does not give the password, so one that ends up in a log template or an exception message by
/// mistake does not show. Read <see cref="Value"/> only to show it once to its owner.
/// </para>
/// </remarks>
public sealed class GeneratedPassword
{
    /// <summary>How many random bytes a password holds.</summary>
    public const int RandomBytes = 16;

    /// <summary>The characters of the random part: five bits each, the last one holding three.</summary>
    public const int RandomLength = 26;

    // Five bits a character: 8 characters for ProofKind.Password's 5 bytes.
    private static readonly int TagLength = ProofKind.Password.TagLength * 8 / 5;

    // Long enough for the grouped form with spaces a person may add. Anything longer is not read at all.
    private const int LongestTyped = 200;

    private GeneratedPassword(string value) => Value = value;

    /// <summary>The password without dashes.</summary>
    public string Value { get; }

    /// <summary>The password in groups of four characters with a dash between them, as it is shown and kept in a password manager.</summary>
    public string Grouped => string.Join('-', Value.Chunk(4).Select(group => new string(group)));

    /// <summary>What the registry keeps, and looks a presented password up by.</summary>
    public Sha256Hash Hash => Sha256Hash.Of(Encoding.ASCII.GetBytes(Value));

    /// <summary>Makes a new password from the system's random number generator, tagged when <paramref name="tags"/> are required.</summary>
    public static GeneratedPassword Generate(ProofTags tags)
    {
        var random = Crockford.Encode(RandomNumberGenerator.GetBytes(RandomBytes));
        return new(tags.Required ? random + Crockford.Encode(tags.Make(ProofKind.Password, Encoding.ASCII.GetBytes(random))) : random);
    }

    /// <summary>The password in what a person typed or pasted, or <c>null</c> when it cannot be one this registry made, and so is not worth looking up.</summary>
    /// <param name="typed">A password, with or without dashes.</param>
    /// <param name="tags">What a password has to be tagged with. Without tags every text of a password's form is taken.</param>
    /// <remarks>
    /// A tag that proves is what lets the request open a database connection (<see cref="ProofTags.Proves"/>), so a made-up password is refused
    /// here, without the lookup, on a registry with a key. The comparison is the tag's, in constant time; the random part is only hashed.
    /// </remarks>
    public static GeneratedPassword? Read(string? typed, ProofTags tags)
    {
        if (Crockford.Normalize(typed, LongestTyped) is not { } password)
            return null;

        // Without a key a tag is only more of the password, so a password made while there was one still works.
        var tagged = password.Length == RandomLength + TagLength;
        if (!tagged && (tags.Required || password.Length != RandomLength))
            return null;
        return !tagged || tags.Proves(ProofKind.Password, Encoding.ASCII.GetBytes(password[..RandomLength]), Crockford.Decode(password[RandomLength..]))
            ? new(password)
            : null;
    }

    /// <inheritdoc />
    public override string ToString() => "a password";
}
