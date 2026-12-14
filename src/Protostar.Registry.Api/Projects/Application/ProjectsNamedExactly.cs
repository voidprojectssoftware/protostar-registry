using Microsoft.EntityFrameworkCore;

namespace Protostar.Registry.Api.Projects;

/// <summary>Finds the projects a text names exactly, as a person types one (ADR 0010).</summary>
/// <remarks>
/// The order: an id is that project; else a project's name, ignoring case; else a project's whole origin, ignoring case, as
/// clients older than names typed it. A name is never another project's origin, so the first that matches wins; only an
/// origin two projects share finds more than one. Shared by a link, a project's own routes and a memory move, so a project
/// is named the same way wherever one is asked for.
/// </remarks>
internal static class ProjectsNamedExactly
{
    /// <summary>The projects of <paramref name="owned"/> that <paramref name="text"/> names: none, one, or several sharing an origin.</summary>
    /// <param name="owned">The caller's projects, tracked or not, with whatever the caller includes.</param>
    /// <param name="text">The id, name or whole origin, trimmed.</param>
    /// <param name="cancellationToken">Cancels the queries.</param>
    public static async Task<List<Project>> FindAsync(IQueryable<Project> owned, string text, CancellationToken cancellationToken)
    {
        List<Project> found = Guid.TryParse(text, out var id) ? await owned.Where(p => p.Id == id).ToListAsync(cancellationToken) : [];
        if (found.Count == 0 && ProjectName.TryCreate(text, out var name))
            found = await owned.Where(p => p.Name == name.Value).ToListAsync(cancellationToken);
        if (found.Count == 0)
            found = await owned.Where(p => p.Origin.ToLower() == text.ToLower()).ToListAsync(cancellationToken);
        return found;
    }
}
