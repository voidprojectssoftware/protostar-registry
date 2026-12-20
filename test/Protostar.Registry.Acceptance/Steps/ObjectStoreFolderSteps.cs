using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Protostar.Registry.Acceptance.Support;
using Protostar.Registry.Api.Infrastructure;
using Reqnroll;
using Xunit;

namespace Protostar.Registry.Acceptance.Steps;

/// <summary>Steps for ObjectStoreFolder.feature: the filesystem object store refuses a folder that is not the one it wrote to.</summary>
[Binding]
public sealed class ObjectStoreFolderSteps
{
    private readonly RegistryScenario _scenario;
    private readonly List<string> _folders = [];
    private RegistryScenario? _other;
    private string _folder = "";
    private string? _otherFolder;
    private string? _emptyFolder;
    private string? _copiedFolder;
    private string? _key;

    public ObjectStoreFolderSteps(RegistryScenario scenario) => _scenario = scenario;

    [Given("a registry on the filesystem object store, in a new folder over an empty database")]
    public async Task GivenARegistryOnTheFileSystemObjectStore()
    {
        _folder = NewFolder();
        await _scenario.StartAsync(settings: OnFolder(_folder));
        AssertStarted();
    }

    [Then("the folder holds a store marker with the id the database recorded")]
    public async Task ThenTheFolderHoldsAStoreMarker()
    {
        var recorded = Assert.Single(await _scenario.QueryAsync("""SELECT "StoreId" FROM "ObjectStoreFolders" """))[0];
        var marker = await File.ReadAllTextAsync(Path.Combine(_folder, BlobStoreMarker.Name));
        Assert.Equal(recorded, marker.Trim());
    }

    [Given("alice backs up a session in which she typed {string}")]
    [When("alice backs up a session in which she typed {string}")]
    public async Task WhenAliceBacksUpASession(string prompt)
    {
        var alice = await _scenario.SignInAsync("alice");
        _key = await alice.BackUpSessionAsync(prompt);
    }

    [Given("another registry on the filesystem object store, with a session in its own folder")]
    public async Task GivenAnotherRegistryWithASessionInItsOwnFolder()
    {
        _other = new RegistryScenario();
        _otherFolder = NewFolder();
        await _other.StartAsync(settings: OnFolder(_otherFolder));
        await (await _other.SignInAsync("bob")).BackUpSessionAsync("bob's");
        await _other.StopAsync();
    }

    [Given("the folder's blobs are copied into a new folder, without its marker")]
    public void GivenTheBlobsAreCopiedIntoANewFolder()
    {
        _copiedFolder = NewFolder();
        foreach (var file in Directory.EnumerateFiles(_folder, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(_folder, file);
            if (relative == BlobStoreMarker.Name)
                continue;
            var target = Path.Combine(_copiedFolder, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }

        Assert.NotEmpty(Directory.EnumerateFiles(_copiedFolder, "*", SearchOption.AllDirectories));
    }

    [When("the registry restarts on the same folder")]
    public Task WhenTheRegistryRestartsOnTheSameFolder() => RestartOnAsync(_folder);

    [When("the registry restarts on an empty folder, as an unmounted volume leaves it")]
    public Task WhenTheRegistryRestartsOnAnEmptyFolder()
    {
        _emptyFolder = NewFolder();
        Directory.CreateDirectory(_emptyFolder);
        return RestartOnAsync(_emptyFolder);
    }

    [When("the registry restarts on the other registry's folder")]
    public Task WhenTheRegistryRestartsOnTheOtherRegistrysFolder() => RestartOnAsync(_otherFolder!);

    [When("the registry restarts on the new folder")]
    public Task WhenTheRegistryRestartsOnTheNewFolder() => RestartOnAsync(_copiedFolder!);

    [When("the operator adopts the new folder")]
    public async Task WhenTheOperatorAdoptsTheNewFolder()
    {
        // The command's own code, over the refused host's services, which hold the same configuration a `docker run ...
        // adopt-object-store-folder` would.
        using var output = new StringWriter();
        Assert.Equal(0, await ObjectStoreOwnership.AdoptAsync(_scenario.Factory.Services, ObjectStoreOwnership.AdoptFolderCommand, output));
        Assert.Contains("Adopted", output.ToString());
    }

    [Then("alice reads back the session, with {string} in it")]
    public async Task ThenAliceReadsBackTheSession(string prompt)
    {
        AssertStarted();
        var alice = await _scenario.SignInAsync("alice");
        var response = await alice.Http.GetAsync($"/v1/transcripts/{RegistryUser.Harness}/{_key}/content");
        Assert.True(response.IsSuccessStatusCode, $"Reading the session answered {(int)response.StatusCode}.");
        Assert.Contains(prompt, await response.Content.ReadAsStringAsync());
    }

    [Then("the registry refuses to start, saying the folder looks unmounted")]
    public void ThenTheRegistryRefusesSayingUnmounted() => AssertRefused("looks unmounted");

    [Then("the registry refuses to start, saying the folder belongs to another registry database")]
    public void ThenTheRegistryRefusesSayingAnotherDatabase() => AssertRefused("belongs to another registry database");

    [Then("the empty folder is still empty")]
    public void ThenTheEmptyFolderIsStillEmpty() => Assert.Empty(Directory.EnumerateFileSystemEntries(_emptyFolder!));

    [AfterScenario]
    public async Task RemoveFoldersAsync()
    {
        if (_other is not null)
            await _other.DisposeAsync();
        foreach (var folder in _folders.Where(Directory.Exists))
            Directory.Delete(folder, recursive: true);
    }

    private async Task RestartOnAsync(string folder)
    {
        await _scenario.StopAsync();
        await _scenario.StartAsync(settings: OnFolder(folder));
    }

    private void AssertStarted() =>
        Assert.True(_scenario.Factory.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStarted.IsCancellationRequested,
            "The registry did not start: " + string.Join("\n", _scenario.Factory.Logs.Entries));

    private void AssertRefused(string reason)
    {
        // Program returns before app.Run, so under WebApplicationFactory the host just never starts.
        Assert.False(_scenario.Factory.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStarted.IsCancellationRequested,
            "The registry started on a folder that is not its own.");
        var refusal = Assert.Single(_scenario.Factory.Logs.Entries, entry => entry.Level == LogLevel.Critical).ToString();
        Assert.Contains(reason, refusal);
        Assert.Contains(ObjectStoreOwnership.AdoptCommand, refusal);
    }

    private string NewFolder()
    {
        var folder = Path.Combine(Path.GetTempPath(), $"protostar-store-folder-{Guid.NewGuid():N}");
        _folders.Add(folder);
        return folder;
    }

    private static Dictionary<string, string> OnFolder(string folder) => new()
    {
        ["ObjectStore:Provider"] = "filesystem",
        ["ObjectStore:Root"] = folder,
    };
}
