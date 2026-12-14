using Protostar.Registry.Api.Common;

namespace Protostar.Registry.Tests.Common;

public sealed class ProvenanceTests
{
    private static readonly Guid Machine = Guid.Parse("6f1c2a8e-0b7d-4c1e-9f3a-2d4b5c6e7f80");

    [Fact]
    public void Parse_reads_every_known_key_percent_decoded()
    {
        var reported = ReportedProvenance.Parse(
            "os=windows; os-version=11%2026100; arch=x64; cli=0.31.0; harness=claude-code; harness-version=2.1.346; source=~%2F.claude%2Fskills%2Fdeploy");

        Assert.Equal(new ReportedProvenance("windows", "11 26100", "x64", "0.31.0", "claude-code", "2.1.346", "~/.claude/skills/deploy"), reported);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("nothing here")]
    [InlineData("unknown=1; =x; os=")]
    public void Parse_reads_nothing_usable_as_none(string? header) => Assert.Null(ReportedProvenance.Parse(header));

    [Fact]
    public void Parse_ignores_a_header_longer_than_the_limit() =>
        Assert.Null(ReportedProvenance.Parse("os=linux; source=" + new string('a', ReportedProvenance.MaxHeaderLength)));

    [Fact]
    public void Parse_skips_a_malformed_pair_and_keeps_the_others()
    {
        var reported = ReportedProvenance.Parse("os=Linux; broken; arch=ARM64; os-version=%E0%A4%A");

        Assert.NotNull(reported);
        Assert.Equal("linux", reported.OperatingSystem);
        Assert.Equal("arm64", reported.Architecture);
    }

    [Fact]
    public void Parse_keeps_the_first_of_a_repeated_key() =>
        Assert.Equal("linux", ReportedProvenance.Parse("os=linux; os=windows")!.OperatingSystem);

    [Fact]
    public void Parse_drops_control_characters_and_cuts_long_values()
    {
        var reported = ReportedProvenance.Parse($"cli=0.31%0A.0; harness-version={new string('9', 300)}")!;

        Assert.Equal("0.31.0", reported.CliVersion);
        Assert.Equal(ReportedProvenance.MaxValueLength, reported.HarnessVersion!.Length);
    }

    [Theory]
    [InlineData("/home/alice/.claude/skills/deploy", "~/.claude/skills/deploy")]
    [InlineData("/Users/alice/.claude/skills/deploy", "~/.claude/skills/deploy")]
    [InlineData(@"C:\Users\alice\.claude\skills\deploy", @"~\.claude\skills\deploy")]
    [InlineData("c:/Users/alice/.claude", "~/.claude")]
    [InlineData(@"D:\Users\alice\src\demo", @"~\src\demo")]
    [InlineData(@"C:\users\alice\.claude", @"~\.claude")]
    [InlineData("/mnt/c/Users/alice/.claude/skills/deploy", "~/.claude/skills/deploy")]
    [InlineData("/mnt/d/Users/alice", "~")]
    [InlineData("/mnt/c/users/alice/src", "~/src")]
    [InlineData("/mnt/c/Windows/System32", "/mnt/c/Windows/System32")]
    [InlineData("/mnt/data/Users/alice", "/mnt/data/Users/alice")]
    [InlineData(@"C:\Program Files\x", @"C:\Program Files\x")]
    [InlineData("/root/.claude", "~/.claude")]
    [InlineData("/home/alice", "~")]
    [InlineData("~/.claude/skills/deploy", "~/.claude/skills/deploy")]
    [InlineData("/srv/work/.claude/skills/deploy", "/srv/work/.claude/skills/deploy")]
    [InlineData("/homework/x", "/homework/x")]
    public void A_source_under_a_home_folder_has_it_replaced_by_a_tilde(string sent, string kept) =>
        Assert.Equal(kept, ReportedProvenance.Parse("source=" + Uri.EscapeDataString(sent))!.Source);

    [Fact]
    public void Capture_takes_the_machine_name_and_system_from_its_row_at_push_time()
    {
        var captured = Provenance.Capture(Machine, ("alice-laptop", "linux"), null);

        Assert.Equal(new Provenance(Machine, "alice-laptop", "linux", null, null, null, null, null, null), captured);
    }

    [Fact]
    public void Capture_prefers_the_system_the_client_reports_over_the_row()
    {
        var reported = ReportedProvenance.Parse("os=windows; os-version=11%2026100")!;

        var captured = Provenance.Capture(Machine, ("alice-desktop", "linux"), reported)!;

        Assert.Equal(("alice-desktop", "windows", "11 26100"), (captured.MachineName, captured.OperatingSystem, captured.OperatingSystemVersion));
    }

    [Fact]
    public void Capture_does_not_take_unknown_as_a_system() =>
        Assert.Null(Provenance.Capture(Machine, ("box", "unknown"), null)!.OperatingSystem);

    [Fact]
    public void Capture_is_null_when_nothing_is_known() => Assert.Null(Provenance.Capture(null, null, null));

    [Fact]
    public void Capture_of_an_empty_machine_id_records_no_machine() =>
        Assert.Null(Provenance.Capture(Guid.Empty, null, ReportedProvenance.Parse("cli=0.31.0"))!.MachineId);

    [Fact]
    public void OrMachine_gives_a_version_stored_before_provenance_its_machine_id_and_nothing_else()
    {
        var old = Provenance.OrMachine(null, Machine);

        Assert.Equal(new Provenance(Machine, null, null, null, null, null, null, null, null), old);
    }

    [Fact]
    public void OrMachine_is_null_when_neither_is_known() => Assert.Null(Provenance.OrMachine(null, null));

    [Fact]
    public void OrMachine_keeps_a_recorded_provenance()
    {
        var recorded = new Provenance(Machine, "alice-laptop", "linux", "ubuntu 24.04", "x64", "0.31.0", "claude-code", null, null);

        Assert.Same(recorded, Provenance.OrMachine(recorded, Guid.NewGuid()));
    }

    [Fact]
    public void The_stored_json_leaves_unknown_fields_out_and_reads_back_equal()
    {
        var converter = new ProvenanceConverter();
        var recorded = new Provenance(Machine, "alice-laptop", "linux", null, "x64", null, null, null, null);

        var json = (string)converter.ConvertToProvider(recorded)!;

        Assert.DoesNotContain("cliVersion", json);
        Assert.DoesNotContain("isEmpty", json);
        Assert.Equal(recorded, converter.ConvertFromProvider(json));
    }
}
