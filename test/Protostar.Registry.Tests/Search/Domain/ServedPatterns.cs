using System.Text.RegularExpressions;
using Protostar.Registry.Api.Search;

namespace Protostar.Registry.Tests.Search.Domain;

/// <summary>Redacts with <see cref="SecretRedactor.Served"/> the way a client is told to: as data, compiled fresh, in order.</summary>
/// <remarks>
/// What <c>GET /v1/secret-patterns</c> documents and nothing more: each <c>regex</c> with its <c>options</c> and the served
/// timeout, replacing what it matches (or only its secret group) with the marker, before the next runs. <see cref="PrefilterCheck"/>
/// holds it to <see cref="SecretRedactor.Redact"/> on every sample the redactor tests use.
/// </remarks>
internal static class ServedPatterns
{
    private static readonly (string Marker, Regex Regex, string? Group)[] Compiled = SecretRedactor.Served.Patterns
        .Select(p => (
            SecretRedactor.Marker(p.Type),
            new Regex(p.Regex, p.Options.Aggregate(RegexOptions.None, (all, o) => all | Enum.Parse<RegexOptions>(o)),
                TimeSpan.FromMilliseconds(SecretRedactor.Served.MatchTimeoutMilliseconds)),
            p.SecretGroup))
        .ToArray();

    public static string Redact(string text)
    {
        if (string.IsNullOrEmpty(text))
            return text;

        try
        {
            foreach (var (marker, regex, group) in Compiled)
            {
                text = group is null
                    ? regex.Replace(text, marker)
                    : regex.Replace(text, m =>
                    {
                        var secret = m.Groups[group];
                        var start = secret.Index - m.Index;
                        return string.Concat(m.Value.AsSpan(0, start), marker, m.Value.AsSpan(start + secret.Length));
                    });
            }
        }
        catch (RegexMatchTimeoutException)
        {
            return SecretRedactor.Unscannable;
        }

        return text;
    }
}
