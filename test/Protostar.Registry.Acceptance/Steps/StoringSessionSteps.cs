using System.IO.Compression;
using System.Net;
using System.Text;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Protostar.Registry.Acceptance.Support;
using Protostar.Registry.Api.Infrastructure;
using Protostar.Registry.Api.Sessions;
using Reqnroll;
using Xunit;

namespace Protostar.Registry.Acceptance.Steps;

/// <summary>Steps for StoringSessions.feature and CompactingSessions.feature: how chunks are stored, compacted, and read back.</summary>
[Binding]
public sealed class StoringSessionSteps
{
    private readonly RegistryScenario _scenario;
    private readonly List<byte> _uploaded = [];
    private string? _key;
    private HttpResponseMessage? _upload;
    private List<string>? _chunksBefore;
    private long _storedBefore;
    private TranscriptCompactionResult? _compaction;
    private OrphanChunkBlobSweepResult? _sweep;
    private NpgsqlConnection? _holder;
    private NpgsqlTransaction? _hold;
    private Task<TranscriptCompactionResult>? _waiting;
    private readonly CancellationTokenSource _stop = new();
    private readonly ReadGate _gate = new();
    private Task<byte[]>? _download;

    private static readonly Dictionary<string, string> CompactionOn = new() { ["Compaction:Enabled"] = "true" };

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

    // Stores every chunk as such a registry did: its blob the gzip of its bytes, its row's encoding gzip.
    [Given("an earlier registry stored each of its chunks as gzip")]
    public async Task StoreAsGzipAsync()
    {
        await using var scope = _scenario.Factory.Services.CreateAsyncScope();
        var blobs = scope.ServiceProvider.GetRequiredService<IBlobStore>();
        foreach (var row in await _scenario.QueryAsync("""SELECT "BlobKey", "Offset", "Length" FROM "TranscriptChunks" """))
        {
            var (blobKey, offset, length) = (row[0]!, int.Parse(row[1]!), int.Parse(row[2]!));
            using var gzipped = new MemoryStream();
            await using (var gzip = new GZipStream(gzipped, CompressionLevel.Fastest, leaveOpen: true))
                await gzip.WriteAsync(_uploaded.ToArray().AsMemory(offset, length));
            await blobs.PutAsync(blobKey, gzipped.ToArray(), CancellationToken.None);
            await _scenario.ExecuteAsync(
                $"""UPDATE "TranscriptChunks" SET "Encoding" = 'gzip', "StoredBytes" = {gzipped.Length} WHERE "BlobKey" = '{blobKey}'""");
        }
    }

    [Given("a running registry that compacts sessions as events arrive")]
    public Task GivenACompactingRegistry() => _scenario.StartAsync(settings: CompactionOn);

    [Given("a running registry whose object store can hold a chunk read")]
    public Task GivenARegistryWithAGate() => _scenario.StartAsync(services: _gate.Install);

    [When("the registry restarts, compacting sessions as events arrive")]
    public async Task WhenTheRegistryRestartsCompacting()
    {
        await _scenario.StopAsync();
        await _scenario.StartAsync(settings: CompactionOn);
        await _scenario.SignInAsync("alice");
    }

    [Given("alice has backed up a session as {int} hook pushes, each repeating the same tool output")]
    public Task GivenHookPushes(int pushes) => BackUpHookPushesAsync(pushes, ended: false);

    [Given("alice has backed up a session as {int} hook pushes, each repeating the same tool output, the last saying the session ended")]
    public Task GivenHookPushesThatEnd(int pushes) => BackUpHookPushesAsync(pushes, ended: true);

    private async Task BackUpHookPushesAsync(int pushes, bool ended)
    {
        _key = Guid.NewGuid().ToString();
        for (var turn = 1; turn <= pushes; turn++)
        {
            if (turn == pushes)
                _storedBefore = turn == 1 ? 0 : await StoredBytesAsync();
            await PushTurnAsync($"turn {turn} of {pushes}", ended && turn == pushes);
        }

        _chunksBefore = await ChunkFactsAsync();
    }

    [When("alice pushes another turn, saying the session ended")]
    public Task WhenAlicePushesAnEndedTurn() => PushTurnAsync("one more turn", ended: true);

    [When("alice says the session ended, with no chunk to carry it")]
    public Task WhenAliceSaysEnded() => AssertStatusAsync(SayEnded(Alice, Key), HttpStatusCode.NoContent);

    [Then("bob saying alice's session ended is refused as an unknown transcript")]
    public Task ThenBobIsRefused() => AssertUnknownTranscriptAsync(SayEnded(_scenario.User("bob"), Key));

    [Then("alice saying a session she never backed up ended is refused as an unknown transcript")]
    public Task ThenAliceIsRefusedAnUnknownSession() => AssertUnknownTranscriptAsync(SayEnded(Alice, Guid.NewGuid().ToString()));

    private static Task<HttpResponseMessage> SayEnded(RegistryUser user, string key) =>
        user.Http.PostAsync($"/v1/transcripts/{RegistryUser.Harness}/{key}/ended", null);

    private static async Task AssertUnknownTranscriptAsync(Task<HttpResponseMessage> request)
    {
        var response = await request;
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.NotFound, $"Expected 404, got {(int)response.StatusCode}: {body}");
        Assert.Equal(SessionProblemTypes.UnknownTranscript, JsonNode.Parse(body)!["type"]!.GetValue<string>());
    }

    // One hook push: a prompt and a long tool output, appended at the end of what is stored.
    private async Task PushTurnAsync(string prompt, bool ended)
    {
        var output = string.Join(' ', Enumerable.Range(0, 300).Select(i => $"line {i} of the build log"));
        var line = Alice.PromptLine(Key, prompt).ToJsonString();
        var bytes = Encoding.UTF8.GetBytes(line + "\n" + new JsonObject { ["type"] = "user", ["sessionId"] = Key, ["toolResult"] = output }.ToJsonString() + "\n");
        if (_uploaded.Count == 0)
            await Alice.BackUpTranscriptAsync(Key, bytes);
        else
            await AssertStatusAsync(Alice.AppendAsync(Key, bytes, 1, _uploaded.Count, sessionEnded: ended ? "true" : null), HttpStatusCode.OK);
        _uploaded.AddRange(bytes);
    }

    [When("the registry compacts the session")]
    public async Task WhenTheRegistryCompacts() => _compaction = await CompactAsync(recompressGzip: false);

    [When("the operator runs compact-sessions")]
    public async Task WhenTheOperatorCompacts()
    {
        await using var scope = _scenario.Factory.Services.CreateAsyncScope();
        _compaction = await scope.ServiceProvider.GetRequiredService<TranscriptCompactor>().RunAsync(recompressGzip: true, CancellationToken.None);
        Assert.Equal(0, _compaction.Failed);
    }

    [Then("it stopped, having compacted nothing")]
    public void ThenItStopped() => Assert.Equal(new TranscriptCompactionResult(0, 0, 0, 0, 0, Stopped: true), _compaction);

    [Then("that compaction stopped, having compacted nothing")]
    public async Task ThenThatCompactionStopped() => Assert.Equal(new TranscriptCompactionResult(0, 0, 0, 0, 0, Stopped: true), await _waiting!);

    [Then("it compacted nothing")]
    public void ThenNothing() => Assert.Equal(new TranscriptCompactionResult(0, 0, 0, 0, 0), _compaction);

    [Then("the session's {int} chunks are stored in {int} blob(s)")]
    public async Task ThenStoredIn(int chunks, int blobs) => Assert.Equal((chunks, blobs), await ChunksAndBlobsAsync());

    [Then("the session's {int} chunks are soon stored in {int} blob(s)")]
    public Task ThenSoonStoredIn(int chunks, int blobs) =>
        WaitForAsync(async () => await ChunksAndBlobsAsync() == (chunks, blobs), $"{chunks} chunks in {blobs} blobs");

    [Then("the session's {int} chunks are stored in {int} blob(s), as {string}")]
    public async Task ThenStoredInAs(int chunks, int blobs, string encoding)
    {
        await ThenStoredIn(chunks, blobs);
        var encodings = await _scenario.QueryAsync("""SELECT DISTINCT "Encoding" FROM "TranscriptChunks" """);
        Assert.Equal(encoding, Assert.Single(encodings)[0]);
    }

    [Then("every chunk keeps its id, offset, length and SHA-256")]
    public async Task ThenChunksKeepWhatTheyHold() => Assert.Equal(_chunksBefore, await ChunkFactsAsync());

    [Then("the session's storedBytes is less than a third of what its first {int} chunks took")]
    public async Task ThenStoredBytesDropped(int _) => Assert.InRange(await StoredBytesAsync(), 1, _storedBefore / 3);

    [Then("reading the session redacted gives all {int} prompts")]
    public async Task ThenRedactedReadHasAll(int prompts)
    {
        var read = await Alice.Http.GetStringAsync($"/v1/transcripts/{RegistryUser.Harness}/{Key}/content?redacted=true");
        for (var turn = 1; turn <= prompts; turn++)
            Assert.Contains($"turn {turn} of {prompts}\"", read);
    }

    [Then("after a reprocessing pass rebuilds its summary it shows {int} prompts")]
    public async Task ThenReprocessingReads(int prompts)
    {
        await WhenReprocessed();
        await ThenTheSessionShows($"turn 1 of {prompts}", prompts);
    }

    [When("the orphan sweep runs with no grace period")]
    public async Task WhenTheSweepRuns()
    {
        await using var scope = _scenario.Factory.Services.CreateAsyncScope();
        var sweep = new OrphanChunkBlobSweep(
            scope.ServiceProvider.GetRequiredService<RegistryDbContext>(), scope.ServiceProvider.GetRequiredService<IBlobStore>(),
            scope.ServiceProvider.GetRequiredService<BlobDeletionGuard>(),
            Options.Create(new ObjectStoreOptions { OrphanSweepGrace = TimeSpan.Zero }), NullLogger<OrphanChunkBlobSweep>.Instance);
        _sweep = await sweep.RunAsync(CancellationToken.None);
    }

    [Then("the store holds {int} chunk blob(s)")]
    public async Task ThenTheStoreHolds(int blobs) => Assert.Equal(blobs, await CountBlobsAsync());

    [Then("the store soon holds {int} chunk blob(s)")]
    public Task ThenTheStoreSoonHolds(int blobs) => WaitForAsync(async () => await CountBlobsAsync() == blobs, $"{blobs} chunk blobs in the store");

    [Then("it deleted {int} blob(s), and the store holds {int} chunk blobs")]
    public async Task ThenTheSweepDeleted(int deleted, int blobs)
    {
        Assert.Equal(deleted, _sweep!.Deleted);
        await ThenTheStoreHolds(blobs);
    }

    [When("alice starts downloading the session and the object store holds its first chunk read")]
    public async Task WhenAliceStartsDownloading()
    {
        var held = _gate.HoldNextRead();
        _download = Alice.Http.GetByteArrayAsync($"/v1/transcripts/{RegistryUser.Harness}/{Key}/content");
        await held.WaitAsync(TimeSpan.FromSeconds(30));
    }

    [When("the object store lets the held read go on")]
    public void WhenTheGateOpens() => _gate.Release();

    [Then("alice's download gives exactly the bytes she uploaded")]
    public async Task ThenTheDownloadIsIdentical() => Assert.Equal(_uploaded.ToArray(), await _download!);

    [Given("the test holds the session's chunks")]
    public async Task GivenTheTestHoldsTheChunks()
    {
        _holder = new NpgsqlConnection(RegistryInfrastructure.ConnectionString(_scenario.Database));
        await _holder.OpenAsync();
        _hold = await _holder.BeginTransactionAsync();
        await using var command = new NpgsqlCommand("""SELECT count(*) FROM (SELECT 1 FROM "TranscriptChunks" FOR UPDATE) held""", _holder, _hold);
        Assert.True((long)(await command.ExecuteScalarAsync())! > 0, "There were no chunks to hold.");
    }

    [When("a compaction of the session starts and waits for the held chunks")]
    public async Task WhenACompactionWaits()
    {
        var transcriptId = Guid.Parse((await _scenario.QueryAsync("""SELECT "Id" FROM "Transcripts" """)).Single()[0]!);
        _waiting = Task.Run(async () =>
        {
            await using var scope = _scenario.Factory.Services.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<TranscriptCompactor>().CompactAsync(transcriptId, false, _stop.Token);
        });

        // It has written its blob and is blocked on the held rows: the moment a crash would cost the most.
        await WaitForLockWaitersAsync(1, _waiting);
    }

    [When("the registry's own compaction waits for the held chunks too")]
    public Task WhenTheWorkerWaitsToo() => WaitForLockWaitersAsync(2, _waiting!);

    [When("that compaction is stopped")]
    public async Task WhenTheCompactionIsStopped()
    {
        await _stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _waiting!);
    }

    [When("the test lets go of the session's chunks")]
    public async Task WhenTheTestLetsGo()
    {
        await _hold!.RollbackAsync();
        await _holder!.DisposeAsync();
        if (_waiting is { IsCanceled: false })
            Assert.Equal(0, (await _waiting).Failed);
    }

    private async Task WaitForLockWaitersAsync(int waiters, Task compaction)
    {
        await using var connection = new NpgsqlConnection(RegistryInfrastructure.ConnectionString(_scenario.Database));
        await connection.OpenAsync();
        await using var waiting = new NpgsqlCommand(
            "SELECT count(*) FROM pg_stat_activity WHERE datname = @database AND wait_event_type = 'Lock'", connection);
        waiting.Parameters.AddWithValue("database", _scenario.Database);
        await WaitForAsync(async () =>
        {
            Assert.False(compaction.IsCompleted, "The compaction finished without waiting for the held chunks.");
            return (long)(await waiting.ExecuteScalarAsync())! >= waiters;
        }, $"{waiters} compactions waiting for the held chunks");
    }

    // Compaction runs on the registry's worker, off the request: wait for what it does, polling, for up to 30 seconds.
    private static async Task WaitForAsync(Func<Task<bool>> done, string what)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (!await done())
        {
            Assert.True(DateTime.UtcNow < deadline, $"Waited 30 seconds for {what}.");
            await Task.Delay(50);
        }
    }

    private async Task<TranscriptCompactionResult> CompactAsync(bool recompressGzip)
    {
        var transcriptId = Guid.Parse((await _scenario.QueryAsync("""SELECT "Id" FROM "Transcripts" """)).Single()[0]!);
        await using var scope = _scenario.Factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<TranscriptCompactor>().CompactAsync(transcriptId, recompressGzip, CancellationToken.None);
    }

    private async Task<(int Chunks, int Blobs)> ChunksAndBlobsAsync()
    {
        var rows = await _scenario.QueryAsync("""SELECT "BlobKey" FROM "TranscriptChunks" """);
        return (rows.Count, rows.Select(r => r[0]).Distinct().Count());
    }

    private async Task<List<string>> ChunkFactsAsync() =>
        (await _scenario.QueryAsync("""SELECT "Id", "Revision", "Offset", "Length", "Sha256" FROM "TranscriptChunks" ORDER BY "Offset" """))
            .Select(r => string.Join(' ', r)).ToList();

    private async Task<long> StoredBytesAsync() =>
        (await Alice.GetJsonAsync($"/v1/transcripts/{RegistryUser.Harness}/{Key}"))["transcript"]!["storedBytes"]!.GetValue<long>();

    private async Task<int> CountBlobsAsync()
    {
        await using var scope = _scenario.Factory.Services.CreateAsyncScope();
        var blobs = scope.ServiceProvider.GetRequiredService<IBlobStore>();
        var count = 0;
        await foreach (var page in blobs.ListAsync(TranscriptChunk.BlobKeyPrefix, CancellationToken.None))
            count += page.Count;
        return count;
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
