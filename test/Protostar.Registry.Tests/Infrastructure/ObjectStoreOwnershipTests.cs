using Protostar.Registry.Api.Infrastructure;
using Xunit;

namespace Protostar.Registry.Tests.Infrastructure;

/// <summary>Contract tests for <see cref="ObjectStoreOwnership.Judge"/>: when the registry may start on a folder or a bucket.</summary>
public sealed class ObjectStoreOwnershipTests
{
    private static readonly Guid Ours = Guid.NewGuid();
    private static readonly Guid Theirs = Guid.NewGuid();
    private static readonly ObjectStoreEvidence Nothing = new(StoreHasBlobs: false, Sampled: 0, Found: 0);
    private static readonly ObjectStoreEvidence OnlyBlobs = new(StoreHasBlobs: true, Sampled: 0, Found: 0);
    private static readonly ObjectStoreEvidence AllThere = new(StoreHasBlobs: true, Sampled: 10, Found: 10);

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void A_store_whose_marker_holds_the_recorded_id_is_recognised(bool hadMarker, bool folder) =>
        Assert.Equal(ObjectStoreVerdict.Recognised, ObjectStoreOwnership.Judge(Ours, Ours, hadMarker, Nothing, folder));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void An_empty_store_beside_an_empty_database_is_a_new_install(bool folder) =>
        Assert.Equal(ObjectStoreVerdict.NewInstall, ObjectStoreOwnership.Judge(null, null, false, Nothing, folder));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_first_start_that_recorded_an_id_and_died_before_the_marker_is_judged_as_a_first_start_again(bool folder)
    {
        Assert.Equal(ObjectStoreVerdict.NewInstall, ObjectStoreOwnership.Judge(Ours, null, false, Nothing, folder));
        Assert.Equal(ObjectStoreVerdict.BelongsTogether, ObjectStoreOwnership.Judge(Ours, null, false, AllThere, folder));
        Assert.Equal(ObjectStoreVerdict.MarkerMissing, ObjectStoreOwnership.Judge(Ours, null, false, OnlyBlobs, folder));
        Assert.Equal(ObjectStoreVerdict.MarkerForeign, ObjectStoreOwnership.Judge(Ours, Theirs, false, Nothing, folder));
    }

    [Theory]
    [InlineData(10, 10, true)]
    [InlineData(10, 6, true)]
    [InlineData(10, 5, false)]
    [InlineData(10, 0, false)]
    [InlineData(3, 2, true)]
    [InlineData(2, 1, false)]
    [InlineData(1, 1, true)]
    [InlineData(1, 0, false)]
    public void An_unmarked_store_belongs_to_a_database_when_it_holds_more_than_half_of_the_blobs_checked(int sampled, int found, bool belongs) =>
        Assert.Equal(
            belongs ? ObjectStoreVerdict.BelongsTogether : ObjectStoreVerdict.MarkerMissing,
            ObjectStoreOwnership.Judge(null, null, false, new ObjectStoreEvidence(found > 0, sampled, found), folder: false));

    [Fact]
    public void An_unmarked_store_with_blobs_beside_a_database_that_references_none_is_refused() =>
        Assert.Equal(ObjectStoreVerdict.MarkerMissing, ObjectStoreOwnership.Judge(null, null, false, OnlyBlobs, folder: false));

    [Fact]
    public void A_database_that_has_had_a_marked_store_refuses_an_unmarked_one_whatever_either_holds()
    {
        Assert.Equal(ObjectStoreVerdict.MarkerMissing, ObjectStoreOwnership.Judge(Ours, null, true, Nothing, folder: true));
        Assert.Equal(ObjectStoreVerdict.MarkerMissing, ObjectStoreOwnership.Judge(Ours, null, true, Nothing, folder: false));
        Assert.Equal(ObjectStoreVerdict.MarkerMissing, ObjectStoreOwnership.Judge(Ours, null, true, AllThere, folder: false));
    }

    [Fact]
    public void A_marker_this_database_did_not_record_is_foreign_even_when_the_content_matches()
    {
        Assert.Equal(ObjectStoreVerdict.MarkerForeign, ObjectStoreOwnership.Judge(Ours, Theirs, true, AllThere, folder: false));
        Assert.Equal(ObjectStoreVerdict.MarkerForeign, ObjectStoreOwnership.Judge(null, Theirs, false, AllThere, folder: false));
        Assert.Equal(ObjectStoreVerdict.MarkerForeign, ObjectStoreOwnership.Judge(null, Theirs, false, OnlyBlobs, folder: true));
    }

    [Fact]
    public void An_empty_store_that_kept_a_marker_is_a_new_install_for_a_folder_and_foreign_for_a_bucket()
    {
        Assert.Equal(ObjectStoreVerdict.NewInstall, ObjectStoreOwnership.Judge(null, Theirs, false, Nothing, folder: true));
        Assert.Equal(ObjectStoreVerdict.MarkerForeign, ObjectStoreOwnership.Judge(null, Theirs, false, Nothing, folder: false));
    }
}
