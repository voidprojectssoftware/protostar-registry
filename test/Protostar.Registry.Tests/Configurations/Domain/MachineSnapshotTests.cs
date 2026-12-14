using System.Text.Json.Nodes;
using Protostar.Registry.Api.Configurations;

namespace Protostar.Registry.Tests.Configurations.Domain;

/// <summary>Contract tests for the <see cref="MachineSnapshot"/> aggregate: one writer, a new version only on change (ADR 0004).</summary>
public sealed class MachineSnapshotTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch;

    private static ConfigurationDocumentParse Parse(string model, string harness = "claude-code") => ConfigurationDocument.Parse(new JsonObject
    {
        ["format"] = 1,
        ["harness"] = harness,
        ["entries"] = new JsonArray(new JsonObject { ["key"] = "settings/model", ["kind"] = "setting", ["value"] = model }),
    });

    private static MachineSnapshotPushOutcome Push(MachineSnapshot snapshot, Guid owner, string model)
    {
        var parsed = Parse(model);
        return snapshot.Push(owner, parsed.Document!, parsed.Files, Now);
    }

    [Fact]
    public void The_first_push_is_version_1_and_holds_the_document()
    {
        var owner = Guid.NewGuid();
        var snapshot = MachineSnapshot.Create(owner, Guid.NewGuid(), "claude-code", Now);

        var outcome = Push(snapshot, owner, "opus");

        Assert.Equal(new MachineSnapshotPushOutcome(true, 1), outcome);
        var version = Assert.Single(snapshot.Versions);
        Assert.Equal(Parse("opus").Document!.Json, version.Document);
        Assert.Equal(Parse("opus").Document!.Hash, snapshot.CurrentDocumentHash);
    }

    [Fact]
    public void Pushing_the_same_document_again_stores_nothing()
    {
        var owner = Guid.NewGuid();
        var snapshot = MachineSnapshot.Create(owner, Guid.NewGuid(), "claude-code", Now);
        Push(snapshot, owner, "opus");

        Assert.Equal(new MachineSnapshotPushOutcome(false, 1), Push(snapshot, owner, "opus"));
        Assert.Single(snapshot.Versions);
    }

    [Fact]
    public void A_changed_document_is_the_next_version_with_no_base_version_asked_for()
    {
        var owner = Guid.NewGuid();
        var snapshot = MachineSnapshot.Create(owner, Guid.NewGuid(), "claude-code", Now);
        Push(snapshot, owner, "opus");

        Assert.Equal(new MachineSnapshotPushOutcome(true, 2), Push(snapshot, owner, "sonnet"));
        Assert.Equal(2, snapshot.CurrentVersionNumber);
    }

    [Fact]
    public void Only_the_owner_pushes_and_only_a_document_for_its_harness()
    {
        var owner = Guid.NewGuid();
        var snapshot = MachineSnapshot.Create(owner, Guid.NewGuid(), "claude-code", Now);
        var codex = Parse("o3", "codex");

        Assert.Throws<InvalidOperationException>(() => Push(snapshot, Guid.NewGuid(), "opus"));
        Assert.Throws<InvalidOperationException>(() => snapshot.Push(owner, codex.Document!, codex.Files, Now));
    }

    [Fact]
    public void A_snapshot_is_of_a_machine_and_a_valid_harness()
    {
        Assert.Throws<ArgumentException>(() => MachineSnapshot.Create(Guid.NewGuid(), Guid.Empty, "claude-code", Now));
        Assert.Throws<ArgumentException>(() => MachineSnapshot.Create(Guid.NewGuid(), Guid.NewGuid(), "Claude Code", Now));
    }
}
