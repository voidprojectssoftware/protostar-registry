using System.Text;
using Protostar.Registry.Api.Memory;
using Protostar.Registry.Api.Skills;

namespace Protostar.Registry.Tests.Memory.Domain;

/// <summary>The contract of <see cref="MemoryFile.Delete"/> and <see cref="MemoryFile.Erase"/> (protostar-cli#164).</summary>
public sealed class MemoryFileDeleteTests
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.UnixEpoch;
    private static readonly Guid Laptop = Guid.NewGuid();
    private static readonly Guid Desktop = Guid.NewGuid();
    private static readonly Guid Spare = Guid.NewGuid();
    private const string Repo = "/home/me/src/repo";

    private static MemoryFile NewFile() => MemoryFile.Create(Guid.NewGuid(), Guid.NewGuid(), RelativePath.FromTrusted("notes.md"), T0);

    private static byte[] Text(string text) => Encoding.UTF8.GetBytes(text);

    private static DateTimeOffset At(int minutes) => T0.AddMinutes(minutes);

    // A note at version 2 on the laptop and the desktop, version 1 kept.
    private static MemoryFile TwoVersions()
    {
        var file = NewFile();
        file.Record(Laptop, Repo, Text("a"), At(1));
        file.Record(Desktop, Repo, Text("a"), At(2));
        file.Record(Laptop, Repo, Text("b"), At(3), baseVersion: 1);
        file.Record(Desktop, Repo, Text("b"), At(4), baseVersion: 1);
        file.ClearDomainEvents();
        return file;
    }

    [Fact]
    public void A_delete_keeps_every_version_and_makes_the_file_deleted_everywhere_at_its_current_version()
    {
        var file = TwoVersions();

        var change = file.Delete(At(5));

        Assert.Equal(MemoryFileChange.Deleted, change);
        Assert.Equal(new MemoryFileCurrent(2, true), file.Current());
        Assert.Equal([1, 2], file.Versions.Select(v => v.Number).Order());
        Assert.All(file.Copies, c => Assert.Null(c.DeletedAt));
        Assert.Single(file.DomainEvents);
    }

    [Fact]
    public void Deleting_a_deleted_file_changes_nothing()
    {
        var file = TwoVersions();
        file.Delete(At(5));
        file.ClearDomainEvents();

        Assert.Equal(MemoryFileChange.Unchanged, file.Delete(At(6)));
        Assert.Empty(file.DomainEvents);
    }

    [Fact]
    public void A_machine_sending_the_current_content_again_does_not_bring_a_deleted_file_back()
    {
        var file = TwoVersions();
        file.Delete(At(5));

        var recorded = file.Record(Desktop, Repo, Text("b"), At(6), baseVersion: 2);

        Assert.Equal(new MemoryFileRecorded(MemoryFileChange.Unchanged, 2), recorded);
        Assert.True(file.Current().DeletedEverywhere);
    }

    [Fact]
    public void A_machine_with_no_ledger_sending_an_old_version_does_not_bring_a_deleted_file_back()
    {
        var file = TwoVersions();
        file.Delete(At(5));

        var recorded = file.Record(Spare, "/elsewhere", Text("a"), At(6));

        Assert.Equal(new MemoryFileRecorded(MemoryFileChange.Unchanged, 1), recorded);
        Assert.Equal(new MemoryFileCurrent(2, true), file.Current());
        Assert.Equal(2, file.Versions.Count);
        Assert.DoesNotContain(file.Copies, c => c.MachineId == Spare);
    }

    [Fact]
    public void New_content_from_any_machine_brings_a_deleted_file_back_as_the_next_version()
    {
        var file = TwoVersions();
        file.Delete(At(5));

        var recorded = file.Record(Desktop, Repo, Text("c"), At(6), baseVersion: 2);

        Assert.Equal(new MemoryFileRecorded(MemoryFileChange.Versioned, 3), recorded);
        Assert.Null(file.DeletedAt);
        Assert.Equal(new MemoryFileCurrent(3, false), file.Current());
    }

    [Fact]
    public void An_edit_from_the_version_it_was_deleted_at_brings_a_deleted_file_back()
    {
        var file = TwoVersions();
        file.Delete(At(5));

        var written = file.Write(Laptop, Text("c"), 2, At(6));

        Assert.Equal(new MemoryFileRecorded(MemoryFileChange.Versioned, 3), written);
        Assert.Equal(new MemoryFileCurrent(3, false), file.Current());
    }

    [Fact]
    public void A_deleted_file_can_be_created_again_and_continues_its_numbers()
    {
        var file = TwoVersions();
        file.Delete(At(5));

        var written = file.Write(Laptop, Text("fresh"), null, At(6));

        Assert.Equal(new MemoryFileRecorded(MemoryFileChange.Versioned, 3), written);
        Assert.False(file.Current().DeletedEverywhere);
    }

    [Fact]
    public void A_pull_of_a_deleted_file_is_not_recorded()
    {
        var file = TwoVersions();
        file.Delete(At(5));

        Assert.Equal(MemoryPulledChange.NotCurrent, file.RecordPulled(Spare, "/elsewhere", 2, At(6)));
    }

    [Fact]
    public void An_erase_removes_every_version_and_copy_and_keeps_only_the_hashes_and_the_numbers_used()
    {
        var file = TwoVersions();
        var hashes = file.Versions.Select(v => v.Sha256.Value).Order().ToList();

        var erased = file.Erase(At(5));

        Assert.Equal(2, erased);
        Assert.Empty(file.Versions);
        Assert.Empty(file.Copies);
        Assert.True(file.IsErased);
        Assert.NotNull(file.DeletedAt);
        Assert.Equal(2, file.ErasedThrough);
        Assert.Equal(hashes, file.ErasedHashes.Order());
        Assert.Single(file.DomainEvents);
    }

    [Fact]
    public void Erasing_an_erased_file_erases_nothing()
    {
        var file = TwoVersions();
        file.Erase(At(5));
        file.ClearDomainEvents();

        Assert.Equal(0, file.Erase(At(6)));
        Assert.Empty(file.DomainEvents);
    }

    [Fact]
    public void Every_push_of_an_erased_file_is_refused_and_records_nothing()
    {
        var file = TwoVersions();
        file.Erase(At(5));

        Assert.Equal(new MemoryFileRecorded(MemoryFileChange.Erased, null), file.Record(Spare, "/elsewhere", Text("a"), At(6)));
        Assert.Equal(new MemoryFileRecorded(MemoryFileChange.Erased, null), file.Record(Desktop, Repo, Text("brand new"), At(7), baseVersion: 2));
        Assert.Equal(new MemoryFileRecorded(MemoryFileChange.Erased, null), file.MarkDeleted(Laptop, Repo, At(8)));
        Assert.Empty(file.Versions);
        Assert.Empty(file.Copies);
    }

    [Fact]
    public void An_erased_file_cannot_be_edited()
    {
        var file = TwoVersions();
        file.Erase(At(5));

        Assert.Throws<MemoryFileErasedException>(() => file.Write(Laptop, Text("c"), 2, At(6)));
    }

    [Fact]
    public void An_erased_file_created_again_is_numbered_after_the_erased_versions()
    {
        var file = TwoVersions();
        file.Erase(At(5));

        var written = file.Write(Laptop, Text("clean"), null, At(6));

        Assert.Equal(new MemoryFileRecorded(MemoryFileChange.Created, 3), written);
        Assert.False(file.IsErased);
        Assert.Null(file.DeletedAt);
        Assert.Equal(new MemoryFileCurrent(3, false), file.Current());
    }

    [Fact]
    public void Erased_content_is_refused_even_after_the_file_is_created_again()
    {
        var file = TwoVersions();
        file.Erase(At(5));
        file.Write(Laptop, Text("clean"), null, At(6));

        Assert.Equal(new MemoryFileRecorded(MemoryFileChange.Erased, null), file.Record(Spare, "/elsewhere", Text("a"), At(7)));
        Assert.Equal(new MemoryFileRecorded(MemoryFileChange.Versioned, 4), file.Record(Desktop, Repo, Text("edited"), At(8), baseVersion: 3));
    }

    [Fact]
    public void The_current_version_of_an_erased_file_is_not_asked()
    {
        var file = TwoVersions();
        file.Erase(At(5));

        Assert.Throws<InvalidOperationException>(() => file.Current());
    }
}
