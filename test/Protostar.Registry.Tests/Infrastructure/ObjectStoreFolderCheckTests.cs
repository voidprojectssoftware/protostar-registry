using Protostar.Registry.Api.Infrastructure;
using Xunit;

namespace Protostar.Registry.Tests.Infrastructure;

/// <summary>Contract tests for <see cref="ObjectStoreFolderCheck.Judge"/>: when the filesystem object store may start on a folder.</summary>
public sealed class ObjectStoreFolderCheckTests
{
    private static readonly Guid Ours = Guid.NewGuid();
    private static readonly Guid Theirs = Guid.NewGuid();

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void A_folder_whose_marker_holds_the_recorded_id_is_recognised_whatever_either_holds(bool blobs, bool chunks) =>
        Assert.Equal(ObjectStoreFolderVerdict.Recognised, ObjectStoreFolderCheck.Judge(Ours, Ours, blobs, chunks));

    [Fact]
    public void An_empty_folder_beside_an_empty_database_is_a_new_install() =>
        Assert.Equal(ObjectStoreFolderVerdict.NewInstall, ObjectStoreFolderCheck.Judge(null, null, false, false));

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void A_folder_and_database_with_neither_id_but_content_are_refused_as_unmarked(bool blobs, bool chunks) =>
        Assert.Equal(ObjectStoreFolderVerdict.MarkerMissing, ObjectStoreFolderCheck.Judge(null, null, blobs, chunks));

    [Fact]
    public void An_empty_folder_with_no_marker_beside_a_database_with_sessions_is_refused_as_unmarked() =>
        Assert.Equal(ObjectStoreFolderVerdict.MarkerMissing, ObjectStoreFolderCheck.Judge(Ours, null, false, true));

    [Fact]
    public void Another_database_s_folder_is_refused_as_foreign() =>
        Assert.Equal(ObjectStoreFolderVerdict.MarkerForeign, ObjectStoreFolderCheck.Judge(Ours, Theirs, true, true));

    [Fact]
    public void A_marked_folder_with_blobs_beside_a_database_that_recorded_none_is_refused_as_foreign() =>
        Assert.Equal(ObjectStoreFolderVerdict.MarkerForeign, ObjectStoreFolderCheck.Judge(null, Theirs, true, false));

    [Theory]
    [InlineData(null)]
    [InlineData("theirs")]
    public void An_empty_folder_beside_an_empty_database_that_recorded_no_folder_is_a_new_install_whatever_its_marker(string? marker) =>
        Assert.Equal(
            ObjectStoreFolderVerdict.NewInstall,
            ObjectStoreFolderCheck.Judge(null, marker is null ? null : Theirs, false, false));

    [Fact]
    public void An_empty_unmarked_folder_beside_a_database_that_recorded_one_is_refused_even_with_no_sessions() =>
        Assert.Equal(ObjectStoreFolderVerdict.MarkerMissing, ObjectStoreFolderCheck.Judge(Ours, null, false, false));

    [Fact]
    public void An_empty_folder_with_another_marker_beside_a_database_that_recorded_one_is_refused_even_with_no_sessions() =>
        Assert.Equal(ObjectStoreFolderVerdict.MarkerForeign, ObjectStoreFolderCheck.Judge(Ours, Theirs, false, false));
}
