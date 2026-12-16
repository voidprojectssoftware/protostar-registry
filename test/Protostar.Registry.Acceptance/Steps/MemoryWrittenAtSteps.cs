using System.Globalization;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using Protostar.Registry.Acceptance.Support;
using Reqnroll;
using Xunit;

namespace Protostar.Registry.Acceptance.Steps;

/// <summary>Steps for MemoryWrittenAt.feature: a memory version is dated when it was written on the machine (registry#227).</summary>
[Binding]
public sealed class MemoryWrittenAtSteps
{
    private const string Path = "walrus.md";
    private const string Note = "The walrus left the pier in spring; pick the work up from the harbour branch.\n";

    // Postgres keeps microseconds; a time read back may differ from the one sent by less than one.
    private static readonly TimeSpan Precision = TimeSpan.FromMilliseconds(1);

    private readonly RegistryScenario _scenario;
    private RegistryUser? _user;
    private JsonObject? _folder;
    private Guid _projectId;
    private DateTimeOffset? _writtenAt;
    private DateTimeOffset _pushedFrom;
    private Guid? _desktop;

    public MemoryWrittenAtSteps(RegistryScenario scenario) => _scenario = scenario;

    private RegistryUser User => _user ?? throw new InvalidOperationException("Nothing was backed up in this scenario.");

    [Given(@"^(\w+) has backed up a memory note about the walrus written (\d+) days ago$")]
    [When(@"^(\w+) backs up a memory note about the walrus written (\d+) days ago$")]
    public Task BacksUpWrittenDaysAgo(string login, int days)
    {
        _writtenAt = DateTimeOffset.UtcNow.AddDays(-days);
        return BackUpAsync(login, _writtenAt);
    }

    [When(@"^(\w+) backs up a memory note about the walrus with no written time$")]
    public Task BacksUpWithNoWrittenTime(string login) => BackUpAsync(login, null);

    [When(@"^(\w+) backs up a memory note about the walrus written at (.+)$")]
    public Task BacksUpWrittenAt(string login, string written)
    {
        var at = written switch
        {
            "one day from now" => DateTimeOffset.UtcNow.AddDays(1),
            "two minutes from now" => DateTimeOffset.UtcNow.AddMinutes(2),
            _ => DateTimeOffset.Parse(written, CultureInfo.InvariantCulture),
        };
        return BackUpAsync(login, at);
    }

    [When("her desktop sends the same note written today")]
    public async Task WhenHerDesktopSendsTheSameNote()
    {
        var desktop = await DesktopAsync();
        var response = await User.Http.PostAsJsonAsync("/v1/memory", new
        {
            machineId = desktop,
            project = Folder("/home/alice/work/demo"),
            files = new[] { new { path = Path, content = Encoding.UTF8.GetBytes(Note), writtenAt = DateTimeOffset.UtcNow } },
        });
        Assert.True(response.IsSuccessStatusCode, $"The desktop's push answered {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        var outcome = Assert.Single((await response.Content.ReadFromJsonAsync<JsonObject>())!["files"]!.AsArray())!;
        Assert.Equal("unchanged", outcome["change"]!.GetValue<string>());
    }

    [When("her desktop records a pull of the note")]
    public async Task WhenHerDesktopRecordsAPull()
    {
        var desktop = await DesktopAsync();
        var response = await User.Http.PostAsJsonAsync($"/v1/memory/{_projectId}/pulled", new
        {
            machineId = desktop,
            project = Folder("/home/alice/elsewhere/demo"),
            files = new[] { new { path = Path, version = 1 } },
        });
        Assert.True(response.IsSuccessStatusCode, $"Recording the pull answered {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
    }

    [Then(@"^the note's version in her file list is dated (\d+) days ago, and was stored today$")]
    public async Task ThenTheVersionIsDatedDaysAgo(int days)
    {
        var version = await VersionAsync();
        AssertClose(_writtenAt ?? throw new InvalidOperationException($"No written time {days} days ago was sent."), version["writtenAt"]);
        Assert.InRange(version["createdAt"]!.GetValue<DateTimeOffset>(), _pushedFrom.AddSeconds(-1), DateTimeOffset.UtcNow.AddSeconds(1));
    }

    [Then("the note's version in her file list is dated when it was stored")]
    public async Task ThenTheVersionIsDatedWhenStored()
    {
        var version = await VersionAsync();
        Assert.Equal(version["createdAt"]!.GetValue<DateTimeOffset>(), version["writtenAt"]!.GetValue<DateTimeOffset>());
    }

    [Then(@"^the note read as `memories show` reads it is dated (\d+) days ago$")]
    public async Task ThenTheNoteReadIsDatedDaysAgo(int days)
    {
        var file = Assert.Single((await User.GetJsonAsync($"/v1/memory/{_projectId}/content?redacted=true&path={Path}"))["files"]!.AsArray())!;
        AssertClose(_writtenAt ?? throw new InvalidOperationException($"No written time {days} days ago was sent."), file["writtenAt"]);
    }

    [Then(@"^a search for ""walrus"" finds the note dated (\d+) days ago$")]
    public async Task ThenSearchFindsTheNoteDatedDaysAgo(int days)
    {
        var hit = await HitAsync();
        AssertClose(_writtenAt ?? throw new InvalidOperationException($"No written time {days} days ago was sent."), hit["date"]);
    }

    [Then(@"^a search for ""walrus"" finds the note dated when it was stored$")]
    public async Task ThenSearchFindsTheNoteDatedWhenStored()
    {
        var hit = await HitAsync();
        var version = await VersionAsync();
        Assert.Equal(version["createdAt"]!.GetValue<DateTimeOffset>(), hit["date"]!.GetValue<DateTimeOffset>());
    }

    private async Task BackUpAsync(string login, DateTimeOffset? writtenAt)
    {
        _user = _scenario.User(login);
        var machineId = await User.EnsureMachineAsync();
        _pushedFrom = DateTimeOffset.UtcNow;
        var response = await User.Http.PostAsJsonAsync("/v1/memory", new
        {
            machineId,
            project = Folder("/home/alice/src/demo"),
            files = new[] { new { path = Path, content = Encoding.UTF8.GetBytes(Note), writtenAt } },
        });
        Assert.True(response.IsSuccessStatusCode, $"Pushing memory answered {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        _projectId = (await response.Content.ReadFromJsonAsync<JsonObject>())!["projectId"]!.GetValue<Guid>();
    }

    private async Task<Guid> DesktopAsync() => _desktop ??= await User.RegisterAnotherMachineAsync();

    // One repository, so every checkout of it is the same project.
    private JsonObject Folder(string path) => RegistryUser.GitFolder(path, (_folder ??= RegistryUser.GitFolder(path, RegistryUser.NewCommit()))["rootCommit"]!.GetValue<string>());

    private async Task<JsonNode> VersionAsync()
    {
        var file = Assert.Single((await User.GetJsonAsync($"/v1/memory/{_projectId}"))["files"]!.AsArray())!;
        return Assert.Single(file["versions"]!.AsArray())!;
    }

    private async Task<JsonNode> HitAsync()
    {
        var hits = (await User.GetJsonAsync("/v1/search?q=walrus")).AsArray();
        var hit = Assert.Single(hits)!;
        Assert.Equal("memory", hit["source"]!.GetValue<string>());
        return hit;
    }

    private static void AssertClose(DateTimeOffset expected, JsonNode? actual) =>
        Assert.InRange((actual!.GetValue<DateTimeOffset>() - expected).Duration(), TimeSpan.Zero, Precision);
}
