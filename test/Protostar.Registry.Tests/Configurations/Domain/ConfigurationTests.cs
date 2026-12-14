using System.Text.Json.Nodes;
using Protostar.Registry.Api.Configurations;

namespace Protostar.Registry.Tests.Configurations.Domain;

/// <summary>Contract tests for the named <see cref="Configuration"/> aggregate and its tombstone: versioned like an agent (ADR 0004).</summary>
public sealed class ConfigurationTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch;

    private static ConfigurationDocumentParse Parse(string model, string harness = "claude-code") => ConfigurationDocument.Parse(new JsonObject
    {
        ["format"] = 1,
        ["harness"] = harness,
        ["entries"] = new JsonArray(new JsonObject { ["key"] = "settings/model", ["kind"] = "setting", ["value"] = model }),
    });

    private static ConfigurationPushOutcome Push(Configuration configuration, Guid creator, string model, int baseVersion, ConfigurationSource? source = null)
    {
        var parsed = Parse(model);
        return configuration.Push(creator, parsed.Document!, parsed.Files, baseVersion, source, Now);
    }

    [Fact]
    public void A_new_configuration_takes_version_1_from_base_0()
    {
        var creator = Guid.NewGuid();
        var global = Configuration.Create(creator, "claude-code", "global", Now);

        Assert.Equal(new ConfigurationPushOutcome(true, 1), Push(global, creator, "opus", 0));
        var version = Assert.Single(global.Versions);
        Assert.Equal(Parse("opus").Document!.Json, version.Document);
        Assert.Null(version.Source);
    }

    [Fact]
    public void A_copy_of_a_snapshot_remembers_where_it_came_from()
    {
        var creator = Guid.NewGuid();
        var global = Configuration.Create(creator, "claude-code", "global", Now);
        var laptop = new ConfigurationSource(Guid.NewGuid(), "laptop", "linux", 4);

        Push(global, creator, "opus", 0, laptop);

        Assert.Equal(laptop, Assert.Single(global.Versions).Source);
    }

    [Fact]
    public void An_edit_of_the_current_version_is_the_next_and_the_same_document_stores_nothing()
    {
        var creator = Guid.NewGuid();
        var global = Configuration.Create(creator, "claude-code", "global", Now);
        Push(global, creator, "opus", 0);

        Assert.Equal(new ConfigurationPushOutcome(true, 2), Push(global, creator, "sonnet", 1));
        Assert.Equal(new ConfigurationPushOutcome(false, 2), Push(global, creator, "sonnet", 2));
        Assert.Equal(2, global.CurrentVersionNumber);
    }

    [Fact]
    public void An_edit_of_an_older_version_is_refused_as_stale_naming_the_current_one()
    {
        var creator = Guid.NewGuid();
        var global = Configuration.Create(creator, "claude-code", "global", Now);
        Push(global, creator, "opus", 0);
        Push(global, creator, "sonnet", 1);
        Push(global, creator, "haiku", 2);

        var stale = Assert.Throws<ConfigurationVersionStaleException>(() => Push(global, creator, "opus-4", 2));
        Assert.Equal(3, stale.CurrentVersion);
        Assert.Contains("based on version 2", stale.Message);
        Assert.Equal(3, global.CurrentVersionNumber);
    }

    [Fact]
    public void Creating_a_name_that_exists_is_stale_unless_it_is_the_same_document()
    {
        var creator = Guid.NewGuid();
        var global = Configuration.Create(creator, "claude-code", "global", Now);
        Push(global, creator, "opus", 0);

        Assert.Equal(new ConfigurationPushOutcome(false, 1), Push(global, creator, "opus", 0));
        Assert.Throws<ConfigurationVersionStaleException>(() => Push(global, creator, "sonnet", 0));
    }

    [Fact]
    public void A_configuration_on_a_removed_name_numbers_after_it()
    {
        var creator = Guid.NewGuid();
        var old = Configuration.Create(creator, "claude-code", "global", Now);
        Push(old, creator, "opus", 0);
        Push(old, creator, "sonnet", 1);
        var tombstone = ConfigurationTombstone.Deleted(old, Now);

        var again = Configuration.Create(creator, "claude-code", "global", Now, tombstone);

        Assert.Equal(new ConfigurationPushOutcome(true, 3), Push(again, creator, "haiku", 0));
        Assert.Equal(3, again.FirstVersionNumber);
    }

    [Fact]
    public void A_tombstone_refuses_an_edit_of_the_removed_configuration_and_follows_renames()
    {
        var creator = Guid.NewGuid();
        var global = Configuration.Create(creator, "claude-code", "global", Now);
        Push(global, creator, "opus", 0);
        Push(global, creator, "sonnet", 1);
        global.Rename(creator, "base", []);
        var tombstone = ConfigurationTombstone.Renamed(global, "global", Now);

        Assert.Equal("global", tombstone.Name);
        Assert.Equal("base", tombstone.RenamedTo);
        Assert.Equal(2, tombstone.LastVersion);
        Assert.True(tombstone.Refuses(1));
        Assert.True(tombstone.Refuses(2));
        Assert.False(tombstone.Refuses(0));
        Assert.Throws<ArgumentException>(() => ConfigurationTombstone.Renamed(global, "base", Now));
    }

    [Fact]
    public void A_rename_is_refused_onto_a_name_in_use_or_an_invalid_one_and_is_a_no_op_onto_its_own()
    {
        var creator = Guid.NewGuid();
        var global = Configuration.Create(creator, "claude-code", "global", Now);

        Assert.False(global.Rename(creator, "global", ["global"]));
        Assert.Throws<ConfigurationNameTakenException>(() => global.Rename(creator, "containers", ["global", "containers"]));
        Assert.Throws<ArgumentException>(() => global.Rename(creator, "a/b", []));
        Assert.True(global.Rename(creator, "base", ["global"]));
        Assert.Equal("base", global.Name);
    }

    [Fact]
    public void Only_the_creator_changes_it_and_only_with_a_document_for_its_harness()
    {
        var creator = Guid.NewGuid();
        var global = Configuration.Create(creator, "claude-code", "global", Now);
        var codex = Parse("o3", "codex");

        Assert.Throws<ConfigurationCreatorViolationException>(() => Push(global, Guid.NewGuid(), "opus", 0));
        Assert.Throws<ConfigurationCreatorViolationException>(() => global.Rename(Guid.NewGuid(), "base", []));
        Assert.Throws<ConfigurationCreatorViolationException>(() => global.EnsureCanDelete(Guid.NewGuid()));
        Assert.Throws<InvalidOperationException>(() => global.Push(creator, codex.Document!, codex.Files, 0, null, Now));
    }

    [Theory]
    [InlineData("global", true)]
    [InlineData("my setup 2", true)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData(" global", false)]
    [InlineData("a/b", false)]
    [InlineData("a\\b", false)]
    [InlineData("tab\there", false)]
    public void A_name_is_addressable_text(string name, bool valid) => Assert.Equal(valid, Configuration.IsValidName(name));

    [Fact]
    public void A_name_is_at_most_128_characters()
    {
        Assert.True(Configuration.IsValidName(new string('a', 128)));
        Assert.False(Configuration.IsValidName(new string('a', 129)));
    }

    [Fact]
    public void A_tombstone_is_only_reused_by_its_own_name()
    {
        var creator = Guid.NewGuid();
        var old = Configuration.Create(creator, "claude-code", "global", Now);
        var tombstone = ConfigurationTombstone.Deleted(old, Now);

        Assert.Throws<ArgumentException>(() => Configuration.Create(creator, "claude-code", "other", Now, tombstone));
        Assert.Throws<ArgumentException>(() => Configuration.Create(Guid.NewGuid(), "claude-code", "global", Now, tombstone));
    }
}
