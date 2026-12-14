using System.Text;
using Protostar.Registry.Api.Memory;
using Protostar.Registry.Api.Skills;
using Xunit;

namespace Protostar.Registry.Tests.Memory.Domain;

/// <summary>Contract tests for moving a stand-in's memory file to the project that replaced it (ADR 0008).</summary>
public sealed class MemoryFileStandInTests
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.UnixEpoch;
    private static readonly Guid Owner = Guid.NewGuid();
    private static readonly Guid Laptop = Guid.NewGuid();
    private static readonly Guid Desktop = Guid.NewGuid();
    private const string HarnessName = "-home-me-src-zoe";
    private const string Checkout = "/home/me/src/zoe";
    private const string DesktopCheckout = "/home/me/work/zoe";

    private static MemoryFile NewFile(Guid? project = null) => MemoryFile.Create(Owner, project ?? Guid.NewGuid(), RelativePath.FromTrusted("MEMORY.md"), T0);

    private static byte[] Text(string text) => Encoding.UTF8.GetBytes(text);

    private static DateTimeOffset At(int minutes) => T0.AddMinutes(minutes);

    private static string Read(MemoryFile file, int version) => Encoding.UTF8.GetString(file.Versions.Single(v => v.Number == version).Content);

    [Fact]
    public void Moving_a_file_to_the_replacement_keeps_its_versions_and_copies()
    {
        var file = NewFile();
        file.Record(Laptop, HarnessName, Text("a"), At(1));
        file.Record(Laptop, HarnessName, Text("b"), At(2), baseVersion: 1);
        var replacement = Guid.NewGuid();
        file.ClearDomainEvents();

        file.MoveTo(replacement, At(3));

        Assert.Equal(replacement, file.ProjectId);
        Assert.Equal([1, 2], file.Versions.Select(v => v.Number).Order());
        Assert.Equal((HarnessName, 2), (Assert.Single(file.Copies).Folder, file.Copies.Single().VersionNumber));
        Assert.Single(file.DomainEvents);
    }

    [Fact]
    public void Moving_a_file_keeps_its_id()
    {
        var file = NewFile();
        file.Record(Laptop, HarnessName, Text("a"), At(1));
        var id = file.Id;

        file.MoveTo(Guid.NewGuid(), At(2));

        Assert.Equal(id, file.Id);
        Assert.Empty(file.AbsorbedIds);
    }

    [Fact]
    public void Absorbing_keeps_this_files_id_and_takes_the_other_files_id_and_the_ids_it_had_absorbed()
    {
        var earlier = NewFile();
        earlier.Record(Laptop, HarnessName, Text("earliest"), At(1));
        var standIn = NewFile();
        standIn.Record(Laptop, HarnessName, Text("laptop"), At(2));
        standIn.Absorb(earlier, At(3));
        var real = NewFile();
        real.Record(Desktop, DesktopCheckout, Text("desktop"), At(4));
        var id = real.Id;

        real.Absorb(standIn, At(5));

        Assert.Equal(id, real.Id);
        Assert.Equal([standIn.Id, earlier.Id], real.AbsorbedIds);
    }

    [Fact]
    public void An_erased_file_takes_in_nothing_but_the_other_files_id()
    {
        var real = NewFile();
        real.Record(Desktop, DesktopCheckout, Text("desktop"), At(1));
        real.Erase(At(2));
        var standIn = NewFile();
        standIn.Record(Laptop, HarnessName, Text("laptop"), At(3));

        real.Absorb(standIn, At(4));

        Assert.Empty(real.Versions);
        Assert.Equal([standIn.Id], real.AbsorbedIds);
    }

    [Fact]
    public void Absorbing_appends_the_other_files_new_content_after_this_files_versions_and_renumbers_its_bases()
    {
        var real = NewFile();
        real.Record(Desktop, DesktopCheckout, Text("shared"), At(1));
        real.Record(Desktop, DesktopCheckout, Text("desktop"), At(2), baseVersion: 1);
        var standIn = NewFile();
        standIn.Record(Laptop, HarnessName, Text("laptop 1"), At(3));
        standIn.Record(Laptop, HarnessName, Text("shared"), At(4), baseVersion: 1);
        standIn.Record(Laptop, HarnessName, Text("laptop 3"), At(5), baseVersion: 2);

        var numbers = real.Absorb(standIn, At(6));

        Assert.Equal(new Dictionary<int, int> { [1] = 3, [2] = 1, [3] = 4 }, numbers);
        Assert.Equal(["shared", "desktop", "laptop 1", "laptop 3"], real.Versions.OrderBy(v => v.Number).Select(v => Read(real, v.Number)));
        Assert.Equal([null, 1, null, 1], real.Versions.OrderBy(v => v.Number).Select(v => v.BaseNumber));
        var taken = real.Versions.Single(v => v.Number == 4);
        Assert.Equal((Laptop, At(5)), (taken.MachineId, taken.CreatedAt));
    }

    [Fact]
    public void Absorbing_brings_the_other_files_copies_at_their_renumbered_versions_and_the_copy_changed_last_is_current()
    {
        var real = NewFile();
        real.Record(Desktop, DesktopCheckout, Text("desktop"), At(1));
        var standIn = NewFile();
        standIn.Record(Laptop, HarnessName, Text("laptop"), At(2));

        real.Absorb(standIn, At(3));

        Assert.Equal(
            [(Desktop, DesktopCheckout, 1), (Laptop, HarnessName, 2)],
            real.Copies.OrderBy(c => c.UpdatedAt).Select(c => (c.MachineId, c.Folder, c.VersionNumber)));
        Assert.Equal(new MemoryFileCurrent(2, false), real.Current());
    }

    [Fact]
    public void An_older_stand_in_copy_leaves_the_newer_edit_current()
    {
        var standIn = NewFile();
        standIn.Record(Laptop, HarnessName, Text("laptop"), At(1));
        var real = NewFile();
        real.Record(Desktop, DesktopCheckout, Text("desktop"), At(2));

        real.Absorb(standIn, At(3));

        Assert.Equal(new MemoryFileCurrent(1, false), real.Current());
        Assert.Equal(2, real.Versions.Count);
    }

    [Fact]
    public void Absorbing_keeps_the_later_of_two_copies_for_the_same_machine_and_folder()
    {
        var real = NewFile();
        real.Record(Laptop, HarnessName, Text("old"), At(1));
        var standIn = NewFile();
        standIn.Record(Laptop, HarnessName, Text("new"), At(2));

        real.Absorb(standIn, At(3));

        var copy = Assert.Single(real.Copies);
        Assert.Equal((2, At(2)), (copy.VersionNumber, copy.UpdatedAt));
    }

    [Fact]
    public void Content_erased_from_this_file_is_never_taken_in_and_an_erased_file_takes_nothing()
    {
        var real = NewFile();
        real.Record(Desktop, DesktopCheckout, Text("secret"), At(1));
        real.Erase(At(2));
        var standIn = NewFile();
        standIn.Record(Laptop, HarnessName, Text("secret"), At(3));
        standIn.Record(Laptop, HarnessName, Text("other"), At(4));

        var numbers = real.Absorb(standIn, At(5));

        Assert.Empty(numbers);
        Assert.Empty(real.Versions);
        Assert.True(real.IsErased);
    }

    [Fact]
    public void Content_erased_from_the_stand_in_stays_refused_here()
    {
        var real = NewFile();
        real.Record(Desktop, DesktopCheckout, Text("desktop"), At(1));
        var standIn = NewFile();
        standIn.Record(Laptop, HarnessName, Text("secret"), At(2));
        standIn.Erase(At(3));

        real.Absorb(standIn, At(4));

        Assert.Equal(MemoryFileChange.Erased, real.Record(Laptop, Checkout, Text("secret"), At(5)).Change);
        Assert.Single(real.Versions);
    }

    [Fact]
    public void New_content_brings_a_file_deleted_from_the_registry_back()
    {
        var real = NewFile();
        real.Record(Desktop, DesktopCheckout, Text("desktop"), At(1));
        real.Delete(At(2));
        var standIn = NewFile();
        standIn.Record(Laptop, HarnessName, Text("laptop"), At(3));

        real.Absorb(standIn, At(4));

        Assert.Null(real.DeletedAt);
        Assert.Equal(new MemoryFileCurrent(2, false), real.Current());
    }

    [Fact]
    public void Old_content_leaves_a_deleted_file_deleted_and_brings_no_copy()
    {
        var real = NewFile();
        real.Record(Desktop, DesktopCheckout, Text("same"), At(1));
        real.Delete(At(2));
        var standIn = NewFile();
        standIn.Record(Laptop, HarnessName, Text("same"), At(3));

        real.Absorb(standIn, At(4));

        Assert.NotNull(real.DeletedAt);
        Assert.Equal(Desktop, Assert.Single(real.Copies).MachineId);
    }

    [Fact]
    public void A_stand_in_file_deleted_from_the_registry_gives_its_history_but_no_copy()
    {
        var real = NewFile();
        real.Record(Desktop, DesktopCheckout, Text("desktop"), At(1));
        var standIn = NewFile();
        standIn.Record(Laptop, HarnessName, Text("laptop"), At(2));
        standIn.Delete(At(3));

        real.Absorb(standIn, At(4));

        Assert.Equal(2, real.Versions.Count);
        Assert.Equal(new MemoryFileCurrent(1, false), real.Current());
    }

    [Fact]
    public void Only_another_file_of_the_same_owner_and_path_can_be_absorbed()
    {
        var real = NewFile();
        var other = MemoryFile.Create(Owner, Guid.NewGuid(), RelativePath.FromTrusted("port.md"), T0);
        var stranger = MemoryFile.Create(Guid.NewGuid(), Guid.NewGuid(), RelativePath.FromTrusted("MEMORY.md"), T0);

        Assert.Throws<InvalidOperationException>(() => real.Absorb(real, T0));
        Assert.Throws<InvalidOperationException>(() => real.Absorb(other, T0));
        Assert.Throws<InvalidOperationException>(() => real.Absorb(stranger, T0));
    }

    [Fact]
    public void Refiling_a_copy_files_it_under_the_checkout_without_changing_what_it_says()
    {
        var file = NewFile();
        file.Record(Laptop, HarnessName, Text("a"), At(1));

        Assert.True(file.RefileCopy(Laptop, HarnessName, Checkout));

        var copy = Assert.Single(file.Copies);
        Assert.Equal((Checkout, 1, At(1)), (copy.Folder, copy.VersionNumber, copy.UpdatedAt));
        Assert.False(file.RefileCopy(Laptop, HarnessName, Checkout));
        Assert.False(file.RefileCopy(Desktop, Checkout, "/elsewhere"));
    }

    [Fact]
    public void Refiling_onto_a_copy_already_there_keeps_the_one_changed_last()
    {
        var newer = NewFile();
        newer.Record(Laptop, Checkout, Text("a"), At(1));
        newer.Record(Laptop, HarnessName, Text("b"), At(2));
        var older = NewFile();
        older.Record(Laptop, HarnessName, Text("a"), At(1));
        older.Record(Laptop, Checkout, Text("b"), At(2));

        newer.RefileCopy(Laptop, HarnessName, Checkout);
        older.RefileCopy(Laptop, HarnessName, Checkout);

        Assert.Equal((Checkout, 2, At(2)), (Assert.Single(newer.Copies).Folder, newer.Copies.Single().VersionNumber, newer.Copies.Single().UpdatedAt));
        Assert.Equal((Checkout, 2, At(2)), (Assert.Single(older.Copies).Folder, older.Copies.Single().VersionNumber, older.Copies.Single().UpdatedAt));
    }
}
