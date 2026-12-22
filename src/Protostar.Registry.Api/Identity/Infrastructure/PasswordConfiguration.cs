using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Protostar.Registry.Api.Skills;

namespace Protostar.Registry.Api.Identity;

/// <summary>EF mapping for <see cref="Password"/>.</summary>
public sealed class PasswordConfiguration : IEntityTypeConfiguration<Password>
{
    public void Configure(EntityTypeBuilder<Password> builder)
    {
        builder.HasKey(p => p.Id);
        builder.Property(p => p.Id).ValueGeneratedNever();
        builder.Property(p => p.Hash)
            .HasConversion(h => h.Value, v => Sha256Hash.FromTrusted(v))
            .HasMaxLength(64)
            .IsRequired();
        // A password is looked up by its hash alone: there is no user name to go with it.
        builder.HasIndex(p => p.Hash).IsUnique();

        // One password an account.
        builder.HasIndex(p => p.UserId).IsUnique();
        builder.HasOne<User>().WithMany().HasForeignKey(p => p.UserId).OnDelete(DeleteBehavior.Cascade);
    }
}
