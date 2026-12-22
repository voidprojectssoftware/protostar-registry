using System.Reflection;

namespace Protostar.Registry.Api;

/// <summary>
/// The registry's version, read at runtime from the assembly attribute MinVer stamps in at
/// build time (never hardcoded). Build metadata ("+&lt;git-sha&gt;") is trimmed for display.
/// </summary>
internal static class ApiInfo
{
    public static string Version { get; } = Resolve();

    /// <summary>The API major versions this build serves; advertised at <c>/v1/meta</c>.</summary>
    public static int[] ApiMajors { get; } = [1];

    private static string Resolve()
    {
        var info = typeof(ApiInfo).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (string.IsNullOrEmpty(info))
            return "0.0.0";
        var plus = info.IndexOf('+');
        return plus >= 0 ? info[..plus] : info;
    }
}

/// <summary>The registry's identity and API-compatibility surface, returned by <c>/v1/meta</c>.</summary>
/// <remarks>
/// Serialized with the default camelCase policy (<c>service</c>, <c>version</c>, <c>apiMajors</c>, <c>capabilities</c>).
/// </remarks>
/// <param name="Service">Always <c>protostar-registry</c>.</param>
/// <param name="Version">The registry build's version.</param>
/// <param name="ApiMajors">The API major versions this build serves. A client whose major is not listed stops with an upgrade hint.</param>
/// <param name="Capabilities">
/// The features this build serves within the API major, as stable kebab-case names (see <c>docs/reference/capabilities.md</c>).
/// A client checks for a name before using its feature, and treats a missing name as "upgrade the registry". Names are
/// only ever added within v1, never removed.
/// </param>
/// <param name="Limits">The limits a client sizes its requests by (capability <c>meta-limits</c>).</param>
public sealed record ApiMeta(string Service, string Version, int[] ApiMajors, IReadOnlyList<string> Capabilities, ApiLimits Limits);

/// <summary>The limits a client sizes its requests by, advertised in <c>/v1/meta</c>'s <c>limits</c> (capability <c>meta-limits</c>, registry#133).</summary>
/// <remarks>
/// Each is the registry's own bound, read from where it is enforced, so a client never keeps a copy that can drift. A request
/// over one is refused as before; the numbers only let a client split its work to fit. A request over
/// <see cref="MemoryRequestBytes"/>, <see cref="TranscriptChunkBytes"/>, <see cref="SkillRequestBytes"/> or
/// <see cref="ConfigurationRequestBytes"/> is refused with <c>413</c> and a problem. Those four are settings (<c>UploadLimits</c>,
/// <see cref="Infrastructure.UploadLimitOptions"/>), today's bounds by default. Fields are only ever added within v1.
/// </remarks>
/// <param name="MemoryFileBytes">The largest memory file, in bytes; a larger one is refused with <c>413</c> <c>memory-file-too-large</c>.</param>
/// <param name="MemoryFilesPerRequest">The most memory files one push may carry, sent and deleted together.</param>
/// <param name="MemoryRequestBytes">The largest memory push request body, in bytes, its content base64-encoded (a setting since registry#254).</param>
/// <param name="MemoryPathLength">The longest path of a memory file within its memory folder, in characters.</param>
/// <param name="TranscriptKeyPrefixMinLength">The shortest transcript key prefix <c>GET /v1/transcripts?keyPrefix=</c> looks up, and the MCP session tools match.</param>
/// <param name="TranscriptChunkBytes">The largest transcript chunk body as sent, compressed or not, in bytes (registry#254); uncompressed a chunk is still at most 16 MiB.</param>
/// <param name="SkillRequestBytes">The largest skill push request body, in bytes, its multipart framing included; a client keeps a bulk push under it too (registry#254).</param>
/// <param name="ConfigurationRequestBytes">The largest configuration or snapshot push (or diff) request body, in bytes, its files base64-encoded (registry#254).</param>
public sealed record ApiLimits(
    int MemoryFileBytes, int MemoryFilesPerRequest, long MemoryRequestBytes, int MemoryPathLength, int TranscriptKeyPrefixMinLength,
    long TranscriptChunkBytes, long SkillRequestBytes, long ConfigurationRequestBytes)
{
    /// <summary>This build's limits under <paramref name="uploads"/>, the upload limits it was configured with.</summary>
    public static ApiLimits Of(Infrastructure.UploadLimitOptions uploads) => new(
        Memory.MemoryFileSizePolicy.MaxBytes, Memory.MemoryLimits.MaxFilesPerPush, uploads.MemoryRequestBytes, Memory.MemoryLimits.MaxPathLength,
        Sessions.TranscriptKeyPrefix.MinLength, uploads.TranscriptChunkBytes, uploads.SkillRequestBytes, uploads.ConfigurationRequestBytes);
}
