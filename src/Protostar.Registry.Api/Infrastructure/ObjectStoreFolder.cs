using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Protostar.Registry.Api.Infrastructure;

/// <summary>Which folder this database's blobs are in, for the <c>filesystem</c> object store: the id that folder's store marker holds.</summary>
/// <remarks>
/// One row at most. The marker is a hidden file at the root of <see cref="ObjectStoreOptions.Root"/>
/// (<see cref="ObjectStoreFolderCheck.MarkerName"/>); the registry starts only when it holds this id, unless the folder and the
/// database are both new (<see cref="ObjectStoreFolderCheck"/>, ADR 0013). Nothing records it for the <c>s3</c> provider.
/// </remarks>
public sealed class ObjectStoreFolder
{
    /// <summary>The key of the one row.</summary>
    public const int OnlyId = 1;

    private ObjectStoreFolder()
    {
    }

    public int Id { get; private set; }

    /// <summary>The id the folder's marker holds.</summary>
    public Guid StoreId { get; private set; }

    /// <summary>When this database took the folder as its own: a new install, or an operator adopting it.</summary>
    public DateTimeOffset RecordedAt { get; private set; }

    internal static ObjectStoreFolder Record(Guid storeId, DateTimeOffset now) => new() { Id = OnlyId, StoreId = storeId, RecordedAt = now };

    /// <summary>Takes another folder as this database's own, as the operator asked.</summary>
    internal void Adopt(Guid storeId, DateTimeOffset now)
    {
        StoreId = storeId;
        RecordedAt = now;
    }
}

/// <summary>EF mapping for <see cref="ObjectStoreFolder"/>.</summary>
public sealed class ObjectStoreFolderConfiguration : IEntityTypeConfiguration<ObjectStoreFolder>
{
    public void Configure(EntityTypeBuilder<ObjectStoreFolder> builder)
    {
        builder.HasKey(f => f.Id);
        builder.Property(f => f.Id).ValueGeneratedNever();

        // A second row would be a second folder, which no registry has.
        builder.ToTable(t => t.HasCheckConstraint("CK_ObjectStoreFolders_OnlyOne", $"\"Id\" = {ObjectStoreFolder.OnlyId}"));
    }
}
