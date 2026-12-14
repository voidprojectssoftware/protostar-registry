using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Protostar.Registry.Api.Identity;
using Protostar.Registry.Api.Skills;

namespace Protostar.Registry.Api.Configurations;

/// <summary>EF mapping for the named <see cref="Configuration"/> aggregate root.</summary>
public sealed class ConfigurationConfiguration : IEntityTypeConfiguration<Configuration>
{
    public void Configure(EntityTypeBuilder<Configuration> builder)
    {
        builder.ToTable("Configurations");
        builder.HasKey(c => c.Id);
        builder.Property(c => c.Harness).HasMaxLength(64).IsRequired();
        builder.Property(c => c.Name).HasMaxLength(Configuration.MaxNameLength).IsRequired();
        builder.Property(c => c.CurrentDocumentHash)
            .HasConversion(hash => hash!.Value, value => Sha256Hash.FromTrusted(value));

        // One configuration per name; two creates or a create and a rename racing are decided here.
        builder.HasIndex(c => new { c.CreatorId, c.Harness, c.Name }).IsUnique();

        builder.HasOne<User>().WithMany().HasForeignKey(c => c.CreatorId).OnDelete(DeleteBehavior.Cascade);

        builder.HasMany(c => c.Versions).WithOne().HasForeignKey(v => v.ConfigurationId).OnDelete(DeleteBehavior.Cascade);
        builder.Navigation(c => c.Versions).UsePropertyAccessMode(PropertyAccessMode.Field);
    }
}

/// <summary>EF mapping for <see cref="ConfigurationVersion"/>, a child of the named configuration aggregate.</summary>
public sealed class ConfigurationVersionConfiguration : IEntityTypeConfiguration<ConfigurationVersion>
{
    public void Configure(EntityTypeBuilder<ConfigurationVersion> builder)
    {
        builder.HasKey(v => v.Id);
        // Two pushes racing for the same next number: one saves, the other is decided by VersionLine.AfterLostRace.
        builder.HasIndex(v => new { v.ConfigurationId, v.VersionNumber }).IsUnique();
        builder.Property(v => v.Harness).HasMaxLength(64).IsRequired();
        builder.Property(v => v.Document).HasColumnType("jsonb").IsRequired();
        builder.Property(v => v.DocumentHash)
            .HasConversion(hash => hash.Value, value => Sha256Hash.FromTrusted(value))
            .IsRequired();
        builder.Property(v => v.SourceMachineName).HasMaxLength(256);
        builder.Property(v => v.SourceOperatingSystem).HasMaxLength(32);
        builder.Ignore(v => v.Source);

        builder.HasMany(v => v.Files).WithOne().HasForeignKey(f => f.VersionId).OnDelete(DeleteBehavior.Cascade);
        builder.Navigation(v => v.Files).UsePropertyAccessMode(PropertyAccessMode.Field);
    }
}

/// <summary>EF mapping for <see cref="ConfigurationVersionFile"/>, the bytes of a named configuration's file entries.</summary>
public sealed class ConfigurationVersionFileConfiguration : IEntityTypeConfiguration<ConfigurationVersionFile>
{
    public void Configure(EntityTypeBuilder<ConfigurationVersionFile> builder)
    {
        builder.ToTable("ConfigurationVersionFiles");
        builder.HasKey(f => new { f.VersionId, f.Key });
        builder.Property(f => f.Key).HasMaxLength(ConfigurationDocument.MaxKeyLength);
        builder.Property(f => f.Content).IsRequired();
    }
}

/// <summary>EF mapping for <see cref="ConfigurationTombstone"/>.</summary>
public sealed class ConfigurationTombstoneConfiguration : IEntityTypeConfiguration<ConfigurationTombstone>
{
    public void Configure(EntityTypeBuilder<ConfigurationTombstone> builder)
    {
        builder.HasKey(t => t.Id);
        builder.Property(t => t.Harness).HasMaxLength(64).IsRequired();
        builder.Property(t => t.Name).HasMaxLength(Configuration.MaxNameLength).IsRequired();
        builder.Property(t => t.RenamedTo).HasMaxLength(Configuration.MaxNameLength);

        // One tombstone per removed name, as for agents.
        builder.HasIndex(t => new { t.CreatorId, t.Harness, t.Name }).IsUnique();
        builder.HasOne<User>().WithMany().HasForeignKey(t => t.CreatorId).OnDelete(DeleteBehavior.Cascade);
    }
}
