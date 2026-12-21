using System.Buffers.Text;
using System.Text.Json;

namespace Protostar.Registry.Api.Identity;

/// <summary>What a browser's answer to a sign-in ceremony says about whose passkey it is, read before anything is looked up.</summary>
/// <remarks>
/// Only read, never trusted: the passkey and account it names are looked up, and then the handler checks the answer against them. Anything
/// that is not the shape of an answer is <c>null</c>, as is an answer longer than <see cref="LongestJson"/>.
/// </remarks>
/// <param name="CredentialId">The credential id it names.</param>
/// <param name="Handle">The user handle it names, as text.</param>
public sealed record PasskeyAnswer(byte[] CredentialId, string Handle)
{
    /// <summary>The longest answer read, in characters. A real one is far shorter; an attestation without its statement is a few hundred bytes.</summary>
    public const int LongestJson = 64 * 1024;

    /// <summary>The ids in <paramref name="json"/>, or <c>null</c>.</summary>
    public static PasskeyAnswer? Read(string? json)
    {
        if (json is not { Length: > 0 and <= LongestJson })
            return null;
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String ||
                !root.TryGetProperty("response", out var response) || response.ValueKind != JsonValueKind.Object ||
                !response.TryGetProperty("userHandle", out var handle) || handle.ValueKind != JsonValueKind.String)
                return null;
            var credentialId = Base64Url.DecodeFromChars(id.GetString());
            var handleBytes = Base64Url.DecodeFromChars(handle.GetString());
            return credentialId.Length is > 0 and <= 1023 && handleBytes.Length is > 0 and <= 64
                ? new PasskeyAnswer(credentialId, System.Text.Encoding.UTF8.GetString(handleBytes))
                : null;
        }
        catch (Exception exception) when (exception is JsonException or FormatException)
        {
            return null;
        }
    }
}
