using Protostar.Registry.Api.Search;

namespace Protostar.Registry.Tests.Search.Domain;

/// <summary>Contract tests for <see cref="SnippetMarkup"/>: text comes back verbatim, and only a match is marked with « and ».</summary>
/// <remarks>
/// A headline here is what <c>ts_headline</c> makes of <see cref="SnippetMarkup.Escape"/>'s output: the escaped text, with
/// <c>&lt;</c> and <c>&gt;</c> (the markers in <see cref="SnippetMarkup.Options"/>) put around each match.
/// </remarks>
public sealed class SnippetMarkupTests
{
    // As ts_headline would mark `word` in the escaped text: the first occurrence, between its markers.
    private static string Headline(string text, string word)
    {
        var escaped = SnippetMarkup.Escape(text);
        var at = escaped.IndexOf(word, StringComparison.Ordinal);
        return escaped[..at] + "<" + word + ">" + escaped[(at + word.Length)..];
    }

    [Theory]
    [InlineData("git checkout <branch>")]
    [InlineData("implement List<T> and Dictionary<TKey, TValue>")]
    [InlineData("wrap it in <b>bold</b> or <script>alert(1)</script>")]
    [InlineData("write &lt; for <, &amp; for & and &gt; for >")]
    [InlineData("a & b && c &; &amp &lt")]
    [InlineData("")]
    public void Escaped_text_with_no_match_decodes_to_itself(string text) =>
        Assert.Equal(text, SnippetMarkup.Decode(SnippetMarkup.Escape(text)));

    [Fact]
    public void Escaped_text_holds_no_marker_character()
    {
        var escaped = SnippetMarkup.Escape("<branch> <b>x</b> a<b c>d >< <<>>");

        Assert.DoesNotContain("<", escaped, StringComparison.Ordinal);
        Assert.DoesNotContain(">", escaped, StringComparison.Ordinal);
    }

    [Fact]
    public void A_match_beside_a_placeholder_is_marked_and_the_placeholder_kept()
    {
        Assert.Equal("git «checkout» <branch>", SnippetMarkup.Decode(Headline("git checkout <branch>", "checkout")));
    }

    [Fact]
    public void A_match_inside_tags_in_the_text_is_marked_and_the_tags_kept()
    {
        Assert.Equal("wrap <b>«bold»</b> &lt;", SnippetMarkup.Decode(Headline("wrap <b>bold</b> &lt;", "bold")));
    }

    [Fact]
    public void Match_markers_in_the_text_itself_are_shown_as_single_guillemets()
    {
        var snippet = SnippetMarkup.Decode(Headline("the «pinned» note says » and «", "pinned"));

        Assert.Equal("the ‹«pinned»› note says › and ‹", snippet);
        Assert.Equal(1, snippet.Count(c => c == SnippetMarkup.MatchStart));
        Assert.Equal(1, snippet.Count(c => c == SnippetMarkup.MatchEnd));
    }

    [Fact]
    public void The_markers_are_the_ones_clients_parse()
    {
        Assert.Equal(SearchService.MatchStart, SnippetMarkup.MatchStart.ToString());
        Assert.Equal(SearchService.MatchEnd, SnippetMarkup.MatchEnd.ToString());
        Assert.Equal('«', SnippetMarkup.MatchStart);
        Assert.Equal('»', SnippetMarkup.MatchEnd);
    }

    [Theory]
    [InlineData("&", "&")]
    [InlineData("&am", "&am")]
    [InlineData("&lt", "&lt")]
    [InlineData("&quot;", "&quot;")]
    public void An_ampersand_that_starts_no_escape_is_kept(string headline, string snippet) =>
        Assert.Equal(snippet, SnippetMarkup.Decode(headline));
}
