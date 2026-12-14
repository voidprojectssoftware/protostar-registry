using System.IO.Compression;
using System.Net;
using System.Text;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Protostar.Registry.Acceptance.Support;
using Protostar.Registry.Api.Infrastructure;
using Protostar.Registry.Api.Sessions;
using Reqnroll;
using Xunit;

namespace Protostar.Registry.Acceptance.Steps;

/// <summary>Steps for StoringSessions.feature: chunks are stored as zstd, and gzip chunks from before still read.</summary>
[Binding]
public sealed class StoringSessionSteps
{
    private readonly RegistryScenario _scenario;
    private readonly List<byte> _uploaded = [];
    private string? _key;
    private HttpResponseMessage? _upload;

    public StoringSessionSteps(RegistryScenario scenario) => _scenario = scenario;

    private RegistryUser Alice => _scenario.User("alice");

    private string Key => _key ?? throw new InvalidOperationException("alice has not backed up a session in this scenario.");

    [When("alice backs up a session of repetitive tool output, sent {word}")]
    public async Task WhenAliceBacksUpRepetitiveOutput(string sentAs)
    {
        _key = Guid.NewGuid().ToString();
        // A tool result that comes back whole several times, as transcripts repeat file reads and attachments.
        var output = string.Join(' ', Enumerable.Range(0, 2000).Select(i => $"line {i} of the build log"));
        var content = new StringBuilder();
        for (var turn = 0; turn < 8; turn++)
            content.Append(new JsonObject { ["type"] = "user", ["sessionId"] = _key, ["toolResult"] = output, ["turn"] = turn }.ToJsonString()).Append('\n');
        var bytes = Encoding.UTF8.GetBytes(content.ToString());

        await Alice.BackUpTranscriptAsync(_key, bytes, encoding: sentAs == "raw" ? null : sentAs);
        _uploaded.AddRange(bytes);
    }

    [Given("an earlier registry stored a session in which alice typed {string}")]
    public async Task GivenASession(string prompt)
    {
        _key = Guid.NewGuid().ToString();
        var bytes = PromptBytes(prompt);
        await Alice.BackUpTranscriptAsync(_key, bytes);
        _uploaded.AddRange(bytes);
        await StoreAsGzipAsync();
    }

    // Then stores the chunk as such a registry did: its blob the gzip of its bytes, its row's encoding gzip.
    private async Task StoreAsGzipAsync()
    {
        var blobKey = Assert.Single(await _scenario.QueryAsync($"""SELECT "BlobKey" FROM "TranscriptChunks" """))[0]!;
        await using var scope = _scenario.Factory.Services.CreateAsyncScope();
        var blobs = scope.ServiceProvider.GetRequiredService<IBlobStore>();

        using var gzipped = new MemoryStream();
        await using (var gzip = new GZipStream(gzipped, CompressionLevel.Fastest, leaveOpen: true))
            await gzip.WriteAsync(_uploaded.ToArray());
        await blobs.PutAsync(blobKey, gzipped.ToArray(), CancellationToken.None);
        await _scenario.ExecuteAsync(
            $"""UPDATE "TranscriptChunks" SET "Encoding" = 'gzip', "StoredBytes" = {gzipped.Length} WHERE "BlobKey" = '{blobKey}'""");
    }

    [Given("a later chunk in which she typed {string} is stored as zstd")]
    public async Task GivenALaterChunk(string prompt)
    {
        var bytes = PromptBytes(prompt);
        await AssertStatusAsync(Alice.AppendAsync(Key, bytes, 1, _uploaded.Count), HttpStatusCode.OK);
        _uploaded.AddRange(bytes);
    }

    [When("alice uploads a chunk with Content-Encoding {string}")]
    public async Task WhenAliceUploadsWithEncoding(string encoding)
    {
        await RegisterAsync();
        _upload = await Alice.AppendAsync(Key, PromptBytes("never stored"), 1, 0, encoding);
    }

    [When("alice uploads a chunk with Content-Encoding \"zstd\" whose body is not zstd")]
    public async Task WhenAliceUploadsNotZstd()
    {
        await RegisterAsync();
        var body = new ByteArrayContent(PromptBytes("plainly not zstd"));
        body.Headers.ContentEncoding.Add("zstd");
        _upload = await Alice.Http.PostAsync(
            $"/v1/transcripts/{RegistryUser.Harness}/{Key}/content?revision=1&offset=0&machineId={await Alice.EnsureMachineAsync()}", body);
    }

    [When("alice uploads a zstd chunk of 17 MiB of newlines")]
    public async Task WhenAliceUploadsAZstdBomb()
    {
        await RegisterAsync();
        _upload = await Alice.AppendAsync(Key, Enumerable.Repeat((byte)'\n', 17 * 1024 * 1024).ToArray(), 1, 0, "zstd");
    }

    [Then("the upload is refused with {int}")]
    public async Task ThenRefused(int status)
    {
        var body = await _upload!.Content.ReadAsStringAsync();
        Assert.True((int)_upload.StatusCode == status, $"Expected {status}, got {(int)_upload.StatusCode}: {body}");
    }

    [Then("the session holds no chunks")]
    public async Task ThenNoChunks()
    {
        Assert.Equal("0", (await _scenario.QueryAsync("""SELECT count(*) FROM "TranscriptChunks" """))[0][0]);
        var transcript = (await Alice.GetJsonAsync($"/v1/transcripts/{RegistryUser.Harness}/{Key}"))["transcript"]!;
        Assert.Equal(0, transcript["length"]!.GetValue<long>());
        Assert.Equal(0, transcript["storedBytes"]!.GetValue<long>());
    }

    [Then("the session's chunk is stored as {string}")]
    public Task ThenStoredAs(string encoding) => AssertEncodingsAsync(encoding);

    [Then("the session's chunks are stored as {string} and {string}")]
    public Task ThenStoredAs(string first, string second) => AssertEncodingsAsync(first, second);

    private async Task AssertEncodingsAsync(params string[] encodings)
    {
        var rows = await _scenario.QueryAsync("""SELECT "Encoding" FROM "TranscriptChunks" ORDER BY "Offset" """);
        Assert.Equal(encodings, rows.Select(r => r[0]));
    }

    [Then("downloading the session gives exactly the bytes she uploaded")]
    public async Task ThenDownloadIsIdentical() =>
        Assert.Equal(_uploaded.ToArray(), await Alice.Http.GetByteArrayAsync($"/v1/transcripts/{RegistryUser.Harness}/{Key}/content"));

    [Then("the session's storedBytes is less than a fifth of its length")]
    public async Task ThenStoredBytesAreSmall()
    {
        var transcript = (await Alice.GetJsonAsync($"/v1/transcripts/{RegistryUser.Harness}/{Key}"))["transcript"]!;
        var (length, stored) = (transcript["length"]!.GetValue<long>(), transcript["storedBytes"]!.GetValue<long>());
        Assert.Equal(_uploaded.Count, length);
        Assert.InRange(stored, 1, length / 5);
    }

    [Then("reading the session redacted gives both prompts")]
    public async Task ThenRedactedReadHasBoth()
    {
        var read = await Alice.Http.GetStringAsync($"/v1/transcripts/{RegistryUser.Harness}/{Key}/content?redacted=true");
        Assert.Contains("the gzip era", read);
        Assert.Contains("the zstd era", read);
    }

    [When("the session was processed by an older registry and a reprocessing pass runs")]
    public async Task WhenReprocessed()
    {
        await _scenario.ExecuteAsync(
            $"""UPDATE "Transcripts" SET "Summary_ParserVersion" = {TranscriptSummary.CurrentParserVersion - 1}, "Summary_FirstPrompt" = 'wrong', "Summary_UserMessages" = 0""");
        await using var scope = _scenario.Factory.Services.CreateAsyncScope();
        var result = await scope.ServiceProvider.GetRequiredService<TranscriptReprocessor>().RunAsync(CancellationToken.None);
        Assert.Equal((1, 0), (result.Summaries, result.Failed));
    }

    [Then("the session shows the first prompt {string} and {int} prompts")]
    public async Task ThenTheSessionShows(string firstPrompt, int prompts)
    {
        var transcript = (await Alice.GetJsonAsync($"/v1/transcripts/{RegistryUser.Harness}/{Key}"))["transcript"]!;
        Assert.Equal((firstPrompt, prompts), (transcript["firstPrompt"]!.GetValue<string>(), transcript["userMessages"]!.GetValue<int>()));
    }

    private async Task RegisterAsync()
    {
        _key = Guid.NewGuid().ToString();
        var machineId = await Alice.EnsureMachineAsync();
        await AssertStatusAsync(Alice.Http.PutAsJsonAsync($"/v1/transcripts/{RegistryUser.Harness}/{_key}", new
        {
            kind = "session",
            machineId,
            sourcePath = $"/home/alice/.claude/projects/demo/{_key}.jsonl",
        }), HttpStatusCode.OK);
    }

    private byte[] PromptBytes(string prompt) => Encoding.UTF8.GetBytes(Alice.PromptLine(_key!, prompt).ToJsonString() + "\n");

    private static async Task AssertStatusAsync(Task<HttpResponseMessage> request, HttpStatusCode expected)
    {
        var response = await request;
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == expected, $"Expected {(int)expected}, got {(int)response.StatusCode}: {body}");
    }
}
