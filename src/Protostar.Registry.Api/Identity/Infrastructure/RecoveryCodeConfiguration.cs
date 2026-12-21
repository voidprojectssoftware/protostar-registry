using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Protostar.Registry.Api.Skills;

namespace Protostar.Registry.Api.Identity;

/// <summary>EF mapping for <see cref="RecoveryCode"/>.</summary>
public sealed class RecoveryCodeConfiguration : IEntityTypeConfiguration<RecoveryCode>
{
    public void Configure(EntityTypeBuilder<RecoveryCode> builder)
    {
        builder.HasKey(c => c.Id);
        builder.Property(c => c.Id).ValueGeneratedNever();
        builder.Property(c => c.Hash)
            .HasConversion(h => h.Value, v => Sha256Hash.FromTrusted(v))
            .HasMaxLength(64)
            .IsRequired();
        builder.HasIndex(c => c.Hash).IsUnique();
        builder.Property(c => c.Kind).HasConversion<string>().HasMaxLength(16);

        // What makes a code sign in once: of two saves that use it, only the first finds it unused.
        builder.Property(c => c.UsedAt).IsConcurrencyToken();

        builder.HasIndex(c => c.UserId);
        builder.HasOne<User>().WithMany().HasForeignKey(c => c.UserId).OnDelete(DeleteBehavior.Cascade);
    }
}
