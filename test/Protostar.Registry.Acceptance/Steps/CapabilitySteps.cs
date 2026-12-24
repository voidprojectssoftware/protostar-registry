using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using ModelContextProtocol.Client;
using Protostar.Registry.Acceptance.Support;
using Reqnroll;
using Xunit;

namespace Protostar.Registry.Acceptance.Steps;

/// <summary>Steps for Capabilities.feature: the capability list in /v1/meta, and each listed feature used once.</summary>
/// <remarks>
/// Each capability has one check below that uses the behavior its name promises, not just its route: a name that stays
/// listed after its feature was removed fails here. The checks are deliberately small; the features' own scenarios
/// cover them in depth.
/// </remarks>
[Binding]
public sealed class CapabilitySteps
{
    // A well-formed fake, assembled here so the literal is not in the repository.
    private static readonly string GitHubToken = "gh" + "p_" + "abcdefghijklmnopqrstuvwxyz0123456789";

    private readonly RegistryScenario _scenario;
    private readonly Dictionary<string, Func<RegistryUser, Task>> _checks;
    private JsonObject? _meta;

    public CapabilitySteps(RegistryScenario scenario)
    {
        _scenario = scenario;
        _checks = new(StringComparer.Ordinal)
        {
            ["skills"] = UseSkillsAsync,
            ["stale-skill-push"] = UseStaleSkillPushAsync,
            ["project-skills"] = UseProjectSkillsAsync,
            ["skill-rename"] = UseSkillRenameAsync,
            ["skill-delete"] = UseSkillDeleteAsync,
            ["skill-tombstones"] = UseSkillTombstonesAsync,
            ["skill-tombstone-hashes"] = UseSkillTombstoneHashesAsync,
            ["sessions"] = UseSessionsAsync,
            ["transcript-lookup"] = UseTranscriptLookupAsync,
            ["transcript-prefix-lookup"] = UseTranscriptPrefixLookupAsync,
            ["session-skills"] = UseSessionSkillsAsync,
            ["redacted-read"] = UseRedactedReadAsync,
            ["projects"] = UseProjectsAsync,
            ["memory"] = UseMemoryAsync,
            ["memory-content"] = UseMemoryContentAsync,
            ["memory-base-versions"] = UseMemoryBaseVersionsAsync,
            ["search"] = UseSearchAsync,
            ["memory-redacted-read"] = UseMemoryRedactedReadAsync,
            ["agents"] = UseAgentsAsync,
            ["agent-content"] = UseAgentContentAsync,
            ["session-agents"] = UseSessionAgentsAsync,
            ["agent-search"] = UseAgentSearchAsync,
            ["agent-tombstone-hashes"] = UseAgentTombstoneHashesAsync,
            ["access-tokens"] = UseAccessTokensAsync,
            ["clusters"] = UseClustersAsync,
            ["memory-write"] = UseMemoryWriteAsync,
            ["skill-redacted-read"] = UseSkillRedactedReadAsync,
            ["memory-pulled-copies"] = UseMemoryPulledCopiesAsync,
            ["pushing-machine"] = UsePushingMachineAsync,
            ["session-delete"] = UseSessionDeleteAsync,
            ["memory-delete"] = UseMemoryDeleteAsync,
            ["config-snapshots"] = UseConfigSnapshotsAsync,
            ["memory-stand-in"] = UseMemoryStandInAsync,
            ["mcp-endpoint"] = UseMcpEndpointAsync,
            ["config-diff"] = UseConfigDiffAsync,
            ["mcp-browser-sign-in"] = UseMcpBrowserSignInAsync,
            ["client-consents"] = UseClientConsentsAsync,
            ["memory-file-ids"] = UseMemoryFileIdsAsync,
            ["configurations"] = UseConfigurationsAsync,
            ["delete-preview"] = UseDeletePreviewAsync,
            ["sync-state"] = UseSyncStateAsync,
            ["project-names"] = UseProjectNamesAsync,
            ["skill-versions"] = UseSkillVersionsAsync,
            ["agent-versions"] = UseAgentVersionsAsync,
            ["cluster-configurations"] = UseClusterConfigurationsAsync,
            ["memory-follows-link"] = UseMemoryFollowsLinkAsync,
            ["memory-move"] = UseMemoryMoveAsync,
            ["skill-ids"] = UseSkillIdsAsync,
            ["agent-ids"] = UseAgentIdsAsync,
            ["transcript-ids"] = UseTranscriptIdsAsync,
            ["snapshot-ids"] = UseSnapshotIdsAsync,
            ["version-provenance"] = UseVersionProvenanceAsync,
            ["rename-rewrites-name"] = UseRenameRewritesNameAsync,
            ["name-lookup"] = UseNameLookupAsync,
            ["create-templates"] = UseCreateTemplatesAsync,
            ["memory-base-relations"] = UseMemoryBaseRelationsAsync,
            ["project-lookup"] = UseProjectLookupAsync,
            ["meta-limits"] = UseMetaLimitsAsync,
            ["memory-template"] = UseMemoryTemplateAsync,
            ["cluster-coverage"] = UseClusterCoverageAsync,
            ["zstd-chunk-upload"] = UseZstdChunkUploadAsync,
            ["transcript-stored-bytes"] = UseTranscriptStoredBytesAsync,
            ["session-ended-signal"] = UseSessionEndedSignalAsync,
            ["session-ended-endpoint"] = UseSessionEndedEndpointAsync,
            ["version-events"] = UseVersionEventsAsync,
            ["mcp-machine"] = UseMcpMachineAsync,
            ["name-lookup-project-rule"] = UseNameLookupProjectRuleAsync,
            ["secret-patterns"] = UseSecretPatternsAsync,
            ["memory-written-at"] = UseMemoryWrittenAtAsync,
            ["administration"] = UseAdministrationAsync,
            ["account-closing"] = UseAccountClosingAsync,
            ["mid-line-chunks"] = UseMidLineChunksAsync,
            ["otlp-relay"] = UseOtlpRelayAsync,
            ["userinfo-administrator"] = UseUserInfoAdministratorAsync,
        };
    }

    private IReadOnlyList<string> Capabilities =>
        (_meta ?? throw new InvalidOperationException("The meta has not been read in this scenario."))["capabilities"]!
            .AsArray().Select(c => c!.GetValue<string>()).ToList();

    [Then("the meta's limits are")]
    public void ThenTheMetasLimitsAre(DataTable table)
    {
        var limits = (_meta ?? throw new InvalidOperationException("The meta has not been read in this scenario."))["limits"]!.AsObject();
        Assert.Equal(
            table.Rows.Select(r => (r["limit"], long.Parse(r["value"]))).ToList(),
            limits.Select(l => (l.Key, l.Value!.GetValue<long>())).ToList());
    }

    [When("a client asks the registry for its meta")]
    public async Task WhenAClientAsksForTheMeta()
    {
        using var http = _scenario.CreateAnonymousClient();
        var response = await http.GetAsync("/v1/meta");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        _meta = (await response.Content.ReadFromJsonAsync<JsonObject>())!;
    }

    [Given("the meta lists the capability {string}")]
    public async Task GivenTheMetaListsTheCapability(string capability)
    {
        await WhenAClientAsksForTheMeta();
        Assert.Contains(capability, Capabilities);
    }

    [Then("the meta lists API major {int}")]
    public void ThenTheMetaListsApiMajor(int major) =>
        Assert.Contains(major, _meta!["apiMajors"]!.AsArray().Select(m => m!.GetValue<int>()));

    [Then("the meta lists exactly these capabilities, in this order")]
    public void ThenTheMetaListsExactlyTheseCapabilities(DataTable table) =>
        Assert.Equal(table.Rows.Select(row => row["capability"]), Capabilities);

    [Then("every capability the meta lists has a check of its feature")]
    public void ThenEveryCapabilityHasACheck() =>
        Assert.Equal(Capabilities.Order(StringComparer.Ordinal), _checks.Keys.Order(StringComparer.Ordinal));

    [Then("{word} can use the feature behind {string}")]
    public Task ThenCanUseTheFeatureBehind(string login, string capability) =>
        _checks.TryGetValue(capability, out var check)
            ? check(_scenario.User(login))
            : throw new InvalidOperationException($"No check for the capability \"{capability}\": add one to CapabilitySteps.");

    // Every scenario's registry starts with SignIn__FirstAccountIsAdministrator=false (RegistryFactory), so alice is not one.
    private static async Task UseUserInfoAdministratorAsync(RegistryUser user) =>
        Assert.False((await user.GetJsonAsync("/connect/userinfo"))["is_administrator"]!.GetValue<bool>());

    private static async Task UseOtlpRelayAsync(RegistryUser user)
    {
        var response = await TelemetryRelaySteps.SendSpanAsync(user.Http);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
    }

    private static async Task UseSkillsAsync(RegistryUser user)
    {
        await AssertStatusAsync(user.PushSkillAsync("probe"), HttpStatusCode.Created);
        var listed = (await user.GetJsonAsync("/v1/skills"))["skills"]!.AsArray();
        Assert.Contains(listed, s => s!["name"]!.GetValue<string>() == "probe");
        var files = (await user.GetJsonAsync("/v1/skills/probe/files"))["files"]!.AsArray();
        Assert.Contains(files, f => f!["path"]!.GetValue<string>() == "SKILL.md");
    }

    private static async Task UseStaleSkillPushAsync(RegistryUser user)
    {
        await AssertStatusAsync(user.PushSkillAsync("probe", baseVersion: 0), HttpStatusCode.Created);
        await AssertStatusAsync(user.PushSkillAsync("probe", baseVersion: 1), HttpStatusCode.Created);
        var stale = await AssertStatusAsync(user.PushSkillAsync("probe", baseVersion: 1), HttpStatusCode.Conflict);
        Assert.Equal("https://protostar.dev/problems/stale-skill-version", stale["type"]!.GetValue<string>());
        Assert.Equal(2, stale["currentVersion"]!.GetValue<int>());
    }

    private static async Task UseProjectSkillsAsync(RegistryUser user)
    {
        var folder = RegistryUser.GitFolder("/home/alice/src/demo", RegistryUser.NewCommit());
        var pushed = await AssertStatusAsync(user.PushSkillAsync("probe", project: folder), HttpStatusCode.Created);
        var projectId = pushed["projectId"]!.GetValue<Guid>();

        Assert.Empty((await user.GetJsonAsync("/v1/skills"))["skills"]!.AsArray());
        var listed = (await user.GetJsonAsync($"/v1/skills?projectId={projectId}"))["skills"]!.AsArray();
        Assert.Equal(projectId, Assert.Single(listed)!["projectId"]!.GetValue<Guid>());
    }

    private static async Task UseSkillRenameAsync(RegistryUser user)
    {
        await AssertStatusAsync(user.PushSkillAsync("probe"), HttpStatusCode.Created);
        var renamed = await AssertStatusAsync(user.Http.PostAsJsonAsync("/v1/skills/probe/rename", new { newName = "renamed" }), HttpStatusCode.OK);
        Assert.Equal("renamed", renamed["name"]!.GetValue<string>());
        await AssertStatusAsync(user.Http.GetAsync("/v1/skills/renamed/files"), HttpStatusCode.OK);
    }

    private static async Task UseSkillDeleteAsync(RegistryUser user)
    {
        await AssertStatusAsync(user.PushSkillAsync("probe"), HttpStatusCode.Created);
        Assert.Equal(HttpStatusCode.NoContent, (await user.Http.DeleteAsync("/v1/skills/probe")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await user.Http.GetAsync("/v1/skills/probe/files")).StatusCode);
    }

    private static async Task UseSkillTombstonesAsync(RegistryUser user)
    {
        await AssertStatusAsync(user.PushSkillAsync("probe", baseVersion: 0), HttpStatusCode.Created);
        Assert.Equal(HttpStatusCode.NoContent, (await user.Http.DeleteAsync("/v1/skills/probe")).StatusCode);

        var removed = Assert.Single((await user.GetJsonAsync("/v1/skills"))["removed"]!.AsArray())!;
        Assert.Equal("probe", removed["name"]!.GetValue<string>());
        Assert.Equal(1, removed["lastVersion"]!.GetValue<int>());
        var refused = await AssertStatusAsync(user.PushSkillAsync("probe", baseVersion: 1), HttpStatusCode.Conflict);
        Assert.Equal("https://protostar.dev/problems/skill-deleted", refused["type"]!.GetValue<string>());
    }

    private static async Task UseSkillTombstoneHashesAsync(RegistryUser user)
    {
        var pushed = await AssertStatusAsync(user.PushSkillAsync("probe", baseVersion: 0), HttpStatusCode.Created);
        var hash = Assert.Single((await user.GetJsonAsync("/v1/skills"))["skills"]!.AsArray())!["contentHash"]!.GetValue<string>();
        Assert.Equal(HttpStatusCode.NoContent, (await user.Http.DeleteAsync("/v1/skills/probe")).StatusCode);

        var removed = Assert.Single((await user.GetJsonAsync("/v1/skills"))["removed"]!.AsArray())!;
        var version = Assert.Single(removed["versions"]!.AsArray())!;
        Assert.Equal(pushed["version"]!.GetValue<int>(), version["version"]!.GetValue<int>());
        Assert.Equal(hash, version["contentHash"]!.GetValue<string>());
    }

    private static async Task UseSessionsAsync(RegistryUser user)
    {
        var key = await user.BackUpSessionAsync("hello from the capability check");
        Assert.NotNull(await user.GetJsonAsync($"/v1/transcripts/{RegistryUser.Harness}/{key}"));
        var listed = (await user.GetJsonAsync("/v1/transcripts")).AsArray();
        Assert.Contains(listed, t => t!["key"]!.GetValue<string>() == key);
        var content = await user.Http.GetStringAsync($"/v1/transcripts/{RegistryUser.Harness}/{key}/content");
        Assert.Contains("hello from the capability check", content);
    }

    private static async Task UseTranscriptLookupAsync(RegistryUser user)
    {
        var key = await user.BackUpSessionAsync("hello");
        var unknown = Guid.NewGuid().ToString();
        var response = await user.Http.PostAsJsonAsync("/v1/transcripts/lookup", new
        {
            transcripts = new[] { new { harness = RegistryUser.Harness, key }, new { harness = RegistryUser.Harness, key = unknown } },
        });
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"Lookup answered {(int)response.StatusCode}: {body}");

        var answers = JsonNode.Parse(body)!.AsArray();
        Assert.Equal(2, answers.Count);
        Assert.True(answers[0]!["known"]!.GetValue<bool>());
        Assert.False(answers[1]!["known"]!.GetValue<bool>());
    }

    private static async Task UseTranscriptPrefixLookupAsync(RegistryUser user)
    {
        var key = await user.BackUpSessionAsync("hello");
        await user.BackUpSessionAsync("another");
        var found = (await user.GetJsonAsync($"/v1/transcripts?keyPrefix={key[..8].ToUpperInvariant()}&limit=11")).AsArray();
        Assert.Equal(key, Assert.Single(found)!["key"]!.GetValue<string>());
        await AssertStatusAsync(user.Http.GetAsync("/v1/transcripts?keyPrefix=abc"), HttpStatusCode.BadRequest);
    }

    private static async Task UseSessionSkillsAsync(RegistryUser user)
    {
        await AssertStatusAsync(user.PushSkillAsync("probe"), HttpStatusCode.Created);
        var usedAt = DateTimeOffset.UtcNow;
        var key = await user.BackUpSessionAsync(k => RegistryUser.Jsonl(RegistryUser.SkillCallLine(k, "probe", usedAt)));
        var used = Assert.Single((await user.GetJsonAsync($"/v1/transcripts/{RegistryUser.Harness}/{key}/skills"))["skills"]!.AsArray())!;
        Assert.Equal("probe", used["name"]!.GetValue<string>());
        Assert.Equal(1, used["version"]!.GetValue<int>());
        Assert.True(used["versionInferred"]!.GetValue<bool>());
    }

    private static async Task UsePushingMachineAsync(RegistryUser user)
    {
        await AssertStatusAsync(user.PushSkillAsync("probe"), HttpStatusCode.Created);
        await AssertStatusAsync(user.PushAgentAsync("probe"), HttpStatusCode.Created);
        var usedAt = DateTimeOffset.UtcNow;
        var key = await user.BackUpSessionAsync(k => RegistryUser.Jsonl(RegistryUser.SkillCallLine(k, "probe", usedAt), RegistryUser.AgentCallLine(k, "probe", usedAt)));
        var desktop = await user.RegisterAnotherMachineAsync();
        await AssertStatusAsync(user.PushSkillAsync("probe", machineId: desktop), HttpStatusCode.Created);
        await AssertStatusAsync(user.PushAgentAsync("probe", machineId: desktop), HttpStatusCode.Created);

        // Version 2 came from another machine within the grace, so the session used version 1 of each.
        var skill = Assert.Single((await user.GetJsonAsync($"/v1/transcripts/{RegistryUser.Harness}/{key}/skills"))["skills"]!.AsArray())!;
        Assert.Equal(1, skill["version"]!.GetValue<int>());
        var agent = Assert.Single((await user.GetJsonAsync($"/v1/transcripts/{RegistryUser.Harness}/{key}/agents"))["agents"]!.AsArray())!;
        Assert.Equal(1, agent["version"]!.GetValue<int>());
    }

    private static async Task UseSessionDeleteAsync(RegistryUser user)
    {
        var key = await user.BackUpSessionAsync("a session to delete");
        await AssertStatusAsync(user.Http.DeleteAsync($"/v1/transcripts/{RegistryUser.Harness}/{key}"), HttpStatusCode.NoContent);
        var problem = await AssertStatusAsync(
            user.Http.PutAsJsonAsync($"/v1/transcripts/{RegistryUser.Harness}/{key}", new { kind = "session", machineId = await user.EnsureMachineAsync(), sourcePath = "/s.jsonl" }),
            HttpStatusCode.Gone);
        Assert.Equal("https://protostar.dev/problems/deleted-transcript", problem["type"]!.GetValue<string>());
        var lookup = await user.Http.PostAsJsonAsync("/v1/transcripts/lookup", new { transcripts = new[] { new { harness = RegistryUser.Harness, key } } });
        lookup.EnsureSuccessStatusCode();
        Assert.True(Assert.Single((await lookup.Content.ReadFromJsonAsync<JsonArray>())!)!["deleted"]!.GetValue<bool>());
    }

    private static async Task UseConfigSnapshotsAsync(RegistryUser user)
    {
        await AssertStatusAsync(user.PushSnapshotAsync(MachineSnapshotSteps.Document("opus")), HttpStatusCode.Created);
        await AssertStatusAsync(user.PushSnapshotAsync(MachineSnapshotSteps.Document("opus")), HttpStatusCode.OK);
        var secret = await AssertStatusAsync(
            user.PushSnapshotAsync(MachineSnapshotSteps.Document("opus", new JsonObject { ["key"] = "settings/env/EDITOR", ["kind"] = "env", ["value"] = "vim" })),
            HttpStatusCode.BadRequest);
        Assert.Equal("https://protostar.dev/problems/configuration-secret", secret["type"]!.GetValue<string>());
        var machine = await user.EnsureMachineAsync();
        Assert.Equal(1, (await user.GetJsonAsync($"/v1/snapshots/{machine}/content?version=1&redacted=true"))["version"]!.GetValue<int>());
        Assert.Single((await user.GetJsonAsync("/v1/snapshots"))["snapshots"]!.AsArray());
        Assert.Equal(HttpStatusCode.NoContent, (await user.Http.DeleteAsync($"/v1/snapshots/{machine}")).StatusCode);
    }

    private static async Task UseRedactedReadAsync(RegistryUser user)
    {
        var key = await user.BackUpSessionAsync($"deploy it with my token {GitHubToken} please");
        var read = await user.Http.GetStringAsync($"/v1/transcripts/{RegistryUser.Harness}/{key}/content?redacted=true");
        Assert.Contains("[redacted:github-token]", read);
        Assert.DoesNotContain(GitHubToken, read);
    }

    private static async Task UseProjectsAsync(RegistryUser user)
    {
        var machineId = await user.EnsureMachineAsync();
        var home = RegistryUser.GitFolder("/home/alice/src/demo", RegistryUser.NewCommit());
        var projectId = await user.PushMemoryAsync(home, "MEMORY.md", "a project of its own");

        var resolved = await AssertStatusAsync(user.Http.PostAsJsonAsync("/v1/projects/resolve", new { machineId, facts = home }), HttpStatusCode.OK);
        Assert.Equal(projectId, resolved["projectId"]!.GetValue<Guid>());

        var other = RegistryUser.GitFolder("/home/alice/src/other", RegistryUser.NewCommit());
        var linked = await AssertStatusAsync(
            user.Http.PostAsJsonAsync("/v1/projects/link", new { machineId, facts = other, project = projectId.ToString() }), HttpStatusCode.OK);
        Assert.Equal(projectId, linked["project"]!["projectId"]!.GetValue<Guid>());
        await AssertStatusAsync(user.Http.PostAsJsonAsync("/v1/projects/unlink", new { machineId, facts = other }), HttpStatusCode.OK);
    }

    private static async Task UseMemoryAsync(RegistryUser user)
    {
        var projectId = await user.PushMemoryAsync(RegistryUser.GitFolder("/home/alice/src/demo", RegistryUser.NewCommit()), "MEMORY.md", "remember this");
        var projects = (await user.GetJsonAsync("/v1/memory")).AsArray();
        Assert.Equal(projectId, Assert.Single(projects)!["projectId"]!.GetValue<Guid>());
        var files = (await user.GetJsonAsync($"/v1/memory/{projectId}"))["files"]!.AsArray();
        Assert.Equal("MEMORY.md", Assert.Single(files)!["path"]!.GetValue<string>());
    }

    private static async Task UseMemoryContentAsync(RegistryUser user)
    {
        var projectId = await user.PushMemoryAsync(RegistryUser.GitFolder("/home/alice/src/demo", RegistryUser.NewCommit()), "MEMORY.md", "remember this");
        var file = Assert.Single((await user.GetJsonAsync($"/v1/memory/{projectId}/content"))["files"]!.AsArray())!;
        Assert.Equal("remember this", Encoding.UTF8.GetString(Convert.FromBase64String(file["content"]!.GetValue<string>())));
    }

    private static async Task UseMemoryBaseVersionsAsync(RegistryUser user)
    {
        var folder = RegistryUser.GitFolder("/home/alice/src/demo", RegistryUser.NewCommit());
        var projectId = await user.PushMemoryAsync(folder, "MEMORY.md", "first");
        var machineId = await user.EnsureMachineAsync();
        await AssertStatusAsync(user.Http.PostAsJsonAsync("/v1/memory", new
        {
            machineId,
            project = folder,
            files = new[] { new { path = "MEMORY.md", content = Encoding.UTF8.GetBytes("second"), baseVersion = 1 } },
        }), HttpStatusCode.OK);

        var file = Assert.Single((await user.GetJsonAsync($"/v1/memory/{projectId}/content"))["files"]!.AsArray())!;
        var second = file["history"]!.AsArray().Single(h => h!["version"]!.GetValue<int>() == 2)!;
        Assert.Equal(1, second["base"]!.GetValue<int>());
        Assert.NotNull(file["deletedOn"]);
    }

    private static async Task UseSearchAsync(RegistryUser user)
    {
        var key = await user.BackUpSessionAsync("the zebra crossing is closed");
        var hits = (await user.GetJsonAsync("/v1/search?q=zebra")).AsArray();
        Assert.Equal(key, Assert.Single(hits)!["key"]!.GetValue<string>());
    }

    private static async Task UseMemoryRedactedReadAsync(RegistryUser user)
    {
        var projectId = await user.PushMemoryAsync(
            RegistryUser.GitFolder("/home/alice/src/demo", RegistryUser.NewCommit()), "MEMORY.md", $"the token is {GitHubToken}");
        var file = Assert.Single((await user.GetJsonAsync($"/v1/memory/{projectId}/content?redacted=true"))["files"]!.AsArray())!;
        var read = Encoding.UTF8.GetString(Convert.FromBase64String(file["content"]!.GetValue<string>()));
        Assert.Equal("the token is [redacted:github-token]", read);
    }

    private static async Task UseMemoryWriteAsync(RegistryUser user)
    {
        var projectId = await user.PushMemoryAsync(RegistryUser.GitFolder("/home/alice/src/demo", RegistryUser.NewCommit()), "MEMORY.md", "v1");
        await AssertStatusAsync(user.WriteMemoryAsync(projectId, "notes.md", "new", baseVersion: null), HttpStatusCode.OK);
        var exists = await AssertStatusAsync(user.WriteMemoryAsync(projectId, "notes.md", "again", baseVersion: null), HttpStatusCode.Conflict);
        Assert.Equal("https://protostar.dev/problems/memory-file-exists", exists["type"]!.GetValue<string>());
        await AssertStatusAsync(user.WriteMemoryAsync(projectId, "MEMORY.md", "v2", baseVersion: 1), HttpStatusCode.OK);
        var stale = await AssertStatusAsync(user.WriteMemoryAsync(projectId, "MEMORY.md", "v3", baseVersion: 1), HttpStatusCode.Conflict);
        Assert.Equal("https://protostar.dev/problems/stale-memory-version", stale["type"]!.GetValue<string>());
        Assert.Equal(2, stale["currentVersion"]!.GetValue<int>());
    }

    private static async Task UseAgentsAsync(RegistryUser user)
    {
        await AssertStatusAsync(user.PushAgentAsync("probe", baseVersion: 0), HttpStatusCode.Created);
        await AssertStatusAsync(user.PushAgentAsync("probe", baseVersion: 1), HttpStatusCode.Created);
        var stale = await AssertStatusAsync(user.PushAgentAsync("probe", baseVersion: 1), HttpStatusCode.Conflict);
        Assert.Equal("https://protostar.dev/problems/stale-agent-version", stale["type"]!.GetValue<string>());

        var folder = RegistryUser.GitFolder("/home/alice/src/demo", RegistryUser.NewCommit());
        var inProject = await AssertStatusAsync(user.PushAgentAsync("probe", project: folder), HttpStatusCode.Created);
        var listed = (await user.GetJsonAsync($"/v1/agents?projectId={inProject["projectId"]!.GetValue<Guid>()}"))["agents"]!.AsArray();
        Assert.Equal("probe", Assert.Single(listed)!["name"]!.GetValue<string>());

        await AssertStatusAsync(user.Http.PostAsJsonAsync("/v1/agents/probe/rename", new { newName = "renamed" }), HttpStatusCode.OK);
        Assert.Equal(HttpStatusCode.NoContent, (await user.Http.DeleteAsync("/v1/agents/renamed")).StatusCode);
        var removed = (await user.GetJsonAsync("/v1/agents"))["removed"]!.AsArray().Select(r => r!["name"]!.GetValue<string>());
        Assert.Equal(["probe", "renamed"], removed);
        var refused = await AssertStatusAsync(user.PushAgentAsync("renamed", baseVersion: 2), HttpStatusCode.Conflict);
        Assert.Equal("https://protostar.dev/problems/agent-deleted", refused["type"]!.GetValue<string>());
    }

    private static async Task UseAgentTombstoneHashesAsync(RegistryUser user)
    {
        var pushed = await AssertStatusAsync(user.PushAgentAsync("probe", baseVersion: 0), HttpStatusCode.Created);
        var hash = Assert.Single((await user.GetJsonAsync("/v1/agents"))["agents"]!.AsArray())!["contentHash"]!.GetValue<string>();
        Assert.Equal(HttpStatusCode.NoContent, (await user.Http.DeleteAsync("/v1/agents/probe")).StatusCode);

        var removed = Assert.Single((await user.GetJsonAsync("/v1/agents"))["removed"]!.AsArray())!;
        var version = Assert.Single(removed["versions"]!.AsArray())!;
        Assert.Equal(pushed["version"]!.GetValue<int>(), version["version"]!.GetValue<int>());
        Assert.Equal(hash, version["contentHash"]!.GetValue<string>());
    }

    private static async Task UseAgentContentAsync(RegistryUser user)
    {
        await AssertStatusAsync(user.PushAgentAsync("probe", markdown: $"---\nname: probe\ndescription: Probes.\n---\nUse {GitHubToken}.\n"), HttpStatusCode.Created);
        var stored = await user.GetJsonAsync("/v1/agents/probe/content");
        Assert.Contains(GitHubToken, Encoding.UTF8.GetString(Convert.FromBase64String(stored["content"]!.GetValue<string>())));
        var redacted = await user.GetJsonAsync("/v1/agents/probe/content?redacted=true&version=1");
        var text = Encoding.UTF8.GetString(Convert.FromBase64String(redacted["content"]!.GetValue<string>()));
        Assert.Contains("[redacted:github-token]", text);
        Assert.DoesNotContain(GitHubToken, text);
    }

    private static async Task UseSessionAgentsAsync(RegistryUser user)
    {
        await AssertStatusAsync(user.PushAgentAsync("probe"), HttpStatusCode.Created);
        var usedAt = DateTimeOffset.UtcNow;
        var key = await user.BackUpSessionAsync(k => RegistryUser.Jsonl(
            RegistryUser.AgentCallLine(k, "probe", usedAt), RegistryUser.AgentCallLine(k, "Explore", usedAt)));
        var used = Assert.Single((await user.GetJsonAsync($"/v1/transcripts/{RegistryUser.Harness}/{key}/agents"))["agents"]!.AsArray())!;
        Assert.Equal("probe", used["name"]!.GetValue<string>());
        Assert.Equal(1, used["version"]!.GetValue<int>());
        Assert.True(used["versionInferred"]!.GetValue<bool>());
    }

    private static async Task UseAgentSearchAsync(RegistryUser user)
    {
        await AssertStatusAsync(user.PushAgentAsync("probe", markdown: "---\nname: probe\ndescription: Probes.\n---\nReview the flamingo migrations.\n"), HttpStatusCode.Created);
        var hit = Assert.Single((await user.GetJsonAsync("/v1/search?q=flamingo&kind=agent")).AsArray())!;
        Assert.Equal("agent", hit["kind"]!.GetValue<string>());
        Assert.Equal("probe", hit["name"]!.GetValue<string>());
    }

    private static async Task UseClustersAsync(RegistryUser user)
    {
        await AssertStatusAsync(user.PushSkillAsync("probe"), HttpStatusCode.Created);
        await AssertStatusAsync(user.Http.PostAsJsonAsync("/v1/clusters", new { name = "probe" }), HttpStatusCode.Created);
        await AssertStatusAsync(user.Http.PostAsJsonAsync("/v1/clusters/probe/members", new { items = new[] { new { name = "probe" } } }), HttpStatusCode.OK);
        await AssertStatusAsync(user.Http.PostAsJsonAsync("/v1/clusters/probe/rename", new { newName = "renamed" }), HttpStatusCode.OK);
        Assert.Equal("probe", Assert.Single((await user.GetJsonAsync("/v1/clusters/renamed"))["skills"]!.AsArray())!["name"]!.GetValue<string>());
        await AssertStatusAsync(user.Http.PostAsJsonAsync("/v1/clusters/renamed/members/remove", new { items = new[] { new { name = "probe" } } }), HttpStatusCode.OK);
        Assert.Equal(HttpStatusCode.NoContent, (await user.Http.DeleteAsync("/v1/clusters/renamed")).StatusCode);
        Assert.Empty((await user.GetJsonAsync("/v1/clusters")).AsArray());
    }

    private static async Task UseSkillRedactedReadAsync(RegistryUser user)
    {
        var manifest = $"---\nname: probe\ndescription: Probes.\n---\nUse {GitHubToken}.\n";
        byte[] image = [0x89, 0x50, 0x4E, 0x47, 0xFF, 0xFE, 0x00, 0xC3];
        await AssertStatusAsync(user.PushSkillFilesAsync(new Dictionary<string, byte[]> { ["SKILL.md"] = Encoding.UTF8.GetBytes(manifest), ["logo.png"] = image }), HttpStatusCode.Created);

        var stored = (await user.GetJsonAsync("/v1/skills/probe/files"))["files"]!.AsArray();
        Assert.Contains(GitHubToken, Encoding.UTF8.GetString(Convert.FromBase64String(stored.Single(f => f!["path"]!.GetValue<string>() == "SKILL.md")!["content"]!.GetValue<string>())));

        var redacted = await user.GetJsonAsync("/v1/skills/probe/files?redacted=true&version=1");
        Assert.True(redacted["redacted"]!.GetValue<bool>());
        var files = redacted["files"]!.AsArray();
        var skill = files.Single(f => f!["path"]!.GetValue<string>() == "SKILL.md")!;
        var bytes = Convert.FromBase64String(skill["content"]!.GetValue<string>());
        var text = Encoding.UTF8.GetString(bytes);
        Assert.Contains("[redacted:github-token]", text);
        Assert.DoesNotContain(GitHubToken, text);
        Assert.Equal(bytes.LongLength, skill["size"]!.GetValue<long>());
        Assert.Equal(Convert.ToHexString(SHA256.HashData(bytes)), skill["sha256"]!.GetValue<string>());
        var logo = files.Single(f => f!["path"]!.GetValue<string>() == "logo.png")!;
        Assert.True(logo["binary"]!.GetValue<bool>());
        Assert.Empty(Convert.FromBase64String(logo["content"]!.GetValue<string>()));
    }

    private static async Task UseMemoryPulledCopiesAsync(RegistryUser user)
    {
        var projectId = await user.PushMemoryAsync(RegistryUser.GitFolder("/home/alice/src/demo", RegistryUser.NewCommit()), "MEMORY.md", "remember this");
        var desktop = Guid.NewGuid();
        await AssertStatusAsync(user.Http.PutAsJsonAsync($"/v1/machines/{desktop}", new { name = "alice-desktop", operatingSystem = "linux" }), HttpStatusCode.Created);
        var recorded = await AssertStatusAsync(user.Http.PostAsJsonAsync($"/v1/memory/{projectId}/pulled", new
        {
            machineId = desktop,
            project = RegistryUser.GitFolder("/home/alice/work/demo", RegistryUser.NewCommit()),
            files = new[] { new { path = "MEMORY.md", version = 1 } },
        }), HttpStatusCode.OK);
        Assert.Equal("recorded", Assert.Single(recorded["files"]!.AsArray())!["change"]!.GetValue<string>());
        var copies = Assert.Single((await user.GetJsonAsync($"/v1/memory/{projectId}"))["files"]!.AsArray())!["copies"]!.AsArray();
        Assert.Contains(copies, c => c!["machineId"]!.GetValue<Guid>() == desktop && c["folder"]!.GetValue<string>() == "/home/alice/work/demo");
    }

    private static async Task UseMemoryDeleteAsync(RegistryUser user)
    {
        var folder = RegistryUser.GitFolder("/home/alice/src/demo", RegistryUser.NewCommit());
        var projectId = await user.PushMemoryAsync(folder, "notes.md", "kept");
        await user.PushMemoryAsync(folder, "secret.md", "erased");
        var deleted = await AssertStatusAsync(user.Http.DeleteAsync($"/v1/memory/{projectId}/files?path=notes.md"), HttpStatusCode.OK);
        Assert.Equal("deleted", deleted["change"]!.GetValue<string>());
        var erased = await AssertStatusAsync(user.Http.DeleteAsync($"/v1/memory/{projectId}/files?path=secret.md&allVersions=true"), HttpStatusCode.OK);
        Assert.Equal(("erased", 1), (erased["change"]!.GetValue<string>(), erased["versions"]!.GetValue<int>()));
        var files = (await user.GetJsonAsync($"/v1/memory/{projectId}"))["files"]!.AsArray();
        Assert.NotNull(files.Single(f => f!["path"]!.GetValue<string>() == "notes.md")!["deletedAt"]);
        Assert.True(files.Single(f => f!["path"]!.GetValue<string>() == "secret.md")!["erased"]!.GetValue<bool>());
    }

    private static async Task UseConfigDiffAsync(RegistryUser user)
    {
        await AssertStatusAsync(user.PushSnapshotAsync(MachineSnapshotSteps.Document("opus")), HttpStatusCode.Created);
        var machine = await user.EnsureMachineAsync();
        var diff = await AssertStatusAsync(
            ConfigurationDiffSteps.DiffAsync(user, ConfigurationDiffSteps.Stored(machine), ConfigurationDiffSteps.Sent(machine, MachineSnapshotSteps.Document("sonnet"))),
            HttpStatusCode.OK);
        Assert.Equal("changed", Assert.Single(diff["entries"]!.AsArray())!["change"]!.GetValue<string>());
    }

    private static async Task UseMemoryFileIdsAsync(RegistryUser user)
    {
        var projectId = await user.PushMemoryAsync(RegistryUser.GitFolder("/home/alice/src/demo", RegistryUser.NewCommit()), "notes.md", "by id");
        var id = Assert.Single((await user.GetJsonAsync($"/v1/memory/{projectId}"))["files"]!.AsArray())!["id"]!.GetValue<Guid>();
        var file = await user.GetJsonAsync($"/v1/memories/{id}?content=true");
        Assert.Equal((id, "notes.md"), (file["id"]!.GetValue<Guid>(), file["path"]!.GetValue<string>()));
        Assert.Equal("by id", Encoding.UTF8.GetString(Convert.FromBase64String(file["content"]!["content"]!.GetValue<string>())));
    }

    private static async Task UseConfigurationsAsync(RegistryUser user)
    {
        await AssertStatusAsync(user.PushSnapshotAsync(MachineSnapshotSteps.Document("opus")), HttpStatusCode.Created);
        var created = await AssertStatusAsync(
            user.Http.PostAsJsonAsync("/v1/configurations", new { name = "global", baseVersion = 0, fromMachine = new { machineId = await user.EnsureMachineAsync() } }),
            HttpStatusCode.Created);
        Assert.Equal(1, created["version"]!.GetValue<int>());
        var stale = await user.Http.PostAsJsonAsync("/v1/configurations", new { name = "global", baseVersion = 0, document = MachineSnapshotSteps.Document("sonnet") });
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        var listed = await user.GetJsonAsync("/v1/configurations");
        Assert.Equal("global", Assert.Single(listed["configurations"]!.AsArray())!["name"]!.GetValue<string>());
    }

    private static async Task UseSkillVersionsAsync(RegistryUser user)
    {
        await AssertStatusAsync(user.PushSkillAsync("probe", baseVersion: 0), HttpStatusCode.Created);
        await AssertStatusAsync(user.PushSkillAsync("probe", baseVersion: 1), HttpStatusCode.Created);
        var history = await user.GetJsonAsync("/v1/skills/probe/versions");
        var versions = history["versions"]!.AsArray().Select(v => (v!["change"]!.GetValue<string>(), v["version"]!.GetValue<int>())).ToList();
        Assert.Equal([("edited", 2), ("created", 1)], versions);
        await AssertStatusAsync(user.Http.GetAsync("/v1/skills/probe/files?version=1"), HttpStatusCode.OK);
    }

    private static async Task UseAgentVersionsAsync(RegistryUser user)
    {
        await AssertStatusAsync(user.PushAgentAsync("probe", baseVersion: 0), HttpStatusCode.Created);
        await AssertStatusAsync(user.PushAgentAsync("probe", baseVersion: 1), HttpStatusCode.Created);
        var history = await user.GetJsonAsync("/v1/agents/probe/versions");
        var versions = history["versions"]!.AsArray().Select(v => (v!["change"]!.GetValue<string>(), v["version"]!.GetValue<int>())).ToList();
        Assert.Equal([("edited", 2), ("created", 1)], versions);
        await AssertStatusAsync(user.Http.GetAsync("/v1/agents/probe/content?version=1"), HttpStatusCode.OK);
    }

    private static async Task UseClusterConfigurationsAsync(RegistryUser user)
    {
        await AssertStatusAsync(user.Http.PostAsJsonAsync("/v1/configurations", new { name = "global", baseVersion = 0, document = MachineSnapshotSteps.Document("opus") }), HttpStatusCode.Created);
        await AssertStatusAsync(user.Http.PostAsJsonAsync("/v1/configurations", new { name = "work", baseVersion = 0, document = MachineSnapshotSteps.Document("sonnet") }), HttpStatusCode.Created);
        await AssertStatusAsync(user.Http.PostAsJsonAsync("/v1/clusters", new { name = "probe" }), HttpStatusCode.Created);
        var added = await AssertStatusAsync(
            user.Http.PostAsJsonAsync("/v1/clusters/probe/members", new { items = new[] { new { kind = "configuration", name = "global" } } }), HttpStatusCode.OK);
        Assert.Equal("global", Assert.Single(added["cluster"]!["configurations"]!.AsArray())!["name"]!.GetValue<string>());
        var second = await user.Http.PostAsJsonAsync("/v1/clusters/probe/members", new { items = new[] { new { kind = "configuration", name = "work" } } });
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        var problem = (await second.Content.ReadFromJsonAsync<JsonObject>())!;
        Assert.Equal("https://protostar.dev/problems/cluster-configuration-taken", problem["type"]!.GetValue<string>());
        Assert.Equal("global", problem["configuration"]!["name"]!.GetValue<string>());
    }

    private static async Task UseMemoryFollowsLinkAsync(RegistryUser user)
    {
        var target = await user.PushMemoryAsync(RegistryUser.GitFolder("/home/alice/src/demo", RegistryUser.NewCommit()), "MEMORY.md", "repo index");
        var folder = RegistryUser.PlainFolder("/home/alice/notes");
        await user.PushMemoryAsync(folder, "MEMORY.md", "notes index");
        var id = (await user.GetJsonAsync($"/v1/memory/{target}"))["files"]![0]!["id"]!.GetValue<Guid>();

        var linked = await AssertStatusAsync(
            user.Http.PostAsJsonAsync("/v1/projects/link", new { machineId = await user.EnsureMachineAsync(), facts = folder, project = target.ToString() }),
            HttpStatusCode.OK);
        Assert.Empty(linked["movedMemory"]!.AsArray());
        var merged = Assert.Single(linked["mergedMemory"]!.AsArray())!;
        Assert.Equal((id, "MEMORY.md"), (merged["id"]!.GetValue<Guid>(), merged["path"]!.GetValue<string>()));
        Assert.Equal(2, (await user.GetJsonAsync($"/v1/memories/{id}"))["versions"]!.AsArray().Count);
    }

    private static async Task UseMemoryMoveAsync(RegistryUser user)
    {
        var from = await user.PushMemoryAsync(RegistryUser.PlainFolder("/home/alice/void-projects"), "notes.md", "about demo");
        var to = await user.PushMemoryAsync(RegistryUser.GitFolder("/home/alice/src/demo", RegistryUser.NewCommit()), "MEMORY.md", "index");
        var id = Assert.Single((await user.GetJsonAsync($"/v1/memories?projectId={from}"))["files"]!.AsArray())!["id"]!.GetValue<Guid>();

        var moved = await AssertStatusAsync(user.Http.PostAsJsonAsync($"/v1/memories/{id}/move", new { project = to.ToString() }), HttpStatusCode.OK);
        Assert.Equal((id, to, false), (moved["id"]!.GetValue<Guid>(), moved["projectId"]!.GetValue<Guid>(), moved["merged"]!.GetValue<bool>()));
        Assert.Empty((await user.GetJsonAsync($"/v1/memories?projectId={from}"))["files"]!.AsArray());
    }

    private static async Task UseSkillIdsAsync(RegistryUser user)
    {
        await AssertStatusAsync(user.PushSkillAsync("by-id"), HttpStatusCode.Created);
        var id = Assert.Single((await user.GetJsonAsync("/v1/skills"))["skills"]!.AsArray())!["id"]!.GetValue<Guid>();
        var skill = await user.GetJsonAsync($"/v1/skills/{id}?content=true");
        Assert.Equal((id, "by-id"), (skill["id"]!.GetValue<Guid>(), skill["name"]!.GetValue<string>()));
        Assert.Equal(id, skill["content"]!["id"]!.GetValue<Guid>());
    }

    private static async Task UseAgentIdsAsync(RegistryUser user)
    {
        await AssertStatusAsync(user.PushAgentAsync("by-id"), HttpStatusCode.Created);
        var id = Assert.Single((await user.GetJsonAsync("/v1/agents"))["agents"]!.AsArray())!["id"]!.GetValue<Guid>();
        var agent = await user.GetJsonAsync($"/v1/agents/{id}?content=true");
        Assert.Equal((id, "by-id"), (agent["id"]!.GetValue<Guid>(), agent["name"]!.GetValue<string>()));
        Assert.Equal(id, agent["content"]!["id"]!.GetValue<Guid>());
    }

    private static async Task UseTranscriptIdsAsync(RegistryUser user)
    {
        var key = await user.BackUpSessionAsync("hello by id");
        var id = (await user.GetJsonAsync("/v1/transcripts")).AsArray().Single(t => t!["key"]!.GetValue<string>() == key)!["id"]!.GetValue<Guid>();
        Assert.Equal((id, key), ((await user.GetJsonAsync($"/v1/transcripts/{id}"))["transcript"]!["id"]!.GetValue<Guid>(), key));
        Assert.Contains("hello by id", await user.Http.GetStringAsync($"/v1/transcripts/{id}/content"));
    }

    private static async Task UseSnapshotIdsAsync(RegistryUser user)
    {
        var pushed = await AssertStatusAsync(user.PushSnapshotAsync(MachineSnapshotSteps.Document("opus")), HttpStatusCode.Created);
        var id = pushed["id"]!.GetValue<Guid>();
        Assert.Equal(id, Assert.Single((await user.GetJsonAsync("/v1/snapshots"))["snapshots"]!.AsArray())!["id"]!.GetValue<Guid>());
        Assert.Equal(id, (await user.GetJsonAsync($"/v1/snapshots/{id}?content=true"))["content"]!["id"]!.GetValue<Guid>());
        Assert.Equal(HttpStatusCode.NoContent, (await user.Http.DeleteAsync($"/v1/snapshots/{id}")).StatusCode);
    }

    private static async Task UseRenameRewritesNameAsync(RegistryUser user)
    {
        await AssertStatusAsync(user.PushSkillAsync("probe"), HttpStatusCode.Created);
        var answer = await AssertStatusAsync(user.Http.PostAsJsonAsync("/v1/skills/probe/rename", new { newName = "probed", rewriteName = true }), HttpStatusCode.OK);
        Assert.Equal((2, true), (answer["version"]!.GetValue<int>(), answer["nameRewritten"]!.GetValue<bool>()));
    }

    private static async Task UseNameLookupAsync(RegistryUser user)
    {
        await AssertStatusAsync(user.PushSkillAsync("probe"), HttpStatusCode.Created);
        var found = await AssertStatusAsync(user.Http.GetAsync("/v1/skills/lookup?name=probe"), HttpStatusCode.OK);
        Assert.Equal("probe", found["name"]!.GetValue<string>());
    }

    private static async Task UseCreateTemplatesAsync(RegistryUser user)
    {
        var template = await AssertStatusAsync(user.Http.GetAsync("/v1/agents/template?name=probe"), HttpStatusCode.OK);
        Assert.Equal("---\nname: probe\ndescription: \n---\n\n", template["content"]!.GetValue<string>());
    }

    private static async Task UseMemoryBaseRelationsAsync(RegistryUser user)
    {
        var projectId = await user.PushMemoryAsync(RegistryUser.GitFolder("/home/alice/src/demo", RegistryUser.NewCommit()), "MEMORY.md", "v1");
        await AssertStatusAsync(user.WriteMemoryAsync(projectId, "MEMORY.md", "v2", baseVersion: 1), HttpStatusCode.OK);
        var answer = await AssertStatusAsync(user.Http.PostAsJsonAsync("/v1/memories/relations", new
        {
            projectId, files = new object[] { new { path = "MEMORY.md", baseVersion = 1 }, new { path = "none.md", baseVersion = 1 } },
        }), HttpStatusCode.OK);
        Assert.Equal(("buildsOn", 2, "notInRegistry"), (
            answer["files"]![0]!["relation"]!.GetValue<string>(), answer["files"]![0]!["currentVersion"]!.GetValue<int>(),
            answer["files"]![1]!["relation"]!.GetValue<string>()));
    }

    private static async Task UseProjectLookupAsync(RegistryUser user)
    {
        var projectId = await user.PushMemoryAsync(RegistryUser.GitFolder("/home/alice/src/demo", RegistryUser.NewCommit()), "MEMORY.md", "v1");
        var found = await AssertStatusAsync(user.Http.PostAsJsonAsync("/v1/projects/lookup", new { project = "DEM" }), HttpStatusCode.OK);
        Assert.Equal(projectId, found["id"]!.GetValue<Guid>());
        var unknown = await AssertStatusAsync(user.Http.PostAsJsonAsync("/v1/projects/lookup", new { project = "nothing" }), HttpStatusCode.NotFound);
        Assert.Equal(projectId, Assert.Single(unknown["candidates"]!.AsArray())!["id"]!.GetValue<Guid>());
    }

    private static async Task UseMetaLimitsAsync(RegistryUser user)
    {
        var limits = (await user.GetJsonAsync("/v1/meta"))["limits"]!;
        Assert.Equal((262144, 100, 4), (
            limits["memoryFileBytes"]!.GetValue<int>(), limits["memoryFilesPerRequest"]!.GetValue<int>(), limits["transcriptKeyPrefixMinLength"]!.GetValue<int>()));
        // The upload limits a client sizes its requests by (registry#254): every one served, at the bound this registry enforces.
        Assert.Equal((36001109L, 16777216L, 22020096L, 15029589L), (
            limits["memoryRequestBytes"]!.GetValue<long>(), limits["transcriptChunkBytes"]!.GetValue<long>(),
            limits["skillRequestBytes"]!.GetValue<long>(), limits["configurationRequestBytes"]!.GetValue<long>()));
    }

    private static async Task UseMemoryTemplateAsync(RegistryUser user)
    {
        var template = await AssertStatusAsync(user.Http.GetAsync("/v1/memories/template?path=notes/deploy.md"), HttpStatusCode.OK);
        Assert.Equal(("notes/deploy.md", ""), (template["path"]!.GetValue<string>(), template["text"]!.GetValue<string>()));
        await AssertStatusAsync(user.Http.GetAsync("/v1/memories/template?path=../out.md"), HttpStatusCode.BadRequest);
    }

    private static async Task UseClusterCoverageAsync(RegistryUser user)
    {
        await AssertStatusAsync(user.PushSkillAsync("probe"), HttpStatusCode.Created);
        await AssertStatusAsync(user.Http.PostAsJsonAsync("/v1/clusters", new { name = "probe" }), HttpStatusCode.Created);
        await AssertStatusAsync(user.Http.PostAsJsonAsync("/v1/clusters/probe/members", new { items = new[] { new { name = "probe", kind = "skill" } } }), HttpStatusCode.OK);
        var skill = Assert.Single((await user.GetJsonAsync("/v1/clusters/probe/coverage"))["skills"]!.AsArray())!;
        Assert.Equal(("probe", "member"), (skill["name"]!.GetValue<string>(), skill["via"]!.GetValue<string>()));
    }

    private static async Task UseZstdChunkUploadAsync(RegistryUser user)
    {
        var key = Guid.NewGuid().ToString();
        var content = Encoding.UTF8.GetBytes(user.PromptLine(key, "sent as zstd").ToJsonString() + "\n");
        await user.BackUpTranscriptAsync(key, content, encoding: "zstd");
        var read = await user.Http.GetByteArrayAsync($"/v1/transcripts/{RegistryUser.Harness}/{key}/content");
        Assert.Equal(content, read);
    }

    private static async Task UseTranscriptStoredBytesAsync(RegistryUser user)
    {
        var key = await user.BackUpSessionAsync("how much does this take");
        var transcript = (await user.GetJsonAsync($"/v1/transcripts/{RegistryUser.Harness}/{key}"))["transcript"]!;
        Assert.InRange(transcript["storedBytes"]!.GetValue<long>(), 1, long.MaxValue);
    }

    private static async Task UseSessionEndedSignalAsync(RegistryUser user)
    {
        var key = await user.BackUpSessionAsync("the first turn");
        var length = (await user.GetJsonAsync($"/v1/transcripts/{RegistryUser.Harness}/{key}"))["transcript"]!["length"]!.GetValue<long>();
        var last = Encoding.UTF8.GetBytes(user.PromptLine(key, "the last turn").ToJsonString() + "\n");
        await AssertStatusAsync(user.AppendAsync(key, last, 1, length, sessionEnded: "maybe"), HttpStatusCode.BadRequest);
        await AssertStatusAsync(user.AppendAsync(key, last, 1, length, sessionEnded: "true"), HttpStatusCode.OK);
    }

    private static async Task UseSessionEndedEndpointAsync(RegistryUser user)
    {
        var key = await user.BackUpSessionAsync("the only turn");
        await AssertStatusAsync(user.Http.PostAsync($"/v1/transcripts/{RegistryUser.Harness}/{key}/ended", null), HttpStatusCode.NoContent);
        await AssertStatusAsync(user.Http.PostAsync($"/v1/transcripts/{RegistryUser.Harness}/{key}/ended", null), HttpStatusCode.NoContent);
        await AssertStatusAsync(user.Http.PostAsync($"/v1/transcripts/{RegistryUser.Harness}/{Guid.NewGuid()}/ended", null), HttpStatusCode.NotFound);
    }

    private static async Task UseNameLookupProjectRuleAsync(RegistryUser user)
    {
        await AssertStatusAsync(user.PushSkillAsync("probe", project: RegistryUser.PlainFolder("/home/alice/src/probed")), HttpStatusCode.Created);
        var found = await AssertStatusAsync(user.Http.GetAsync("/v1/skills/lookup?name=probe&project=PROBED"), HttpStatusCode.OK);
        Assert.Equal("probed", found["projectName"]!.GetValue<string>());
        var refused = await AssertStatusAsync(user.Http.GetAsync("/v1/skills/lookup?name=probe&project=elsewhere"), HttpStatusCode.NotFound);
        Assert.Equal("https://protostar.dev/problems/unknown-project", refused["type"]!.GetValue<string>());
        Assert.Equal("probed", Assert.Single(refused["candidates"]!.AsArray())!["name"]!.GetValue<string>());
    }

    private static async Task UseVersionEventsAsync(RegistryUser user)
    {
        await AssertStatusAsync(user.PushSkillAsync("probe"), HttpStatusCode.Created);
        await AssertStatusAsync(user.Http.PostAsJsonAsync("/v1/skills/probe/rename", new { newName = "probed" }), HttpStatusCode.OK);
        var version = Assert.Single((await user.GetJsonAsync("/v1/skills/probed/versions"))["versions"]!.AsArray())!;
        var renamed = Assert.Single(version["events"]!.AsArray())!;
        Assert.Equal(("created", "renamed", "probe", "probed"), (
            version["change"]!.GetValue<string>(), renamed["change"]!.GetValue<string>(),
            renamed["from"]!.GetValue<string>(), renamed["to"]!.GetValue<string>()));
    }

    private static async Task UseVersionProvenanceAsync(RegistryUser user)
    {
        user.Http.DefaultRequestHeaders.TryAddWithoutValidation("Protostar-Provenance", "os=windows; os-version=11%2026100; cli=0.31.0");
        await AssertStatusAsync(user.PushSkillAsync("probe", machineId: await user.EnsureMachineAsync()), HttpStatusCode.Created);
        user.Http.DefaultRequestHeaders.Remove("Protostar-Provenance");
        var provenance = (await user.GetJsonAsync("/v1/skills/probe/versions"))["versions"]![0]!["provenance"]!;
        Assert.Equal(("windows", "11 26100", "0.31.0", $"{user.Login}-laptop"), (
            provenance["operatingSystem"]!.GetValue<string>(), provenance["operatingSystemVersion"]!.GetValue<string>(),
            provenance["cliVersion"]!.GetValue<string>(), provenance["machineName"]!.GetValue<string>()));
    }

    private static async Task UseMemoryStandInAsync(RegistryUser user)
    {
        var machineId = await user.EnsureMachineAsync();
        var harnessFolder = new { harness = "claude-code", name = "-home-alice-gone" };
        var standIn = await AssertStatusAsync(user.Http.PostAsJsonAsync("/v1/memory", new
        {
            machineId, harnessFolder, files = new[] { new { path = "MEMORY.md", content = Encoding.UTF8.GetBytes("index") } },
        }), HttpStatusCode.OK);
        Assert.Equal("gone-unplaced", standIn["projectName"]!.GetValue<string>());

        var placed = await AssertStatusAsync(user.Http.PostAsJsonAsync("/v1/memory", new
        {
            machineId, harnessFolder, project = RegistryUser.GitFolder("/home/alice/gone", RegistryUser.NewCommit()),
            files = new[] { new { path = "MEMORY.md", content = Encoding.UTF8.GetBytes("index") } },
        }), HttpStatusCode.OK);
        Assert.Equal(("unchanged", 1), (placed["files"]![0]!["change"]!.GetValue<string>(), placed["files"]![0]!["version"]!.GetValue<int>()));
        Assert.DoesNotContain((await user.GetJsonAsync("/v1/memory")).AsArray(), p => p!["projectId"]!.GetValue<Guid>() == standIn["projectId"]!.GetValue<Guid>());
    }

    // Two repos with the same remote's last segment get "demo" and "demo-2"; one is renamed, and taking the other's name is refused.
    private static async Task UseProjectNamesAsync(RegistryUser user)
    {
        var first = await user.PushMemoryAsync(RegistryUser.GitFolder("/home/alice/src/demo", RegistryUser.NewCommit()), "MEMORY.md", "first");
        var second = await user.PushMemoryAsync(RegistryUser.GitFolder("/home/alice/src/demo-again", RegistryUser.NewCommit()), "MEMORY.md", "second");
        var listed = (await user.GetJsonAsync("/v1/projects")).AsArray();
        Assert.Equal("demo", listed.Single(p => p!["id"]!.GetValue<Guid>() == first)!["name"]!.GetValue<string>());
        Assert.Equal("demo-2", listed.Single(p => p!["id"]!.GetValue<Guid>() == second)!["name"]!.GetValue<string>());
        Assert.Equal("github.com/example/demo", listed.Single(p => p!["id"]!.GetValue<Guid>() == second)!["origin"]!.GetValue<string>());

        var renamed = await AssertStatusAsync(user.Http.PatchAsJsonAsync("/v1/projects/demo-2", new { name = "Demo-Fork" }), HttpStatusCode.OK);
        Assert.Equal(("renamed", "demo-fork"), (renamed["outcome"]!.GetValue<string>(), renamed["project"]!["name"]!.GetValue<string>()));
        Assert.Equal(second, (await user.GetJsonAsync("/v1/projects/DEMO-FORK"))["id"]!.GetValue<Guid>());

        var taken = await user.Http.PatchAsJsonAsync($"/v1/projects/{second}", new { name = "demo" });
        Assert.Equal(HttpStatusCode.Conflict, taken.StatusCode);
        var problem = (await taken.Content.ReadFromJsonAsync<JsonObject>())!;
        Assert.Equal(("https://protostar.dev/problems/project-name-taken", first), (problem["type"]!.GetValue<string>(), problem["projectId"]!.GetValue<Guid>()));
    }

    // An agent with a read-only access token reads a session through /mcp with the MCP client.
    private async Task UseMcpEndpointAsync(RegistryUser user)
    {
        var key = await user.BackUpSessionAsync("read me through mcp");
        var created = await AssertStatusAsync(user.Http.PostAsJsonAsync("/v1/access-tokens", new { name = "mcp-probe", readOnly = true }), HttpStatusCode.Created);
        await using var client = await RegistryMcp.ConnectAsync(_scenario, created["value"]!.GetValue<string>());
        var read = RegistryMcp.Json(await client.CallToolAsync("get_session", new Dictionary<string, object?> { ["id"] = key }));
        Assert.Equal("read me through mcp", read["messages"]![0]!["text"]!.GetValue<string>());
    }

    // The CLI's browser sign-in for /mcp names its machine in Protostar-Machine, and the memory it creates is that machine's.
    private async Task UseMcpMachineAsync(RegistryUser user)
    {
        var projectId = await user.PushMemoryAsync(RegistryUser.GitFolder("/home/alice/src/demo", RegistryUser.NewCommit()), "MEMORY.md", "v1");
        var machineId = await user.EnsureMachineAsync();
        var token = await _scenario.IssueTokenAsync(user.Login, "protostar-cli", "registry", "https://localhost/mcp");
        await using (var client = await RegistryMcp.ConnectAsync(_scenario, token, machineId))
        {
            var created = await client.CallToolAsync("create_memory", new Dictionary<string, object?>
            {
                ["project"] = projectId.ToString(), ["path"] = "notes.md", ["content"] = "written by this machine",
            });
            Assert.NotEqual(true, created.IsError);
        }

        var file = (await user.GetJsonAsync($"/v1/memory/{projectId}"))["files"]!.AsArray().Single(f => f!["path"]!.GetValue<string>() == "notes.md")!;
        Assert.Equal(machineId, file["versions"]![0]!["machineId"]!.GetValue<Guid>());
    }

    // The served patterns compile as they say, run in order, and name a GitHub token in a value as the registry's own check
    // would; a second read gives the same version.
    private static async Task UseSecretPatternsAsync(RegistryUser user)
    {
        var served = await user.GetJsonAsync("/v1/secret-patterns");
        var version = served["version"]!.GetValue<string>();
        Assert.False(string.IsNullOrEmpty(version));
        Assert.True(served["matchTimeoutMilliseconds"]!.GetValue<int>() > 0);

        var text = "token for ci: ghp_" + new string('a', 36);
        var found = new List<string>();
        foreach (var pattern in served["patterns"]!.AsArray())
        {
            var options = pattern!["options"]!.AsArray().Aggregate(System.Text.RegularExpressions.RegexOptions.None,
                (all, o) => all | Enum.Parse<System.Text.RegularExpressions.RegexOptions>(o!.GetValue<string>()));
            var regex = new System.Text.RegularExpressions.Regex(pattern["regex"]!.GetValue<string>(), options);
            var type = pattern["type"]!.GetValue<string>();
            var group = pattern["secretGroup"]?.GetValue<string>();
            var marker = $"[redacted:{type}]";
            var replaced = group is null
                ? regex.Replace(text, marker)
                : regex.Replace(text, m => m.Value[..(m.Groups[group].Index - m.Index)] + marker + m.Value[(m.Groups[group].Index - m.Index + m.Groups[group].Length)..]);
            if (replaced != text)
            {
                found.Add(type);
                text = replaced;
            }
        }

        Assert.Equal(new[] { "github-token" }, found);
        Assert.Equal(version, (await user.GetJsonAsync("/v1/secret-patterns"))["version"]!.GetValue<string>());
    }

    private static async Task UseMemoryWrittenAtAsync(RegistryUser user)
    {
        var folder = RegistryUser.GitFolder("/home/alice/src/demo", RegistryUser.NewCommit());
        var machineId = await user.EnsureMachineAsync();
        var writtenAt = DateTimeOffset.UtcNow.AddDays(-30);
        var pushed = await AssertStatusAsync(user.Http.PostAsJsonAsync("/v1/memory", new
        {
            machineId,
            project = folder,
            files = new[] { new { path = "MEMORY.md", content = Encoding.UTF8.GetBytes("the walrus left in spring"), writtenAt } },
        }), HttpStatusCode.OK);
        var projectId = pushed["projectId"]!.GetValue<string>();

        var version = Assert.Single(Assert.Single((await user.GetJsonAsync($"/v1/memory/{projectId}"))["files"]!.AsArray())!["versions"]!.AsArray())!;
        Assert.InRange((version["writtenAt"]!.GetValue<DateTimeOffset>() - writtenAt).Duration(), TimeSpan.Zero, TimeSpan.FromMilliseconds(1));
        var file = Assert.Single((await user.GetJsonAsync($"/v1/memory/{projectId}/content?redacted=true&path=MEMORY.md"))["files"]!.AsArray())!;
        Assert.InRange((file["writtenAt"]!.GetValue<DateTimeOffset>() - writtenAt).Duration(), TimeSpan.Zero, TimeSpan.FromMilliseconds(1));
        var hit = Assert.Single((await user.GetJsonAsync("/v1/search?q=walrus")).AsArray())!;
        Assert.InRange((hit["date"]!.GetValue<DateTimeOffset>() - writtenAt).Duration(), TimeSpan.Zero, TimeSpan.FromMilliseconds(1));
    }

    // An MCP client with no token signs in with the browser as protostar-mcp and reads a session; its token is for /mcp only.
    // The registry offers sign-in by metadata document, and a signed-in user can list approved clients (none yet) and open the page.
    // Who am I answers any sign-in; administering refuses one without registry:admin, saying which scope to ask for.
    private static async Task UseAdministrationAsync(RegistryUser user)
    {
        Assert.False((await user.GetJsonAsync("/v1/account"))["isAdministrator"]!.GetValue<bool>());
        var refused = await user.Http.GetAsync("/v1/invites");
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Contains("scope=\"registry:admin\"", refused.Headers.WwwAuthenticate.ToString());
        Assert.Equal("https://protostar.dev/problems/admin-scope-required",
            (await refused.Content.ReadFromJsonAsync<JsonObject>())!["type"]!.GetValue<string>());
    }

    // Who am I says the account is open; closing one refuses a sign-in without registry:admin, saying which scope to ask for.
    // A prompt line sent as two chunks, cut in the middle of it: the first completes no line, the second ends it.
    private static async Task UseMidLineChunksAsync(RegistryUser user)
    {
        var key = Guid.NewGuid().ToString();
        var line = Encoding.UTF8.GetBytes(user.PromptLine(key, "cut in two").ToJsonString() + "\n");
        await user.BackUpTranscriptAsync(key, line[..10]);
        await AssertStatusAsync(user.AppendAsync(key, line[10..], 1, 10), HttpStatusCode.OK);
        var transcript = (await user.GetJsonAsync($"/v1/transcripts/{RegistryUser.Harness}/{key}"))["transcript"]!;
        Assert.Equal(("cut in two", 1), (transcript["firstPrompt"]!.GetValue<string>(), transcript["lines"]!.GetValue<int>()));
        Assert.Equal(line, await user.Http.GetByteArrayAsync($"/v1/transcripts/{RegistryUser.Harness}/{key}/content"));
    }

    private static async Task UseAccountClosingAsync(RegistryUser user)
    {
        var account = await user.GetJsonAsync("/v1/account");
        Assert.True(account.AsObject().ContainsKey("closedAt"));
        Assert.Null(account["closedAt"]);
        var refused = await user.Http.PutAsync($"/v1/accounts/{account["id"]!.GetValue<Guid>()}/closed", null);
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Contains("scope=\"registry:admin\"", refused.Headers.WwwAuthenticate.ToString());
        Assert.Null((await user.GetJsonAsync("/v1/account"))["closedAt"]);
    }

    private async Task UseClientConsentsAsync(RegistryUser user)
    {
        using var anonymous = _scenario.CreateAnonymousClient();
        var metadata = (await anonymous.GetFromJsonAsync<JsonObject>("/.well-known/oauth-authorization-server"))!;
        Assert.True(metadata["client_id_metadata_document_supported"]!.GetValue<bool>());
        Assert.Empty((await user.GetJsonAsync("/v1/client-consents")).AsArray());
        using var browser = await _scenario.CreateBrowserAsync(user.Login);
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/client-consents")).StatusCode);
    }

    private static async Task UseDeletePreviewAsync(RegistryUser user)
    {
        await AssertStatusAsync(user.PushSkillAsync("probe"), HttpStatusCode.Created);
        var preview = await user.GetJsonAsync("/v1/skills/probe/delete-preview");
        Assert.Equal("probe", preview["confirm"]!.GetValue<string>());
        Assert.Equal(1, preview["versions"]!.GetValue<int>());
        Assert.Equal(HttpStatusCode.OK, (await user.Http.GetAsync("/v1/skills/probe/files")).StatusCode);
    }

    private async Task UseSyncStateAsync(RegistryUser user)
    {
        await AssertStatusAsync(user.PushSkillAsync("probe", baseVersion: 0), HttpStatusCode.Created);
        var hash = (await user.GetJsonAsync("/v1/skills"))["skills"]![0]!["contentHash"]!.GetValue<string>();
        var answer = await AssertStatusAsync(user.Http.PostAsJsonAsync("/v1/sync-state", new
        {
            items = new object[] { new { kind = "skill", name = "probe", baseVersion = 1, contentHash = hash.ToLowerInvariant() } },
        }), HttpStatusCode.OK);
        Assert.Equal("upToDate", answer["items"]![0]!["state"]!.GetValue<string>());
    }

    private async Task UseMcpBrowserSignInAsync(RegistryUser user)
    {
        var key = await user.BackUpSessionAsync("read me after a browser sign-in");
        using var browser = await _scenario.CreateBrowserAsync(user.Login);
        var tokens = new List<string>();
        await using var client = await RegistryMcp.ConnectWithBrowserSignInAsync(_scenario, browser, tokens);
        var read = RegistryMcp.Json(await client.CallToolAsync("get_session", new Dictionary<string, object?> { ["id"] = key }));
        Assert.Equal("read me after a browser sign-in", read["messages"]![0]!["text"]!.GetValue<string>());

        using var http = _scenario.CreateAnonymousClient();
        http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", Assert.Single(tokens));
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync("/v1/clusters")).StatusCode);
    }

    private async Task UseAccessTokensAsync(RegistryUser user)
    {
        var created = await AssertStatusAsync(user.Http.PostAsJsonAsync("/v1/access-tokens", new { name = "probe", readOnly = true }), HttpStatusCode.Created);
        var http = _scenario.CreateAnonymousClient();
        http.DefaultRequestHeaders.Authorization = new("Bearer", created["value"]!.GetValue<string>());
        var container = new RegistryUser(user.Login, http);
        Assert.Equal("probe", (await container.GetJsonAsync("/v1/access-tokens/current"))["accessToken"]!["name"]!.GetValue<string>());
        await AssertStatusAsync(container.PushSkillAsync("probe"), HttpStatusCode.Forbidden);
        Assert.Equal(HttpStatusCode.NoContent, (await user.Http.DeleteAsync($"/v1/access-tokens/{created["accessToken"]!["id"]}")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await container.Http.GetAsync("/v1/skills")).StatusCode);
    }

    private static async Task<JsonObject> AssertStatusAsync(Task<HttpResponseMessage> request, HttpStatusCode expected)
    {
        var response = await request;
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == expected, $"Expected {(int)expected}, got {(int)response.StatusCode}: {body}");
        return body.Length == 0 ? [] : JsonNode.Parse(body)!.AsObject();
    }
}
