using Microsoft.EntityFrameworkCore;
using Protostar.Registry.Api.Common;
using Protostar.Registry.Api.Identity;
using Protostar.Registry.Api.Infrastructure;
using Protostar.Registry.Api.Skills;

namespace Protostar.Registry.Api.Memory;

/// <summary>Application service that answers questions about memory a client used to decide itself (registry#133, ADR 0007).</summary>
/// <remarks>
/// How a file's current version relates to the base a copy synced (<see cref="MemoryBaseRelation"/>), and what a new note starts
/// from (<see cref="NewItemTemplate.MemoryNote"/>). Each answer reads and stores nothing else; the rules are the domain's.
/// </remarks>
public sealed class MemoryAnswerService
{
    /// <summary>The most files one relations request may ask about.</summary>
    public const int MaxRelationFiles = 1000;

    private readonly RegistryDbContext _db;

    public MemoryAnswerService(RegistryDbContext db) => _db = db;

    /// <summary>How each named file of the request's project stands against the base a copy of it synced, in the order asked.</summary>
    /// <param name="caller">The signed-in user whose project it is.</param>
    /// <param name="request">The project, which must be the caller's, and the files, each a path, the base version and optionally the file id the copy synced as.</param>
    /// <param name="cancellationToken">Cancels the queries.</param>
    public async Task<MemoryResult<MemoryRelations>> RelationsAsync(
        RegistryCaller caller, MemoryRelationsRequest? request, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<MemoryAnswerService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Memory).Caller(caller).Project(request?.ProjectId);
        try
        {
            var result = await RelationsCoreAsync(caller, request, cancellationToken);
            _ = result.Value is { } answered ? activity.Items(answered.Files.Count).Outcome(ProtostarOutcome.Ok) : activity.Refused(result.Failure);
            return result;
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    private async Task<MemoryResult<MemoryRelations>> RelationsCoreAsync(
        RegistryCaller caller, MemoryRelationsRequest? request, CancellationToken cancellationToken)
    {
        if (Problem(request) is { } problem)
            return MemoryResult<MemoryRelations>.Invalid(problem);

        var ownerId = caller.UserId;
        var projectId = request!.ProjectId!.Value;
        if (!await _db.Projects.AnyAsync(p => p.OwnerId == ownerId && p.Id == projectId, cancellationToken))
            return MemoryResult<MemoryRelations>.UnknownProject($"No project {projectId}.");

        var asked = request!.Files!.Select(f => (File: f!, Path: RelativePath.TryCreate(f!.Path, out var valid) ? valid : throw new InvalidOperationException("Checked above."))).ToList();
        var files = await _db.MemoryFiles.AsNoTracking().Include(f => f.Copies)
            .Where(f => f.OwnerId == ownerId && f.ProjectId == projectId)
            .ToListAsync(cancellationToken);
        var fileIds = files.Select(f => f.Id).ToList();
        var bases = (await _db.MemoryFileVersions.AsNoTracking()
                .Where(v => fileIds.Contains(v.MemoryFileId))
                .Select(v => new { v.MemoryFileId, v.Number, v.BaseNumber })
                .ToListAsync(cancellationToken))
            .GroupBy(v => v.MemoryFileId)
            .ToDictionary(g => g.Key, g => (IReadOnlyDictionary<int, int?>)g.ToDictionary(v => v.Number, v => v.BaseNumber));
        var byPath = files.ToDictionary(f => f.Path.Value, StringComparer.Ordinal);

        var answers = asked.Select(a =>
        {
            var (copy, path) = a;
            if (!byPath.TryGetValue(path.Value, out var file))
                return new MemoryRelation(null, path.Value, copy.BaseVersion, MemoryRelationState.NotInRegistry, null, false);
            if (file.IsErased)
                return new MemoryRelation(file.Id, path.Value, copy.BaseVersion, MemoryRelationState.Erased, null, true);

            var current = file.Current();
            var relation = MemoryBaseRelation.Of(
                current.Version, bases.GetValueOrDefault(file.Id) ?? new Dictionary<int, int?>(), copy.BaseVersion, copy.Id is not { } synced || synced == file.Id);
            return new MemoryRelation(file.Id, path.Value, copy.BaseVersion, State(relation), current.Version, current.DeletedEverywhere);
        }).ToList();

        return MemoryResult<MemoryRelations>.Ok(new MemoryRelations(projectId, answers));
    }

    private static MemoryRelationState State(MemoryBaseRelationKind relation) => relation switch
    {
        MemoryBaseRelationKind.Unchanged => MemoryRelationState.Unchanged,
        MemoryBaseRelationKind.BuildsOn => MemoryRelationState.BuildsOn,
        MemoryBaseRelationKind.Older => MemoryRelationState.Older,
        _ => MemoryRelationState.Parallel,
    };

    private static string? Problem(MemoryRelationsRequest? request)
    {
        if (request?.ProjectId is not { } projectId || projectId == Guid.Empty)
            return "projectId is required: the project the files are in.";
        if (request.Files is not { Count: > 0 } files)
            return "files is required: at least one file, each with its path.";
        if (files.Count > MaxRelationFiles)
            return $"files may name at most {MaxRelationFiles} files.";
        for (var i = 0; i < files.Count; i++)
        {
            var file = files[i];
            if (file?.Path is not { } path || path.Length > MemoryLimits.MaxPathLength || !RelativePath.TryCreate(path, out _))
                return $"files[{i}].path must be a relative path of at most {MemoryLimits.MaxPathLength} characters.";
            if (file.BaseVersion is < 0)
                return $"files[{i}].baseVersion must be 0 or more.";
        }

        return null;
    }

    /// <summary>The text a new memory note at <paramref name="path"/> starts from, or why the path cannot name one.</summary>
    /// <param name="caller">The caller.</param>
    /// <param name="path">The new note's path in its project's memory folder.</param>
    /// <remarks>Reads nothing: a path in use is refused by the create itself.</remarks>
    public MemoryTemplate Template(RegistryCaller caller, string? path)
    {
        using var activity = ProtostarTelemetry.StartService<MemoryAnswerService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Memory, name: path).Caller(caller);
        if (path is null || path.Length > MemoryLimits.MaxPathLength || !RelativePath.TryCreate(path, out var valid))
        {
            activity.Refused(MemoryFailure.Invalid);
            return new MemoryTemplate(null, null, $"path is required: a relative path of at most {MemoryLimits.MaxPathLength} characters, with / separators.");
        }

        activity.Outcome(ProtostarOutcome.Ok);
        return new MemoryTemplate(valid.Value, NewItemTemplate.MemoryNote(), null);
    }
}

/// <summary>The copies to ask about, by path in one project.</summary>
/// <param name="ProjectId">The project the files are in.</param>
/// <param name="Files">At least one.</param>
public sealed record MemoryRelationsRequest(Guid? ProjectId, IReadOnlyList<MemoryRelationQuestion?>? Files);

/// <summary>One copy of a memory file, as the client's records describe it.</summary>
/// <param name="Path">The file's path in the project's memory folder.</param>
/// <param name="BaseVersion">The version the copy last synced; 0 or none when it never synced one.</param>
/// <param name="Id">The file id the copy last synced as, when the client kept it: a different id means its base numbers another file.</param>
public sealed record MemoryRelationQuestion(string? Path, int? BaseVersion, Guid? Id = null);

/// <summary>How a copy stands against the registry's current version of the file.</summary>
public enum MemoryRelationState
{
    /// <summary>The current version is the copy's base.</summary>
    Unchanged,

    /// <summary>The current version builds on the base: a copy still equal to its base may take it.</summary>
    BuildsOn,

    /// <summary>The current version is older than the base: nothing to take.</summary>
    Older,

    /// <summary>The current version was made without the base, or the copy has none: taking it could lose something.</summary>
    Parallel,

    /// <summary>The project has no file at the path.</summary>
    NotInRegistry,

    /// <summary>The file was erased with every version: nothing of it is served.</summary>
    Erased,
}

/// <summary>The relations of one project's files, in the order asked.</summary>
public sealed record MemoryRelations(Guid ProjectId, IReadOnlyList<MemoryRelation> Files);

/// <summary>How one copy of a memory file stands.</summary>
/// <param name="Id">The file's id (ADR 0009); null when the project has no file at the path.</param>
/// <param name="Path">The path, as asked.</param>
/// <param name="BaseVersion">The base, as asked.</param>
/// <param name="Relation">The relation.</param>
/// <param name="CurrentVersion">The file's current version; null for <see cref="MemoryRelationState.NotInRegistry"/> and <see cref="MemoryRelationState.Erased"/>.</param>
/// <param name="DeletedEverywhere">Whether every machine's copy is deleted, or the file was deleted from the registry: a pull does not write it.</param>
public sealed record MemoryRelation(Guid? Id, string Path, int? BaseVersion, MemoryRelationState Relation, int? CurrentVersion, bool DeletedEverywhere);

/// <summary>A new memory note's template, or why the path cannot name one.</summary>
/// <param name="Path">The path, normalised; null when refused.</param>
/// <param name="Text">The text it starts from; null when refused.</param>
/// <param name="Problem">Why it was refused.</param>
public sealed record MemoryTemplate(string? Path, string? Text, string? Problem);
