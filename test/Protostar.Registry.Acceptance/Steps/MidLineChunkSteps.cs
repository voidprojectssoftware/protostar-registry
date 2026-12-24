using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Protostar.Registry.Acceptance.Support;
using Protostar.Registry.Api.Sessions;
using Reqnroll;
using Xunit;

namespace Protostar.Registry.Acceptance.Steps;

/// <summary>Steps for <c>MidLineChunks.feature</c>: a transcript cut into chunks that end in the middle of a line (registry#343, ADR 0024).</summary>
[Binding]
public sealed class MidLineChunkSteps
{
    private const string BigPrompt = "please read zebrafish";

    private readonly RegistryScenario _scenario;
    private readonly List<(long Offset, int Length, int SentBytes, bool EndsLine)> _sent = [];
    private string _key = "";
    private byte[] _content = [];
    private (long Start, long End) _bigLine;
    private int _limit;
    private HttpResponseMessage? _refused;

    public MidLineChunkSteps(RegistryScenario scenario) => _scenario = scenario;

    private RegistryUser Alice => _scenario.User("alice");

    [Given("a running registry whose transcript chunks are at most {int} bytes as sent")]
    public Task GivenALimit(int bytes)
    {
        _limit = bytes;
        return _scenario.StartAsync(settings: new Dictionary<string, string> { ["UploadLimits:TranscriptChunkBytes"] = bytes.ToString() });
    }

    [Given("alice has a session whose second line is 20 MB of random base64, too large to send whole")]
    public void GivenTheSession()
    {
        _key = Guid.NewGuid().ToString();
        // 15,000,000 random bytes are 20,000,000 characters of base64, which zstd leaves at about 15 MB.
        var base64 = Convert.ToBase64String(RandomNumberGenerator.GetBytes(15_000_000));
        var big = Alice.PromptLine(_key, $"{BigPrompt} PAYLOAD").ToJsonString().Replace("PAYLOAD", base64, StringComparison.Ordinal);
        var before = Alice.PromptLine(_key, "before the big line").ToJsonString() + "\n";
        var after = Alice.PromptLine(_key, "after the big line").ToJsonString() + "\n";
        _content = Encoding.UTF8.GetBytes(before + big + "\n" + after);
        _bigLine = (Encoding.UTF8.GetByteCount(before), Encoding.UTF8.GetByteCount(before + big));
        Assert.True(Zstd(_content.AsSpan((int)_bigLine.Start, (int)(_bigLine.End - _bigLine.Start))).Length > _limit,
            "The long line must be too large to send whole.");
    }

    [When("alice backs up the session in chunks of at most {int} bytes as sent, cut wherever they fall")]
    public async Task WhenBackedUp(int bytes)
    {
        await RegisterAsync();
        await SendFromAsync(0, bytes, chunks: int.MaxValue);
    }

    [When("alice sends the first {int} chunks of the session in chunks of at most {int} bytes as sent")]
    public async Task WhenSendsTheFirst(int chunks, int bytes)
    {
        await RegisterAsync();
        await SendFromAsync(0, bytes, chunks);
    }

    [When("her third chunk arrives damaged, and is refused with 400")]
    public async Task WhenTheThirdArrivesDamaged()
    {
        var offset = _sent[^1].Offset + _sent[^1].Length;
        var piece = _content.AsSpan((int)offset, LargestPiece((int)offset, _limit)).ToArray();
        // The body's last bytes changed on the way: the hash the client sent no longer matches.
        var damaged = (byte[])piece.Clone();
        damaged[^1] ^= 0x20;
        var response = await AppendAsync(offset, damaged, Sha256(piece));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [When("she sends her second chunk again, and is refused with 409 and the position after it")]
    public async Task WhenSendsTheSecondAgain()
    {
        var (offset, length, _, _) = _sent[1];
        var piece = _content.AsSpan((int)offset, length).ToArray();
        _refused = await AppendAsync(offset, piece, Sha256(piece));
        Assert.Equal(HttpStatusCode.Conflict, _refused.StatusCode);
        var problem = (await _refused.Content.ReadFromJsonAsync<JsonObject>())!;
        Assert.Equal((1, offset + length), (problem["revision"]!.GetValue<int>(), problem["length"]!.GetValue<long>()));
    }

    [Then("the registry holds the session up to the middle of the long line")]
    public async Task ThenHeldToTheMiddle()
    {
        var length = (await TranscriptAsync())["length"]!.GetValue<long>();
        Assert.Equal(_sent[^1].Offset + _sent[^1].Length, length);
        Assert.InRange(length, _bigLine.Start + 1, _bigLine.End - 1);
        var pending = long.Parse((await _scenario.QueryAsync("""SELECT "PendingLineBytes" FROM "Transcripts" """)).Single()[0]!);
        Assert.Equal(length - _bigLine.Start, pending);
    }

    [When("alice resumes from the position the registry gives, in chunks of at most {int} bytes as sent")]
    public async Task WhenResumes(int bytes)
    {
        var position = await TranscriptAsync();
        Assert.Equal(1, position["revision"]!.GetValue<int>());
        await SendFromAsync(position["length"]!.GetValue<long>(), bytes, chunks: int.MaxValue);
    }

    [When("alice backs up a session of 3 prompts, one whole line per chunk")]
    public async Task WhenBacksUpWholeLines()
    {
        _key = Guid.NewGuid().ToString();
        var lines = new[] { "the first whole line", "the second whole line", "the third whole line" }
            .Select(p => Encoding.UTF8.GetBytes(Alice.PromptLine(_key, p).ToJsonString() + "\n")).ToList();
        _content = lines.SelectMany(l => l).ToArray();
        await RegisterAsync();
        long offset = 0;
        foreach (var line in lines)
        {
            var response = await AppendAsync(offset, line, Sha256(line));
            Assert.True(response.IsSuccessStatusCode, $"Appending answered {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
            offset += line.Length;
        }
    }

    [When("the registry compacts the long session")]
    public async Task WhenCompacted()
    {
        var transcriptId = Guid.Parse((await _scenario.QueryAsync("""SELECT "Id" FROM "Transcripts" """)).Single()[0]!);
        await using var scope = _scenario.Factory.Services.CreateAsyncScope();
        var result = await scope.ServiceProvider.GetRequiredService<TranscriptCompactor>().CompactAsync(transcriptId, false, CancellationToken.None);
        Assert.Equal(0, result.Failed);
    }

    [When("the chunk that ended the long line lost its search entries, so searching for {string} finds nothing")]
    public async Task WhenTheEndingChunkLostItsEntries(string query)
    {
        var ending = (await _scenario.QueryAsync(
            $"""SELECT "Id", "CarriedBytes" FROM "TranscriptChunks" WHERE "Offset" < {_bigLine.End + 1} AND "Offset" + "Length" > {_bigLine.End}""")).Single();
        Assert.NotEqual("0", ending[1]);
        await _scenario.ExecuteAsync($"""DELETE FROM "SearchEntries" WHERE "ChunkId" = '{ending[0]}'""");
        Assert.Empty((await Alice.GetJsonAsync($"/v1/search?q={Uri.EscapeDataString(query)}")).AsArray());
    }

    [When("the session was summarized by an older registry")]
    public Task WhenSummarizedByAnOlderRegistry() => _scenario.ExecuteAsync(
        $"""UPDATE "Transcripts" SET "Summary_ParserVersion" = {TranscriptSummary.CurrentParserVersion - 1}, "Summary_FirstPrompt" = 'wrong', "Summary_UserMessages" = 0, "Summary_Lines" = 0""");

    [When("the registry reprocesses the session, re-indexing {int} chunk(s) and rebuilding {int} summary/summaries")]
    public async Task WhenReprocessed(int chunks, int summaries)
    {
        await using var scope = _scenario.Factory.Services.CreateAsyncScope();
        var result = await scope.ServiceProvider.GetRequiredService<TranscriptReprocessor>().RunAsync(CancellationToken.None);
        Assert.Equal((chunks, summaries, 0), (result.Chunks, result.Summaries, result.Failed));
    }

    [Then("every chunk was taken, and the long line was cut across several of them")]
    public void ThenEveryChunkWasTaken()
    {
        Assert.All(_sent, s => Assert.InRange(s.SentBytes, 1, _limit));
        Assert.Equal(_content.Length, _sent.Sum(s => (long)s.Length));
        var cutMidLine = _sent.Count(s => !s.EndsLine);
        Assert.True(cutMidLine >= 3, $"Only {cutMidLine} chunks ended mid-line.");
    }

    [Then("downloading the session gives exactly the bytes she wrote")]
    public async Task ThenDownloadIsExact()
    {
        var read = await Alice.Http.GetByteArrayAsync($"/v1/transcripts/{RegistryUser.Harness}/{_key}/content");
        Assert.Equal(_content.Length, read.Length);
        Assert.True(_content.AsSpan().SequenceEqual(read), "The download differs from what was uploaded.");
    }

    [Then("the session shows {int} lines, {int} prompts and the first prompt {string}")]
    public async Task ThenTheSessionShows(int lines, int prompts, string firstPrompt)
    {
        var transcript = await TranscriptAsync();
        var malformed = (await _scenario.QueryAsync("""SELECT "Summary_MalformedLines" FROM "Transcripts" """)).Single()[0];
        Assert.Equal(
            (lines, prompts, firstPrompt, "0"),
            (transcript["lines"]!.GetValue<int>(), transcript["userMessages"]!.GetValue<int>(), transcript["firstPrompt"]!.GetValue<string>(), malformed));
    }

    [Then("reading the session redacted gives its 3 lines, the long one with its base64 left out")]
    public async Task ThenRedactedReadSlimsTheLongLine()
    {
        var lines = await RedactedLinesAsync();
        Assert.Equal(3, lines.Count);
        Assert.Equal("before the big line", Prompt(lines[0]));
        Assert.Matches(@$"^{BigPrompt} \[protostar: \d+ bytes left out\]$", Prompt(lines[1]));
        Assert.Equal("after the big line", Prompt(lines[2]));
    }

    [Then("reading the session redacted gives its 3 lines")]
    public async Task ThenRedactedReadGivesTheLines()
    {
        var lines = await RedactedLinesAsync();
        Assert.Equal(new[] { "the first whole line", "the second whole line", "the third whole line" }, lines.Select(Prompt));
    }

    [Then("reading the session through MCP gives the prompts {string}, {string} and {string}")]
    public async Task ThenMcpGivesThePrompts(string first, string second, string third)
    {
        var created = await Alice.Http.PostAsJsonAsync("/v1/access-tokens", new { name = "mid-line", readOnly = true });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var token = (await created.Content.ReadFromJsonAsync<JsonObject>())!["value"]!.GetValue<string>();
        await using var client = await RegistryMcp.ConnectAsync(_scenario, token);
        var read = RegistryMcp.Json(await client.CallToolAsync("get_session", new Dictionary<string, object?> { ["id"] = _key }));
        var prompts = read["messages"]!.AsArray().Where(m => m!["type"]!.GetValue<string>() == "prompt").Select(m => m!["text"]!.GetValue<string>()).ToList();
        Assert.Equal(3, prompts.Count);
        Assert.Equal(first, prompts[0]);
        Assert.StartsWith(second + " [protostar: ", prompts[1]);
        Assert.Equal(third, prompts[2]);
    }

    [Then("searching for {string} finds the session")]
    public async Task ThenSearchFinds(string query)
    {
        var hits = (await Alice.GetJsonAsync($"/v1/search?q={Uri.EscapeDataString(query)}")).AsArray();
        Assert.Contains(hits, h => h!["kind"]!.GetValue<string>() == "session" && h["key"]!.GetValue<string>() == _key);
    }

    [Then("the session's chunks are stored in fewer blobs than chunks")]
    public async Task ThenFewerBlobs()
    {
        var rows = await _scenario.QueryAsync("""SELECT "BlobKey" FROM "TranscriptChunks" """);
        Assert.InRange(rows.Select(r => r[0]).Distinct().Count(), 1, rows.Count - 1);
    }

    [Then("no chunk of the session continued a line, and none is left unfinished")]
    public async Task ThenNothingCarried()
    {
        Assert.Equal("0", (await _scenario.QueryAsync("""SELECT coalesce(sum("CarriedBytes"), 0) FROM "TranscriptChunks" """)).Single()[0]);
        Assert.Equal("0", (await _scenario.QueryAsync("""SELECT "PendingLineBytes" FROM "Transcripts" """)).Single()[0]);
    }

    private async Task RegisterAsync()
    {
        var registered = await Alice.Http.PutAsJsonAsync($"/v1/transcripts/{RegistryUser.Harness}/{_key}", new
        {
            kind = "session",
            machineId = await Alice.EnsureMachineAsync(),
            sourcePath = $"/home/alice/.claude/projects/demo/{_key}.jsonl",
        });
        Assert.True(registered.IsSuccessStatusCode, $"Registering answered {(int)registered.StatusCode}");
    }

    // Sends the file from offset as a client that may cut anywhere does: each chunk the largest piece whose zstd fits the limit.
    private async Task SendFromAsync(long offset, int limit, int chunks)
    {
        for (var sent = 0; sent < chunks && offset < _content.Length; sent++)
        {
            var length = LargestPiece((int)offset, limit);
            var piece = _content.AsSpan((int)offset, length).ToArray();
            var response = await AppendAsync(offset, piece, Sha256(piece));
            Assert.True(response.IsSuccessStatusCode, $"Appending at {offset} answered {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
            _sent.Add((offset, length, Zstd(piece).Length, piece[^1] == (byte)'\n'));
            offset += length;
        }
    }

    private int LargestPiece(int offset, int limit)
    {
        var length = Math.Min(Transcript.MaxChunkBytes, _content.Length - offset);
        while (Zstd(_content.AsSpan(offset, length)).Length > limit)
            length = length * 9 / 10;
        return length;
    }

    private async Task<HttpResponseMessage> AppendAsync(long offset, byte[] piece, string sha256)
    {
        var body = new ByteArrayContent(Zstd(piece));
        body.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        body.Headers.ContentEncoding.Add("zstd");
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"/v1/transcripts/{RegistryUser.Harness}/{_key}/content?revision=1&offset={offset}&machineId={await Alice.EnsureMachineAsync()}")
        {
            Content = body,
        };
        request.Headers.Add("X-Content-SHA256", sha256);
        return await Alice.Http.SendAsync(request);
    }

    private async Task<JsonNode> TranscriptAsync() =>
        (await Alice.GetJsonAsync($"/v1/transcripts/{RegistryUser.Harness}/{_key}"))["transcript"]!;

    private async Task<List<string>> RedactedLinesAsync()
    {
        var read = await Alice.Http.GetStringAsync($"/v1/transcripts/{RegistryUser.Harness}/{_key}/content?redacted=true");
        Assert.EndsWith("\n", read);
        return read[..^1].Split('\n').ToList();
    }

    private static string Prompt(string line) => JsonNode.Parse(line)!["message"]!["content"]!.GetValue<string>();

    private static byte[] Zstd(ReadOnlySpan<byte> raw) => new ZstdSharp.Compressor(3).Wrap(raw).ToArray();

    private static string Sha256(byte[] raw) => Convert.ToHexStringLower(SHA256.HashData(raw));
}
