using System.Text;
using System.Text.RegularExpressions;
using YamlDotNet.RepresentationModel;

namespace Protostar.Registry.Api.Common;

/// <summary>Reads the YAML front matter of a Markdown document: the block between a leading <c>---</c> line and the next <c>---</c> or <c>...</c> line.</summary>
/// <remarks>
/// Shared by <see cref="Skills.SkillManifestParser"/> (a skill's SKILL.md) and <see cref="Agents.AgentManifestParser"/>
/// (a custom agent's file), which read different fields out of the same fence (ADR 0003). Lenient on shape: a UTF-8 BOM
/// and blank lines before the opening fence are tolerated.
/// </remarks>
public static partial class FrontMatter
{
    /// <summary>The front matter of <paramref name="markdown"/> as a YAML mapping, or <c>null</c> when there is none.</summary>
    /// <remarks>
    /// <c>null</c> when the document has no leading fence, the block is not closed, the YAML is malformed, or its root
    /// is not a mapping.
    /// </remarks>
    public static YamlMappingNode? Read(string markdown)
    {
        if (!TryExtract(markdown, out var yaml))
            return null;

        var stream = new YamlStream();
        try
        {
            stream.Load(new StringReader(yaml));
        }
        catch (YamlDotNet.Core.YamlException)
        {
            return null;
        }

        return stream.Documents.Count > 0 && stream.Documents[0].RootNode is YamlMappingNode root ? root : null;
    }

    /// <summary>The scalar value of <paramref name="key"/>, or <c>null</c> when it is absent or not a scalar.</summary>
    public static string? Scalar(YamlMappingNode root, string key) =>
        root.Children.TryGetValue(new YamlScalarNode(key), out var node) && node is YamlScalarNode scalar
            ? scalar.Value
            : null;

    /// <summary>The values of <paramref name="key"/> as a list: a YAML sequence of scalars, or one scalar split on commas.</summary>
    /// <remarks>Empty when the key is absent or holds anything else. Empty items are dropped.</remarks>
    public static IReadOnlyList<string> Sequence(YamlMappingNode root, string key)
    {
        if (!root.Children.TryGetValue(new YamlScalarNode(key), out var node))
            return [];

        return node switch
        {
            // A YAML sequence (block or flow) of scalars.
            YamlSequenceNode seq => seq.Children
                .OfType<YamlScalarNode>()
                .Select(s => s.Value)
                .OfType<string>()
                .Where(v => v.Length > 0)
                .ToList(),
            // A single scalar, or a comma-separated string, is accepted too.
            YamlScalarNode { Value: { Length: > 0 } value } => value
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToList(),
            _ => [],
        };
    }

    /// <summary>
    /// <paramref name="markdown"/> with the top-level <c>name</c> field of its front matter set to <paramref name="name"/>;
    /// <c>null</c> when it has no front matter or no <c>name</c> field.
    /// </summary>
    /// <remarks>
    /// Only that one line changes; line endings, a leading byte order mark and everything else are kept. The CLI's rule for a
    /// renamed skill's SKILL.md and an installed agent's file (protostar-cli <c>SkillChangeService.RewriteName</c>), which a
    /// rename through MCP needs as well (ADR 0007).
    /// </remarks>
    public static string? WithName(string markdown, string name)
    {
        var bom = markdown.StartsWith('﻿') ? "﻿" : "";
        var lines = markdown[bom.Length..].Split('\n');
        if (lines.Length == 0 || lines[0].TrimEnd('\r').Trim() != "---")
            return null;

        for (var i = 1; i < lines.Length; i++)
        {
            var line = lines[i].TrimEnd('\r');
            if (line.Trim() is "---" or "...")
                return null;
            if (!NameField().IsMatch(line))
                continue;

            var ending = lines[i].EndsWith('\r') ? "\r" : "";
            lines[i] = $"name: {YamlScalar(name)}{ending}";
            return bom + string.Join('\n', lines);
        }

        return null;
    }

    /// <summary>
    /// The UTF-8 file <paramref name="content"/> with its front matter's <c>name</c> set to <paramref name="name"/>; <c>null</c> when
    /// that changes nothing: the name already says <paramref name="name"/>, there is no <c>name</c> line, or the bytes are not UTF-8.
    /// </summary>
    /// <remarks>
    /// What a client writes when it installs a renamed agent or completes a skill rename (protostar-cli <c>AgentInstaller.Named</c>),
    /// so the sync state rule can tell that copy from an edit (<see cref="SyncState"/>). A leading byte order mark is kept.
    /// </remarks>
    public static byte[]? Named(byte[] content, string name)
    {
        string text;
        try
        {
            text = StrictUtf8.GetString(content);
        }
        catch (DecoderFallbackException)
        {
            return null;
        }

        if (Read(text) is { } root && Scalar(root, "name") == name)
            return null;
        return WithName(text, name) is { } renamed ? StrictUtf8.GetBytes(renamed) : null;
    }

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary><paramref name="value"/> as a YAML scalar: plain when it is plainly safe in YAML, otherwise double-quoted.</summary>
    public static string YamlScalar(string value) =>
        PlainScalar().IsMatch(value) ? value : "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    [GeneratedRegex(@"^name\s*:")]
    private static partial Regex NameField();

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9 ._-]*$")]
    private static partial Regex PlainScalar();

    private static bool TryExtract(string markdown, out string yaml)
    {
        yaml = string.Empty;
        if (string.IsNullOrEmpty(markdown))
            return false;

        var text = markdown.Replace("\r\n", "\n").Replace('\r', '\n');
        // Tolerate a UTF-8 BOM and leading blank lines before the opening fence.
        var start = 0;
        if (text.Length > 0 && text[0] == '﻿')
            start = 1;
        while (start < text.Length && (text[start] == '\n' || text[start] == ' ' || text[start] == '\t'))
            start++;

        var lines = text[start..].Split('\n');
        if (lines.Length == 0 || lines[0].Trim() != "---")
            return false;

        var body = new List<string>();
        for (var i = 1; i < lines.Length; i++)
        {
            var trimmed = lines[i].Trim();
            if (trimmed is "---" or "...")
            {
                yaml = string.Join('\n', body);
                return true;
            }

            body.Add(lines[i]);
        }

        // No closing fence: not a valid front-matter block.
        return false;
    }
}
