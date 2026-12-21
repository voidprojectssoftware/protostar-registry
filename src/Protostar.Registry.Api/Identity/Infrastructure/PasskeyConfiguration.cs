using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Protostar.Registry.Api.Identity;

/// <summary>EF mapping for <see cref="Passkey"/>.</summary>
public sealed class PasskeyConfiguration : IEntityTypeConfiguration<Passkey>
{
    public void Configure(EntityTypeBuilder<Passkey> builder)
    {
        builder.HasKey(p => p.Id);
        builder.Property(p => p.Id).ValueGeneratedNever();
        // WebAuthn's limit; what makes a credential id that exists already refused, whoever's it is.
        builder.Property(p => p.CredentialId).HasMaxLength(1023).IsRequired();
        builder.HasIndex(p => p.CredentialId).IsUnique();
        builder.Property(p => p.PublicKey).IsRequired();
        builder.Property(p => p.Transports).IsRequired();
        builder.Property(p => p.Name).HasMaxLength(PasskeyName.MaxLength);

        // Of two sign-ins with one passkey at the same moment, or one sign-in replayed, only one is saved (Passkey.Use).
        builder.Property(p => p.LastUsedAt).IsConcurrencyToken();

        builder.HasOne<User>().WithMany().HasForeignKey(p => p.UserId).OnDelete(DeleteBehavior.Cascade);
    }
}
