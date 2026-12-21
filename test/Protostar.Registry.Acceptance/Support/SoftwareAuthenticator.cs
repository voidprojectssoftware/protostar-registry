using System.Buffers.Text;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Protostar.Registry.Acceptance.Support;

/// <summary>A passkey authenticator in code: what a phone, a security key or a password manager does when a browser asks it for a passkey.</summary>
/// <remarks>
/// <para>
/// It answers the registry's options as WebAuthn says a browser does (Level 3, the JSON form of <c>PublicKeyCredential</c>): an ES256 key
/// pair, attestation format <c>none</c>, a resident key with the user handle it was given. The CBOR is written by hand; it has three
/// shapes. A real browser and Chromium's own virtual authenticator are run separately, since a browser cannot run in this suite.
/// </para>
/// <para>
/// Every way it can be told to lie is a property, so a scenario says what is forged: the origin and RP ID it claims, the flags, the counter,
/// and the key it signs with.
/// </para>
/// </remarks>
public sealed class SoftwareAuthenticator
{
    private readonly List<Credential> _credentials = [];

    /// <summary>The origin the browser says the page was at.</summary>
    public string Origin { get; set; } = "https://localhost";

    /// <summary>The RP ID whose hash it puts in what it signs, or <c>null</c> to take the one the options name.</summary>
    public string? RpId { get; set; }

    /// <summary>Whether it says it verified the user (fingerprint, face, PIN).</summary>
    public bool VerifiesUser { get; set; } = true;

    /// <summary>Whether it counts its signatures; a synced passkey usually does not, and always answers 0.</summary>
    public bool Counts { get; set; }

    /// <summary>Whether the page that asked was in another site's frame.</summary>
    public bool CrossOrigin { get; set; }

    /// <summary>The passkeys it holds, newest last.</summary>
    public IReadOnlyList<Credential> Credentials => _credentials;

    /// <summary>A passkey it holds: its id, its key, the user handle it was made for, and how many signatures it has made.</summary>
    public sealed class Credential(byte[] id, ECDsa key, byte[] userHandle)
    {
        public byte[] Id { get; } = id;

        public ECDsa Key { get; set; } = key;

        public byte[] UserHandle { get; set; } = userHandle;

        public uint Counter { get; set; }

        public string IdText => Base64Url.EncodeToString(Id);
    }

    /// <summary>Makes a passkey, as <c>navigator.credentials.create</c> does with <paramref name="optionsJson"/>, and returns the answer as JSON.</summary>
    /// <param name="optionsJson">The registry's creation options.</param>
    /// <param name="reuse">A passkey it already holds, to answer with its id again, as an authenticator that ignores <c>excludeCredentials</c> would.</param>
    public string Create(string optionsJson, Credential? reuse = null)
    {
        var options = JsonNode.Parse(optionsJson)!.AsObject();
        var rpId = options["rp"]!["id"]!.GetValue<string>();
        var userHandle = Base64Url.DecodeFromChars(options["user"]!["id"]!.GetValue<string>());
        var credential = reuse is null
            ? new Credential(RandomNumberGenerator.GetBytes(16), ECDsa.Create(ECCurve.NamedCurves.nistP256), userHandle)
            : new Credential(reuse.Id, ECDsa.Create(ECCurve.NamedCurves.nistP256), userHandle);
        _credentials.Add(credential);

        var clientData = ClientData("webauthn.create", options["challenge"]!.GetValue<string>());
        var authenticatorData = AuthenticatorData(rpId, credential, attested: true);
        var attestationObject = Cbor.Map(
            (Cbor.Text("fmt"), Cbor.Text("none")),
            (Cbor.Text("attStmt"), Cbor.Map()),
            (Cbor.Text("authData"), Cbor.Bytes(authenticatorData)));

        return new JsonObject
        {
            ["id"] = credential.IdText,
            ["rawId"] = credential.IdText,
            ["type"] = "public-key",
            ["authenticatorAttachment"] = "platform",
            ["clientExtensionResults"] = new JsonObject(),
            ["response"] = new JsonObject
            {
                ["clientDataJSON"] = Base64Url.EncodeToString(clientData),
                ["attestationObject"] = Base64Url.EncodeToString(attestationObject),
                ["transports"] = new JsonArray("internal", "hybrid"),
            },
        }.ToJsonString();
    }

    /// <summary>Signs in with a passkey it holds, as <c>navigator.credentials.get</c> does with <paramref name="optionsJson"/>, and returns the answer as JSON.</summary>
    /// <param name="optionsJson">The registry's request options.</param>
    /// <param name="credential">Which passkey; the newest when <c>null</c>.</param>
    public string Get(string optionsJson, Credential? credential = null)
    {
        credential ??= _credentials[^1];
        var options = JsonNode.Parse(optionsJson)!.AsObject();
        var rpId = options["rpId"]!.GetValue<string>();
        var clientData = ClientData("webauthn.get", options["challenge"]!.GetValue<string>());
        var authenticatorData = AuthenticatorData(rpId, credential, attested: false);
        var signature = credential.Key.SignData([.. authenticatorData, .. SHA256.HashData(clientData)], HashAlgorithmName.SHA256,
            DSASignatureFormat.Rfc3279DerSequence);

        return new JsonObject
        {
            ["id"] = credential.IdText,
            ["rawId"] = credential.IdText,
            ["type"] = "public-key",
            ["authenticatorAttachment"] = "platform",
            ["clientExtensionResults"] = new JsonObject(),
            ["response"] = new JsonObject
            {
                ["clientDataJSON"] = Base64Url.EncodeToString(clientData),
                ["authenticatorData"] = Base64Url.EncodeToString(authenticatorData),
                ["signature"] = Base64Url.EncodeToString(signature),
                ["userHandle"] = Base64Url.EncodeToString(credential.UserHandle),
            },
        }.ToJsonString();
    }

    private byte[] ClientData(string type, string challenge) => JsonSerializer.SerializeToUtf8Bytes(new JsonObject
    {
        ["type"] = type,
        ["challenge"] = challenge,
        ["origin"] = Origin,
        ["crossOrigin"] = CrossOrigin,
    });

    // WebAuthn section 6.1: the RP ID's hash, the flags, the counter, and when a passkey is made, the passkey's id and public key.
    private byte[] AuthenticatorData(string rpId, Credential credential, bool attested)
    {
        if (Counts)
            credential.Counter++;
        const byte userPresent = 0x01, userVerified = 0x04, backupEligible = 0x08, backedUp = 0x10, attestedData = 0x40;
        var flags = (byte)(userPresent | backupEligible | backedUp | (VerifiesUser ? userVerified : 0) | (attested ? attestedData : 0));

        var data = new List<byte>();
        data.AddRange(SHA256.HashData(Encoding.UTF8.GetBytes(RpId ?? rpId)));
        data.Add(flags);
        var counter = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(counter, credential.Counter);
        data.AddRange(counter);
        if (!attested)
            return [.. data];

        data.AddRange(new byte[16]);
        var length = new byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(length, (ushort)credential.Id.Length);
        data.AddRange(length);
        data.AddRange(credential.Id);
        var point = credential.Key.ExportParameters(false).Q;
        // COSE_Key (RFC 9053): kty EC2, alg ES256, crv P-256, x, y.
        data.AddRange(Cbor.Map(
            (Cbor.Int(1), Cbor.Int(2)),
            (Cbor.Int(3), Cbor.Int(-7)),
            (Cbor.Int(-1), Cbor.Int(1)),
            (Cbor.Int(-2), Cbor.Bytes(point.X!)),
            (Cbor.Int(-3), Cbor.Bytes(point.Y!))));
        return [.. data];
    }

    // The few CBOR items (RFC 8949) an attestation and a COSE key need.
    private static class Cbor
    {
        public static byte[] Int(int value) => value >= 0 ? Head(0, (ulong)value) : Head(1, (ulong)(-1 - value));

        public static byte[] Bytes(byte[] value) => [.. Head(2, (ulong)value.Length), .. value];

        public static byte[] Text(string value) => [.. Head(3, (ulong)Encoding.UTF8.GetByteCount(value)), .. Encoding.UTF8.GetBytes(value)];

        public static byte[] Map(params (byte[] Key, byte[] Value)[] entries) =>
            [.. Head(5, (ulong)entries.Length), .. entries.SelectMany(entry => entry.Key.Concat(entry.Value))];

        private static byte[] Head(int major, ulong length) => length switch
        {
            < 24 => [(byte)((major << 5) | (int)length)],
            <= byte.MaxValue => [(byte)((major << 5) | 24), (byte)length],
            <= ushort.MaxValue => [(byte)((major << 5) | 25), (byte)(length >> 8), (byte)length],
            _ => throw new ArgumentOutOfRangeException(nameof(length)),
        };
    }
}
