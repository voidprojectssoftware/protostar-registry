using System.Text;
using Protostar.Registry.Api.Memory;
using Protostar.Registry.Api.Skills;

namespace Protostar.Registry.Tests.Memory.Domain;

/// <summary>The contract of <see cref="MemoryFile.Write"/> and how a written version is current.</summary>
public sealed class MemoryFileWriteTests
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.UnixEpoch;
    private static readonly Guid Laptop = Guid.NewGuid();
    private static readonly Guid Desktop = Guid.NewGuid();
    private const string Repo = "/home/me/src/repo";

    private static MemoryFile NewFile() => MemoryFile.Create(Guid.NewGuid(), Guid.NewGuid(), RelativePath.FromTrusted("notes.md"), T0);

    private static byte[] Text(string text) => Encoding.UTF8.GetBytes(text);

    private static DateTimeOffset At(int minutes) => T0.AddMinutes(minutes);

    [Fact]
    public void Creating_a_new_file_stores_version_1_and_makes_it_current_with_no_copy()
    {
        var file = NewFile();

        var written = file.Write(Laptop, Text("a"), null, At(1));

        Assert.Equal(new MemoryFileRecorded(MemoryFileChange.Created, 1), written);
        Assert.Empty(file.Copies);
        Assert.Equal(new MemoryFileCurrent(1, false), file.Current());
        Assert.Equal(Laptop, Assert.Single(file.Versions).MachineId);
    }

    [Fact]
    public void Creating_a_file_present_on_a_machine_is_refused_with_its_current_version()
    {
        var file = NewFile();
        file.Record(Laptop, Repo, Text("a"), At(1));

        var refused = Assert.Throws<MemoryWriteRefusedException>(() => file.Write(Desktop, Text("b"), null, At(2)));

        Assert.True(refused.Exists);
        Assert.Equal(1, refused.CurrentVersion);
        Assert.Single(file.Versions);
    }

    [Fact]
    public void Creating_a_file_deleted_everywhere_continues_its_version_numbers()
    {
        var file = NewFile();
        file.Record(Laptop, Repo, Text("a"), At(1));
        file.MarkDeleted(Laptop, Repo, At(2));

        var written = file.Write(Desktop, Text("b"), null, At(3));

        Assert.Equal(new MemoryFileRecorded(MemoryFileChange.Versioned, 2), written);
        Assert.Equal(new MemoryFileCurrent(2, false), file.Current());
    }

    [Fact]
    public void An_edit_from_the_current_version_becomes_current_and_keeps_it_as_its_base()
    {
        var file = NewFile();
        file.Record(Laptop, Repo, Text("a"), At(1));

        var written = file.Write(Desktop, Text("b"), 1, At(2));

        Assert.Equal(new MemoryFileRecorded(MemoryFileChange.Versioned, 2), written);
        Assert.Equal(new MemoryFileCurrent(2, false), file.Current());
        Assert.Equal(1, file.Versions.Single(v => v.Number == 2).BaseNumber);
    }

    [Fact]
    public void An_edit_from_an_older_version_is_refused_as_stale_and_stores_nothing()
    {
        var file = NewFile();
        file.Record(Laptop, Repo, Text("a"), At(1));
        file.Write(Desktop, Text("b"), 1, At(2));
        file.ClearDomainEvents();

        var refused = Assert.Throws<MemoryWriteRefusedException>(() => file.Write(Laptop, Text("c"), 1, At(3)));

        Assert.False(refused.Exists);
        Assert.Equal(2, refused.CurrentVersion);
        Assert.Equal(2, file.Versions.Count);
        Assert.Empty(file.DomainEvents);
    }

    [Fact]
    public void An_edit_to_the_current_content_changes_nothing_whatever_its_base()
    {
        var file = NewFile();
        file.Record(Laptop, Repo, Text("a"), At(1));
        file.Write(Desktop, Text("b"), 1, At(2));
        file.ClearDomainEvents();

        var written = file.Write(Laptop, Text("b"), 1, At(3));

        Assert.Equal(new MemoryFileRecorded(MemoryFileChange.Unchanged, 2), written);
        Assert.Empty(file.DomainEvents);
    }

    [Fact]
    public void A_copy_changed_after_the_write_is_current_again()
    {
        var file = NewFile();
        file.Record(Laptop, Repo, Text("a"), At(1));
        file.Write(Desktop, Text("b"), 1, At(2));

        file.Record(Laptop, Repo, Text("c"), At(3), baseVersion: 1);

        Assert.Equal(new MemoryFileCurrent(3, false), file.Current());
    }

    [Fact]
    public void A_deletion_elsewhere_after_the_write_leaves_the_written_version_current_while_a_copy_is_present()
    {
        var file = NewFile();
        file.Record(Laptop, Repo, Text("a"), At(1));
        file.Record(Desktop, Repo, Text("a"), At(1));
        file.Write(Desktop, Text("b"), 1, At(2));

        file.MarkDeleted(Desktop, Repo, At(3));

        Assert.Equal(new MemoryFileCurrent(2, false), file.Current());
    }

    [Fact]
    public void A_written_file_is_deleted_everywhere_once_every_copy_is_deleted_after_the_write()
    {
        var file = NewFile();
        file.Write(Laptop, Text("a"), null, At(1));

        file.MarkDeleted(Laptop, Repo, At(2));

        Assert.Equal(new MemoryFileCurrent(1, true), file.Current());
    }

    [Fact]
    public void A_deletion_from_before_the_write_does_not_delete_the_written_version()
    {
        var file = NewFile();
        file.Record(Laptop, Repo, Text("a"), At(1));
        file.MarkDeleted(Laptop, Repo, At(2));

        file.Write(Desktop, Text("b"), null, At(3));

        Assert.False(file.Current().DeletedEverywhere);
    }

    [Fact]
    public void A_write_raises_memory_file_changed()
    {
        var file = NewFile();

        file.Write(Laptop, Text("a"), null, At(1));

        Assert.Single(file.DomainEvents.OfType<MemoryFileChanged>());
    }
}
