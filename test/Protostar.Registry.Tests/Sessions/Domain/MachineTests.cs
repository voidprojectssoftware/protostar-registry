using Protostar.Registry.Api.Sessions;
using Xunit;

namespace Protostar.Registry.Tests.Sessions.Domain;

/// <summary>Contract tests for <see cref="Machine"/>.</summary>
public sealed class MachineTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 19, 10, 0, 0, TimeSpan.Zero);

    private static Machine NewMachine() => Machine.Register(Guid.NewGuid(), Guid.NewGuid(), "box", "linux", Now);

    [Fact]
    public void A_new_machine_was_last_seen_when_it_registered()
    {
        var machine = NewMachine();

        Assert.Equal(Now, machine.RegisteredAt);
        Assert.Equal(Now, machine.LastSeenAt);
    }

    [Fact]
    public void A_registration_under_the_all_zeros_id_is_refused()
    {
        var refusal = Assert.Throws<MachineIdMissingException>(() => Machine.Register(Guid.Empty, Guid.NewGuid(), "box", "linux", Now));

        Assert.Contains("all zeros", refusal.Message);
    }

    [Fact]
    public void A_later_sighting_moves_last_seen_forward()
    {
        var machine = NewMachine();

        machine.Seen(Now.AddMinutes(5));

        Assert.Equal(Now.AddMinutes(5), machine.LastSeenAt);
    }

    [Fact]
    public void An_earlier_sighting_does_not_move_last_seen_backwards()
    {
        var machine = NewMachine();
        machine.Seen(Now.AddMinutes(5));

        machine.Seen(Now.AddMinutes(1));

        Assert.Equal(Now.AddMinutes(5), machine.LastSeenAt);
    }

    [Fact]
    public void A_rename_changes_the_details_but_does_not_mark_the_machine_seen()
    {
        var machine = NewMachine();

        machine.Update("renamed", "Windows");

        Assert.Equal("renamed", machine.Name);
        Assert.Equal("windows", machine.OperatingSystem);
        Assert.Equal(Now, machine.LastSeenAt);
    }

    [Fact]
    public void A_sighting_after_a_rename_still_moves_last_seen_forward()
    {
        var machine = NewMachine();
        machine.Update("renamed", "linux");

        machine.Seen(Now.AddMinutes(5));

        Assert.Equal(Now.AddMinutes(5), machine.LastSeenAt);
    }

    [Fact]
    public void A_blank_name_and_os_are_stored_as_unnamed_and_unknown()
    {
        var machine = Machine.Register(Guid.NewGuid(), Guid.NewGuid(), "  ", "", Now);

        Assert.Equal("unnamed", machine.Name);
        Assert.Equal("unknown", machine.OperatingSystem);
    }

    [Fact]
    public void An_mcp_client_is_the_same_machine_at_every_sign_in()
    {
        var owner = Guid.NewGuid();

        Assert.Equal(Machine.IdForClient(owner, "protostar-mcp"), Machine.IdForClient(owner, "protostar-mcp"));
    }

    [Fact]
    public void Each_user_and_each_client_is_a_machine_of_its_own()
    {
        var owner = Guid.NewGuid();
        var ids = new[]
        {
            Machine.IdForClient(owner, "protostar-mcp"),
            Machine.IdForClient(owner, "https://claude.ai/oauth/client.json"),
            Machine.IdForClient(Guid.NewGuid(), "protostar-mcp"),
        };

        Assert.Equal(3, ids.Distinct().Count());
        Assert.DoesNotContain(Guid.Empty, ids);
    }

    [Fact]
    public void An_mcp_client_machine_id_is_never_a_random_one()
    {
        // Client-generated machine ids are random (version 4); these are version 8, so the two can never meet.
        Assert.Equal(8, Machine.IdForClient(Guid.NewGuid(), "protostar-mcp").Version);
    }
}
