using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Protostar.Registry.Api.Common;

/// <summary>Where one version of a synced item came from, as the registry recorded it when the version was pushed (ADR 0012).</summary>
/// <remarks>
/// <para>
/// One record shared by every module that keeps versions (skill, agent and memory file versions, configuration snapshot
/// versions, named configuration versions) and by transcripts. It is captured once, at push time, and never changed: the
/// machine's name and operating system are what they were then, not what the machine row says today. Every field may be
/// <c>null</c>, meaning unknown: a version stored before the registry kept provenance has none, and an older client that does
/// not report its build still gets the machine's name and operating system from its registered machine.
/// </para>
/// <para>
/// Nothing here identifies a person: the machine's name is already held by its machine row, and <see cref="Source"/> has the
/// home folder replaced by <c>~</c> (<see cref="ReportedProvenance.HomeRelative"/>).
/// </para>
/// </remarks>
/// <param name="MachineId">The machine the push came from; <c>null</c> when the push did not say.</param>
/// <param name="MachineName">That machine's name at push time.</param>
/// <param name="OperatingSystem">The operating system family, lowercase: <c>linux</c>, <c>windows</c>, <c>macos</c>.</param>
/// <param name="OperatingSystemVersion">The release as the client describes it: <c>11 26100</c> on Windows, <c>ubuntu 24.04</c> on Linux, <c>15.2</c> on macOS.</param>
/// <param name="Architecture">The processor architecture, lowercase: <c>x64</c>, <c>arm64</c>.</param>
/// <param name="CliVersion">The protostar CLI version that pushed.</param>
/// <param name="Harness">The harness the item belongs to, for example <c>claude-code</c>.</param>
/// <param name="HarnessVersion">That harness's version, where the client knows it.</param>
/// <param name="Source">The folder or file pushed from, with the home folder as <c>~</c>.</param>
public sealed record Provenance(
    Guid? MachineId,
    string? MachineName,
    string? OperatingSystem,
    string? OperatingSystemVersion,
    string? Architecture,
    string? CliVersion,
    string? Harness,
    string? HarnessVersion,
    string? Source)
{
    /// <summary>Records a push from <paramref name="machineId"/>, given the machine's row as it is now and what the client reported.</summary>
    /// <param name="machineId">The machine the push names; <c>null</c> when it names none.</param>
    /// <param name="machine">That machine's registered name and operating system now; <c>null</c> when it is not registered.</param>
    /// <param name="reported">What the client said about itself; <c>null</c> for a client that says nothing.</param>
    /// <returns>The record, or <c>null</c> when nothing at all is known.</returns>
    /// <remarks>The operating system the client reports wins over the machine row's, which the client set when it registered.</remarks>
    public static Provenance? Capture(Guid? machineId, (string Name, string OperatingSystem)? machine, ReportedProvenance? reported)
    {
        var rowOs = machine is { } m && m.OperatingSystem is { Length: > 0 } os && os != "unknown" ? os : null;
        var captured = new Provenance(
            machineId is { } id && id != Guid.Empty ? id : null,
            machine?.Name,
            reported?.OperatingSystem ?? rowOs,
            reported?.OperatingSystemVersion,
            reported?.Architecture,
            reported?.CliVersion,
            reported?.Harness,
            reported?.HarnessVersion,
            reported?.Source);
        return captured.IsEmpty ? null : captured;
    }

    /// <summary>True when every field is unknown.</summary>
    [JsonIgnore]
    public bool IsEmpty => this == Empty;

    private static readonly Provenance Empty = new(null, null, null, null, null, null, null, null, null);

    /// <summary>This record with <see cref="MachineId"/> filled from <paramref name="machineId"/> when it has none.</summary>
    /// <remarks>For a version stored before provenance, whose machine id is in its own column: the id stays known, the rest unknown.</remarks>
    public static Provenance? OrMachine(Provenance? provenance, Guid? machineId) =>
        provenance is not null
            ? provenance.MachineId is null && machineId is { } id ? provenance with { MachineId = id } : provenance
            : machineId is { } only && only != Guid.Empty ? Empty with { MachineId = only } : null;
}

/// <summary>What a client says about itself on a push, read from the <c>Protostar-Provenance</c> request header.</summary>
/// <remarks>
/// <para>
/// The header is per request, so a push of many files or skills sends it once. Its value is a list of <c>key=value</c> pairs
/// separated by <c>;</c>, each value percent-encoded (RFC 3986), for example
/// <c>os=linux; os-version=ubuntu%2024.04; arch=x64; cli=0.31.0; harness=claude-code; harness-version=2.1.346; source=~%2F.claude%2Fskills%2Fdeploy</c>.
/// </para>
/// <para>
/// It is provenance, never trusted for anything: a malformed pair is skipped, an unknown key ignored, and a header that is
/// too long or holds nothing usable reads as none, so a push is never refused for what it says here. Values are trimmed and
/// cut to a length, control characters dropped, and a source under a home folder (<c>/home/&lt;name&gt;</c>,
/// <c>/Users/&lt;name&gt;</c>, <c>/root</c>, <c>C:\Users\&lt;name&gt;</c> on any drive, and WSL's <c>/mnt/c/Users/&lt;name&gt;</c>) has it
/// replaced by <c>~</c>, in case a client did not.
/// </para>
/// </remarks>
public sealed record ReportedProvenance(
    string? OperatingSystem,
    string? OperatingSystemVersion,
    string? Architecture,
    string? CliVersion,
    string? Harness,
    string? HarnessVersion,
    string? Source)
{
    /// <summary>The request header a client reports itself in.</summary>
    public const string Header = "Protostar-Provenance";

    /// <summary>The header's description in the OpenAPI document.</summary>
    public const string HeaderDescription =
        "Where the push comes from (ADR 0012), kept on each version it stores: `key=value` pairs separated by `;`, values " +
        "percent-encoded. Keys: `os` (linux, windows, macos), `os-version`, `arch`, `cli` (protostar CLI version), `harness`, " +
        "`harness-version`, `source` (the folder pushed from, home folder as `~`). Optional; unknown keys are ignored and a " +
        "malformed header never refuses a push.";

    /// <summary>The longest header value read; a longer one is ignored whole.</summary>
    public const int MaxHeaderLength = 4096;

    /// <summary>The longest value kept for every field but the source.</summary>
    public const int MaxValueLength = 100;

    /// <summary>The longest source kept.</summary>
    public const int MaxSourceLength = 1000;

    /// <summary>Reads <paramref name="header"/>; <c>null</c> when it is absent, malformed throughout, or says nothing usable.</summary>
    public static ReportedProvenance? Parse(string? header)
    {
        if (string.IsNullOrWhiteSpace(header) || header.Length > MaxHeaderLength)
            return null;

        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in header.Split(';'))
        {
            var equals = pair.IndexOf('=');
            if (equals <= 0)
                continue;
            var key = pair[..equals].Trim();
            string value;
            try
            {
                value = Uri.UnescapeDataString(pair[(equals + 1)..].Trim());
            }
            catch (UriFormatException)
            {
                continue;
            }

            values.TryAdd(key, value);
        }

        var reported = new ReportedProvenance(
            Lower(Clean(values.GetValueOrDefault("os"), MaxValueLength)),
            Clean(values.GetValueOrDefault("os-version"), MaxValueLength),
            Lower(Clean(values.GetValueOrDefault("arch"), MaxValueLength)),
            Clean(values.GetValueOrDefault("cli"), MaxValueLength),
            Lower(Clean(values.GetValueOrDefault("harness"), MaxValueLength)),
            Clean(values.GetValueOrDefault("harness-version"), MaxValueLength),
            HomeRelative(Clean(values.GetValueOrDefault("source"), MaxSourceLength)));
        return reported == None ? null : reported;
    }

    /// <summary>This record with a different harness, for a push whose harness the registry knows better than the header.</summary>
    public ReportedProvenance WithHarness(string? harness) => harness is null ? this : this with { Harness = Lower(Clean(harness, MaxValueLength)) };

    /// <summary>This record without its source, for a push whose source the registry keeps elsewhere (a transcript's own path).</summary>
    public ReportedProvenance WithoutSource() => this with { Source = null };

    private static readonly ReportedProvenance None = new(null, null, null, null, null, null, null);

    // /home/<name>, /Users/<name> and /root, then any drive's Users folder: <drive>:\Users\<name> (either slash), and WSL's view of
    // it, /mnt/<drive>/Users/<name>. Windows folder names are not case-sensitive, so the drive forms match in any case.
    private static readonly Regex HomePrefix = new(
        @"^(?:/home/[^/]+|/Users/[^/]+|/root|(?i:[a-z]:[\\/]users[\\/][^\\/]+|/mnt/[a-z]/users/[^/]+))(?=$|[\\/])",
        RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    /// <summary><paramref name="path"/> with a leading home folder replaced by <c>~</c>; unchanged when it has none.</summary>
    public static string? HomeRelative(string? path) => path is null ? null : HomePrefix.Replace(path, "~", 1);

    private static string? Clean(string? value, int maxLength)
    {
        if (value is null)
            return null;
        var builder = new StringBuilder(value.Length);
        foreach (var c in value)
        {
            if (!char.IsControl(c))
                builder.Append(c);
        }

        var cleaned = builder.ToString().Trim();
        if (cleaned.Length > maxLength)
            cleaned = cleaned[..maxLength].TrimEnd();
        return cleaned.Length == 0 ? null : cleaned;
    }

    private static string? Lower(string? value) => value?.ToLowerInvariant();
}

/// <summary>Stores a <see cref="Provenance"/> as a <c>jsonb</c> column, camelCase, leaving unknown fields out.</summary>
public sealed class ProvenanceConverter() : Microsoft.EntityFrameworkCore.Storage.ValueConversion.ValueConverter<Provenance, string>(
    provenance => JsonSerializer.Serialize(provenance, ProvenanceJson.Options),
    json => JsonSerializer.Deserialize<Provenance>(json, ProvenanceJson.Options)!);

/// <summary>The serializer options a stored <see cref="Provenance"/> uses.</summary>
internal static class ProvenanceJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };
}
