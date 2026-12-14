using System.Text;
using Protostar.Registry.Api.Memory;
using Protostar.Registry.Api.Skills;
using Xunit;

namespace Protostar.Registry.Tests.Memory.Domain;

/// <summary>Contract tests for which memory files are a folder's alone, so a link takes them from a shared project (registry#160).</summary>
public sealed class MemoryFileLinkTests
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.UnixEpoch;
    private static readonly Guid Laptop = Guid.NewGuid();
    private static readonly Guid Desktop = Guid.NewGuid();
    private const string Checkout = "/home/me/src/zoe";

    private static MemoryFile NewFile() => MemoryFile.Create(Guid.NewGuid(), Guid.NewGuid(), RelativePath.FromTrusted("notes.md"), T0);

    private static byte[] Text(string text) => Encoding.UTF8.GetBytes(text);

    [Fact]
    public void A_file_only_one_folder_sent_is_held_only_by_that_folder()
    {
        var file = NewFile();
        file.Record(Laptop, Checkout, Text("a"), T0);

        Assert.True(file.HeldOnlyBy(Laptop, Checkout));
        Assert.False(file.HeldOnlyBy(Desktop, Checkout));
        Assert.False(file.HeldOnlyBy(Laptop, "/home/me/other"));
    }

    [Fact]
    public void A_file_another_folder_holds_or_deleted_is_not_one_folders_alone()
    {
        var pulled = NewFile();
        pulled.Record(Laptop, Checkout, Text("a"), T0);
        pulled.RecordPulled(Desktop, Checkout, 1, T0.AddMinutes(1));
        var deletedElsewhere = NewFile();
        deletedElsewhere.Record(Laptop, Checkout, Text("a"), T0);
        deletedElsewhere.MarkDeleted(Desktop, Checkout, T0.AddMinutes(1));

        Assert.False(pulled.HeldOnlyBy(Laptop, Checkout));
        Assert.False(deletedElsewhere.HeldOnlyBy(Laptop, Checkout));
    }

    [Fact]
    public void A_file_only_ever_written_is_no_folders()
    {
        var file = NewFile();
        file.Write(Laptop, Text("a"), null, T0);

        Assert.False(file.HeldOnlyBy(Laptop, Checkout));
    }
}
