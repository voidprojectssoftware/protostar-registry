using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Protostar.Registry.Api.Common;
using Protostar.Registry.Api.Skills;

namespace Protostar.Registry.Api.Identity;

/// <summary>EF mapping for <see cref="AccessToken"/>.</summary>
public sealed class AccessTokenConfiguration : IEntityTypeConfiguration<AccessToken>
{
    public void Configure(EntityTypeBuilder<AccessToken> builder)
    {
        builder.HasKey(t => t.Id);
        builder.Property(t => t.Id).ValueGeneratedNever();
        builder.Property(t => t.Name).HasMaxLength(PlainName.MaxLength).IsRequired();
        builder.Property(t => t.Hash)
            .HasConversion(h => h.Value, v => Sha256Hash.FromTrusted(v))
            .HasMaxLength(64)
            .IsRequired();
        builder.HasIndex(t => t.Hash).IsUnique();

        // One unrevoked token per name. An expired one holds its name until the next create revokes it (AccessTokenService).
        builder.HasIndex(t => new { t.OwnerId, t.Name }).IsUnique().HasFilter("\"RevokedAt\" IS NULL");
        builder.HasOne<User>().WithMany().HasForeignKey(t => t.OwnerId).OnDelete(DeleteBehavior.Cascade);
    }
}
