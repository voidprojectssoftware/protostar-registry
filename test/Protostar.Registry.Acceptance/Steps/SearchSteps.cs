using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Protostar.Registry.Acceptance.Support;
using Protostar.Registry.Api.Search;
using Reqnroll;
using Xunit;

namespace Protostar.Registry.Acceptance.Steps;

/// <summary>Steps for Search.feature: a phrase is found, the secret beside it is redacted out of the index.</summary>
[Binding]
public sealed class SearchSteps
{
    // A well-formed GitHub token (the prefix, then 36 characters), assembled here so the literal is not in the repository.
    private static readonly string GitHubToken = "gh" + "p_" + "abcdefghijklmnopqrstuvwxyz0123456789";

    private readonly RegistryScenario _scenario;
    private string? _sessionKey;
    private Guid? _projectId;
    private JsonArray? _hits;

    public SearchSteps(RegistryScenario scenario) => _scenario = scenario;

    private JsonArray Hits => _hits ?? throw new InvalidOperationException("No search has been made in this scenario.");

    [Given("{word} has backed up a session saying {string}")]
    public async Task GivenHasBackedUpASessionSaying(string login, string text) =>
        _sessionKey = await _scenario.User(login).BackUpSessionAsync(Expand(text));

    [Given("{word} has backed up a memory saying {string}")]
    public async Task GivenHasBackedUpAMemorySaying(string login, string text) =>
        _projectId = await _scenario.User(login).PushMemoryAsync(
            RegistryUser.GitFolder($"/home/{login}/src/demo", RegistryUser.NewCommit()), "MEMORY.md", Expand(text) + "\n");

    [Given("another of alice's machines has pulled that memory")]
    public async Task GivenAnotherOfAlicesMachinesHasPulledThatMemory()
    {
        var alice = _scenario.User("alice");
        var desktop = Guid.NewGuid();
        (await alice.Http.PutAsJsonAsync($"/v1/machines/{desktop}", new { name = "alice-desktop", operatingSystem = "linux" })).EnsureSuccessStatusCode();
        var pulled = await alice.Http.PostAsJsonAsync($"/v1/memory/{_projectId}/pulled", new
        {
            machineId = desktop,
            project = RegistryUser.GitFolder("/home/alice/work/demo", RegistryUser.NewCommit()),
            files = new[] { new { path = "MEMORY.md", version = 1 } },
        });
        pulled.EnsureSuccessStatusCode();
        var recorded = JsonNode.Parse(await pulled.Content.ReadAsStringAsync())!;
        Assert.Equal("recorded", Assert.Single(recorded["files"]!.AsArray())!["change"]!.GetValue<string>());
    }

    [Given("its search entry was made by a registry from before it kept the version indexed")]
    public async Task GivenItsSearchEntryWasMadeByAnOlderRegistry()
    {
        await using var connection = new NpgsqlConnection(RegistryInfrastructure.ConnectionString(_scenario.Database));
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """UPDATE "SearchEntries" SET "MemoryFileVersionId" = NULL WHERE "MemoryFileId" IS NOT NULL""", connection);
        Assert.Equal(1, await command.ExecuteNonQueryAsync());
    }

    [When("the search backfill runs")]
    public async Task WhenTheSearchBackfillRuns()
    {
        await using var scope = _scenario.Factory.Services.CreateAsyncScope();
        var result = await scope.ServiceProvider.GetRequiredService<SearchBackfill>().RunAsync(CancellationToken.None);
        Assert.Equal(1, result.MemoryFiles);
    }

    [When("{word} searches for {string}")]
    public async Task WhenSearchesFor(string login, string query) =>
        _hits = (await _scenario.User(login).GetJsonAsync($"/v1/search?q={Uri.EscapeDataString(Expand(query))}")).AsArray();

    [Then("the search finds her session")]
    public void ThenTheSearchFindsHerSession()
    {
        var hit = Assert.Single(Hits)!;
        Assert.Equal("session", hit["kind"]!.GetValue<string>());
        Assert.Equal(_sessionKey, hit["key"]!.GetValue<string>());
    }

    [Then("the search finds her memory")]
    public void ThenTheSearchFindsHerMemory()
    {
        var hit = Assert.Single(Hits)!;
        Assert.Equal("memory", hit["kind"]!.GetValue<string>());
        Assert.Equal(_projectId, hit["projectId"]!.GetValue<Guid>());
        Assert.Equal("MEMORY.md", hit["path"]!.GetValue<string>());
    }

    [Then("the snippet marks {string} and {string} as matches")]
    public void ThenTheSnippetMarksAsMatches(string first, string second)
    {
        Assert.Contains($"«{first}»", Snippet);
        Assert.Contains($"«{second}»", Snippet);
    }

    [Then("the snippet marks {int} match(es)")]
    public void ThenTheSnippetMarksMatches(int count)
    {
        Assert.Equal(count, Snippet.Count(c => c == '«'));
        Assert.Equal(count, Snippet.Count(c => c == '»'));
    }

    [Then("the snippet shows {string}")]
    public void ThenTheSnippetShows(string text) => Assert.Contains(Expand(text), Snippet);

    [Then("the snippet does not contain {string}")]
    public void ThenTheSnippetDoesNotContain(string text) => Assert.DoesNotContain(Expand(text), Snippet);

    // registry#224: a recorded pull moves the file's updatedAt, which once dated the hit.
    [Then("the hit is dated when that version was written, not when the pull was recorded")]
    public async Task ThenTheHitIsDatedWhenThatVersionWasWritten()
    {
        var file = Assert.Single((await _scenario.User("alice").GetJsonAsync($"/v1/memory/{_projectId}"))["files"]!.AsArray())!;
        var written = Assert.Single(file["versions"]!.AsArray())!["createdAt"]!.GetValue<DateTimeOffset>();
        var date = Assert.Single(Hits)!["date"]!.GetValue<DateTimeOffset>();
        Assert.Equal(written, date);
        Assert.True(file["updatedAt"]!.GetValue<DateTimeOffset>() > written, "The pull should have moved the file's updatedAt past the version's.");
    }

    [Then("the search finds nothing")]
    public void ThenTheSearchFindsNothing() => Assert.Empty(Hits);

    private string Snippet => Assert.Single(Hits)!["snippet"]!.GetValue<string>();

    private static string Expand(string text) => text.Replace("{github-token}", GitHubToken);
}
