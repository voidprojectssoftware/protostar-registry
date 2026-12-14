using Protostar.Registry.Api.Projects;

namespace Protostar.Registry.Api.Common;

/// <summary>Why a create, edit or rename of a skill, agent or memory file through the registry's own writes (ADR 0007) changed nothing.</summary>
/// <remarks>
/// One vocabulary for the three resources, so their tools refuse alike; each tool turns it into its resource's problem types
/// (<c>stale-skill-version</c>, <c>stale-agent-version</c>, <c>stale-memory-version</c>, ...), the ones the HTTP API answers with.
/// </remarks>
public enum WriteFailure
{
    None,

    /// <summary>An argument is missing, malformed or contradicts another, or the content breaks a push rule (no SKILL.md, a bad path).</summary>
    Invalid,

    /// <summary>No project of the caller's matches; <see cref="ResourceWrite.Projects"/> lists them.</summary>
    UnknownProject,

    /// <summary>The project text matches several projects; <see cref="ResourceWrite.Projects"/> lists them.</summary>
    AmbiguousProject,

    /// <summary>The caller has no such item (or no such file in it).</summary>
    NotFound,

    /// <summary>The name is an item in more than one scope; <see cref="ResourceWrite.Candidates"/> lists them.</summary>
    Ambiguous,

    /// <summary>A create named an item that exists, or a rename a name in use.</summary>
    Exists,

    /// <summary>A create named an item deleted from the registry; its name stays reserved, as the CLI's create refuses it.</summary>
    Deleted,

    /// <summary>A create named an item renamed away; <see cref="ResourceWrite.RenamedTo"/> is its name now.</summary>
    Renamed,

    /// <summary>The edit's base version is not the current one; <see cref="ResourceWrite.CurrentVersion"/> is.</summary>
    Stale,

    /// <summary>An edit changed the item's <c>name:</c>, which only a rename may do.</summary>
    NameChanged,

    /// <summary>The replacements could not be applied through the redacted view; <see cref="ResourceWrite.Edit"/> says why.</summary>
    Edit,

    /// <summary>The caller is not the item's creator.</summary>
    NotCreator,

    /// <summary>The content is over the resource's size limit.</summary>
    TooLarge,
}

/// <summary>What a write stored: the item, its version now, and what changed.</summary>
/// <param name="Name">The skill or agent's name, or the memory file's path.</param>
/// <param name="ProjectId">Its project; <c>null</c> for a global skill or personal agent.</param>
/// <param name="ProjectName">That project's name.</param>
/// <param name="Version">The current version after the write.</param>
/// <param name="Change"><c>created</c>, <c>versioned</c> (a new version of an existing item), <c>unchanged</c> or <c>renamed</c>.</param>
/// <param name="Id">The item's own id (ADR 0009); <c>null</c> only when the write stored nothing it could name.</param>
public sealed record Written(string Name, Guid? ProjectId, string? ProjectName, int Version, string Change, Guid? Id = null);

/// <summary>A write's outcome: <see cref="Written"/>, or why nothing was stored.</summary>
public sealed record ResourceWrite
{
    public WriteFailure Failure { get; init; }
    public Written? Value { get; init; }
    public string? Message { get; init; }

    /// <summary>For <see cref="WriteFailure.Stale"/> and <see cref="WriteFailure.Exists"/>, the item's current version.</summary>
    public int? CurrentVersion { get; init; }

    /// <summary>For <see cref="WriteFailure.Deleted"/> and <see cref="WriteFailure.Renamed"/>, the removed item's last version.</summary>
    public int? LastVersion { get; init; }

    /// <summary>For <see cref="WriteFailure.Renamed"/>, the item's name now.</summary>
    public string? RenamedTo { get; init; }

    /// <summary>For <see cref="WriteFailure.Edit"/>, which rule refused the replacements.</summary>
    public RedactedEditRefusal Edit { get; init; }

    /// <summary>For <see cref="WriteFailure.UnknownProject"/> and <see cref="WriteFailure.AmbiguousProject"/>, the projects to choose from.</summary>
    public IReadOnlyList<ProjectChoice> Projects { get; init; } = [];

    /// <summary>For <see cref="WriteFailure.Ambiguous"/>, the items of that name; for <see cref="WriteFailure.NotFound"/>, those in other scopes (<see cref="NameLookup"/>).</summary>
    public IReadOnlyList<NameCandidate> Candidates { get; init; } = [];

    public static ResourceWrite Ok(Written value) => new() { Value = value };

    public static ResourceWrite Fail(WriteFailure failure, string message) => new() { Failure = failure, Message = message };

    /// <summary>The refusal of an edit that <paramref name="edit"/> refused.</summary>
    public static ResourceWrite Refused(RedactedEditResult edit) => new() { Failure = WriteFailure.Edit, Edit = edit.Refusal, Message = edit.Message };

    /// <summary>The refusal for a project argument that found none, or several.</summary>
    public static ResourceWrite NoProject(ProjectFind find) => new()
    {
        Failure = find.Outcome switch
        {
            ProjectFindOutcome.Ambiguous => WriteFailure.AmbiguousProject,
            ProjectFindOutcome.Unknown => WriteFailure.UnknownProject,
            _ => WriteFailure.Invalid,
        },
        Message = find.Message,
        Projects = find.Choices,
    };
}
