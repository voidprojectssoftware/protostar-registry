using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Protostar.Registry.Api.Identity;
using Protostar.Registry.Api.Sessions;
using Protostar.Registry.Api.Skills;

namespace Protostar.Registry.Api.Configurations;

/// <summary>EF mapping for the <see cref="MachineSnapshot"/> aggregate root.</summary>
public sealed class MachineSnapshotConfiguration : IEntityTypeConfiguration<MachineSnapshot>
{
    public void Configure(EntityTypeBuilder<MachineSnapshot> builder)
    {
        builder.HasKey(s => s.Id);
        builder.Property(s => s.Harness).HasMaxLength(64).IsRequired();
        builder.Property(s => s.CurrentDocumentHash)
            .HasConversion(hash => hash!.Value, value => Sha256Hash.FromTrusted(value));

        // One snapshot per machine and harness; two first pushes racing are decided here.
        builder.HasIndex(s => new { s.OwnerId, s.MachineId, s.Harness }).IsUnique();

        builder.HasOne<User>().WithMany().HasForeignKey(s => s.OwnerId).OnDelete(DeleteBehavior.Cascade);

        // A machine's id is unique per owner only. Deleting a snapshot never deletes its machine.
        builder.HasOne<Machine>().WithMany().HasForeignKey(s => new { s.OwnerId, s.MachineId }).OnDelete(DeleteBehavior.Restrict);

        builder.HasMany(s => s.Versions).WithOne().HasForeignKey(v => v.SnapshotId).OnDelete(DeleteBehavior.Cascade);
        builder.Navigation(s => s.Versions).UsePropertyAccessMode(PropertyAccessMode.Field);
    }
}

/// <summary>EF mapping for <see cref="MachineSnapshotVersion"/>, a child of the snapshot aggregate.</summary>
public sealed class MachineSnapshotVersionConfiguration : IEntityTypeConfiguration<MachineSnapshotVersion>
{
    public void Configure(EntityTypeBuilder<MachineSnapshotVersion> builder)
    {
        builder.HasKey(v => v.Id);
        // Two pushes racing for the same next number: one saves, the other retries (SnapshotService).
        builder.HasIndex(v => new { v.SnapshotId, v.VersionNumber }).IsUnique();
        builder.Property(v => v.Harness).HasMaxLength(64).IsRequired();
        builder.Property(v => v.Document).HasColumnType("jsonb").IsRequired();
        builder.Property(v => v.DocumentHash)
            .HasConversion(hash => hash.Value, value => Sha256Hash.FromTrusted(value))
            .IsRequired();

        builder.HasMany(v => v.Files).WithOne().HasForeignKey(f => f.VersionId).OnDelete(DeleteBehavior.Cascade);
        builder.Navigation(v => v.Files).UsePropertyAccessMode(PropertyAccessMode.Field);
    }
}

/// <summary>EF mapping for <see cref="ConfigurationFile"/>, the bytes of a document's file entries.</summary>
public sealed class ConfigurationFileConfiguration : IEntityTypeConfiguration<ConfigurationFile>
{
    public void Configure(EntityTypeBuilder<ConfigurationFile> builder)
    {
        builder.ToTable("ConfigurationFiles");
        builder.HasKey(f => new { f.VersionId, f.Key });
        builder.Property(f => f.Key).HasMaxLength(ConfigurationDocument.MaxKeyLength);
        builder.Property(f => f.Content).IsRequired();
    }
}
