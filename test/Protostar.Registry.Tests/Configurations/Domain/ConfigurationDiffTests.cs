using System.Text;
using System.Text.Json.Nodes;
using Protostar.Registry.Api.Configurations;

namespace Protostar.Registry.Tests.Configurations.Domain;

/// <summary>Contract tests for <see cref="ConfigurationDiff"/>, <see cref="MachineSpecificPolicy"/> and <see cref="TextDiff"/>: one classification of two documents.</summary>
public sealed class ConfigurationDiffTests
{
    private static ConfigurationDiffSide Side(string os, params JsonObject[] entries)
    {
        var parsed = ConfigurationDocument.Parse(new JsonObject
        {
            ["format"] = 1,
            ["harness"] = "claude-code",
            ["entries"] = new JsonArray(entries.Select(e => (JsonNode)e).ToArray()),
        });
        Assert.NotNull(parsed.Document);
        return new ConfigurationDiffSide(parsed.Document!, parsed.Files, os);
    }

    private static JsonObject Entry(string key, string kind, string valueJson) => new() { ["key"] = key, ["kind"] = kind, ["value"] = JsonNode.Parse(valueJson) };

    private static JsonObject Env(string name) => new() { ["key"] = $"settings/env/{name}", ["kind"] = "env", ["heldBack"] = true };

    private static JsonObject FileEntry(string key, string text) =>
        new() { ["key"] = key, ["kind"] = "file", ["content"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(text)) };

    [Fact]
    public void Entries_are_only_left_only_right_or_changed_and_equal_ones_are_counted()
    {
        var diff = ConfigurationDiff.Compare(
            Side("linux", Entry("settings/model", "setting", "\"opus\""), Entry("settings/theme", "setting", "\"dark\""), Entry("settings/a", "setting", "1")),
            Side("linux", Entry("settings/model", "setting", "\"sonnet\""), Entry("settings/theme", "setting", "\"dark\""), Entry("settings/b", "setting", "2")));

        Assert.Equal(1, diff.Equal);
        Assert.Equal(
            [("settings/a", EntryChange.OnlyLeft), ("settings/b", EntryChange.OnlyRight), ("settings/model", EntryChange.Changed)],
            diff.Entries.Select(e => (e.Key, e.Change)));
        var model = diff.Entries.Single(e => e.Key == "settings/model");
        Assert.Equal("opus", model.Left!["value"]!.GetValue<string>());
        Assert.Equal("sonnet", model.Right!["value"]!.GetValue<string>());
        Assert.Null(diff.Entries.Single(e => e.Key == "settings/a").Right);
    }

    [Fact]
    public void Home_folders_stored_as_tilde_are_equal()
    {
        var hook = """[{"type": "command", "command": "~/.claude/hooks/format.sh"}]""";
        var diff = ConfigurationDiff.Compare(Side("linux", Entry("hooks/Stop/", "hook", hook)), Side("linux", Entry("hooks/Stop/", "hook", hook)));

        Assert.Equal(1, diff.Equal);
        Assert.Empty(diff.Entries);
    }

    [Fact]
    public void A_held_back_value_compares_by_name_whatever_held_it_back()
    {
        var diff = ConfigurationDiff.Compare(
            Side("linux",
                Env("EDITOR"), Env("ONLY_HERE"),
                Entry("mcp/gh", "mcp-server", """{"command": "gh-mcp", "env": {"TOKEN": {"heldBack": true}}}"""),
                Entry("settings/apiKeyHelper", "setting", """{"heldBack": true, "secretType": "github-token"}""")),
            Side("linux",
                Env("EDITOR"),
                Entry("mcp/gh", "mcp-server", """{"command": "gh-mcp", "env": {"TOKEN": {"heldBack": true}, "EXTRA": {"heldBack": true}}}"""),
                Entry("settings/apiKeyHelper", "setting", """{"heldBack": true, "secretType": "secret"}""")));

        Assert.Equal(2, diff.Equal);
        Assert.Equal([("mcp/gh", EntryChange.Changed), ("settings/env/ONLY_HERE", EntryChange.OnlyLeft)], diff.Entries.Select(e => (e.Key, e.Change)));
    }

    [Fact]
    public void A_text_file_that_differs_carries_a_unified_diff()
    {
        var diff = ConfigurationDiff.Compare(
            Side("linux", FileEntry("file/CLAUDE.md", "# Rules\nBe brief.\nUse tabs.\n")),
            Side("linux", FileEntry("file/CLAUDE.md", "# Rules\nBe brief.\nUse spaces.\n")));

        var file = Assert.Single(diff.Entries);
        Assert.Equal(EntryChange.Changed, file.Change);
        Assert.Equal("--- left/file/CLAUDE.md\n+++ right/file/CLAUDE.md\n@@ -1,3 +1,3 @@\n # Rules\n Be brief.\n-Use tabs.\n+Use spaces.\n", file.TextDiff);
        Assert.Null(file.Left!["content"]);
    }

    [Fact]
    public void A_file_with_bytes_that_are_not_text_gets_no_line_diff()
    {
        var left = new JsonObject { ["key"] = "file/x.bin", ["kind"] = "file", ["content"] = Convert.ToBase64String([0xff, 0xfe, 0x00]) };
        var right = new JsonObject { ["key"] = "file/x.bin", ["kind"] = "file", ["content"] = Convert.ToBase64String([0xff, 0x00]) };

        Assert.Null(Assert.Single(ConfigurationDiff.Compare(Side("linux", left), Side("linux", right)).Entries).TextDiff);
    }

    [Fact]
    public void Machine_shaped_values_are_marked_on_the_side_that_has_them()
    {
        var diff = ConfigurationDiff.Compare(
            Side("linux",
                Entry("hooks/Stop/", "hook", """[{"type": "command", "command": "~/.claude/hooks/notify.sh"}]"""),
                Entry("settings/statusLine", "setting", """{"type": "command", "command": "python3 /opt/tools/status.py"}""")),
            Side("windows",
                Entry("mcp/db", "mcp-server", """{"command": "C:\\Tools\\db-mcp.exe", "args": []}"""),
                Entry("settings/statusLine", "setting", """{"type": "command", "command": "powershell -File ~\\.claude\\status.ps1"}""")));

        var stop = diff.Entries.Single(e => e.Key == "hooks/Stop/");
        Assert.Equal([new MachineSpecificMark("left", "a shell script, and the other machine runs Windows: ~/.claude/hooks/notify.sh")], stop.MachineSpecific);
        var db = diff.Entries.Single(e => e.Key == "mcp/db");
        Assert.Equal([new MachineSpecificMark("right", @"a Windows drive path: C:\Tools\db-mcp.exe")], db.MachineSpecific);
        var status = diff.Entries.Single(e => e.Key == "settings/statusLine");
        Assert.Equal(
            [
                new MachineSpecificMark("left", "a path outside the home folder: /opt/tools/status.py"),
                new MachineSpecificMark("right", @"a PowerShell script, and the other machine runs linux: ~\.claude\status.ps1"),
            ],
            status.MachineSpecific);
    }

    [Theory]
    [InlineData("""{"url": "https://example.com/a/b"}""")]
    [InlineData("""{"command": "cmd /c echo"}""")]
    [InlineData("""{"command": "~/bin/tool --flag"}""")]
    [InlineData("""{"command": "x", "env": {"PATH_VALUE": {"heldBack": true}}}""")]
    public void A_url_a_switch_a_home_path_and_a_held_back_value_are_not_machine_specific(string value)
    {
        Assert.Empty(MachineSpecificPolicy.Reasons(Entry("mcp/x", "mcp-server", value), "linux"));
    }

    [Fact]
    public void A_script_is_not_judged_against_an_unknown_system()
    {
        Assert.Empty(MachineSpecificPolicy.Reasons(Entry("hooks/Stop/", "hook", """[{"command": "~/x.ps1"}]"""), "unknown"));
    }

    [Fact]
    public void A_text_diff_ignores_line_endings_and_is_empty_for_the_same_lines()
    {
        Assert.Equal("", TextDiff.Unified("a\r\nb\r\n", "a\nb\n", "l", "r"));
    }

    [Fact]
    public void Distant_changes_are_separate_hunks()
    {
        var left = string.Join('\n', Enumerable.Range(1, 20).Select(i => $"line {i}"));
        var right = left.Replace("line 2\n", "line two\n", StringComparison.Ordinal).Replace("line 19", "line nineteen", StringComparison.Ordinal);

        var diff = TextDiff.Unified(left, right, "l", "r")!;

        Assert.Equal(2, diff.Split('\n').Count(l => l.StartsWith("@@", StringComparison.Ordinal)));
        Assert.Contains("@@ -1,5 +1,5 @@", diff);
        Assert.Contains("@@ -16,5 +16,5 @@", diff);
    }
}
