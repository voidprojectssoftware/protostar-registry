using System.Security.Cryptography;
using System.Text;

namespace Protostar.Registry.Api.Identity;

/// <summary>What a <see cref="ProofTags"/> tag is on. Each kind has a key of its own, so a tag made for one proves nothing for another.</summary>
/// <remarks>The purpose is part of the key: changing it refuses everything of that kind made before.</remarks>
public sealed class ProofKind
{
    /// <summary>The value of an <see cref="AccessToken"/>.</summary>
    public static readonly ProofKind AccessToken = new("access-token", tagLength: 16);

    /// <summary>The code of an <see cref="Identity.Invite"/>.</summary>
    /// <remarks>Shorter than an access token's: it has to be read and pasted by people, and 80 bits cannot be tried out either.</remarks>
    public static readonly ProofKind Invite = new("invite", tagLength: 10);

    /// <summary>The user handle of a <see cref="Passkey"/> (<see cref="PasskeyHandle"/>).</summary>
    /// <remarks>Nobody types it, and it fits WebAuthn's 64 bytes with room to spare.</remarks>
    public static readonly ProofKind PasskeyHandle = new("passkey-handle", tagLength: 16);

    /// <summary>A recovery code, or the code of an operator's recovery link (<see cref="RecoverySecret"/>).</summary>
    /// <remarks>
    /// Shorter again, because people copy these from paper. A tag only saves a lookup, and making the registry do one by guessing 40 bits
    /// takes about 2^39 requests: years of them at any rate a front door lets through.
    /// </remarks>
    public static readonly ProofKind Recovery = new("recovery", tagLength: 5);

    /// <summary>A password the registry made (<see cref="GeneratedPassword"/>).</summary>
    /// <remarks>
    /// As short as a recovery code's, because a password is sometimes typed on a phone. The tag only saves the lookup: the 128 random bits
    /// before it are what nobody can guess.
    /// </remarks>
    public static readonly ProofKind Password = new("password", tagLength: 5);

    /// <summary>An OpenIddict authorization code: a reference to a row, which <c>/connect/token</c> would otherwise look up whatever it is sent.</summary>
    /// <remarks>Nobody types it; it goes from the browser's redirect to the client and back.</remarks>
    public static readonly ProofKind AuthorizationCode = new("authorization-code", tagLength: 16);

    private ProofKind(string purpose, int tagLength) => (Purpose, TagLength) = (purpose, tagLength);

    /// <summary>The name the kind's key is derived with.</summary>
    internal string Purpose { get; }

    /// <summary>The length of this kind's tags, in bytes. A tag of another length is refused.</summary>
    public int TagLength { get; }
}

/// <summary>Short tags showing that this registry made a value, so that a made-up one is refused without looking it up (ADR 0017 section 8).</summary>
/// <remarks>
/// <para>
/// A tag only saves the lookup. It is not what lets anyone in: the value is still looked up, and has to be random enough to be
/// safe without its tag. That is why the previous key's tags may still be accepted after that key leaked
/// (<see cref="SignInKey.PreviousSetting"/>): whoever has it can make the registry look something up, and nothing more.
/// </para>
/// <para>Made with <see cref="SignInKey"/>. Without one there are no tags (<see cref="None"/>) and everything is looked up.</para>
/// </remarks>
public sealed class ProofTags
{
    /// <summary>No tags are made and none are asked for: a registry without a <see cref="SignInKey"/>.</summary>
    public static readonly ProofTags None = new(null, null);

    private readonly byte[]? _key;
    private readonly byte[]? _previousKey;

    /// <param name="key">The key tags are made with, already derived for tags alone; <c>null</c> to make none.</param>
    /// <param name="previousKey">A second key whose tags are accepted too; <c>null</c> for none.</param>
    internal ProofTags(byte[]? key, byte[]? previousKey) => (_key, _previousKey) = (key, previousKey);

    /// <summary>Whether this registry tags what it makes and refuses what has no tag.</summary>
    public bool Required => _key is not null;

    /// <summary>Whether tags made with the previous key are accepted too.</summary>
    public bool AcceptsPrevious => _previousKey is not null;

    /// <summary>The tag to send along with <paramref name="value"/>, <see cref="ProofKind.TagLength"/> bytes.</summary>
    /// <exception cref="InvalidOperationException">Tags are not <see cref="Required"/>.</exception>
    public byte[] Make(ProofKind kind, ReadOnlySpan<byte> value) =>
        Tag(_key ?? throw new InvalidOperationException("This registry has no key to make tags with."), kind, value);

    /// <summary>Whether <paramref name="tag"/> shows that this registry made <paramref name="value"/>; always, when tags are not <see cref="Required"/>.</summary>
    /// <remarks>
    /// Constant time in what is accepted. Both keys are tried whether or not the first matched. A tag that proves is also what lets the request
    /// it came with open a database connection (<see cref="Infrastructure.RequestProof"/>), so every kind is checked here and nowhere else.
    /// </remarks>
    public bool Proves(ProofKind kind, ReadOnlySpan<byte> value, ReadOnlySpan<byte> tag)
    {
        if (_key is null)
            return true;
        var proven = CryptographicOperations.FixedTimeEquals(Tag(_key, kind, value), tag);
        if (_previousKey is not null)
            proven |= CryptographicOperations.FixedTimeEquals(Tag(_previousKey, kind, value), tag);
        if (proven)
            Infrastructure.RequestProof.Establish();
        return proven;
    }

    private static byte[] Tag(byte[] key, ProofKind kind, ReadOnlySpan<byte> value)
    {
        var kindKey = HKDF.Expand(HashAlgorithmName.SHA256, key, outputLength: 32, Encoding.ASCII.GetBytes(kind.Purpose));
        return HMACSHA256.HashData(kindKey, value)[..kind.TagLength];
    }
}
