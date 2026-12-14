using System.Text.Json.Nodes;

namespace Protostar.Registry.Api.Common;

/// <summary>Which scopes a name is looked up in: the unscoped item (a global skill or personal agent), a project's, both, or every one.</summary>
/// <param name="Unscoped">Consider the global skill or personal agent of that name.</param>
/// <param name="Project">Consider the items of the project this names: its id, or text in its name (any case); <c>null</c> for none.</param>
/// <remarks>Neither given means every scope: the person named no scope, so every item of that name is a candidate.</remarks>
public sealed record NameScope(bool Unscoped, string? Project)
{
    /// <summary>Every scope.</summary>
    public static NameScope Any { get; } = new(false, null);

    /// <summary>Whether no scope was named, so every item of the name is considered.</summary>
    public bool IsAny => !Unscoped && Project is null;
}

/// <summary>How a name lookup ended.</summary>
public enum NameLookupOutcome
{
    /// <summary>Exactly one item of that name in the scopes asked.</summary>
    Found,

    /// <summary>No item of that name in the scopes asked; the candidates are the items of that name in other scopes.</summary>
    NotFound,

    /// <summary>More than one item of that name in the scopes asked; the candidates are all of them, and none is picked.</summary>
    Ambiguous,
}

/// <summary>What <see cref="NameLookup.Decide"/> decided: the one item, or the candidates to choose from.</summary>
/// <param name="Outcome">How the lookup ended.</param>
/// <param name="Item">The item, for <see cref="NameLookupOutcome.Found"/>.</param>
/// <param name="Candidates">
/// For <see cref="NameLookupOutcome.Ambiguous"/>, every item of the name in the scopes asked; for <see cref="NameLookupOutcome.NotFound"/>,
/// the items of the name in other scopes (empty when there are none). Empty when found.
/// </param>
public sealed record NameLookupResult<T>(NameLookupOutcome Outcome, T? Item, IReadOnlyList<T> Candidates) where T : class;

/// <summary>
/// The one rule for what a skill or agent name means (registry#181): the same for both kinds, and for the HTTP API and the MCP tools.
/// </summary>
/// <remarks>
/// <para>
/// A name matches exactly, as the (creator, project, name) unique index compares it: <c>Tidy</c> is not <c>tidy</c>. Only the
/// caller's live items take part; a deleted or renamed-away name is not a candidate (its tombstone answers pushes, not lookups).
/// </para>
/// <para>
/// The registry never picks between scopes (ADR 0005). A name that is an item in more than one of the scopes asked is refused
/// with every candidate, each with its id, so the caller can ask again by id or with the candidate's scope. Before this rule the
/// CLI's skills commands took a project skill over the global one of the same name without saying so; its agents commands
/// already refused.
/// </para>
/// </remarks>
public static class NameLookup
{
    /// <summary>Decides which of <paramref name="named"/>, the caller's items with exactly the name looked up, the lookup means.</summary>
    /// <param name="named">The caller's items with exactly that name, in every scope.</param>
    /// <param name="scope">The scopes asked.</param>
    /// <param name="projectIdOf">An item's project id; <c>null</c> for the unscoped item.</param>
    /// <param name="projectNameOf">An item's project name; <c>null</c> for the unscoped item.</param>
    public static NameLookupResult<T> Decide<T>(
        IReadOnlyList<T> named, NameScope scope, Func<T, Guid?> projectIdOf, Func<T, string?> projectNameOf) where T : class
    {
        var asked = named.Where(item => InScope(scope, projectIdOf(item), projectNameOf(item))).ToList();
        return asked.Count switch
        {
            1 => new NameLookupResult<T>(NameLookupOutcome.Found, asked[0], []),
            0 => new NameLookupResult<T>(NameLookupOutcome.NotFound, null, named.ToList()),
            _ => new NameLookupResult<T>(NameLookupOutcome.Ambiguous, null, asked),
        };
    }

    // Whether an item in this project (null: the unscoped item) is in one of the scopes asked.
    private static bool InScope(NameScope scope, Guid? projectId, string? projectName)
    {
        if (scope.IsAny)
            return true;
        if (projectId is null)
            return scope.Unscoped;
        if (scope.Project is not { } project)
            return false;
        return Guid.TryParse(project, out var id)
            ? projectId == id
            : projectName?.Contains(project, StringComparison.OrdinalIgnoreCase) == true;
    }
}

/// <summary>One item a name could mean, as a refusal lists it: the same shape over HTTP and MCP.</summary>
/// <param name="Id">The item's id (ADR 0009): ask again with it.</param>
/// <param name="Name">The item's name.</param>
/// <param name="ProjectId">Its project; <c>null</c> for a global skill or personal agent.</param>
/// <param name="Project">That project's name; <c>null</c> for a global skill or personal agent.</param>
/// <param name="Version">Its current version.</param>
public sealed record NameCandidate(Guid Id, string Name, Guid? ProjectId, string? Project, int Version)
{
    /// <summary>The <c>candidates</c> member of a refusal, as both the HTTP problem and the MCP tool result carry it.</summary>
    /// <remarks>Every field is written, <c>null</c> included, so the two faces write the same bytes for the same candidates.</remarks>
    public static JsonArray Json(IEnumerable<NameCandidate> candidates) =>
        new([.. candidates.Select(c => (JsonNode)new JsonObject
        {
            ["id"] = c.Id, ["name"] = c.Name, ["projectId"] = c.ProjectId, ["project"] = c.Project, ["version"] = c.Version,
        })]);
}
