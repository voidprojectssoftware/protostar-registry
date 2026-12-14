using Microsoft.Extensions.DependencyInjection;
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
    private readonly RegistryScenario _scenario;
    private string? _sessionKey;
    private string? _orphanKey;

    public OrphanSweepSteps(RegistryScenario scenario) => _scenario = scenario;

    [Given("a running registry whose orphan sweep grace period is zero")]
    public Task GivenARunningRegistryWithNoGrace() =>
        _scenario.StartAsync(settings: new Dictionary<string, string> { ["ObjectStore:OrphanSweepGrace"] = "00:00:00" });

    [Given("alice backs up a session before the sweep, in which she typed {string}")]
    public async Task GivenAliceHasBackedUpASession(string prompt) =>
        _sessionKey = await _scenario.User("alice").BackUpSessionAsync(prompt);

    [Given("the store holds a chunk blob that no session references")]
    public async Task GivenAnUnreferencedChunkBlob()
    {
        // Shaped like a real chunk's key, as a put whose row never committed leaves it.
        _orphanKey = $"{TranscriptChunk.BlobKeyPrefix}{Guid.NewGuid():N}/{Guid.NewGuid():N}/r1/0000000000000000-{Guid.NewGuid():N}.jsonl.gz";
        await using var scope = _scenario.Factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IBlobStore>().PutAsync(_orphanKey, "orphan"u8.ToArray(), CancellationToken.None);
    }

    [When("the orphan sweep runs")]
    public async Task WhenTheOrphanSweepRuns()
    {
        // The pass the background service and the sweep-orphan-blobs command run.
        await using var scope = _scenario.Factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<OrphanChunkBlobSweep>().RunAsync(CancellationToken.None);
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
}
