using System.Text;

namespace Protostar.Registry.Api.Search;

/// <summary>Keeps a search snippet's text verbatim through <c>ts_headline</c>, and its match markers unambiguous (registry#203).</summary>
/// <remarks>
/// <para>
/// <c>ts_headline</c> parses its text with the default parser, which reads <c>&lt;branch&gt;</c> or <c>&lt;T&gt;</c> as an
/// HTML tag and drops it from the headline. So the text is escaped first (<see cref="Escape"/>): <c>&amp;</c>,
/// <c>&lt;</c> and <c>&gt;</c> become <c>&amp;amp;</c>, <c>&amp;lt;</c> and <c>&amp;gt;</c>, which the parser reads as
/// entities and the headline keeps as they are. The escaped text then holds no <c>&lt;</c> or <c>&gt;</c> of its own, so
/// those are the markers <c>ts_headline</c> puts around a match (<see cref="Options"/>), and they cannot collide with the
/// text. <see cref="Decode"/> turns them into <see cref="MatchStart"/> and <see cref="MatchEnd"/> and unescapes the rest.
/// </para>
/// <para>
/// The snippet keeps the format clients parse: each match between « and », with no escape. A « or » in the text itself
/// would read as a marker, so it is shown as ‹ or › instead; the snippet is for reading, and the full text is a fetch away.
/// Only how the snippet is cut and marked changes: the stored <c>tsvector</c>, the query and so the ranking are as before.
/// </para>
/// </remarks>
public static class SnippetMarkup
{
    /// <summary>Marks the start of a match in a snippet.</summary>
    public const char MatchStart = '«';

    /// <summary>Marks the end of a match in a snippet.</summary>
    public const char MatchEnd = '»';

    /// <summary>Shown in place of a <see cref="MatchStart"/> in the text itself.</summary>
    public const char TextMatchStart = '‹';

    /// <summary>Shown in place of a <see cref="MatchEnd"/> in the text itself.</summary>
    public const char TextMatchEnd = '›';

    // What ts_headline puts around a match: characters the escaped text never holds.
    private const char HeadlineStart = '<';
    private const char HeadlineEnd = '>';

    /// <summary>The <c>ts_headline</c> options: its markers, and how long a snippet is and how many fragments it has.</summary>
    public const string Options = "StartSel=\"<\", StopSel=\">\", MaxWords=30, MinWords=12, ShortWord=2, MaxFragments=2, FragmentDelimiter=\" ... \"";

    /// <summary>What <c>ts_headline</c> is given for <paramref name="text"/>: <c>&amp;</c> escaped first, so it is not escaped twice.</summary>
    /// <remarks><see cref="SearchService"/>'s query does the same in SQL, with <c>replace</c>.</remarks>
    public static string Escape(string text) =>
        text.Replace("&", "&amp;", StringComparison.Ordinal).Replace("<", "&lt;", StringComparison.Ordinal).Replace(">", "&gt;", StringComparison.Ordinal);

    /// <summary>The headline <c>ts_headline</c> made from escaped text, as the snippet clients read.</summary>
    /// <remarks>An <c>&amp;</c> that starts none of the three escapes, which escaped text never has, is kept as it is.</remarks>
    public static string Decode(string headline)
    {
        var snippet = new StringBuilder(headline.Length);
        for (var i = 0; i < headline.Length; i++)
        {
            var c = headline[i];
            switch (c)
            {
                case HeadlineStart:
                    snippet.Append(MatchStart);
                    break;
                case HeadlineEnd:
                    snippet.Append(MatchEnd);
                    break;
                case MatchStart:
                    snippet.Append(TextMatchStart);
                    break;
                case MatchEnd:
                    snippet.Append(TextMatchEnd);
                    break;
                case '&' when Entity(headline, i + 1, "amp;"):
                    snippet.Append('&');
                    i += 4;
                    break;
                case '&' when Entity(headline, i + 1, "lt;"):
                    snippet.Append('<');
                    i += 3;
                    break;
                case '&' when Entity(headline, i + 1, "gt;"):
                    snippet.Append('>');
                    i += 3;
                    break;
                default:
                    snippet.Append(c);
                    break;
            }
        }

        return snippet.ToString();
    }

    private static bool Entity(string text, int start, string name) =>
        text.AsSpan(start).StartsWith(name, StringComparison.Ordinal);
}
