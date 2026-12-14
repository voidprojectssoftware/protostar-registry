using Microsoft.EntityFrameworkCore;

namespace Protostar.Registry.Api.Projects;

/// <summary>The query a list filters by when a person types a project as text, for sessions and search.</summary>
public static class ProjectFilters
{
    /// <summary>The owner's projects <paramref name="text"/> picks: the one whose whole name it is, else every one with it in its name or origin.</summary>
    /// <remarks>
    /// A short name names one project (ADR 0010), so typing <c>web</c> filters to the project named <c>web</c> rather than also
    /// to <c>github.com/acme/website</c>. Text that is no project's name keeps the older rule: in the name or the origin, ignoring case.
    /// One query, so it composes into the caller's.
    /// </remarks>
    public static IQueryable<Guid> Matching(this IQueryable<Project> projects, Guid ownerId, string text)
    {
        var pattern = "%" + text + "%";
        var name = ProjectName.TryCreate(text, out var typed) ? typed.Value : null;
        var owned = projects.Where(p => p.OwnerId == ownerId);
        return owned
            .Where(p => p.Name == name || (!owned.Any(q => q.Name == name) && (EF.Functions.ILike(p.Name, pattern) || EF.Functions.ILike(p.Origin, pattern))))
            .Select(p => p.Id);
    }
}
