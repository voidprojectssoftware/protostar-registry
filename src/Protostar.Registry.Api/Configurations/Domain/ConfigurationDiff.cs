using System.Text;
using System.Text.Json.Nodes;

namespace Protostar.Registry.Api.Configurations;

/// <summary>Two configuration documents compared entry by entry: what is only on one side, what differs, and how much is equal.</summary>
/// <remarks>
/// <para>
/// The one classification every client shows (ADR 0004, ADR 0007): <c>config diff</c>, the apply preview (4.3) and the MCP
/// <c>diff_config</c> tool. Entries are matched by key. Home folders are already <c>~</c> in both documents, so they never
/// differ. A held-back value compares by name only: <c>{"heldBack": true}</c> on both sides is equal whatever pattern held it
/// back, and a name present on one side only is a difference. A file compares by its hash and executable bit; when both
/// sides are small UTF-8 text, the difference also carries a line diff.
/// </para>
/// <para>
/// Every value shown is redacted (<see cref="ConfigurationDocument.ToJson"/>), as every read is, so a value matching a pattern
/// added since it was pushed reads as a marker. Equal entries are counted, not listed.
/// </para>
/// </remarks>
/// <param name="Equal">How many entries both sides have with the same value.</param>
/// <param name="Entries">Each entry that is on one side only or differs, sorted by key.</param>
public sealed record ConfigurationDiff(int Equal, IReadOnlyList<EntryDifference> Entries)
{
    /// <summary>The largest file, in bytes, a line diff is made for.</summary>
    public const int MaxTextDiffBytes = 64 * 1024;

    /// <summary>Compares <paramref name="left"/> with <paramref name="right"/>.</summary>
    public static ConfigurationDiff Compare(ConfigurationDiffSide left, ConfigurationDiffSide right)
    {
        var leftEntries = SideEntries(left);
        var rightEntries = SideEntries(right);
        var equal = 0;
        var differences = new List<EntryDifference>();

        foreach (var key in leftEntries.Keys.Union(rightEntries.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            leftEntries.TryGetValue(key, out var l);
            rightEntries.TryGetValue(key, out var r);
            if (l is not null && r is not null && JsonNode.DeepEquals(Comparable(l.Entry), Comparable(r.Entry)))
            {
                equal++;
                continue;
            }

            var change = l is null ? EntryChange.OnlyRight : r is null ? EntryChange.OnlyLeft : EntryChange.Changed;
            var marks = new List<MachineSpecificMark>();
            if (l is not null)
                marks.AddRange(MachineSpecificPolicy.Reasons(l.Entry, right.OperatingSystem).Select(reason => new MachineSpecificMark(DiffSideName.Left, reason)));
            if (r is not null)
                marks.AddRange(MachineSpecificPolicy.Reasons(r.Entry, left.OperatingSystem).Select(reason => new MachineSpecificMark(DiffSideName.Right, reason)));

            var kind = (l ?? r)!.Entry["kind"]!.GetValue<string>();
            differences.Add(new EntryDifference(key, kind, change, l?.Entry, r?.Entry, TextDiffOf(key, l, r), marks));
        }

        return new ConfigurationDiff(equal, differences);
    }

    // Raw is the stored bytes, to tell text from binary; Shown is the redacted bytes a line diff is made of.
    private sealed record SideEntry(JsonObject Entry, byte[]? Raw, byte[]? Shown);

    // Each entry as shown (redacted, without its base64 content), with a file's redacted bytes beside it.
    private static Dictionary<string, SideEntry> SideEntries(ConfigurationDiffSide side)
    {
        var json = side.Document.ToJson(side.Files, redacted: true);
        var entries = new Dictionary<string, SideEntry>(StringComparer.Ordinal);
        foreach (var entry in json["entries"]!.AsArray().OfType<JsonObject>())
        {
            var key = entry["key"]!.GetValue<string>();
            byte[]? shown = null;
            if (entry["content"] is JsonValue base64 && base64.TryGetValue<string>(out var text))
                shown = Convert.FromBase64String(text);
            entry.Remove("content");
            entries[key] = new SideEntry(entry, side.Files.GetValueOrDefault(key), shown);
        }

        return entries;
    }

    // What decides equality: the entry with every held-back marker reduced to {"heldBack": true}, so the pattern that held a
    // value back is not a difference, only whether the name is there.
    private static JsonNode? Comparable(JsonNode? node) => node switch
    {
        JsonObject obj when obj["heldBack"] is JsonValue held && held.TryGetValue<bool>(out var isHeld) && isHeld =>
            new JsonObject(obj.Where(p => p.Key != "secretType").Select(p => KeyValuePair.Create(p.Key, Comparable(p.Value)))),
        JsonObject obj => new JsonObject(obj.Select(p => KeyValuePair.Create(p.Key, Comparable(p.Value)))),
        JsonArray array => new JsonArray(array.Select(Comparable).ToArray()),
        null => null,
        _ => node.DeepClone(),
    };

    private static string? TextDiffOf(string key, SideEntry? left, SideEntry? right)
    {
        if (left is not { Raw: { } a, Shown: { } shownLeft } || right is not { Raw: { } b, Shown: { } shownRight }
            || a.Length > MaxTextDiffBytes || b.Length > MaxTextDiffBytes || !IsText(a) || !IsText(b))
            return null;
        return TextDiff.Unified(Encoding.UTF8.GetString(shownLeft), Encoding.UTF8.GetString(shownRight), $"left/{key}", $"right/{key}");
    }

    private static bool IsText(byte[] bytes)
    {
        try
        {
            _ = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes);
            return !bytes.Contains((byte)0);
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }
}

/// <summary>Two documents, the two sides of a <see cref="ConfigurationDiff"/>.</summary>
/// <param name="Document">The document.</param>
/// <param name="Files">Its files' bytes by entry key; a held-back file has none.</param>
/// <param name="OperatingSystem">The operating system of the machine it is from, such as <c>linux</c> or <c>windows</c>; <c>unknown</c> when not known.</param>
public sealed record ConfigurationDiffSide(ConfigurationDocument Document, IReadOnlyDictionary<string, byte[]> Files, string OperatingSystem);

/// <summary>One entry that is on one side only, or differs.</summary>
/// <param name="Key">The entry key.</param>
/// <param name="Kind">The entry kind.</param>
/// <param name="Change">One of <see cref="EntryChange"/>'s values.</param>
/// <param name="Left">The left side's entry, redacted and without file bytes; <c>null</c> when only the right has it.</param>
/// <param name="Right">The right side's entry, likewise.</param>
/// <param name="TextDiff">For a file that is small UTF-8 text on both sides, a unified line diff from left to right; otherwise <c>null</c>.</param>
/// <param name="MachineSpecific">Why a side's value may not fit the other machine; empty when nothing was found.</param>
public sealed record EntryDifference(
    string Key, string Kind, string Change, JsonObject? Left, JsonObject? Right, string? TextDiff, IReadOnlyList<MachineSpecificMark> MachineSpecific);

/// <summary>A side's value that is tied to its machine: a path outside the home folder, a drive letter, a script for another system.</summary>
/// <param name="Side"><see cref="DiffSideName.Left"/> or <see cref="DiffSideName.Right"/>.</param>
/// <param name="Reason">What was found, for a person to read, such as <c>a path outside the home folder: /opt/tools/x.sh</c>.</param>
public sealed record MachineSpecificMark(string Side, string Reason);

/// <summary>How an entry differs; equal entries are only counted.</summary>
public static class EntryChange
{
    /// <summary>Only the left side has the entry.</summary>
    public const string OnlyLeft = "only-left";

    /// <summary>Only the right side has the entry.</summary>
    public const string OnlyRight = "only-right";

    /// <summary>Both have it, with different values.</summary>
    public const string Changed = "changed";
}

/// <summary>The names of a diff's two sides.</summary>
public static class DiffSideName
{
    /// <summary>The first side named.</summary>
    public const string Left = "left";

    /// <summary>The second side named.</summary>
    public const string Right = "right";
}
