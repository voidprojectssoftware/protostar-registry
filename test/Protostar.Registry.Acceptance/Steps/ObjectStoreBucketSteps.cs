using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Protostar.Registry.Acceptance.Support;
using Protostar.Registry.Api.Infrastructure;
using Protostar.Registry.Api.Sessions;
using Reqnroll;
using Xunit;

namespace Protostar.Registry.Acceptance.Steps;

/// <summary>Steps for ObjectStoreBucket.feature: the registry refuses a bucket that is not its database's.</summary>
[Binding]
[Scope(Feature = "The registry runs only on the bucket that belongs to its database")]
public sealed class ObjectStoreBucketSteps
{
    private readonly RegistryScenario _scenario;
    private readonly RegistryScenario _other = new();
    private readonly AmazonS3Client _s3 = new(
        new BasicAWSCredentials(RegistryInfrastructure.AccessKey, RegistryInfrastructure.SecretKey),
        new AmazonS3Config { ServiceURL = RegistryInfrastructure.ObjectStoreUrl, ForcePathStyle = true, AuthenticationRegion = "us-east-1" });
    private readonly Dictionary<string, string> _sessions = [];
    private readonly List<string> _buckets = [];
    private ObjectOnlyS3Proxy? _proxy;
    private string _bucket = "";
    private string _startedBucket = "";
    private string _copy = "";
    private RegistryScenario _started;
    private int _callsBefore;
    private IReadOnlyList<string> _objectsBefore = [];
    private (int ExitCode, string Output) _command;
    private (int ExitCode, string Output)[] _instances = [];

    public ObjectStoreBucketSteps(RegistryScenario scenario) => _started = _scenario = scenario;

    [BeforeScenario]
    public async Task StartProxyAsync() => _proxy = await ObjectOnlyS3Proxy.StartAsync(RegistryInfrastructure.ObjectStoreUrl);

    [Given("a registry on a new, empty bucket over an empty database")]
    public async Task GivenANewRegistry()
    {
        _bucket = await NewBucketAsync();
        await StartAsync(_scenario, _bucket);
        AssertStarted();
    }

    [Given("a registry from before markers, whose bucket holds alice's {int} sessions")]
    public async Task GivenARegistryFromBeforeMarkers(int sessions)
    {
        await GivenANewRegistry();
        for (var i = 1; i <= sessions; i++)
            await StoreAsync(_scenario, "alice", $"session {i}");
        await _scenario.StopAsync();
        await ForgetMarkerAsync(_scenario, _bucket);
        _objectsBefore = await ObjectsAsync(_bucket);
    }

    [Given("its database still has the record of a folder it used before the bucket")]
    public Task GivenAFolderRecord() => _scenario.ExecuteAsync(
        $"""INSERT INTO "ObjectStoreFolders" ("Id", "StoreId", "Provider", "RecordedAt", "MarkedAt") VALUES (1, '{Guid.NewGuid()}', 'filesystem', now(), now())""");

    [Given("a first start died after recording the id, before writing the marker")]
    public Task GivenAStartDiedBeforeTheMarker() => RecordAsync(Guid.NewGuid());

    [Given("a first start died after writing the marker, before noting it was done")]
    public async Task GivenAStartDiedAfterTheMarker()
    {
        var id = Guid.NewGuid();
        await RecordAsync(id);
        await _s3.PutObjectAsync(new PutObjectRequest { BucketName = _bucket, Key = BlobStoreMarker.Name, ContentBody = id + "\n" });
    }

    [Given("its database is put back to before the bucket was marked")]
    public Task GivenAnOlderDatabase() => _scenario.ExecuteAsync("""DELETE FROM "ObjectStoreFolders" """);

    [Given("the bucket loses its marker")]
    public Task GivenTheBucketLosesItsMarker() => _s3.DeleteObjectAsync(_bucket, BlobStoreMarker.Name);

    [Given("alice stores a session in which she typed {string}")]
    [When("alice stores a session in which she typed {string}")]
    public Task WhenAliceStores(string prompt) => StoreAsync(_scenario, "alice", prompt);

    [Given("alice stores a session in which she typed {string}, then another turn")]
    public async Task GivenAliceStoresTwoTurns(string prompt)
    {
        await StoreAsync(_scenario, "alice", prompt);
        var alice = _scenario.User("alice");
        var length = (await alice.GetJsonAsync($"/v1/transcripts/{RegistryUser.Harness}/{_sessions[prompt]}"))["transcript"]!["length"]!.GetValue<long>();
        (await alice.AppendPromptAsync(_sessions[prompt], "another turn", 1, length)).EnsureSuccessStatusCode();
    }

    [When("the registry restarts")]
    [Then("the registry restarts")]
    public Task WhenTheRegistryRestarts() => StartAsync(_scenario, _bucket);

    [When("the registry restarts while the object store is still starting, which then comes up")]
    public async Task WhenTheStoreIsStillStarting()
    {
        _proxy!.Starting = true;
        var starting = Task.Run(() => StartAsync(_scenario, _bucket));
        // More calls than the AWS SDK makes of one request, so the registry itself asked again.
        while (_proxy.TurnedAway < 12 && !starting.IsCompleted)
            await Task.Delay(50);
        Assert.False(starting.IsCompleted, "The registry gave up on a store that was still starting.");
        _proxy.Starting = false;
        await starting;
    }

    [When("the registry restarts on an empty bucket")]
    public async Task WhenTheRegistryRestartsOnAnEmptyBucket()
    {
        var empty = await NewBucketAsync();
        _objectsBefore = [];
        await StartAsync(_scenario, empty);
    }

    [When("a registry with an empty database starts on that bucket")]
    public Task WhenAnEmptyRegistryStarts() => StartAsync(_other, _bucket);

    [When("another registry from before markers, with sessions of its own, starts on that bucket")]
    public async Task WhenAnotherOldRegistryStarts()
    {
        await GiveTheOtherASessionAsync(2);
        await _other.ExecuteAsync("""DELETE FROM "ObjectStoreFolders" """);
        await StartAsync(_other, _bucket);
    }

    [When("a registry that may not create its bucket starts on one that does not exist")]
    public Task WhenTheBucketDoesNotExist() => StartAsync(_scenario, "missing-" + Guid.NewGuid().ToString("N")[..20]);

    [When("the registry's database is backed up, alice stores another session, and the backup is restored")]
    public async Task WhenTheDatabaseIsRestored()
    {
        await _scenario.StopAsync();
        await _other.CreateDatabaseFromAsync(_scenario.Database);
        await StartAsync(_scenario, _bucket);
        await StoreAsync(_scenario, "alice", "after the backup");
        await _scenario.StopAsync();
        // The copy made before the second session, on the same bucket, is the database as the backup had it.
        await StartAsync(_other, _bucket);
    }

    [When("{int} instances run at the same moment")]
    public async Task WhenInstancesRunAtOnce(int instances)
    {
        // A command that checks the store exactly as serving does, each in a process of its own.
        _instances = await Task.WhenAll(Enumerable.Range(0, instances)
            .Select(_ => _scenario.RunCommandAsync("reparse-sessions", Settings(_bucket))));
    }

    [Then("every instance ran")]
    public void ThenEveryInstanceRan() => Assert.All(_instances, i => Assert.True(i.ExitCode == 0, i.Output));

    [When("the operator runs adopt-object-store")]
    public async Task WhenTheOperatorAdopts()
    {
        _command = await _scenario.RunCommandAsync(ObjectStoreOwnership.AdoptCommand, Settings(_bucket));
        Assert.True(_command.ExitCode == 0, _command.Output);
    }

    [When("the operator runs sweep-orphan-blobs on it")]
    public async Task WhenTheOperatorSweeps() => _command = await _scenario.RunCommandAsync("sweep-orphan-blobs", Settings(_bucket));

    [When("another registry with a session of its own runs {word} on that bucket with Database:Migrate set to {string}")]
    public async Task WhenAnotherRegistryRuns(string command, string mode)
    {
        await GiveTheOtherASessionAsync(1);
        _command = await _other.RunCommandAsync(command, new Dictionary<string, string>(Settings(_bucket)) { ["Database:Migrate"] = mode });
    }

    [When("another database adopts the bucket and stores a blob in it")]
    public async Task WhenAnotherDatabaseAdopts()
    {
        await GiveTheOtherASessionAsync(1);
        var adopted = await _other.RunCommandAsync(ObjectStoreOwnership.AdoptCommand, Settings(_bucket));
        Assert.True(adopted.ExitCode == 0, adopted.Output);
        await _s3.PutObjectAsync(new PutObjectRequest { BucketName = _bucket, Key = TranscriptChunk.BlobKeyPrefix + "other/blob", ContentBody = "the other's" });
        _objectsBefore = await ObjectsAsync(_bucket);
    }

    [Then("the first registry's sweep stops, having deleted nothing")]
    public async Task ThenTheSweepStops()
    {
        await using var scope = _scenario.Factory.Services.CreateAsyncScope();
        var result = await scope.ServiceProvider.GetRequiredService<OrphanChunkBlobSweep>().RunAsync(CancellationToken.None);
        Assert.Equal((0, true), (result.Deleted, result.Stopped));
        Assert.Equal(_objectsBefore, await ObjectsAsync(_bucket));
        Assert.Contains(_scenario.Factory.Logs.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("marker no longer holds the id"));
    }

    [Then("the first registry's compaction stops, having moved nothing")]
    public async Task ThenTheCompactionStops()
    {
        await using var scope = _scenario.Factory.Services.CreateAsyncScope();
        var result = await scope.ServiceProvider.GetRequiredService<TranscriptCompactor>().RunAsync(recompressGzip: true, CancellationToken.None);
        Assert.Equal((0, true), (result.Chunks, result.Stopped));
        Assert.Equal(_objectsBefore, await ObjectsAsync(_bucket));
    }

    [When("the database and the bucket, marker included, are copied to a second environment")]
    public async Task WhenTheEnvironmentIsCopied()
    {
        await _scenario.StopAsync();
        await _other.CreateDatabaseFromAsync(_scenario.Database);
        _copy = await NewBucketAsync();
        foreach (var key in await ObjectsAsync(_bucket))
            await _s3.CopyObjectAsync(_bucket, key, _copy, key);
        Assert.Equal(await MarkerAsync(_bucket), await MarkerAsync(_copy));
    }

    [When("the second environment runs adopt-object-store on its copy")]
    public async Task WhenTheCopyAdopts()
    {
        var adopted = await _other.RunCommandAsync(ObjectStoreOwnership.AdoptCommand, Settings(_copy));
        Assert.True(adopted.ExitCode == 0, adopted.Output);
        Assert.NotEqual(await MarkerAsync(_bucket), await MarkerAsync(_copy));
    }

    [Then("the second environment starts on its copy")]
    public async Task ThenTheCopyStarts()
    {
        await StartAsync(_other, _copy);
        AssertStarted();
    }

    [Then("the second environment refuses the original bucket, saying {string}")]
    public async Task ThenTheCopyRefusesTheOriginal(string reason)
    {
        await StartAsync(_other, _bucket);
        ThenItRefuses(reason);
    }

    [Then("the registry started")]
    public void AssertStarted() => Assert.True(Started(), "The registry did not start: " + string.Join("\n", _started.Factory.Logs.Entries));

    [Then("it refuses, saying {string}")]
    public void ThenItRefuses(string reason)
    {
        Assert.False(Started(), "The registry started on a bucket it should refuse.");
        var refusal = Assert.Single(_started.Factory.Logs.Entries, e => e.Level == LogLevel.Critical).ToString();
        Assert.Contains(reason, refusal);
        Assert.DoesNotContain(Calls(), call => call.StartsWith("PUT", StringComparison.Ordinal) || call.StartsWith("DELETE", StringComparison.Ordinal));
    }

    [Then("the command exits 1, saying {string}")]
    public void ThenTheCommandExits(string reason)
    {
        Assert.True(_command.ExitCode == 1, $"It exited {_command.ExitCode}: {_command.Output}");
        Assert.Contains(reason, _command.Output);
    }

    [Then("the command says the bucket holds {int} of {int} blobs checked")]
    public void ThenTheCommandSays(int found, int sampled) => Assert.Contains($"It holds {found} of {sampled} blobs checked", _command.Output);

    [Then("the bucket's marker holds the id its database recorded")]
    public async Task ThenTheMarkerMatches()
    {
        var row = Assert.Single(await _scenario.QueryAsync("""SELECT "StoreId", "Provider", "MarkedAt" FROM "ObjectStoreFolders" """));
        Assert.Equal(row[0], await MarkerAsync(_bucket));
        Assert.Equal("s3", row[1]);
        Assert.NotNull(row[2]);
    }

    [Then("the bucket is as it was, without a marker")]
    public async Task ThenTheBucketIsAsItWas()
    {
        Assert.Equal(_objectsBefore, await ObjectsAsync(_startedBucket));
        Assert.DoesNotContain(BlobStoreMarker.Name, _objectsBefore);
    }

    [Then("that start made 1 S3 call, reading the marker")]
    public void ThenOneCall() => Assert.StartsWith($"GET /{_bucket}/{BlobStoreMarker.Name}", Assert.Single(Calls()));

    [Then("that start made at most {int} S3 calls, {int} of them a write")]
    public void ThenAtMost(int calls, int writes)
    {
        Assert.InRange(Calls().Count, 1, calls);
        Assert.Equal(writes, Calls().Count(c => c.StartsWith("PUT", StringComparison.Ordinal)));
    }

    [Then("alice still reads {string}")]
    public async Task ThenAliceStillReads(string prompt)
    {
        AssertStarted();
        var alice = await _started.SignInAsync("alice");
        var response = await alice.Http.GetAsync($"/v1/transcripts/{RegistryUser.Harness}/{_sessions[prompt]}/content");
        Assert.True(response.IsSuccessStatusCode, $"Reading the session answered {(int)response.StatusCode}.");
        Assert.Contains(prompt, await response.Content.ReadAsStringAsync());
    }

    [AfterScenario]
    public async Task CleanUpAsync()
    {
        await _other.DisposeAsync();
        if (_proxy is not null)
        {
            foreach (var bucket in _buckets)
                Assert.Empty(_proxy.RefusedFor(bucket));
            await _proxy.DisposeAsync();
        }

        _s3.Dispose();
    }

    private async Task<string> NewBucketAsync()
    {
        var bucket = "acceptance-" + Guid.NewGuid().ToString("N")[..20];
        await _s3.PutBucketAsync(bucket);
        _buckets.Add(bucket);
        return bucket;
    }

    /// <summary>The bucket behind the proxy, as a deployment with a least-privilege role has it: it may not create one.</summary>
    private Dictionary<string, string> Settings(string bucket) => new()
    {
        ["ObjectStore:Provider"] = "s3",
        ["ObjectStore:ServiceUrl"] = _proxy!.Url,
        ["ObjectStore:AccessKey"] = RegistryInfrastructure.AccessKey,
        ["ObjectStore:SecretKey"] = RegistryInfrastructure.SecretKey,
        ["ObjectStore:Bucket"] = bucket,
        ["ObjectStore:CreateBucket"] = "false",
        // So a sweep that should not have run would show: it deletes whatever its database does not reference.
        ["ObjectStore:OrphanSweepGrace"] = "00:00:00",
    };

    private async Task StartAsync(RegistryScenario registry, string bucket)
    {
        await registry.StopAsync();
        (_started, _startedBucket, _callsBefore) = (registry, bucket, _proxy!.ForwardedFor(bucket).Count);
        await registry.StartAsync(settings: Settings(bucket));
    }

    // Program returns before app.Run when it refuses, so under WebApplicationFactory the host just never starts.
    private bool Started() => _started.Factory.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStarted.IsCancellationRequested;

    /// <summary>The S3 calls on the bucket since the registry last started on it.</summary>
    private List<string> Calls() => _proxy!.ForwardedFor(_startedBucket).Skip(_callsBefore).ToList();

    private async Task StoreAsync(RegistryScenario registry, string login, string prompt) =>
        _sessions[prompt] = await (await registry.SignInAsync(login)).BackUpSessionAsync(prompt);

    private async Task GiveTheOtherASessionAsync(int sessions)
    {
        await _other.StartAsync(settings: Settings(await NewBucketAsync()));
        for (var i = 0; i < sessions; i++)
            await StoreAsync(_other, "bob", $"bob's {i}");
        await _other.StopAsync();
    }

    private async Task ForgetMarkerAsync(RegistryScenario registry, string bucket)
    {
        await registry.ExecuteAsync("""DELETE FROM "ObjectStoreFolders" """);
        await _s3.DeleteObjectAsync(bucket, BlobStoreMarker.Name);
    }

    private Task RecordAsync(Guid id) => _scenario.ExecuteAsync(
        $"""INSERT INTO "ObjectStoreFolders" ("Id", "StoreId", "Provider", "RecordedAt") VALUES (1, '{id}', 's3', now())""");

    private async Task<string?> MarkerAsync(string bucket)
    {
        if (!(await ObjectsAsync(bucket)).Contains(BlobStoreMarker.Name))
            return null;
        using var marker = await _s3.GetObjectAsync(bucket, BlobStoreMarker.Name);
        using var reader = new StreamReader(marker.ResponseStream);
        return (await reader.ReadToEndAsync()).Trim();
    }

    private async Task<IReadOnlyList<string>> ObjectsAsync(string bucket) =>
        ((await _s3.ListObjectsV2Async(new ListObjectsV2Request { BucketName = bucket })).S3Objects ?? []).Select(o => o.Key).ToList();
}
