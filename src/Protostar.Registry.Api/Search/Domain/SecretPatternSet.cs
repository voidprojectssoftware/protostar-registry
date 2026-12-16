using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Protostar.Registry.Api.Search;

/// <summary>The secret patterns as data, in the order they run, with a version that changes whenever any of them does.</summary>
/// <remarks>
/// <para>
/// What <c>GET /v1/secret-patterns</c> serves (ADR 0007): a client that holds values back before upload runs these instead of a
/// copy of its own, so the registry is the one owner of the patterns. They are <see cref="SecretRedactor"/>'s own, regex for
/// regex, without the prefilters, which only make it faster and never change what it finds.
/// </para>
/// <para>
/// <see cref="Version"/> is a hash of every pattern's type, regex, options and secret group, so it changes with any edit to the
/// patterns and with nothing else, and a client may keep a set it has by its version.
/// </para>
/// </remarks>
/// <param name="Version">Names this set: the same text for the same patterns, on every registry and every start.</param>
/// <param name="MatchTimeoutMilliseconds">The longest one pattern may spend on one text before the text counts as unscannable.</param>
/// <param name="Patterns">The patterns, in the order they run.</param>
public sealed record SecretPatternSet(string Version, int MatchTimeoutMilliseconds, IReadOnlyList<SecretPatternDefinition> Patterns)
{
    // The options that change what a pattern matches; any other (Compiled) only changes how fast it runs.
    private static readonly RegexOptions[] Meaningful =
    [
        RegexOptions.IgnoreCase, RegexOptions.Multiline, RegexOptions.ExplicitCapture, RegexOptions.Singleline,
        RegexOptions.IgnorePatternWhitespace, RegexOptions.RightToLeft, RegexOptions.ECMAScript, RegexOptions.CultureInvariant,
        RegexOptions.NonBacktracking,
    ];

    /// <summary>The set made of <paramref name="patterns"/>, versioned by what they hold.</summary>
    public static SecretPatternSet Of(IEnumerable<(string Type, Regex Regex, string? SecretGroup)> patterns, TimeSpan matchTimeout)
    {
        var definitions = patterns
            .Select(p => new SecretPatternDefinition(p.Type, p.Regex.ToString(), OptionNames(p.Regex.Options), p.SecretGroup))
            .ToList();
        var timeout = (int)matchTimeout.TotalMilliseconds;

        var canonical = new StringBuilder().Append(timeout).Append('\n');
        foreach (var d in definitions)
            canonical.Append(d.Type).Append('\0').Append(d.Regex).Append('\0').AppendJoin(',', d.Options).Append('\0').Append(d.SecretGroup).Append('\n');
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical.ToString())));

        return new SecretPatternSet(hash[..16], timeout, definitions);
    }

    private static IReadOnlyList<string> OptionNames(RegexOptions options) =>
        Meaningful.Where(o => (options & o) == o).Select(o => o.ToString()).ToList();
}

/// <summary>One secret pattern as data.</summary>
/// <param name="Type">The type a marker names, as in <c>[redacted:github-token]</c>.</param>
/// <param name="Regex">The .NET regular expression.</param>
/// <param name="Options">The <c>RegexOptions</c> it runs with, by their .NET names, such as <c>CultureInvariant</c>.</param>
/// <param name="SecretGroup">The named group that is the secret, when only part of a match is (a name and an equals sign stay); null for the whole match.</param>
public sealed record SecretPatternDefinition(string Type, string Regex, IReadOnlyList<string> Options, string? SecretGroup);
