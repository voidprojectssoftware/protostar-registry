using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Protostar.Registry.Api.Configurations;

/// <summary>Finds what in an entry is tied to the machine it came from, so a diff or an apply preview can point it out (ADR 0004).</summary>
/// <remarks>
/// <para>
/// The home folder is stored as <c>~</c>, so a path under it carries to any machine. What does not: an absolute path outside
/// home (<c>/opt/x</c>), a Windows drive path (<c>C:\Tools\x.exe</c>), a shell script when the other machine runs Windows,
/// and a PowerShell script when it does not. The other machine is the one the value would be compared with or applied to;
/// when its system is <c>unknown</c>, only the path rules apply.
/// </para>
/// <para>
/// Strings are read as a shell would split them (spaces, quotes, <c>=</c>), so <c>python3 /opt/x.py</c> and
/// <c>--config=/etc/x</c> are found and a URL is not taken for a path. A single-segment switch like <c>cmd /c</c> is not a path.
/// Held-back values hold nothing to read.
/// </para>
/// </remarks>
public static partial class MachineSpecificPolicy
{
    // How many reasons one side of one entry lists; a long command line can name many paths.
    private const int MaxReasons = 5;

    /// <summary>Why <paramref name="entry"/>'s value is tied to its machine, compared with a machine running <paramref name="otherOperatingSystem"/>.</summary>
    /// <param name="entry">A document entry: <c>key</c>, <c>kind</c> and its <c>value</c>.</param>
    /// <param name="otherOperatingSystem">The other machine's system: <c>linux</c>, <c>macos</c>, <c>windows</c> or <c>unknown</c>.</param>
    /// <returns>Each reason once, in the order found; empty when there is none.</returns>
    public static IReadOnlyList<string> Reasons(JsonObject entry, string otherOperatingSystem)
    {
        var reasons = new List<string>();
        var key = entry["key"]?.GetValue<string>() ?? "";
        if (key.StartsWith(ConfigurationDocument.KindPrefixes["file"], StringComparison.Ordinal))
            AddScript(key, otherOperatingSystem, reasons);

        foreach (var text in Strings(entry["value"]))
        {
            foreach (var token in Separator().Split(text).Where(t => t.Length > 0))
            {
                if (DrivePath().IsMatch(token))
                    Add(reasons, $"a Windows drive path: {token}");
                else if (PosixPath().IsMatch(token))
                    Add(reasons, $"a path outside the home folder: {token}");
                AddScript(token, otherOperatingSystem, reasons);
            }
        }

        return reasons.Take(MaxReasons).ToList();
    }

    private static void AddScript(string text, string otherOperatingSystem, List<string> reasons)
    {
        var windows = otherOperatingSystem == "windows";
        if (windows && text.EndsWith(".sh", StringComparison.OrdinalIgnoreCase))
            Add(reasons, $"a shell script, and the other machine runs Windows: {text}");
        else if (!windows && otherOperatingSystem != "unknown" && text.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase))
            Add(reasons, $"a PowerShell script, and the other machine runs {otherOperatingSystem}: {text}");
    }

    private static void Add(List<string> reasons, string reason)
    {
        if (!reasons.Contains(reason, StringComparer.Ordinal))
            reasons.Add(reason);
    }

    private static IEnumerable<string> Strings(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj when obj["heldBack"] is JsonValue held && held.TryGetValue<bool>(out var isHeld) && isHeld:
                yield break;
            case JsonObject obj:
                foreach (var text in obj.SelectMany(p => Strings(p.Value)))
                    yield return text;
                break;
            case JsonArray array:
                foreach (var text in array.SelectMany(Strings))
                    yield return text;
                break;
            case JsonValue value when value.TryGetValue<string>(out var text):
                yield return text;
                break;
        }
    }

    [GeneratedRegex(@"[\s""'=`;|&<>()]+")]
    private static partial Regex Separator();

    [GeneratedRegex(@"\A[A-Za-z]:[\\/]")]
    private static partial Regex DrivePath();

    // A leading slash and at least one more segment: /opt/x, /usr/local/bin/tool. Not //host, not /c.
    [GeneratedRegex(@"\A/[^/\s]+/")]
    private static partial Regex PosixPath();
}
