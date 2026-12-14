using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Protostar.Registry.Api.Agents;
using Protostar.Registry.Api.Common;
using Protostar.Registry.Api.Configurations;
using Protostar.Registry.Api.Identity;
using Protostar.Registry.Api.Projects;
using Protostar.Registry.Api.Skills;

namespace Protostar.Registry.Api.Clusters;

/// <summary>EF mapping for the <see cref="Cluster"/> aggregate root.</summary>
public sealed class ClusterConfiguration : IEntityTypeConfiguration<Cluster>
{
    public void Configure(EntityTypeBuilder<Cluster> builder)
    {
        builder.HasKey(c => c.Id);
        builder.Property(c => c.Id).ValueGeneratedNever();
        builder.Property(c => c.Name).HasMaxLength(PlainName.MaxLength).IsRequired();
        builder.HasIndex(c => new { c.OwnerId, c.Name }).IsUnique();
        builder.HasOne<User>().WithMany().HasForeignKey(c => c.OwnerId).OnDelete(DeleteBehavior.Cascade);

        builder.HasMany(c => c.Members).WithOne().HasForeignKey(m => m.ClusterId).OnDelete(DeleteBehavior.Cascade);
        builder.Navigation(c => c.Members).UsePropertyAccessMode(PropertyAccessMode.Field);
    }
}

/// <summary>EF mapping for <see cref="ClusterMember"/>.</summary>
/// <remarks>
/// The cascades are how a deleted skill, agent, project or configuration leaves its clusters without those modules knowing that clusters
/// exist (ADR 0005).
/// </remarks>
public sealed class ClusterMemberConfiguration : IEntityTypeConfiguration<ClusterMember>
{
    public void Configure(EntityTypeBuilder<ClusterMember> builder)
    {
        builder.ToTable("ClusterMembers", table => table.HasCheckConstraint(
            "CK_ClusterMembers_OneItem",
            """num_nonnulls("SkillId", "AgentId", "ProjectId", "ConfigurationId") = 1 AND "ItemId" = COALESCE("SkillId", "AgentId", "ProjectId", "ConfigurationId")"""));

        // EF inserts in key order, so two requests adding the same items take the rows in the same order and cannot deadlock.
        builder.HasKey(m => new { m.ClusterId, m.ItemId });

        builder.HasOne<Skill>().WithMany().HasForeignKey(m => m.SkillId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<Agent>().WithMany().HasForeignKey(m => m.AgentId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<Project>().WithMany().HasForeignKey(m => m.ProjectId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<Configuration>().WithMany().HasForeignKey(m => m.ConfigurationId).OnDelete(DeleteBehavior.Cascade);

        // One configuration per cluster, also when two requests add different ones at once: the loser retries and is refused.
        builder.HasIndex(m => m.ClusterId).HasDatabaseName("IX_ClusterMembers_OneConfiguration").IsUnique().HasFilter("\"ConfigurationId\" IS NOT NULL");
    }
}
