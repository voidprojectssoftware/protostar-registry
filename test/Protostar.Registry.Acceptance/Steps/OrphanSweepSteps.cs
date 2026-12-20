using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Protostar.Registry.Acceptance.Support;
using Protostar.Registry.Api.Infrastructure;
using Protostar.Registry.Api.Sessions;
using Reqnroll;
using Xunit;

namespace Protostar.Registry.Acceptance.Steps;

/// <summary>Steps for SweepingOrphanBlobs.feature: the orphan sweep over whichever object store the run uses.</summary>
[Binding]
public sealed class OrphanSweepSteps
{
    private const string DoNotBelongTogether = "this database and this store do not belong together";

    private const string NewerRegistry = "a newer registry than this one";

    private static readonly Dictionary<string, string> SweepingEverySecond = new()
    {
        ["ObjectStore:OrphanSweepGrace"] = "00:00:00",
        ["ObjectStore:OrphanSweepEnabled"] = "true",
        ["ObjectStore:OrphanSweepInterval"] = "00:00:01",
    };

    private readonly RegistryScenario _scenario;
    private readonly RegistryScenario _empty = new();
    private string? _sessionKey;
    private string? _orphanKey;
    private IReadOnlyList<string>? _migrationsBefore;
    private (int ExitCode, string Output) _command;
    private string? _firstPageKey;
    private OrphanChunkBlobSweepResult? _pass;

    public OrphanSweepSteps(RegistryScenario scenario) => _scenario = scenario;

    [Given("a running registry whose orphan sweep grace period is zero")]
    public Task GivenARunningRegistryWithNoGrace() =>
        _scenario.StartAsync(settings: new Dictionary<string, string> { ["ObjectStore:OrphanSweepGrace"] = "00:00:00" });

    [Given("alice backs up a session before the sweep, in which she typed {string}")]
    public async Task GivenAliceHasBackedUpASession(string prompt) =>
        _sessionKey = await _scenario.User("alice").BackUpSessionAsync(prompt);

    [Given("the store holds a chunk blob that no session references")]
    [When("the store gains a chunk blob that no session references")]
    public async Task GivenAnUnreferencedChunkBlob() => _orphanKey = await PutOrphanAsync();

    private async Task<string> PutOrphanAsync()
    {
        // Shaped like a real chunk's key, as a put whose row never committed leaves it.
        var key = $"{TranscriptChunk.BlobKeyPrefix}{Guid.NewGuid():N}/{Guid.NewGuid():N}/r1/0000000000000000-{Guid.NewGuid():N}.jsonl.gz";
        await using var scope = _scenario.Factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IBlobStore>().PutAsync(key, "orphan"u8.ToArray(), CancellationToken.None);
        return key;
    }

    [When("the orphan sweep runs")]
    public async Task WhenTheOrphanSweepRuns()
    {
        // The pass alone, as the background service runs it; the command's own steps are below.
        await using var scope = _scenario.Factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<OrphanChunkBlobSweep>().RunAsync(CancellationToken.None);
    }

    [Given("the database lacks this build's latest migration")]
    public async Task GivenTheDatabaseLacksTheLatestMigration() => await _scenario.MigrateToAsync(_scenario.ShippedMigrations()[^2]);

    [When("the operator runs sweep-orphan-blobs")]
    public Task WhenTheOperatorSweeps() => SweepAsync(null);

    [When("the operator runs sweep-orphan-blobs with Database:Migrate set to {string}")]
    public Task WhenTheOperatorSweepsWithMigrate(string mode) => SweepAsync(new Dictionary<string, string> { ["Database:Migrate"] = mode });

    [Then("the command succeeds, having deleted {int} orphan(s)")]
    public void ThenTheCommandSucceeds(int deleted)
    {
        Assert.True(_command.ExitCode == 0, $"The command exited {_command.ExitCode}: {_command.Output}");
        Assert.Contains($"deleted {deleted} orphans.", _command.Output);
        Assert.DoesNotContain("\"LogLevel\":\"Warning\"", _command.Output);
    }

    [Then("the command refuses, naming {string}")]
    public async Task ThenTheCommandRefusesNaming(string migration)
    {
        Assert.True(_command.ExitCode == 1, $"The command exited {_command.ExitCode}: {_command.Output}");
        Assert.Contains(migration, _command.Output);
        Assert.DoesNotContain("Listed", _command.Output);
        Assert.Equal(_migrationsBefore, await _scenario.AppliedMigrationsAsync());
    }

    [Then("the command refuses, naming this build's latest migration")]
    public Task ThenTheCommandRefusesNamingTheLatest() => ThenTheCommandRefusesNaming(_scenario.ShippedMigrations()[^1]);

    [When("the operator runs sweep-orphan-blobs against an empty database, with Database:Migrate set to {string}")]
    public async Task WhenTheOperatorSweepsAgainstAnEmptyDatabase(string mode)
    {
        await _empty.CreateDatabaseAsync();
        await SweepAsync(new Dictionary<string, string>
        {
            ["ConnectionStrings:registrydb"] = RegistryInfrastructure.ConnectionString(_empty.Database),
            ["Database:Migrate"] = mode,
        });
    }

    [Then("the empty database still has no tables")]
    public async Task ThenTheEmptyDatabaseHasNoTables() => Assert.Equal(0, await _empty.CountTablesAsync());

    [Then("the command fails, warning that the database and the store do not belong together")]
    public void ThenTheCommandFailsWarning()
    {
        Assert.True(_command.ExitCode == 1, $"The command exited {_command.ExitCode}: {_command.Output}");
        Assert.Contains(DoNotBelongTogether, _command.Output);
        Assert.Contains("deleted 0 orphans.", _command.Output);
    }

    [When("the registry restarts with its background sweep on")]
    public async Task WhenTheRegistryRestartsWithItsSweepOn()
    {
        await _scenario.StopAsync();
        await _scenario.StartAsync(settings: new Dictionary<string, string>
        {
            ["ObjectStore:OrphanSweepGrace"] = "00:00:00",
            ["ObjectStore:OrphanSweepEnabled"] = "true",
        });
    }

    [Then("the registry soon warns once that the database and the store do not belong together")]
    public async Task ThenTheRegistryWarnsOnce()
    {
        // The pass that runs at start ends in the warning or, were the guard missing, in the blob's deletion.
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (Warnings().Count == 0 && (await ChunkBlobsAsync()).Contains(_orphanKey!) && DateTime.UtcNow < deadline)
            await Task.Delay(50);
        Assert.Equal(LogLevel.Warning, Assert.Single(Warnings()).Level);

        List<CapturedLogEntry> Warnings() => _scenario.Factory.Logs.Entries.Where(entry => entry.Message.Contains(DoNotBelongTogether)).ToList();
    }

    [When("alice backs up a session after the sweep has judged its first page, before the page with the unreferenced blob")]
    public async Task WhenAliceBacksUpDuringTheSweep()
    {
        await using var scope = _scenario.Factory.Services.CreateAsyncScope();
        var store = new TwoPageStore(
            scope.ServiceProvider.GetRequiredService<IBlobStore>(),
            new StoredBlob(TranscriptChunk.BlobKeyPrefix + "young", DateTimeOffset.UtcNow.AddHours(1)), () => GivenAliceHasBackedUpASession("pushed during the sweep"));
        var sweep = new OrphanChunkBlobSweep(
            scope.ServiceProvider.GetRequiredService<RegistryDbContext>(), store, scope.ServiceProvider.GetRequiredService<BlobDeletionGuard>(),
            Options.Create(new ObjectStoreOptions { OrphanSweepGrace = TimeSpan.Zero }), NullLogger<OrphanChunkBlobSweep>.Instance);
        _pass = await sweep.RunAsync(CancellationToken.None);
        Assert.NotNull(_sessionKey);
    }

    [Given("a registry serving with its background sweep running every second")]
    public Task GivenARegistrySweepingEverySecond() => _scenario.StartAsync(settings: SweepingEverySecond);

    [When("the registry restarts with Database:Migrate set to {string} and its background sweep running every second")]
    public async Task WhenTheRegistryRestartsSweeping(string mode)
    {
        await _scenario.StopAsync();
        await _scenario.StartAsync(settings: new Dictionary<string, string>(SweepingEverySecond) { ["Database:Migrate"] = mode });
    }

    [Then("the next background pass warns once that a newer registry migrated the database")]
    public async Task ThenTheNextPassWarnsOnce()
    {
        // The second warning from now ends a pass that began after everything the scenario did; a pass without the check
        // would have deleted the blob instead.
        var before = Warnings();
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (Warnings() < before + 2 && (await ChunkBlobsAsync()).Contains(_orphanKey!) && DateTime.UtcNow < deadline)
            await Task.Delay(50);
        Assert.Contains(_orphanKey!, await ChunkBlobsAsync());
        Assert.True(Warnings() >= before + 2, "No pass warned.");
        Assert.All(_scenario.Factory.Logs.Entries, entry => Assert.Contains(NewerRegistry, entry.Message));

        int Warnings() => _scenario.Factory.Logs.Entries.Count(entry => entry.Level == LogLevel.Warning && entry.Message.Contains(NewerRegistry));
    }

    [Then("the background sweep soon deletes the unreferenced blob")]
    public async Task ThenTheBackgroundSweepDeletes()
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while ((await ChunkBlobsAsync()).Contains(_orphanKey!) && DateTime.UtcNow < deadline)
            await Task.Delay(50);
        await ThenTheUnreferencedBlobIsGone();
    }

    [When("a sweep deletes an orphan on its first page, and the database records a migration this build does not know before the page with the unreferenced blob")]
    public async Task WhenTheDatabaseIsMigratedDuringTheSweep()
    {
        _firstPageKey = await PutOrphanAsync();
        await using var scope = _scenario.Factory.Services.CreateAsyncScope();
        var store = new TwoPageStore(
            scope.ServiceProvider.GetRequiredService<IBlobStore>(), new StoredBlob(_firstPageKey, DateTimeOffset.UtcNow.AddHours(-1)),
            () => _scenario.ExecuteAsync("""INSERT INTO "__EFMigrationsHistory" VALUES ('29991231000000_FromTheFuture', '10.0.8')"""));
        var sweep = new OrphanChunkBlobSweep(
            scope.ServiceProvider.GetRequiredService<RegistryDbContext>(), store, scope.ServiceProvider.GetRequiredService<BlobDeletionGuard>(),
            Options.Create(new ObjectStoreOptions { OrphanSweepGrace = TimeSpan.Zero }), NullLogger<OrphanChunkBlobSweep>.Instance);
        _pass = await sweep.RunAsync(CancellationToken.None);
    }

    [Then("the sweep stopped, having deleted only the first page's orphan")]
    public async Task ThenTheSweepStoppedAfterOnePage()
    {
        Assert.Equal((1, true), (_pass!.Deleted, _pass.Stopped));
        Assert.DoesNotContain(_firstPageKey!, await ChunkBlobsAsync());
    }

    [Then("the sweep stopped, having deleted nothing")]
    public void ThenTheSweepStopped() => Assert.Equal((0, true), (_pass!.Deleted, _pass.Stopped));

    [AfterScenario]
    public Task DropTheEmptyDatabaseAsync() => _empty.DisposeAsync();

    private async Task SweepAsync(IReadOnlyDictionary<string, string>? settings)
    {
        _migrationsBefore = await _scenario.AppliedMigrationsAsync();
        _command = await _scenario.RunCommandAsync("sweep-orphan-blobs", settings);
    }

    [Then("the unreferenced blob is gone")]
    public async Task ThenTheUnreferencedBlobIsGone() => Assert.DoesNotContain(_orphanKey!, await ChunkBlobsAsync());

    [Then("the unreferenced blob is still there")]
    public async Task ThenTheUnreferencedBlobIsStillThere() => Assert.Contains(_orphanKey!, await ChunkBlobsAsync());

    [Then("alice reads back her session, with {string} in it")]
    public async Task ThenAliceReadsBackHerSession(string prompt)
    {
        var response = await _scenario.User("alice").Http.GetAsync($"/v1/transcripts/{RegistryUser.Harness}/{_sessionKey}/content");
        Assert.True(response.IsSuccessStatusCode, $"Reading the session answered {(int)response.StatusCode}.");
        Assert.Contains(prompt, await response.Content.ReadAsStringAsync());
    }

    private async Task<HashSet<string>> ChunkBlobsAsync()
    {
        await using var scope = _scenario.Factory.Services.CreateAsyncScope();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        await foreach (var page in scope.ServiceProvider.GetRequiredService<IBlobStore>().ListAsync(TranscriptChunk.BlobKeyPrefix, CancellationToken.None))
            keys.UnionWith(page.Select(b => b.Key));
        return keys;
    }

    /// <summary>The real store, listed as two pages: a given blob, then, after <c>betweenPages</c>, everything stored.</summary>
    private sealed class TwoPageStore : IBlobStore
    {
        private readonly IBlobStore _store;
        private readonly StoredBlob _firstPage;
        private readonly Func<Task> _betweenPages;

        public TwoPageStore(IBlobStore store, StoredBlob firstPage, Func<Task> betweenPages)
        {
            _store = store;
            _firstPage = firstPage;
            _betweenPages = betweenPages;
        }

        public async Task<BlobPage> ListPageAsync(string prefix, string? continuationToken, CancellationToken cancellationToken)
        {
            if (continuationToken is null)
                return new BlobPage([_firstPage], "second");
            await _betweenPages();
            return await _store.ListPageAsync(prefix, null, cancellationToken);
        }

        public Task PutAsync(string key, ReadOnlyMemory<byte> content, CancellationToken cancellationToken) => _store.PutAsync(key, content, cancellationToken);

        public Task CopyToAsync(string key, Stream destination, CancellationToken cancellationToken) => _store.CopyToAsync(key, destination, cancellationToken);

        public Task DeleteAsync(string key, CancellationToken cancellationToken) => _store.DeleteAsync(key, cancellationToken);

        public Task<string?> ReadMarkerAsync(CancellationToken cancellationToken) => _store.ReadMarkerAsync(cancellationToken);

        public Task WriteMarkerAsync(string content, CancellationToken cancellationToken) => _store.WriteMarkerAsync(content, cancellationToken);
    }
}
