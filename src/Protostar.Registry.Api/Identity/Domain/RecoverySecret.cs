using System.Security.Cryptography;
using System.Text;
using Protostar.Registry.Api.Skills;

namespace Protostar.Registry.Api.Identity;

/// <summary>The secret of a <see cref="RecoveryCode"/>: 100 random bits, and a tag when the registry has a <see cref="SignInKey"/> (ADR 0017 section 4).</summary>
/// <remarks>
/// <para>
/// Written in Crockford's base32 (<see cref="Crockford"/>), shown in groups of four with dashes (<see cref="Grouped"/>): 20 characters, 28
/// with the tag. <see cref="Read"/> takes it with or without the dashes, in small letters, and inside a whole recovery link.
/// </para>
/// <para>
/// 100 bits, so that nothing needs limiting: nobody tries 2^99 codes against the registry, and nobody reverses 2^100 SHA-256 hashes from a
/// database backup either. Fewer than an invite's 130 because people type these from paper.
/// </para>
/// <para>
/// Not a record, and <see cref="ToString"/> does not give the code, so one that ends up in a log template or an exception message by
/// mistake does not show. Read <see cref="Value"/> only to show it once to its owner, or to print an operator's link.
/// </para>
/// </remarks>
public sealed class RecoverySecret
{
    /// <summary>The characters of the random part.</summary>
    public const int RandomLength = 20;

    // Five bits a character: 8 characters for ProofKind.Recovery's 5 bytes.
    private static readonly int TagLength = ProofKind.Recovery.TagLength * 8 / 5;

    // Long enough for a pasted link with a code in it. Anything longer is not read at all.
    private const int LongestTyped = 1000;

    private RecoverySecret(string value) => Value = value;

    /// <summary>The whole code, as it goes in a link.</summary>
    public string Value { get; }

    /// <summary>The code in groups of four characters with a dash between them, as a person reads it.</summary>
    public string Grouped => string.Join('-', Value.Chunk(4).Select(group => new string(group)));

    /// <summary>What the registry keeps, and looks a presented code up by.</summary>
    /// <remarks>Unsalted and fast on purpose, as for access tokens: the code is random, so there is nothing to guess.</remarks>
    public Sha256Hash Hash => Sha256Hash.Of(Encoding.ASCII.GetBytes(Value));

    /// <summary>Makes a new code from the system's random number generator, tagged when <paramref name="tags"/> are required.</summary>
    public static RecoverySecret Generate(ProofTags tags)
    {
        var random = RandomNumberGenerator.GetString(Crockford.Alphabet, RandomLength);
        return new(tags.Required ? random + Crockford.Encode(tags.Make(ProofKind.Recovery, Encoding.ASCII.GetBytes(random))) : random);
    }

    /// <summary>The code in what a person typed or pasted, or <c>null</c> when it cannot be one this registry made, and so is not worth looking up.</summary>
    /// <param name="typed">A code, with or without dashes, or a whole recovery link.</param>
    /// <param name="tags">What a code has to be tagged with. Without tags every text of a code's form is taken.</param>
    public static RecoverySecret? Read(string? typed, ProofTags tags)
    {
        if (Crockford.Normalize(typed, LongestTyped) is not { } code)
            return null;

        // Without a key a tag is only more of the code, so a code made while there was one still works.
        var tagged = code.Length == RandomLength + TagLength;
        if (!tagged && (tags.Required || code.Length != RandomLength))
            return null;
        return !tagged || tags.Proves(ProofKind.Recovery, Encoding.ASCII.GetBytes(code[..RandomLength]), Crockford.Decode(code[RandomLength..])) ? new(code) : null;
    }

    /// <inheritdoc />
    public override string ToString() => "a recovery code";
}
