using Protostar.Registry.Api.Search;
using System.Buffers;

namespace Protostar.Registry.Tests.Search.Domain;

/// <summary>Redacts the way the registry does, and asserts the result is what it would be with no prefilters, and with the served patterns.</summary>
/// <remarks>
/// <see cref="SecretRedactor"/> skips a slow pattern on text holding none of its declared literals. A literal missing
/// from a list would silently skip a secret, so every sample the redactor tests use goes through here: the corpus is
/// every call these tests make, positive and negative samples and the seeded fuzz alike, and no separate list of
/// samples can fall behind them.
/// </remarks>
internal static class PrefilterCheck
{
    /// <summary><see cref="SecretRedactor.Redact"/>, checked against the run without prefilters.</summary>
    public static string Redact(string text)
    {
        string full;
        using (SecretRedactor.WithoutPrefilters())
            full = SecretRedactor.Redact(text);

        var filtered = SecretRedactor.Redact(text);
        Assert.True(full == filtered, $"The prefilters changed the output for: {text}\nwithout: {full}\nwith:    {filtered}");
        AssertSpans(text, filtered);
        var served = ServedPatterns.Redact(text);
        Assert.True(served == filtered, $"The served patterns differ from the redactor for: {text}\nredactor: {filtered}\nserved:   {served}");
        return filtered;
    }

    // RedactWithSpans gives the same text as Redact, and its spans account for it: every character outside a marker is the
    // original's, in order, and each marker replaces exactly the stretch of the original between those.
    private static void AssertSpans(string text, string redacted)
    {
        var view = SecretRedactor.RedactWithSpans(text);
        Assert.True(view.Text == redacted, $"RedactWithSpans differs from Redact for: {text}\nRedact: {redacted}\nspans:  {view.Text}");

        var (at, original) = (0, 0);
        foreach (var span in view.Spans)
        {
            Assert.Equal(text.Substring(original, span.OriginalStart - original), view.Text[at..span.Start]);
            Assert.StartsWith("[redacted:", view.Text.Substring(span.Start, span.Length));
            (at, original) = (span.End, span.OriginalStart + span.OriginalLength);
        }

        Assert.Equal(text[original..], view.Text[at..]);
    }

    /// <summary><see cref="JsonLineRedactor.Redact"/>, checked against the run without prefilters.</summary>
    public static byte[] RedactJsonLines(ReadOnlySpan<byte> content)
    {
        var full = new ArrayBufferWriter<byte>();
        using (SecretRedactor.WithoutPrefilters())
            JsonLineRedactor.Redact(content, full);

        var filtered = new ArrayBufferWriter<byte>();
        JsonLineRedactor.Redact(content, filtered);
        Assert.True(full.WrittenSpan.SequenceEqual(filtered.WrittenSpan),
            $"The prefilters changed the output for: {System.Text.Encoding.UTF8.GetString(content)}");
        return filtered.WrittenSpan.ToArray();
    }
}
