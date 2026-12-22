using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using Protostar.Registry.Acceptance.Support;
using Protostar.Registry.Api.Projects;
using Reqnroll;
using Xunit;

namespace Protostar.Registry.Acceptance.Steps;

/// <summary>Steps for RemoteAddressSecrets.feature: no remote's user part is stored with a session, before or after upgrading (registry#312).</summary>
[Binding]
public sealed class RemoteAddressSecretSteps
{
    private const string StripMigration = "StripRemoteUserInfo";
    private const string FullClone = "/home/alice/src/demo";

    private readonly RegistryScenario _scenario;
    private readonly string _rootCommit = RegistryUser.NewCommit();
    private readonly Dictionary<string, string> _keyOfFolder = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Guid?> _projectBefore = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<string>> _rawRemotes = new(StringComparer.Ordinal);
    private Guid _machine;
    private string? _lastKey;

    public RemoteAddressSecretSteps(RegistryScenario scenario) => _scenario = scenario;

    private RegistryUser Alice => _scenario.User("alice");

    [Given("alice has a session in a full clone whose origin is {string}")]
    public Task GivenAFullClone(string origin) => BackUpAsync(FullClone, Facts(FullClone, "full", origin));

    [When("alice backs up a session from a shallow clone whose origin is {string}")]
    public async Task WhenAShallowClone(string origin) => _lastKey = await BackUpAsync("/home/alice/ci/demo", Facts("/home/alice/ci/demo", "shallow", origin));

    [Then("that session's stored origin is {string}")]
    public async Task ThenTheStoredOriginIs(string expected) =>
        Assert.Equal(new[] { expected }, (await StoredAsync(_lastKey!)).Remotes);

    [Then("no session's stored facts hold {string}")]
    public async Task ThenNoStoredFactsHold(string secret)
    {
        var holding = await _scenario.QueryAsync(
            $"""SELECT count(*) FROM "Transcripts" WHERE "ProjectFactsJson"::text LIKE '%{secret.Replace("'", "''")}%'""");
        Assert.Equal("0", holding[0][0]);
        Assert.NotEqual("0", (await _scenario.QueryAsync("""SELECT count(*) FROM "Transcripts" WHERE "ProjectFactsJson" IS NOT NULL"""))[0][0]);
    }

    [Then("that session is in the same project as the full clone")]
    public async Task ThenInTheFullClonesProject()
    {
        var project = (await StoredAsync(_lastKey!)).ProjectId;
        Assert.NotNull(project);
        Assert.Equal((await StoredAsync(_keyOfFolder[FullClone])).ProjectId, project);
    }

    [Given("a database migrated to just before the remote user part is dropped, holding alice's sessions with these origins")]
    public async Task GivenADatabaseBeforeTheMigration(DataTable table)
    {
        await _scenario.StartAsync();
        await _scenario.SignInAsync("alice");
        _machine = await Alice.EnsureMachineAsync();
        foreach (var row in table.Rows)
        {
            var folder = row["folder"];
            await BackUpAsync(folder, Facts(folder, row["clone"], row["origin"]));
            _rawRemotes[folder] = [row["origin"]];
        }
    }

    [Given("alice's session in {string} was stored with these remotes")]
    public async Task GivenASessionWithTheseRemotes(string folder, DataTable table)
    {
        var urls = table.Rows.Select(r => r["url"]).ToList();
        var facts = RegistryUser.GitFolder(folder, RegistryUser.NewCommit());
        facts["remotes"] = new JsonArray([.. urls.Select((url, i) => (JsonNode)new JsonObject { ["name"] = $"r{i}", ["url"] = url })]);
        await BackUpAsync(folder, facts);
        _rawRemotes[folder] = urls;

        // The registry this build makes stores no user part, so write the facts back as an older registry kept them, below
        // the migration that drops it.
        foreach (var (key, project) in await ProjectsAsync())
            _projectBefore[key] = project;
        await _scenario.StopAsync();
        await _scenario.MigrateToAsync(Before(StripMigration));
        foreach (var (stored, raw) in _rawRemotes)
        {
            var key = _keyOfFolder[stored];
            var json = (await _scenario.QueryAsync($"""SELECT "ProjectFactsJson" FROM "Transcripts" WHERE "Key" = '{key}'"""))[0][0]!;
            var kept = JsonNode.Parse(json)!.AsObject();
            var remotes = kept["remotes"]!.AsArray();
            for (var i = 0; i < raw.Count; i++)
                remotes[i]!["url"] = raw[i];
            await _scenario.ExecuteAsync(
                $"""UPDATE "Transcripts" SET "ProjectFactsJson" = '{kept.ToJsonString().Replace("'", "''")}'::jsonb WHERE "Key" = '{key}'""");
        }

        Assert.Equal("1", (await _scenario.QueryAsync(
            """SELECT count(*) FROM "Transcripts" WHERE "ProjectFactsJson"::text LIKE '%ghp_canaryToken123%'"""))[0][0]);
    }

    [Then("every stored remote is what the registry now stores for the address it held")]
    public async Task ThenEveryRemoteIsWhatTheRegistryStores()
    {
        // RemoteUrl.WithoutUserInfo in C# and the migration's SQL are two copies of one rule; this is where they are held to agree.
        foreach (var (folder, raw) in _rawRemotes)
            Assert.Equal(raw.Select(RemoteUrl.WithoutUserInfo).ToList(), (await StoredAsync(_keyOfFolder[folder])).Remotes);
    }

    [Then("every session is in the project it was in before")]
    public async Task ThenEverySessionIsWhereItWas()
    {
        var now = await ProjectsAsync();
        Assert.Equal(_projectBefore.Count, now.Count);
        Assert.All(_projectBefore, before => Assert.Equal(before.Value, now[before.Key]));
    }

    [Then("alice's shallow clones are all in the full clone's project")]
    public async Task ThenTheShallowClonesAreInTheFullClonesProject()
    {
        var full = (await StoredAsync(_keyOfFolder[FullClone])).ProjectId;
        foreach (var folder in _keyOfFolder.Keys.Where(f => f.StartsWith("/home/alice/ci/", StringComparison.Ordinal)))
            Assert.Equal(full, (await StoredAsync(_keyOfFolder[folder])).ProjectId);
    }

    [When("alice links {string} to the other repo's project and unlinks it again")]
    public async Task WhenAliceLinksAndUnlinks(string folder)
    {
        await _scenario.SignInAsync("alice");
        var other = (await StoredAsync(_keyOfFolder["/home/alice/src/other"])).ProjectId!.Value;
        var facts = Facts(folder, "shallow", "https://github.com/example/demo.git");

        var linked = await Alice.Http.PostAsJsonAsync("/v1/projects/link", new { machineId = _machine, facts, project = other.ToString() });
        Assert.True(linked.IsSuccessStatusCode, await linked.Content.ReadAsStringAsync());
        Assert.Equal(other, (await StoredAsync(_keyOfFolder[folder])).ProjectId);

        var unlinked = await Alice.Http.PostAsJsonAsync("/v1/projects/unlink", new { machineId = _machine, facts });
        Assert.True(unlinked.IsSuccessStatusCode, await unlinked.Content.ReadAsStringAsync());
    }

    private JsonObject Facts(string folder, string clone, string origin)
    {
        var facts = RegistryUser.GitFolder(folder, _rootCommit);
        facts["remotes"] = new JsonArray(new JsonObject { ["name"] = "origin", ["url"] = origin });
        if (clone == "shallow")
        {
            facts["shallow"] = true;
            facts.Remove("rootCommit");
            facts["roots"] = new JsonArray();
        }
        else if (folder != FullClone)
        {
            var root = RegistryUser.NewCommit();
            facts["rootCommit"] = root;
            facts["roots"] = new JsonArray(root);
        }

        return facts;
    }

    private async Task<string> BackUpAsync(string folder, JsonObject facts)
    {
        var key = Guid.NewGuid().ToString();
        await Alice.BackUpTranscriptAsync(key, Encoding.UTF8.GetBytes(Alice.PromptLine(key, "Deploy the demo.").ToJsonString() + "\n"), project: facts);
        _keyOfFolder[folder] = key;
        return key;
    }

    private async Task<(Guid? ProjectId, List<string> Remotes)> StoredAsync(string key)
    {
        var row = (await _scenario.QueryAsync($"""SELECT "ProjectId", "ProjectFactsJson" FROM "Transcripts" WHERE "Key" = '{key}'"""))[0];
        var remotes = JsonNode.Parse(row[1]!)!["remotes"]!.AsArray().Select(r => r!["url"]!.GetValue<string>()).ToList();
        return (row[0] is { } id ? Guid.Parse(id) : null, remotes);
    }

    private async Task<Dictionary<string, Guid?>> ProjectsAsync() =>
        (await _scenario.QueryAsync("""SELECT "Key", "ProjectId" FROM "Transcripts" """))
            .ToDictionary(r => r[0]!, r => r[1] is { } id ? Guid.Parse(id) : (Guid?)null, StringComparer.Ordinal);

    private string Before(string migration)
    {
        var shipped = _scenario.ShippedMigrations();
        var index = shipped.ToList().FindIndex(m => m.EndsWith("_" + migration, StringComparison.Ordinal));
        Assert.True(index > 0, $"No migration {migration}.");
        return shipped[index - 1];
    }
}
