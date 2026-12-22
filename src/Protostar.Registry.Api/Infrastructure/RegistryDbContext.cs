using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Protostar.Registry.Api.Agents;
using Protostar.Registry.Api.Configurations;
using Protostar.Registry.Api.Clusters;
using Protostar.Registry.Api.Identity;
using Protostar.Registry.Api.Memory;
using Protostar.Registry.Api.Projects;
using Protostar.Registry.Api.Search;
using Protostar.Registry.Api.Sessions;
using Protostar.Registry.Api.Skills;

namespace Protostar.Registry.Api.Infrastructure;

/// <summary>
/// The registry database and unit of work. Holds <see cref="User"/> with their <see cref="AccessToken"/>s, the <see cref="Invite"/>s people join with, and the <see cref="Skill"/> aggregate
/// (<see cref="Skill"/>, <see cref="SkillVersion"/>, <see cref="SkillFile"/>) with the <see cref="SkillTombstone"/>s of
/// removed skill names, the <see cref="Agent"/> aggregate (<see cref="Agent"/>, <see cref="AgentVersion"/>) with its
/// <see cref="AgentTombstone"/>s, the sessions feature
/// (<see cref="Machine"/>, <see cref="Transcript"/>, <see cref="TranscriptChunk"/>; their bytes live in blob storage), the
/// <see cref="Project"/> aggregate (<see cref="Project"/>, <see cref="ProjectKey"/>), the <see cref="MemoryFile"/> aggregate
/// (<see cref="MemoryFile"/>, <see cref="MemoryFileVersion"/>, <see cref="MemoryFileCopy"/>), the <see cref="Cluster"/> aggregate
/// (<see cref="Cluster"/>, <see cref="ClusterMember"/>), the search index's
/// <see cref="SearchEntry"/> rows, the <see cref="MachineSnapshot"/> aggregate (<see cref="MachineSnapshotVersion"/>, <see cref="ConfigurationFile"/>), the named <see cref="Configuration"/> aggregate
/// (<see cref="ConfigurationVersion"/>, <see cref="ConfigurationVersionFile"/>) and its <see cref="ConfigurationTombstone"/>s, ASP.NET Core's
/// Data Protection keys (<see cref="DataProtectionKeys"/>), plus OpenIddict's own tables
/// (applications, authorizations, scopes, tokens), added to the model by the <c>UseOpenIddict()</c> call
/// configured on the context options. As the infrastructure boundary it applies each feature's
/// <see cref="IEntityTypeConfiguration{TEntity}"/>. Domain events are dispatched by
/// <see cref="DbContextDomainEventExtensions.SaveChangesAndDispatchAsync"/> at the call site, since Aspire
/// pools this context and a pooled context cannot take a scoped dispatcher in its constructor.
/// </summary>
public sealed class RegistryDbContext(DbContextOptions<RegistryDbContext> options) : DbContext(options), IDataProtectionKeyContext
{
    public DbSet<User> Users => Set<User>();

    public DbSet<AccessToken> AccessTokens => Set<AccessToken>();

    public DbSet<Invite> Invites => Set<Invite>();

    public DbSet<Passkey> Passkeys => Set<Passkey>();

    public DbSet<RecoveryCode> RecoveryCodes => Set<RecoveryCode>();

    public DbSet<Password> Passwords => Set<Password>();

    public DbSet<Skill> Skills => Set<Skill>();

    public DbSet<SkillVersion> SkillVersions => Set<SkillVersion>();

    public DbSet<SkillFile> SkillFiles => Set<SkillFile>();

    public DbSet<SkillTombstone> SkillTombstones => Set<SkillTombstone>();

    public DbSet<Agent> Agents => Set<Agent>();

    public DbSet<AgentVersion> AgentVersions => Set<AgentVersion>();

    public DbSet<AgentTombstone> AgentTombstones => Set<AgentTombstone>();

    public DbSet<Cluster> Clusters => Set<Cluster>();

    public DbSet<Machine> Machines => Set<Machine>();

    public DbSet<Transcript> Transcripts => Set<Transcript>();

    public DbSet<TranscriptChunk> TranscriptChunks => Set<TranscriptChunk>();

    public DbSet<DeletedTranscript> DeletedTranscripts => Set<DeletedTranscript>();

    public DbSet<Project> Projects => Set<Project>();

    public DbSet<ProjectKey> ProjectKeys => Set<ProjectKey>();

    public DbSet<MemoryFile> MemoryFiles => Set<MemoryFile>();

    public DbSet<MemoryFileVersion> MemoryFileVersions => Set<MemoryFileVersion>();

    public DbSet<MemoryFileCopy> MemoryFileCopies => Set<MemoryFileCopy>();

    public DbSet<SearchEntry> SearchEntries => Set<SearchEntry>();

    public DbSet<MachineSnapshot> MachineSnapshots => Set<MachineSnapshot>();

    public DbSet<MachineSnapshotVersion> MachineSnapshotVersions => Set<MachineSnapshotVersion>();

    public DbSet<Configuration> Configurations => Set<Configuration>();

    public DbSet<ConfigurationVersion> ConfigurationVersions => Set<ConfigurationVersion>();

    public DbSet<ConfigurationTombstone> ConfigurationTombstones => Set<ConfigurationTombstone>();

    /// <summary>The folder or bucket this database's blobs are in, by its marker's id; one row at most.</summary>
    public DbSet<ObjectStoreRecord> ObjectStoreRecords => Set<ObjectStoreRecord>();

    /// <summary>ASP.NET Core's Data Protection key ring, shared by every instance of the registry (ADR 0015).</summary>
    /// <remarks>
    /// Written and read only by Data Protection (<c>PersistKeysToDbContext</c> in Program). Each row's XML holds its key
    /// encrypted with the token encryption certificate outside Development without certificates; nothing else reads it.
    /// </remarks>
    public DbSet<DataProtectionKey> DataProtectionKeys => Set<DataProtectionKey>();

    /// <summary>Whether the save in progress came from <see cref="SaveChangesRacingAsync"/>.</summary>
    internal bool SavingRacingInsert { get; private set; }

    /// <summary>Saves the unit of work for a caller that handles a unique violation as a lost insert race.</summary>
    /// <remarks>
    /// <see cref="HandledFailureLogging"/> logs that save's unique violation at Debug instead of Error, because the
    /// caller recovers from it. Any other failure of the save, and a unique violation in any other save, still
    /// logs at Error. Use it only around a save whose unique violation the caller catches.
    /// </remarks>
    public Task<int> SaveChangesRacingAsync(CancellationToken cancellationToken) => RacingAsync(() => SaveChangesAsync(cancellationToken));

    /// <summary><see cref="SaveChangesRacingAsync"/> for a save that something else makes on this context, such as OpenIddict's manager creating an application.</summary>
    /// <remarks>The same rule: only around a save whose unique violation the caller catches.</remarks>
    internal Task RacingAsync(Func<Task> save) => RacingAsync(async () =>
    {
        await save();
        return 0;
    });

    private async Task<T> RacingAsync<T>(Func<Task<T>> save)
    {
        SavingRacingInsert = true;
        try
        {
            return await save();
        }
        finally
        {
            // Aspire pools this context, so the flag must not outlive the save.
            SavingRacingInsert = false;
        }
    }

    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        base.ConfigureConventions(configurationBuilder);

        // Npgsql writes only offset 0 to timestamptz; converting here covers every DateTimeOffset column,
        // nullable ones and complex-type members included, so no feature has to remember it.
        configurationBuilder.Properties<DateTimeOffset>().HaveConversion<UtcDateTimeOffsetConverter>();

        // Every version's provenance (ADR 0012) is one jsonb value, the same shape in every module's table.
        configurationBuilder.Properties<Common.Provenance>().HaveConversion<Common.ProvenanceConverter>().HaveColumnType("jsonb");
    }

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);

        // Each feature owns its mapping in an IEntityTypeConfiguration co-located with its model.
        builder.ApplyConfigurationsFromAssembly(typeof(RegistryDbContext).Assembly);
    }
}
