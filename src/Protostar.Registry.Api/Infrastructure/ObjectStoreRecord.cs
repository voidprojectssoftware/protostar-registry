using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Protostar.Registry.Api.Infrastructure;

/// <summary>Which folder or bucket this database's blobs are in: the id that store's marker holds.</summary>
/// <remarks>
/// One row at most. The marker is in the store itself (<see cref="IBlobStore.ReadMarkerAsync"/>); the registry starts only
/// when it holds this id, or when the two plainly belong together and the store has no marker yet
/// (<see cref="ObjectStoreOwnership"/>, ADR 0016). The table is called <c>ObjectStoreFolders</c> because it first held folders only.
/// </remarks>
public sealed class ObjectStoreRecord
{
    /// <summary>The key of the one row.</summary>
    public const int OnlyId = 1;

    private ObjectStoreRecord()
    {
    }

    public int Id { get; private set; }

    /// <summary>The id the store's marker holds, or is about to while <see cref="MarkedAt"/> is null.</summary>
    public Guid StoreId { get; private set; }

    /// <summary>The kind of store, a value of <see cref="ObjectStoreProviders"/>.</summary>
    /// <remarks>A registry that moved from a folder to a bucket has a row about the folder, which says nothing about the bucket.</remarks>
    public string Provider { get; private set; } = "";

    /// <summary>When this database chose the store: a first start on it, or an operator adopting it.</summary>
    public DateTimeOffset RecordedAt { get; private set; }

    /// <summary>When the store was seen to hold the marker, or <c>null</c> while that is not known.</summary>
    /// <remarks>
    /// The id is recorded first and the marker written second, so a start that dies in between leaves this null, and the next
    /// start knows that a missing marker means unfinished work and not a store that went away.
    /// </remarks>
    public DateTimeOffset? MarkedAt { get; private set; }

    internal static ObjectStoreRecord Claim(Guid storeId, string provider, DateTimeOffset now) =>
        new() { Id = OnlyId, StoreId = storeId, Provider = provider, RecordedAt = now };
}

/// <summary>EF mapping for <see cref="ObjectStoreRecord"/>.</summary>
public sealed class ObjectStoreRecordConfiguration : IEntityTypeConfiguration<ObjectStoreRecord>
{
    public void Configure(EntityTypeBuilder<ObjectStoreRecord> builder)
    {
        builder.HasKey(r => r.Id);
        builder.Property(r => r.Id).ValueGeneratedNever();

        // Rows from before the column, and any an older instance still inserts, are about folders.
        builder.Property(r => r.Provider).HasDefaultValue(ObjectStoreProviders.FileSystem);

        // A second row would be a second store, which no registry has.
        builder.ToTable("ObjectStoreFolders", t => t.HasCheckConstraint("CK_ObjectStoreFolders_OnlyOne", $"\"Id\" = {ObjectStoreRecord.OnlyId}"));
    }
}
