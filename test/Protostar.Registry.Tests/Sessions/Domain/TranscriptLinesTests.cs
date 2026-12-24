using System.Buffers;
using System.Text;
using System.Text.Json;
using Protostar.Registry.Api.Sessions;
using Xunit;

namespace Protostar.Registry.Tests.Sessions.Domain;

/// <summary>Contract tests for reading chunks that may end mid-line as whole lines (<see cref="TranscriptLines"/>, ADR 0024).</summary>
public sealed class TranscriptLinesTests
{
    private const string Transcript =
        "{\"type\":\"user\",\"message\":{\"content\":\"first prompt\"}}\n" +
        "{\"type\":\"assistant\",\"message\":{\"content\":[{\"type\":\"text\",\"text\":\"a reply\"}]}}\n" +
        "{\"type\":\"ai-title\",\"aiTitle\":\"A title\"}\n" +
        "{\"type\":\"user\",\"message\":{\"content\":\"second prompt\"}}\n";

    // Reads content cut at the given positions, as a reader going through the chunks in order does.
    private static (string Lines, long Unfinished) ReadCut(byte[] content, IEnumerable<int> cuts, int maxWholeLineBytes = LineAssembler.MaxWholeLineBytes)
    {
        var carried = new LineAssembler(maxWholeLineBytes);
        var scratch = new ArrayBufferWriter<byte>();
        var read = new StringBuilder();
        var start = 0;
        foreach (var end in cuts.Append(content.Length))
        {
            var lines = TranscriptLines.Advance(carried, content.AsMemory(start, end - start), scratch);
            read.Append(Encoding.UTF8.GetString(lines.Whole.Span));
            start = end;
        }

        return (read.ToString(), carried.Bytes);
    }

    [Fact]
    public void Cut_anywhere_the_chunks_read_as_the_same_whole_lines()
    {
        var content = Encoding.UTF8.GetBytes(Transcript);

        for (var a = 1; a < content.Length; a += 3)
        {
            for (var b = a + 1; b < content.Length; b += 7)
                Assert.Equal((Transcript, 0L), ReadCut(content, [a, b]));
        }
    }

    [Fact]
    public void An_unfinished_last_line_is_carried_and_not_read()
    {
        var content = Encoding.UTF8.GetBytes("{}\n{\"unfinished\":");

        Assert.Equal(("{}\n", 14L), ReadCut(content, [2, 7]));
    }

    [Fact]
    public void A_chunk_that_completes_no_line_reads_as_no_lines_and_says_how_much_is_carried()
    {
        var carried = new LineAssembler();
        carried.Add("{\"a\":"u8);

        var lines = TranscriptLines.Advance(carried, "\"bbb"u8.ToArray(), new ArrayBufferWriter<byte>());

        Assert.True(lines.Whole.IsEmpty);
        Assert.False(lines.Completes);
        Assert.Equal((5L, 9L), (lines.CarriedBytes, lines.TailBytes));
    }

    [Fact]
    public void A_line_up_to_the_bound_is_read_whole_and_a_longer_one_slimmed_however_it_is_cut()
    {
        var big = new string('A', 200_000);
        var line = $"{{\"type\":\"user\",\"message\":{{\"content\":\"look at this {big}\"}}}}\n";
        var content = Encoding.UTF8.GetBytes(line);

        Assert.Equal(line, ReadCut(content, [10, 500], maxWholeLineBytes: content.Length - 1).Lines);

        var slimmedOnce = ReadCut(content, [10, 500], maxWholeLineBytes: 100_000).Lines;
        Assert.Equal("{\"type\":\"user\",\"message\":{\"content\":\"look at this [protostar: 200000 bytes left out]\"}}\n", slimmedOnce);
        Assert.Equal(slimmedOnce, ReadCut(content, [99_999, 100_001, 150_000], maxWholeLineBytes: 100_000).Lines);
        Assert.Equal(slimmedOnce, ReadCut(content, [5], maxWholeLineBytes: 100_000).Lines);
    }

    [Fact]
    public void A_slimmed_line_keeps_its_structure_and_short_strings_and_cuts_a_long_one_back_to_a_space()
    {
        var prompt = "find the marker " + new string('B', LineSlimmer.KeptStringBytes * 3);
        var line = JsonSerializer.Serialize(new { type = "user", timestamp = "2026-12-24T10:00:00Z", message = new { content = prompt } });

        var slimmed = Slim(line);

        using var doc = JsonDocument.Parse(slimmed);
        Assert.Equal("user", doc.RootElement.GetProperty("type").GetString());
        Assert.Equal("2026-12-24T10:00:00Z", doc.RootElement.GetProperty("timestamp").GetString());
        var kept = doc.RootElement.GetProperty("message").GetProperty("content").GetString()!;
        Assert.Equal($"find the marker [protostar: {prompt.Length - 16} bytes left out]", kept);
    }

    [Fact]
    public void A_slimmed_string_never_ends_inside_an_escape()
    {
        var value = string.Concat(Enumerable.Repeat("a \"quoted\" \\ é line\n", LineSlimmer.KeptStringBytes / 10));
        var line = JsonSerializer.Serialize(new { text = value });

        using var doc = JsonDocument.Parse(Slim(line, maxWholeLineBytes: 100_000));
        var kept = doc.RootElement.GetProperty("text").GetString()!;
        Assert.Contains("bytes left out]", kept);
        Assert.StartsWith(kept[..kept.IndexOf("[protostar:", StringComparison.Ordinal)], value, StringComparison.Ordinal);
    }

    [Fact]
    public void A_line_whose_slimmed_form_is_still_too_long_becomes_one_left_out_line()
    {
        var line = "[" + string.Join(',', Enumerable.Range(0, 5000)) + "]";

        Assert.Equal($"{{\"type\":\"protostar-line-left-out\",\"bytes\":{line.Length}}}", Slim(line, maxWholeLineBytes: 1000));
    }

    [Fact]
    public void A_slimmed_huge_prompt_is_still_counted_and_its_start_searchable()
    {
        var prompt = "please read zebrafish " + Convert.ToBase64String(new byte[LineSlimmer.KeptStringBytes * 4]);
        var line = JsonSerializer.Serialize(new { type = "user", message = new { content = prompt } });

        var facts = new ClaudeCodeTranscriptParser().Parse(Encoding.UTF8.GetBytes(Slim(line) + "\n"));

        Assert.Equal((1, 1), (facts.Lines, facts.UserMessages));
        Assert.StartsWith("please read zebrafish", facts.FirstPrompt);
        Assert.Contains("zebrafish", facts.Text);
    }

    [Fact]
    public void A_100_MB_line_is_read_without_ever_being_held_whole()
    {
        var piece = Encoding.ASCII.GetBytes(Convert.ToBase64String(new byte[3_000_000]));
        var assembler = new LineAssembler();
        var output = new ArrayBufferWriter<byte>();
        var before = GC.GetAllocatedBytesForCurrentThread();

        assembler.Add("{\"type\":\"user\",\"message\":{\"content\":\"look "u8);
        for (var i = 0; i < 25; i++)
            assembler.Add(piece);
        assembler.Add("\"}}"u8);
        assembler.WriteTo(output);

        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(100_000_045, assembler.Bytes);
        Assert.InRange(allocated, 0, 2L * LineAssembler.MaxWholeLineBytes + 1024 * 1024);
        Assert.Equal("{\"type\":\"user\",\"message\":{\"content\":\"look [protostar: 100000000 bytes left out]\"}}", Encoding.UTF8.GetString(output.WrittenSpan));
    }

    [Fact]
    public void Carrying_stored_bytes_keeps_only_what_follows_their_last_newline()
    {
        var carried = new LineAssembler();
        TranscriptLines.Carry(carried, "{}\n{\"a\":"u8);
        TranscriptLines.Carry(carried, "1"u8);

        var whole = new ArrayBufferWriter<byte>();
        carried.WriteTo(whole);
        Assert.Equal("{\"a\":1", Encoding.UTF8.GetString(whole.WrittenSpan));
    }

    private static string Slim(string line, int maxWholeLineBytes = 1000)
    {
        var assembler = new LineAssembler(maxWholeLineBytes);
        var bytes = Encoding.UTF8.GetBytes(line);
        for (var i = 0; i < bytes.Length; i += 777)
            assembler.Add(bytes.AsSpan(i, Math.Min(777, bytes.Length - i)));
        var output = new ArrayBufferWriter<byte>();
        assembler.WriteTo(output);
        return Encoding.UTF8.GetString(output.WrittenSpan);
    }
}
