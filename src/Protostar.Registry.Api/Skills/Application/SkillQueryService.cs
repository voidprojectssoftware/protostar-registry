using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Protostar.Registry.Api.Identity;
using Protostar.Registry.Api.Infrastructure;
using Protostar.Registry.Api.Search;

namespace Protostar.Registry.Api.Skills;

/// <summary>
/// Application service for the read side of skills: listing a creator's skills and fetching one version's
/// files so a machine can install it.
/// </summary>
/// <remarks>
/// Reads change no state, so they bypass the aggregate and project straight from the store without
/// tracking. Every query is scoped to the caller as creator: a user only ever sees the skills they pushed.
/// A skill is addressed by its name and its project, where no project means the global skill.
/// </remarks>
public sealed class SkillQueryService
{
    private readonly RegistryDbContext _db;

    public SkillQueryService(RegistryDbContext db) => _db = db;

    /// <summary>The skills <paramref name="caller"/> has pushed that <paramref name="filter"/> selects, with their current versions, ordered by name.</summary>
    public async Task<IReadOnlyList<SkillSummary>> ListAsync(RegistryCaller caller, SkillListFilter filter, CancellationToken cancellationToken)
    {
        var creatorId = caller.UserId;
        var query = _db.Skills.AsNoTracking().Where(s => s.CreatorId == creatorId && s.CurrentVersion != null);
        query = filter switch
        {
            { ProjectId: { } projectId } => query.Where(s => s.ProjectId == projectId),
            { IncludeProjects: true } => query,
            _ => query.Where(s => s.ProjectId == null),
        };

        var rows = await query
            .Select(s => new
            {
                s.Name,
                s.ProjectId,
                ProjectName = _db.Projects.Where(p => p.Id == s.ProjectId).Select(p => p.Name).FirstOrDefault(),
                s.CurrentVersion!.Description,
                s.CurrentVersion.VersionNumber,
                s.CurrentVersion.ContentHash,
                s.CurrentVersion.CreatedAt,
                FirstVersion = _db.SkillVersions.Where(v => v.SkillId == s.Id).Min(v => v.VersionNumber),
                FileCount = s.CurrentVersion.Files.Count,
                TotalBytes = s.CurrentVersion.Files.Sum(f => f.Size),
            })
            .ToListAsync(cancellationToken);

        return rows
            .Select(r => new SkillSummary(r.Name, r.Description, r.VersionNumber, r.ContentHash.Value, r.CreatedAt, r.FileCount, r.TotalBytes, r.ProjectId, r.ProjectName, r.FirstVersion))
            .OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(s => s.ProjectName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>The names <paramref name="caller"/> deleted or renamed away that <paramref name="filter"/> selects, ordered by name.</summary>
    /// <remarks>Listed with the skills so a client can tell a copy of a removed skill from a skill the registry never had, at no extra request.</remarks>
    public async Task<IReadOnlyList<SkillRemoval>> ListRemovedAsync(RegistryCaller caller, SkillListFilter filter, CancellationToken cancellationToken)
    {
        var creatorId = caller.UserId;
        var query = _db.SkillTombstones.AsNoTracking().Where(t => t.CreatorId == creatorId);
        query = filter switch
        {
            { ProjectId: { } projectId } => query.Where(t => t.ProjectId == projectId),
            { IncludeProjects: true } => query,
            _ => query.Where(t => t.ProjectId == null),
        };

        var rows = await query.Select(t => new SkillRemoval(t.Name, t.ProjectId, t.LastVersion, t.RenamedTo, t.RemovedAt, t.Versions)).ToListAsync(cancellationToken);
        return rows.OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// One version of the skill named <paramref name="name"/> with every file's bytes, or <c>null</c> when
    /// the caller has no such skill or the skill has no such version.
    /// </summary>
    /// <param name="caller">The caller; only their skills are visible.</param>
    /// <param name="projectId">The skill's project; <c>null</c> for the global skill of that name.</param>
    /// <param name="name">The skill's exact name, as <see cref="ListAsync"/> reports it.</param>
    /// <param name="version">The version number to fetch; <c>null</c> for the current version.</param>
    /// <param name="redacted">
    /// Read each file as UTF-8 text and pass it through <see cref="SecretRedactor"/>, as search and the agent read do, for
    /// an agent or person to read; each file's size and hash then describe the redacted bytes. A file that is not valid
    /// UTF-8 comes back with no content and <see cref="SkillFileData.Binary"/> set, because no marker can be put in it. A
    /// pull wants the stored bytes.
    /// </param>
    /// <param name="cancellationToken">Cancels the query.</param>
    public async Task<SkillVersionContent?> GetContentAsync(
        RegistryCaller caller, Guid? projectId, string name, int? version, bool redacted, CancellationToken cancellationToken)
    {
        var creatorId = caller.UserId;
        var skill = await _db.Skills
            .AsNoTracking()
            .Where(s => s.CreatorId == creatorId && s.ProjectId == projectId && s.Name == name)
            .Select(s => new { s.Id, s.Name, s.ProjectId, s.CurrentVersionId })
            .FirstOrDefaultAsync(cancellationToken);
        if (skill is null)
            return null;

        var query = _db.SkillVersions.AsNoTracking().Include(v => v.Files).Where(v => v.SkillId == skill.Id);
        query = version is { } number
            ? query.Where(v => v.VersionNumber == number)
            : query.Where(v => v.Id == skill.CurrentVersionId);

        // At most one row matches (a version number is unique within a skill), so a single query with the
        // files joined in is enough: no split query, and no ordering is needed for FirstOrDefault.
        var found = await query.FirstOrDefaultAsync(cancellationToken);
        if (found is null)
            return null;

        var files = found.Files
            .OrderBy(f => f.RelativePath.Value, StringComparer.Ordinal)
            .Select(f => new SkillFileData(f.RelativePath.Value, f.Size, f.Sha256.Value, f.Content))
            .Select(f => redacted ? Redact(f) : f)
            .ToList();

        return new SkillVersionContent(skill.Name, skill.ProjectId, found.VersionNumber, found.Description, found.ContentHash.Value, found.CreatedAt, files, redacted);
    }

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    // The file with known secrets replaced by markers, its size and hash those of what is returned; a file with none comes
    // back as it was, and one that is not text comes back empty.
    private static SkillFileData Redact(SkillFileData file)
    {
        string text;
        try
        {
            text = StrictUtf8.GetString(file.Content);
        }
        catch (DecoderFallbackException)
        {
            return file with { Content = [], Binary = true };
        }

        var redacted = SecretRedactor.Redact(text);
        if (ReferenceEquals(redacted, text))
            return file;
        var bytes = Encoding.UTF8.GetBytes(redacted);
        return file with { Content = bytes, Size = bytes.LongLength, Sha256 = Convert.ToHexString(SHA256.HashData(bytes)) };
    }
}

/// <summary>Which of a creator's skills to list.</summary>
/// <param name="IncludeProjects">List every project's skills as well as the global ones.</param>
/// <param name="ProjectId">List only this project's skills; wins over <paramref name="IncludeProjects"/>.</param>
/// <remarks>The default lists only global skills, which is all a client from before project skills understands.</remarks>
public sealed record SkillListFilter(bool IncludeProjects = false, Guid? ProjectId = null);

/// <summary>One skill in a creator's list, described by its current version.</summary>
/// <param name="Name">The skill's name, unique per creator and project.</param>
/// <param name="Description">The current version's SKILL.md description; <c>null</c> when omitted.</param>
/// <param name="Version">The current version number.</param>
/// <param name="ContentHash">The current version's content hash (see <see cref="Sha256Hash.OfFiles"/>).</param>
/// <param name="UpdatedAt">When the current version was pushed.</param>
/// <param name="FileCount">How many files the current version holds.</param>
/// <param name="TotalBytes">The current version's total size in bytes.</param>
/// <param name="ProjectId">The skill's project; <c>null</c> for a global skill.</param>
/// <param name="ProjectName">That project's display name; <c>null</c> for a global skill.</param>
/// <param name="FirstVersion">
/// The skill's first version number: 1, or above it for a skill that reused a removed skill's name, whose versions are
/// numbered after the removed skill's (<see cref="SkillTombstone"/>).
/// </param>
public sealed record SkillSummary(
    string Name, string? Description, int Version, string ContentHash, DateTimeOffset UpdatedAt, int FileCount, long TotalBytes,
    Guid? ProjectId = null, string? ProjectName = null, int FirstVersion = 1);

/// <summary>A skill name the creator deleted or renamed away (a <see cref="SkillTombstone"/>).</summary>
/// <param name="Name">The removed name.</param>
/// <param name="ProjectId">Its project; <c>null</c> for a global skill.</param>
/// <param name="LastVersion">The skill's last version under this name.</param>
/// <param name="RenamedTo">The skill's name now, when it was renamed; <c>null</c> when it was deleted.</param>
/// <param name="RemovedAt">When the name was removed.</param>
/// <param name="Versions">Each version's content hash under this name (<see cref="SkillTombstone.Versions"/>).</param>
public sealed record SkillRemoval(
    string Name, Guid? ProjectId, int LastVersion, string? RenamedTo, DateTimeOffset RemovedAt, IReadOnlyList<RemovedSkillVersion> Versions);

/// <summary>One version of a skill with every file's bytes.</summary>
/// <param name="Name">The skill's name, exactly as stored.</param>
/// <param name="ProjectId">The skill's project; <c>null</c> for a global skill.</param>
/// <param name="Version">The version number returned.</param>
/// <param name="Description">That version's SKILL.md description; <c>null</c> when omitted.</param>
/// <param name="ContentHash">That version's content hash (see <see cref="Sha256Hash.OfFiles"/>).</param>
/// <param name="PushedAt">When that version was pushed.</param>
/// <param name="Files">Every file of the version, ordered by path (ordinal).</param>
/// <param name="Redacted">True when the files are the redacted read, so they may not hash to <paramref name="ContentHash"/>.</param>
public sealed record SkillVersionContent(
    string Name, Guid? ProjectId, int Version, string? Description, string ContentHash, DateTimeOffset PushedAt, IReadOnlyList<SkillFileData> Files,
    bool Redacted = false);

/// <summary>One file of a fetched skill version.</summary>
/// <param name="Path">The path relative to the skill root, with <c>/</c> separators.</param>
/// <param name="Size">The file size in bytes.</param>
/// <param name="Sha256">The uppercase hex SHA-256 of <paramref name="Content"/>.</param>
/// <param name="Content">The file's bytes, verbatim, or the redacted text as UTF-8; empty for a <paramref name="Binary"/> file in a redacted read.</param>
/// <param name="Binary">True in a redacted read for a file that is not UTF-8 text, whose content is left out.</param>
public sealed record SkillFileData(string Path, long Size, string Sha256, byte[] Content, bool Binary = false);
