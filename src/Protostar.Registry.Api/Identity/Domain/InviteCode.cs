using System.Security.Cryptography;
using System.Text;
using Protostar.Registry.Api.Skills;

namespace Protostar.Registry.Api.Identity;

/// <summary>The secret code of an <see cref="Invite"/>: 130 random bits, and a tag when the registry has a <see cref="SignInKey"/>.</summary>
/// <remarks>
/// <para>
/// Digits and capitals without I, L, O and U (Crockford's base32), so a code read aloud or typed again still works:
/// <see cref="Read"/> takes small letters, spaces and dashes, and reads those letters as the digits they look like.
/// </para>
/// <para>
/// Not a record, and <see cref="ToString"/> does not give the code, so one that ends up in a log template or an exception message by
/// mistake does not show. Read <see cref="Value"/> only to show it once to whoever made the invite, or to seal it.
/// </para>
/// </remarks>
public sealed class InviteCode
{
    private const int RandomLength = 26;

    // Five bits a character: 16 characters for ProofKind.Invite's 10 bytes.
    private static readonly int TagLength = ProofKind.Invite.TagLength * 8 / 5;

    // Long enough for a pasted link with a code in it. Anything longer is not read at all.
    private const int LongestTyped = 1000;

    private InviteCode(string value) => Value = value;

    /// <summary>The whole code, as it goes in a link.</summary>
    public string Value { get; }

    /// <summary>What the registry keeps, and looks a presented code up by.</summary>
    /// <remarks>Unsalted and fast on purpose, as for access tokens: the code is random, so there is nothing to guess.</remarks>
    public Sha256Hash Hash => Sha256Hash.Of(Encoding.ASCII.GetBytes(Value));

    /// <summary>Makes a new code from the system's random number generator, tagged when <paramref name="tags"/> are required.</summary>
    public static InviteCode Generate(ProofTags tags)
    {
        var random = RandomNumberGenerator.GetString(Crockford.Alphabet, RandomLength);
        return new(tags.Required ? random + Crockford.Encode(tags.Make(ProofKind.Invite, Encoding.ASCII.GetBytes(random))) : random);
    }

    /// <summary>The code in what a person typed or pasted, or <c>null</c> when it cannot be one this registry made, and so is not worth looking up.</summary>
    /// <param name="typed">A code, with or without dashes, or a whole invite link.</param>
    /// <param name="tags">What a code has to be tagged with. Without tags every text of a code's form is taken.</param>
    public static InviteCode? Read(string? typed, ProofTags tags)
    {
        if (Crockford.Normalize(typed, LongestTyped) is not { } code)
            return null;

        // Without a key a tag is only more of the code, so a code made while there was one still works.
        var tagged = code.Length == RandomLength + TagLength;
        if (!tagged && (tags.Required || code.Length != RandomLength))
            return null;
        return !tagged || tags.Proves(ProofKind.Invite, Encoding.ASCII.GetBytes(code[..RandomLength]), Crockford.Decode(code[RandomLength..])) ? new(code) : null;
    }

    /// <inheritdoc />
    public override string ToString() => "an invite code";
}
