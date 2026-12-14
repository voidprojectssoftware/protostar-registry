using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Protostar.Registry.Acceptance.Support;
using Protostar.Registry.Api.Projects;
using Reqnroll;
using Xunit;

namespace Protostar.Registry.Acceptance.Steps;

/// <summary>Steps for ProjectNames.feature: short names, their migration, rename and lookup (ADR 0010).</summary>
[Binding]
public sealed class ProjectNameSteps
{
    private const string NamesMigration = "ProjectNames";

    private readonly RegistryScenario _scenario;
    private readonly List<(Guid Id, string Owner, string Origin)> _seeded = [];
    private readonly Dictionary<string, Guid> _owners = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _commits = new(StringComparer.Ordinal);
    private string? _secondRepo;
    private HttpResponseMessage? _response;

    public ProjectNameSteps(RegistryScenario scenario) => _scenario = scenario;

    [Given("a database migrated to just before project names, holding these projects, oldest first")]
    public async Task GivenADatabaseBeforeProjectNames(DataTable table)
    {
        // Sign the owners in on a current schema, then take the schema back to the migration before names: its Down runs too.
        await _scenario.StartAsync();
        foreach (var owner in table.Rows.Select(r => r["owner"]).Distinct())
            await _scenario.SignInAsync(owner);
        await _scenario.StopAsync();
        foreach (var owner in table.Rows.Select(r => r["owner"]).Distinct())
            _owners[owner] = Guid.Parse((await _scenario.QueryAsync($"""SELECT "Id" FROM "Users" WHERE "Login" = '{owner}'"""))[0][0]!);
        await _scenario.MigrateToAsync(Before(NamesMigration));

        var at = new DateTimeOffset(2026, 11, 20, 0, 0, 0, TimeSpan.Zero);
        var machine = Guid.NewGuid();
        var previousTied = false;
        foreach (var row in table.Rows)
        {
            // Tied rows in a row share a time, so their ids decide the order: a sorts before b.
            var tie = row["tie"];
            var id = tie.Length > 0 ? Guid.Parse($"00000000-0000-0000-0000-00000000000{tie}") : Guid.NewGuid();
            if (!(previousTied && tie.Length > 0))
                at = at.AddMinutes(1);
            previousTied = tie.Length > 0;
            var owner = _owners[row["owner"]];
            await _scenario.ExecuteAsync(
                $"""
                INSERT INTO "Projects" ("Id", "OwnerId", "Name", "CreatedAt", "UpdatedAt")
                VALUES ('{id}', '{owner}', '{row["origin"].Replace("'", "''")}', '{at:O}', '{at:O}')
                """);
            if (row["stand-in folder"] is { Length: > 0 } folder)
            {
                await _scenario.ExecuteAsync(
                    $"""
                    INSERT INTO "ProjectKeys" ("Id", "ProjectId", "OwnerId", "Kind", "Key", "CreatedAt")
                    VALUES ('{Guid.NewGuid()}', '{id}', '{owner}', 'HarnessFolder', '{Guid.NewGuid()}:claude-code:{folder}', '{at:O}')
                    """);
            }
            else
            {
                await _scenario.ExecuteAsync(
                    $"""
                    INSERT INTO "ProjectKeys" ("Id", "ProjectId", "OwnerId", "Kind", "Key", "CreatedAt")
                    VALUES ('{Guid.NewGuid()}', '{id}', '{owner}', 'Folder', '{machine}:{row["origin"].Replace("'", "''")}', '{at:O}')
                    """);
            }

            _seeded.Add((id, row["owner"], row["origin"]));
        }
    }

    [Then("the projects are named, in the same order")]
    public async Task ThenTheProjectsAreNamed(DataTable table)
    {
        var names = await NamesAsync();
        Assert.Equal(table.Rows.Select(r => r["name"]).ToList(), _seeded.Select(s => names[s.Id].Name).ToList());
    }

    [Then("each project's origin is what its name was")]
    public async Task ThenEachOriginIsWhatItsNameWas()
    {
        var names = await NamesAsync();
        Assert.All(_seeded, s => Assert.Equal(s.Origin, names[s.Id].Origin));
    }

    [Then("the names are the ones the registry gives a new project, by the same rule")]
    public async Task ThenTheNamesFollowTheSameRule()
    {
        // ProjectName in C# and the migration's SQL are two copies of one rule; this is where they are held to agree.
        var names = await NamesAsync();
        var order = await _scenario.QueryAsync("""SELECT "Id" FROM "Projects" ORDER BY "CreatedAt", "Id" """);
        var taken = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var id in order.Select(r => Guid.Parse(r[0]!)))
        {
            var seeded = _seeded.Single(s => s.Id == id);
            var standIn = (await _scenario.QueryAsync($"""SELECT "Key" FROM "ProjectKeys" WHERE "ProjectId" = '{id}' AND "Kind" = 'HarnessFolder' """)).FirstOrDefault()?[0];
            var start = standIn is null ? ProjectName.DefaultFor(seeded.Origin) : ProjectName.DefaultForStandIn(standIn.Split(':', 3)[2]);
            var ownerTaken = taken.TryGetValue(seeded.Owner, out var set) ? set : taken[seeded.Owner] = [];
            var expected = start.FirstFree(ownerTaken).Value;
            ownerTaken.Add(expected);
            Assert.Equal(expected, names[id].Name);
        }
    }

    [Then("undoing the migration and applying it again gives the same names")]
    public async Task ThenUndoingAndApplyingAgainGivesTheSameNames()
    {
        var before = await NamesAsync();
        await _scenario.StopAsync();
        await _scenario.MigrateToAsync(Before(NamesMigration));
        var undone = await _scenario.QueryAsync("""SELECT "Id", "Name" FROM "Projects" """);
        Assert.All(undone, row => Assert.Equal(_seeded.Single(s => s.Id == Guid.Parse(row[0]!)).Origin, row[1]));

        await _scenario.MigrateToAsync(_scenario.ShippedMigrations()[^1]);
        Assert.Equal(before, await NamesAsync());
    }

    [Given(@"^(\w+) backs up memory from a repo ""([^""]+)"" with the remote ""([^""]+)""$")]
    public Task GivenBacksUpMemoryFromARepo(string login, string folder, string remote) => PushAsync(login, folder, remote);

    [Given(@"^(\w+) backs up memory from another repo ""([^""]+)"" with the remote ""([^""]+)""$")]
    public Task GivenBacksUpMemoryFromAnotherRepo(string login, string folder, string remote)
    {
        _secondRepo = folder;
        return PushAsync(login, folder, remote);
    }

    [When(@"^(\w+) backs up memory from the second repo again, now with the remote ""([^""]+)""$")]
    public Task WhenBacksUpTheSecondRepoAgain(string login, string remote) => PushAsync(login, _secondRepo!, remote);

    [When(@"^(\w+) renames ""([^""]+)"" to ""([^""]*)""$")]
    public async Task WhenRenames(string login, string project, string name) =>
        _response = await _scenario.User(login).Http.PatchAsJsonAsync($"/v1/projects/{Uri.EscapeDataString(project)}", new { name });

    [Then("the rename answers {string} with the name {string}")]
    public async Task ThenTheRenameAnswers(string outcome, string name)
    {
        var body = await Ok(_response!);
        Assert.Equal((outcome, name), (body["outcome"]!.GetValue<string>(), body["project"]!["name"]!.GetValue<string>()));
    }

    [Then("the rename is refused with {int} as {string}, naming the project {string}")]
    public async Task ThenTheRenameIsRefusedNaming(int status, string type, string holder)
    {
        Assert.Equal((HttpStatusCode)status, _response!.StatusCode);
        var problem = (await _response.Content.ReadFromJsonAsync<JsonObject>())!;
        Assert.Equal("https://protostar.dev/problems/" + type, problem["type"]!.GetValue<string>());
        Assert.Equal(holder, problem["name"]!.GetValue<string>());
        var holderId = (await _scenario.User("alice").GetJsonAsync($"/v1/projects/{holder}"))["id"]!.GetValue<Guid>();
        Assert.Equal(holderId, problem["projectId"]!.GetValue<Guid>());
    }

    [Then("the rename is refused with {int}")]
    public void ThenTheRenameIsRefused(int status) => Assert.Equal((HttpStatusCode)status, _response!.StatusCode);

    [Then(@"^(\w+)'s projects are ""([^""]+)"" from ""([^""]+)"" and ""([^""]+)"" from ""([^""]+)""$")]
    public async Task ThenProjectsAre(string login, string firstName, string firstOrigin, string secondName, string secondOrigin)
    {
        var listed = (await _scenario.User(login).GetJsonAsync("/v1/projects")).AsArray()
            .Select(p => (p!["name"]!.GetValue<string>(), p["origin"]!.GetValue<string>())).ToList();
        Assert.Equal([(firstName, firstOrigin), (secondName, secondOrigin)], listed);
    }

    [Then("looking up {string} answers {int}")]
    public async Task ThenLookingUpAnswers(string project, int status) =>
        Assert.Equal((HttpStatusCode)status, (await _scenario.User("alice").Http.GetAsync($"/v1/projects/{Uri.EscapeDataString(project)}")).StatusCode);

    [Then("looking up {string}, {string} and the project's id each finds the project {string}")]
    public async Task ThenLookingUpEachFinds(string byName, string byOrigin, string name)
    {
        var alice = _scenario.User("alice");
        var found = await alice.GetJsonAsync($"/v1/projects/{Uri.EscapeDataString(byName)}");
        Assert.Equal(name, found["name"]!.GetValue<string>());
        Assert.Equal(name, (await alice.GetJsonAsync($"/v1/projects/{Uri.EscapeDataString(byOrigin)}"))["name"]!.GetValue<string>());
        Assert.Equal(name, (await alice.GetJsonAsync($"/v1/projects/{found["id"]}"))["name"]!.GetValue<string>());
    }

    [When(@"^(\w+) links the folder ""([^""]+)"" to ""([^""]+)""$")]
    public async Task WhenLinksTheFolder(string login, string folder, string project)
    {
        var user = _scenario.User(login);
        var machineId = await user.EnsureMachineAsync();
        await Ok(await user.Http.PostAsJsonAsync("/v1/projects/link", new { machineId, facts = RegistryUser.PlainFolder(folder), project }));
    }

    [Then("the folder {string} belongs to the project {string}")]
    public async Task ThenTheFolderBelongsTo(string folder, string name)
    {
        var alice = _scenario.User("alice");
        var machineId = await alice.EnsureMachineAsync();
        var view = await Ok(await alice.Http.PostAsJsonAsync("/v1/projects/resolve", new { machineId, facts = RegistryUser.PlainFolder(folder) }));
        Assert.Equal((name, "link"), (view["name"]!.GetValue<string>(), view["recognisedBy"]!.GetValue<string>()));
    }

    [Then("searching memory in project {string} finds only the project {string}")]
    public async Task ThenSearchingFindsOnly(string project, string name) =>
        Assert.Equal([name], await SearchProjectsAsync(project));

    [Then("searching memory in project {string} finds both projects")]
    public async Task ThenSearchingFindsBoth(string project) =>
        Assert.Equal(2, (await SearchProjectsAsync(project)).Count);

    private async Task<List<string>> SearchProjectsAsync(string project) =>
        (await _scenario.User("alice").GetJsonAsync($"/v1/search?q=ledger&project={Uri.EscapeDataString(project)}")).AsArray()
            .Select(h => h!["projectName"]!.GetValue<string>()).Distinct().Order(StringComparer.Ordinal).ToList();

    private async Task PushAsync(string login, string folder, string remote)
    {
        var commit = _commits.TryGetValue(folder, out var known) ? known : _commits[folder] = RegistryUser.NewCommit();
        var facts = RegistryUser.GitFolder(folder, commit);
        facts["remotes"] = new JsonArray(new JsonObject { ["name"] = "origin", ["url"] = remote });
        await _scenario.User(login).PushMemoryAsync(facts, "MEMORY.md", $"the ledger of {folder} from {remote}");
    }

    private async Task<Dictionary<Guid, (string Name, string Origin)>> NamesAsync() =>
        (await _scenario.QueryAsync("""SELECT "Id", "Name", "Origin" FROM "Projects" """))
            .ToDictionary(r => Guid.Parse(r[0]!), r => (r[1]!, r[2]!));

    private string Before(string migration)
    {
        var shipped = _scenario.ShippedMigrations();
        var index = shipped.ToList().FindIndex(m => m.EndsWith("_" + migration, StringComparison.Ordinal));
        Assert.True(index > 0, $"No migration {migration}.");
        return shipped[index - 1];
    }

    private static async Task<JsonObject> Ok(HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode, $"{response.RequestMessage?.Method} {response.RequestMessage?.RequestUri} answered {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        return (await response.Content.ReadFromJsonAsync<JsonObject>())!;
    }
}
