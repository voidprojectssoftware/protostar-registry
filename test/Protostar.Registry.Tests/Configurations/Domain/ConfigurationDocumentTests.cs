using System.Text;
using System.Text.Json.Nodes;
using Protostar.Registry.Api.Configurations;
using Protostar.Registry.Api.Search;
using Protostar.Registry.Api.Skills;

namespace Protostar.Registry.Tests.Configurations.Domain;

/// <summary>Contract tests for <see cref="ConfigurationDocument"/>: format 1, canonical bytes, and no secret value ever accepted (ADR 0004).</summary>
public sealed class ConfigurationDocumentTests
{
    // Split so the source holds no token-shaped literal for secret scanners to stop a push over.
    private static readonly string GitHubToken = "gh" + "p_" + "aBcDeFgHiJkLmNoPqRsTuVwXyZ0123456789";

    private static JsonObject Document(params JsonObject[] entries) => new()
    {
        ["format"] = 1,
        ["harness"] = "claude-code",
        ["entries"] = new JsonArray(entries.Select(e => (JsonNode)e).ToArray()),
    };

    private static JsonObject Entry(string key, string kind, JsonNode? value) => new() { ["key"] = key, ["kind"] = kind, ["value"] = value };

    private static JsonObject HeldBack() => new() { ["heldBack"] = true };

    private static JsonObject FileEntry(string key, string text, bool executable = false)
    {
        var entry = new JsonObject { ["key"] = key, ["kind"] = "file", ["content"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(text)) };
        if (executable)
            entry["executable"] = true;
        return entry;
    }

    [Fact]
    public void A_valid_document_parses_with_its_harness_entries_and_files()
    {
        var parsed = ConfigurationDocument.Parse(Document(
            Entry("settings/model", "setting", "opus"),
            new JsonObject { ["key"] = "settings/env/EDITOR", ["kind"] = "env", ["heldBack"] = true },
            FileEntry("file/hooks/format.sh", "#!/bin/sh\nprettier --write \"$1\"\n", executable: true)));

        var document = Assert.IsType<ConfigurationDocument>(parsed.Document);
        Assert.Equal("claude-code", document.Harness);
        Assert.Equal(3, document.EntryCount);
        Assert.Equal("#!/bin/sh\nprettier --write \"$1\"\n", Encoding.UTF8.GetString(parsed.Files["file/hooks/format.sh"]));
        var file = JsonNode.Parse(document.Json)!["entries"]!.AsArray().Single(e => e!["key"]!.GetValue<string>() == "file/hooks/format.sh")!;
        Assert.Equal(Sha256Hash.Of(parsed.Files["file/hooks/format.sh"]).Value, file["sha256"]!.GetValue<string>());
        Assert.True(file["executable"]!.GetValue<bool>());
        Assert.Null(file["content"]);
    }

    [Fact]
    public void The_same_entries_in_another_order_with_properties_in_another_order_are_the_same_bytes_and_hash()
    {
        var a = ConfigurationDocument.Parse(Document(
            Entry("settings/model", "setting", "opus"),
            Entry("settings/permissions", "setting", new JsonObject { ["allow"] = new JsonArray("Read"), ["deny"] = new JsonArray() })));
        var b = ConfigurationDocument.Parse(new JsonObject
        {
            ["entries"] = new JsonArray(
                new JsonObject { ["value"] = new JsonObject { ["deny"] = new JsonArray(), ["allow"] = new JsonArray("Read") }, ["kind"] = "setting", ["key"] = "settings/permissions" },
                new JsonObject { ["kind"] = "setting", ["value"] = "opus", ["key"] = "settings/model" }),
            ["harness"] = "claude-code",
            ["format"] = 1,
        });

        Assert.Equal(a.Document!.Json, b.Document!.Json);
        Assert.Equal(a.Document.Hash, b.Document.Hash);
    }

    [Fact]
    public void A_document_as_the_cli_sends_it_hashes_as_the_cli_hashes_it()
    {
        // Pushed by the CLI's ConfigurationDocumentTests.Shared(), which pins the same hash: the two sides write one canonical form.
        var sent = JsonNode.Parse("""{"entries":[{"heldBack":true,"key":"file/hooks/deploy.sh","kind":"file","secretType":"github-token"},{"executable":true,"key":"file/hooks/format.sh","kind":"file","sha256":"ABF949C7E0A45D0FE2DE6C3F76352312406CFF6D055A631F1DC3FAC45632114C","size":18,"content":"IyEvYmluL3NoCmVjaG8gw7wK"},{"key":"hooks/PostToolUse/Edit|Write","kind":"hook","value":[{"command":"~/.claude/hooks/format.sh","timeout":30,"type":"command"}]},{"key":"mcp/github","kind":"mcp-server","value":{"args":["-y","pkg"],"command":"npx","env":{"GITHUB_TOKEN":{"heldBack":true}}}},{"heldBack":true,"key":"settings/env/EDITOR","kind":"env"},{"key":"settings/model","kind":"setting","value":"opus"},{"key":"settings/permissions","kind":"setting","value":{"allow":["Bash(git status:*)"],"deny":[]}}],"format":1,"harness":"claude-code"}""");

        Assert.Equal("BFEED4E8D8743759B830D70293845DA4D6041DC70930B7912A8E86CFA262ED94", ConfigurationDocument.Parse(sent).Document!.Hash.Value);
    }

    [Fact]
    public void A_changed_value_changes_the_hash() =>
        Assert.NotEqual(
            ConfigurationDocument.Parse(Document(Entry("settings/model", "setting", "opus"))).Document!.Hash,
            ConfigurationDocument.Parse(Document(Entry("settings/model", "setting", "sonnet"))).Document!.Hash);

    [Fact]
    public void Paths_and_commands_stay_readable_in_the_canonical_json()
    {
        var parsed = ConfigurationDocument.Parse(Document(Entry("hooks/PostToolUse/Edit|Write", "hook",
            new JsonArray(new JsonObject { ["type"] = "command", ["command"] = "~/.claude/hooks/format.sh && echo <done>" }))));

        Assert.Contains("hooks/PostToolUse/Edit|Write", parsed.Document!.Json);
        Assert.Contains("~/.claude/hooks/format.sh && echo <done>", parsed.Document.Json);
    }

    [Theory]
    [InlineData("""{"format": 2, "harness": "claude-code", "entries": []}""")]
    [InlineData("""{"format": 1, "harness": "Claude Code", "entries": []}""")]
    [InlineData("""{"format": 1, "harness": "claude-code"}""")]
    [InlineData("""{"format": 1, "harness": "claude-code", "entries": [], "extra": 1}""")]
    [InlineData("""{"format": 1, "harness": "claude-code", "entries": [{"key": "settings/model", "kind": "colour", "value": 1}]}""")]
    [InlineData("""{"format": 1, "harness": "claude-code", "entries": [{"key": "mcp/github", "kind": "setting", "value": 1}]}""")]
    [InlineData("""{"format": 1, "harness": "claude-code", "entries": [{"key": "settings/env/HOME", "kind": "setting", "value": 1}]}""")]
    [InlineData("""{"format": 1, "harness": "claude-code", "entries": [{"key": "settings/", "kind": "setting", "value": 1}]}""")]
    [InlineData("""{"format": 1, "harness": "claude-code", "entries": [{"key": "settings/model", "kind": "setting"}]}""")]
    [InlineData("""{"format": 1, "harness": "claude-code", "entries": [{"key": "settings/model", "kind": "setting", "value": 1, "note": 2}]}""")]
    [InlineData("""{"format": 1, "harness": "claude-code", "entries": [{"key": "settings/a", "kind": "setting", "value": 1}, {"key": "settings/a", "kind": "setting", "value": 2}]}""")]
    [InlineData("""{"format": 1, "harness": "claude-code", "entries": [{"key": "file/../etc/passwd", "kind": "file", "content": ""}]}""")]
    [InlineData("""{"format": 1, "harness": "claude-code", "entries": [{"key": "file/CLAUDE.md", "kind": "file"}]}""")]
    [InlineData("""{"format": 1, "harness": "claude-code", "entries": [{"key": "file/CLAUDE.md", "kind": "file", "content": "not base64!"}]}""")]
    public void A_document_that_does_not_follow_format_1_is_refused_as_invalid(string json)
    {
        var parsed = ConfigurationDocument.Parse(JsonNode.Parse(json));

        Assert.Null(parsed.Document);
        Assert.Equal(ConfigurationDocumentRefusal.Invalid, parsed.Refusal);
    }

    [Fact]
    public void An_env_value_is_refused_as_a_secret_whatever_it_looks_like()
    {
        var parsed = ConfigurationDocument.Parse(Document(new JsonObject { ["key"] = "settings/env/EDITOR", ["kind"] = "env", ["value"] = "vim" }));

        Assert.Equal(ConfigurationDocumentRefusal.Secret, parsed.Refusal);
        Assert.Equal(new ConfigurationSecret("settings/env/EDITOR", "env"), Assert.Single(parsed.Secrets));
    }

    [Fact]
    public void An_mcp_servers_env_and_header_values_are_refused_and_held_back_ones_are_not()
    {
        var server = new JsonObject
        {
            ["command"] = "npx",
            ["env"] = new JsonObject { ["GITHUB_TOKEN"] = "plain", ["KEPT"] = HeldBack() },
            ["headers"] = new JsonObject { ["Authorization"] = "x" },
        };

        var parsed = ConfigurationDocument.Parse(Document(Entry("mcp/github", "mcp-server", server)));

        Assert.Equal(ConfigurationDocumentRefusal.Secret, parsed.Refusal);
        Assert.Equal(
            [new ConfigurationSecret("mcp/github/env/GITHUB_TOKEN", "env"), new ConfigurationSecret("mcp/github/headers/Authorization", "header")],
            parsed.Secrets);
        Assert.DoesNotContain("plain", parsed.Problem);
    }

    [Fact]
    public void A_flagged_string_anywhere_in_a_value_is_refused_with_its_pattern_type_and_never_its_value()
    {
        var parsed = ConfigurationDocument.Parse(Document(
            Entry("mcp/github", "mcp-server", new JsonObject { ["args"] = new JsonArray("--token", GitHubToken) })));

        Assert.Equal(new ConfigurationSecret("mcp/github", "github-token"), Assert.Single(parsed.Secrets));
        Assert.DoesNotContain(GitHubToken, parsed.Problem);
    }

    [Fact]
    public void A_file_holding_a_secret_is_refused_and_a_held_back_one_is_kept_by_name()
    {
        var refused = ConfigurationDocument.Parse(Document(FileEntry("file/hooks/deploy.sh", $"curl -H 'x' https://u:{GitHubToken}@example.com\n")));
        Assert.Contains(refused.Secrets, s => s.Key == "file/hooks/deploy.sh");

        var kept = ConfigurationDocument.Parse(Document(
            new JsonObject { ["key"] = "file/hooks/deploy.sh", ["kind"] = "file", ["heldBack"] = true, ["secretType"] = "github-token" }));
        Assert.Empty(kept.Files);
        Assert.Contains("\"heldBack\":true", kept.Document!.Json);
        Assert.Contains("\"secretType\":\"github-token\"", kept.Document.Json);
    }

    [Fact]
    public void A_held_back_file_that_still_carries_content_is_refused()
    {
        var parsed = ConfigurationDocument.Parse(Document(
            new JsonObject { ["key"] = "file/hooks/deploy.sh", ["kind"] = "file", ["heldBack"] = true, ["content"] = "eA==" }));

        Assert.Equal(ConfigurationDocumentRefusal.Secret, parsed.Refusal);
    }

    [Fact]
    public void A_file_over_one_mebibyte_is_refused_as_too_large()
    {
        var parsed = ConfigurationDocument.Parse(Document(FileEntry("file/CLAUDE.md", new string('a', (int)ConfigurationSizePolicy.MaxFileBytes + 1))));

        Assert.Equal(ConfigurationDocumentRefusal.TooLarge, parsed.Refusal);
    }

    [Fact]
    public void A_document_over_ten_mebibytes_with_its_files_is_refused_as_too_large()
    {
        var entries = Enumerable.Range(0, 11).Select(i => FileEntry($"file/commands/c{i}.md", new string('a', (int)ConfigurationSizePolicy.MaxFileBytes))).ToArray();

        Assert.Equal(ConfigurationDocumentRefusal.TooLarge, ConfigurationDocument.Parse(Document(entries)).Refusal);
    }

    [Fact]
    public void A_redacted_read_passes_values_and_files_through_the_patterns_and_a_plain_read_returns_them_as_stored()
    {
        // Stored before a pattern caught it: rehydrated as the persistence layer would.
        var json = $$"""{"entries":[{"key":"file/notes.md","kind":"file","sha256":"X","size":1},{"key":"settings/model","kind":"setting","value":"{{GitHubToken}}"}],"format":1,"harness":"claude-code"}""";
        var document = ConfigurationDocument.FromTrusted("claude-code", 2, json, "H", 1);
        var files = new Dictionary<string, byte[]> { ["file/notes.md"] = Encoding.UTF8.GetBytes($"token {GitHubToken}") };

        var redacted = document.ToJson(files, redacted: true).ToJsonString();
        var plain = document.ToJson(files, redacted: false);

        Assert.DoesNotContain(GitHubToken, redacted);
        Assert.Contains("[redacted:github-token]", redacted);
        Assert.Contains(GitHubToken, plain.ToJsonString());
        Assert.Equal(files["file/notes.md"], Convert.FromBase64String(plain["entries"]![0]!["content"]!.GetValue<string>()));
    }
}

/// <summary>Pins <see cref="SecretRedactor.Types"/>, which the CLI copies (ADR 0004).</summary>
/// <remarks>
/// The CLI holds back what these patterns flag before anything is sent; it carries its own copy of the patterns with the
/// same test over the same list. A pattern added here and not there fails this test until the list below changes, and
/// the reviewer then knows the CLI needs it too.
/// </remarks>
public sealed class SecretPatternTypesTests
{
    [Fact]
    public void The_secret_pattern_types_are_exactly_the_ones_the_cli_copies() =>
        Assert.Equal(
            [
                "private-key", "jwt", "bearer-token", "url-password", "connection-string-password", "azure-storage-key", "azure-sas-signature",
                "azure-client-secret", "aws-access-key", "aws-secret-key", "protostar-token", "github-token", "anthropic-key", "openai-key",
                "google-api-key", "slack-token", "stripe-key", "secret",
            ],
            SecretRedactor.Types);
}
