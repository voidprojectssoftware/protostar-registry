using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Protostar.Registry.Api.Identity;

/// <summary>EF mapping for the <see cref="User"/> entity.</summary>
public sealed class UserConfiguration : IEntityTypeConfiguration<User>
{
    public void Configure(EntityTypeBuilder<User> builder)
    {
        builder.HasKey(u => u.Id);
        // Unique among the accounts that have one: Postgres does not count two nulls as equal.
        builder.HasIndex(u => u.GitHubId).IsUnique();
        builder.Property(u => u.Login).IsRequired();
        // A default in the database too: an instance of the release before inserts accounts without this column during a deploy.
        builder.Property(u => u.IsAdministrator).HasDefaultValue(false);
        // Unique among the accounts that have one, as GitHubId is. The release before does not know the column and leaves it null.
        builder.Property(u => u.ChosenName).HasMaxLength(AccountName.MaxLength);
        builder.HasIndex(u => u.ChosenName).IsUnique();

        // Of two changes to the account's passkeys or recovery codes at the same moment, only one is saved (AccountWaysIn).
        builder.Property(u => u.WaysInVersion).IsConcurrencyToken();
    }
}
