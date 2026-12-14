namespace Protostar.Registry.Api.Projects;

/// <summary>One of the caller's projects as a typed project argument is matched against.</summary>
/// <param name="Id">The project's id.</param>
/// <param name="Name">Its short name (ADR 0010), stored lowercase.</param>
/// <param name="Origin">The remote or folder it was seen from, display only.</param>
public sealed record ProjectCandidate(Guid Id, string Name, string Origin);

/// <summary>What <see cref="ProjectReference.Resolve"/> found.</summary>
public enum ProjectReferenceOutcome
{
    /// <summary>One project: <see cref="ProjectReferenceMatch.Project"/>.</summary>
    Found,

    /// <summary>The argument was blank, or <c>.</c>, which means the folder a client runs in and only that client can resolve.</summary>
    Invalid,

    /// <summary>No project matches; <see cref="ProjectReferenceMatch.Candidates"/> lists every project considered, by name.</summary>
    Unknown,

    /// <summary>The text matches several projects and is none's whole name or the whole origin of just one; the candidates are those matches.</summary>
    Ambiguous,
}

/// <summary>The project a typed argument names, or why it names none.</summary>
/// <param name="Outcome">Found, or the kind of refusal.</param>
/// <param name="Project">The project, for <see cref="ProjectReferenceOutcome.Found"/>.</param>
/// <param name="Candidates">The projects to choose from, for <see cref="ProjectReferenceOutcome.Unknown"/> and <see cref="ProjectReferenceOutcome.Ambiguous"/>.</param>
/// <param name="Problem">For <see cref="ProjectReferenceOutcome.Invalid"/>, why, in words.</param>
public sealed record ProjectReferenceMatch(
    ProjectReferenceOutcome Outcome, ProjectCandidate? Project, IReadOnlyList<ProjectCandidate> Candidates, string? Problem);

/// <summary>The one rule for what a typed <c>project</c> argument names (registry#133, ADR 0007, ADR 0010).</summary>
/// <remarks>
/// <para>
/// The text is trimmed. A project id matches that project exactly. Otherwise a project whose whole short name it is, ignoring
/// case, is the one. Otherwise every project with the text in its name or its origin, ignoring case, matches: one match is the
/// project; of several, the one whose whole origin the text is wins when only one has it; otherwise the matches come back as
/// candidates and none is picked (ADR 0005: the registry never picks one). No match comes back with every project considered as
/// candidates, so a client can say what there is.
/// </para>
/// <para>
/// It is the rule memory, sessions, search and the MCP tools resolve a project by, over the projects each considers (every
/// project of the caller, or those with memory for a memory read). It was the CLI's in four places, which disagreed: sessions
/// matched text in the name only and never let a whole name win. A list filter of sessions or search over HTTP keeps its older
/// meaning, every project the text is in, so a client that does not ask the registry first sees the same list as before.
/// </para>
/// </remarks>
public static class ProjectReference
{
    /// <summary>Why <paramref name="text"/> cannot name a project at all, or <c>null</c> when it can.</summary>
    public static string? Problem(string? text) =>
        string.IsNullOrWhiteSpace(text) ? "project is required: a project's name or id, or text in its origin."
        : text.Trim() == "." ? "project '.' means the folder the CLI runs in, which the registry cannot see: give the project's name or id."
        : null;

    /// <summary>The project <paramref name="text"/> names among <paramref name="projects"/>, or why none is.</summary>
    /// <param name="text">The argument as typed.</param>
    /// <param name="projects">The projects considered, in the order the caller wants candidates of an ambiguous match listed.</param>
    public static ProjectReferenceMatch Resolve(string? text, IReadOnlyCollection<ProjectCandidate> projects)
    {
        if (Problem(text) is { } problem)
            return new ProjectReferenceMatch(ProjectReferenceOutcome.Invalid, null, [], problem);

        var typed = text!.Trim();
        var matches = Matches(typed, projects);
        if (matches.Count > 1)
        {
            var exactOrigin = matches.Where(p => string.Equals(p.Origin, typed, StringComparison.OrdinalIgnoreCase)).ToList();
            if (exactOrigin.Count != 1)
                return new ProjectReferenceMatch(ProjectReferenceOutcome.Ambiguous, null, matches, null);
            matches = exactOrigin;
        }

        return matches.Count == 0
            ? new ProjectReferenceMatch(ProjectReferenceOutcome.Unknown, null, [.. projects.OrderBy(p => p.Name, StringComparer.Ordinal)], null)
            : new ProjectReferenceMatch(ProjectReferenceOutcome.Found, matches[0], [], null);
    }

    // An id exactly, else a whole name, else text in the name or origin; before an ambiguous match is settled.
    private static List<ProjectCandidate> Matches(string typed, IReadOnlyCollection<ProjectCandidate> projects)
    {
        if (Guid.TryParse(typed, out var id))
            return [.. projects.Where(p => p.Id == id)];
        if (ProjectName.TryCreate(typed, out var name) && projects.Where(p => p.Name == name.Value).ToList() is { Count: > 0 } named)
            return named;
        return [.. projects.Where(p => p.Name.Contains(typed, StringComparison.OrdinalIgnoreCase) || p.Origin.Contains(typed, StringComparison.OrdinalIgnoreCase))];
    }
}
