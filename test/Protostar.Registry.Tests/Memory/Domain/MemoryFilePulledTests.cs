using System.Text;
using Protostar.Registry.Api.Memory;
using Protostar.Registry.Api.Skills;

namespace Protostar.Registry.Tests.Memory.Domain;

/// <summary>Contract of <see cref="MemoryFile.RecordPulled"/>: a pull's report gives its checkout a copy at the current version only.</summary>
public sealed class MemoryFilePulledTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch;
    private static readonly Guid Laptop = Guid.NewGuid();
    private static readonly Guid Desktop = Guid.NewGuid();
    private const string Repo = "/home/me/src/repo";
    private const string Work = "/home/me/work/repo";

    private static MemoryFile NewFile() => MemoryFile.Create(Guid.NewGuid(), Guid.NewGuid(), RelativePath.FromTrusted("MEMORY.md"), Now);

    private static byte[] Text(string text) => Encoding.UTF8.GetBytes(text);

    [Fact]
    public void A_pull_of_the_current_version_gives_the_pulling_checkout_a_copy_holding_it()
    {
        var file = NewFile();
        file.Record(Laptop, Repo, Text("a"), Now);
        file.ClearDomainEvents();

        var change = file.RecordPulled(Desktop, Work, 1, Now.AddMinutes(1));

        Assert.Equal(MemoryPulledChange.Recorded, change);
        var copy = Assert.Single(file.Copies, c => c.MachineId == Desktop);
        Assert.Equal((Work, 1, (DateTimeOffset?)null), (copy.Folder, copy.VersionNumber, copy.DeletedAt));
        Assert.Equal(Now.AddMinutes(1), file.UpdatedAt);
        Assert.IsType<MemoryFileChanged>(Assert.Single(file.DomainEvents));
    }

    [Fact]
    public void Reporting_the_same_pull_again_changes_nothing()
    {
        var file = NewFile();
        file.Record(Laptop, Repo, Text("a"), Now);
        file.RecordPulled(Desktop, Work, 1, Now);
        file.ClearDomainEvents();

        var change = file.RecordPulled(Desktop, Work, 1, Now.AddMinutes(1));

        Assert.Equal(MemoryPulledChange.Unchanged, change);
        Assert.Equal(Now, file.UpdatedAt);
        Assert.Empty(file.DomainEvents);
    }

    [Fact]
    public void A_report_of_a_version_no_longer_current_records_nothing_and_the_current_version_stays()
    {
        var file = NewFile();
        file.Record(Laptop, Repo, Text("a"), Now);
        file.Record(Laptop, Repo, Text("b"), Now.AddMinutes(1), baseVersion: 1);

        var change = file.RecordPulled(Desktop, Work, 1, Now.AddMinutes(2));

        Assert.Equal(MemoryPulledChange.NotCurrent, change);
        Assert.DoesNotContain(file.Copies, c => c.MachineId == Desktop);
        Assert.Equal(new MemoryFileCurrent(2, false), file.Current());
    }

    [Fact]
    public void A_pull_that_took_a_newer_version_moves_the_checkouts_copy_to_it()
    {
        var file = NewFile();
        file.Record(Desktop, Work, Text("a"), Now);
        file.Record(Laptop, Repo, Text("b"), Now.AddMinutes(1), baseVersion: 1);

        var change = file.RecordPulled(Desktop, Work, 2, Now.AddMinutes(2));

        Assert.Equal(MemoryPulledChange.Recorded, change);
        Assert.Equal(2, file.Copies.Single(c => c.MachineId == Desktop).VersionNumber);
        Assert.Equal(new MemoryFileCurrent(2, false), file.Current());
    }

    [Fact]
    public void A_pull_that_restored_a_file_deleted_in_that_checkout_makes_its_copy_present_again()
    {
        var file = NewFile();
        file.Record(Desktop, Work, Text("a"), Now);
        file.MarkDeleted(Desktop, Work, Now.AddMinutes(1));
        file.Record(Laptop, Repo, Text("b"), Now.AddMinutes(2), baseVersion: 1);

        var change = file.RecordPulled(Desktop, Work, 2, Now.AddMinutes(3));

        Assert.Equal(MemoryPulledChange.Recorded, change);
        Assert.Null(file.Copies.Single(c => c.MachineId == Desktop).DeletedAt);
    }

    [Fact]
    public void A_file_deleted_everywhere_is_never_recorded_as_pulled()
    {
        var file = NewFile();
        file.Record(Laptop, Repo, Text("a"), Now);
        file.MarkDeleted(Laptop, Repo, Now.AddMinutes(1));

        var change = file.RecordPulled(Desktop, Work, 1, Now.AddMinutes(2));

        Assert.Equal(MemoryPulledChange.NotCurrent, change);
        Assert.Equal(new MemoryFileCurrent(1, true), file.Current());
    }

    [Fact]
    public void A_pull_of_a_written_version_is_recorded_and_the_written_version_stays_current()
    {
        var file = NewFile();
        file.Record(Laptop, Repo, Text("a"), Now);
        file.Write(Laptop, Text("b"), 1, Now.AddMinutes(1));

        var change = file.RecordPulled(Desktop, Work, 2, Now.AddMinutes(2));

        Assert.Equal(MemoryPulledChange.Recorded, change);
        Assert.Equal(new MemoryFileCurrent(2, false), file.Current());
    }

    [Fact]
    public void A_push_after_a_recorded_pull_of_the_same_content_is_unchanged()
    {
        var file = NewFile();
        file.Record(Laptop, Repo, Text("a"), Now);
        file.RecordPulled(Desktop, Work, 1, Now);

        var recorded = file.Record(Desktop, Work, Text("a"), Now.AddMinutes(1), baseVersion: 1);

        Assert.Equal(new MemoryFileRecorded(MemoryFileChange.Unchanged, 1), recorded);
        Assert.Single(file.Copies, c => c.MachineId == Desktop);
    }
}
