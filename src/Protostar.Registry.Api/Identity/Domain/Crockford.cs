using System.Text;

namespace Protostar.Registry.Api.Identity;

/// <summary>Crockford's base32, as people type the registry's codes: digits and capitals without I, L, O and U.</summary>
/// <remarks>
/// A code read aloud or typed again still works: <see cref="Normalize"/> takes small letters, spaces and dashes, and reads I, L and O as the
/// digits they look like. An <see cref="InviteCode"/> and a <see cref="RecoverySecret"/> are written in it.
/// </remarks>
internal static class Crockford
{
    /// <summary>The 32 characters, in the order of the values they stand for.</summary>
    public const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";

    /// <summary>
    /// The characters of a code in what a person typed or pasted, from after the last <c>#</c> (so a whole link works), without dashes and
    /// spaces and in capitals; <c>null</c> when something else is in it, or it is longer than <paramref name="longest"/>.
    /// </summary>
    public static string? Normalize(string? typed, int longest)
    {
        if (typed is null || typed.Length > longest)
            return null;

        var value = new StringBuilder();
        foreach (var typedCharacter in typed.AsSpan(typed.LastIndexOf('#') + 1))
        {
            if (typedCharacter == '-' || char.IsWhiteSpace(typedCharacter))
                continue;
            var character = char.ToUpperInvariant(typedCharacter) switch { 'O' => '0', 'I' or 'L' => '1', var other => other };
            if (!Alphabet.Contains(character))
                return null;
            value.Append(character);
        }

        return value.ToString();
    }

    /// <summary>The bytes as characters, five bits each, the last one filled with zeros.</summary>
    public static string Encode(ReadOnlySpan<byte> bytes)
    {
        var text = new StringBuilder();
        var (pending, bits) = (0, 0);
        foreach (var value in bytes)
        {
            (pending, bits) = ((pending << 8) | value, bits + 8);
            for (; bits >= 5; bits -= 5)
                text.Append(Alphabet[(pending >> (bits - 5)) & 31]);
            pending &= (1 << bits) - 1;
        }

        if (bits > 0)
            text.Append(Alphabet[(pending << (5 - bits)) & 31]);
        return text.ToString();
    }

    /// <summary>The whole bytes <paramref name="text"/> (of <see cref="Alphabet"/> only) holds; bits left over are dropped.</summary>
    public static byte[] Decode(string text)
    {
        var bytes = new List<byte>();
        var (pending, bits) = (0, 0);
        foreach (var character in text)
        {
            (pending, bits) = ((pending << 5) | Alphabet.IndexOf(character), bits + 5);
            if (bits < 8)
                continue;
            bits -= 8;
            bytes.Add((byte)(pending >> bits));
            pending &= (1 << bits) - 1;
        }

        return [.. bytes];
    }
}
