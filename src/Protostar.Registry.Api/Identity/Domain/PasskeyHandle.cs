using System.Buffers.Text;

namespace Protostar.Registry.Api.Identity;

/// <summary>The user handle a passkey holds: the id of its account, and a tag when the registry has a <see cref="SignInKey"/> (ADR 0017 section 8).</summary>
/// <remarks>
/// <para>
/// A browser gives the handle back with every sign-in, and it is how the account is found. Tagged, a handle the registry did not make is
/// refused without a lookup. Whoever knows a real one can make the registry look it up, and nothing more: signing in still takes the passkey.
/// </para>
/// <para>
/// It is written into the passkey when the passkey is made and can never change. A passkey made without a key has no tag, and is refused
/// once a key is set, as access tokens from before the key are. One made with a key still works if the key is removed.
/// </para>
/// <para>It is base64url text, 22 characters, or 43 with the tag. WebAuthn allows 64 bytes.</para>
/// </remarks>
public static class PasskeyHandle
{
    private const int IdLength = 16;

    /// <summary>The handle of a passkey for the account <paramref name="accountId"/>.</summary>
    public static string Of(Guid accountId, ProofTags tags)
    {
        var id = accountId.ToByteArray(bigEndian: true);
        return Base64Url.EncodeToString(tags.Required ? [.. id, .. tags.Make(ProofKind.PasskeyHandle, id)] : id);
    }

    /// <summary>The account <paramref name="handle"/> names, or <c>null</c> when this registry cannot have made it, and so it is not worth looking up.</summary>
    public static Guid? Read(string? handle, ProofTags tags)
    {
        if (handle is not { Length: > 0 and <= 64 })
            return null;
        // A browser sends what the authenticator holds, which anyone can write: check it is base64url before decoding, which throws.
        Span<byte> bytes = stackalloc byte[48];
        if (!Base64Url.IsValid(handle) || !Base64Url.TryDecodeFromChars(handle, bytes, out var length))
            return null;

        var id = bytes[..IdLength];
        var tagged = length == IdLength + ProofKind.PasskeyHandle.TagLength;
        if (length != IdLength && !tagged)
            return null;
        if (tags.Required && (!tagged || !tags.Proves(ProofKind.PasskeyHandle, id, bytes[IdLength..length])))
            return null;
        return new Guid(id, bigEndian: true);
    }
}
