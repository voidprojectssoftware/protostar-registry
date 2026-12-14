using System.Text.RegularExpressions;

namespace Protostar.Registry.Api.Projects;

/// <summary>A harness's own name for a project folder, such as Claude Code's <c>-home-me-src-zoe</c>, with the harness it belongs to.</summary>
/// <remarks>
/// <para>
/// What a client sends for memory whose checkout it cannot place: no transcript records it, no record names it, and the disk
/// holds no one directory of that name (ADR 0008). The name is kept as the harness wrote it and never decoded into a path
/// (ADR 0002 rule 6): Claude Code writes <c>-</c> for every character that is not a letter or a digit, so
/// <c>-src-my-repo</c> could have been <c>/src/my-repo</c>, <c>/src/my/repo</c> or <c>/src/my.repo</c>.
/// </para>
/// <para>
/// Paired with a machine it keys a stand-in project (<see cref="ProjectKeyKind.HarnessFolder"/>): the same name on another
/// machine is another folder.
/// </para>
/// </remarks>
public sealed partial record HarnessFolder
{
    /// <summary>The longest folder name kept, as for any folder a memory copy is filed by.</summary>
    public const int MaxNameLength = 1000;

    /// <summary>What a stand-in's origin ends with, so no one takes it for a checkout's.</summary>
    public const string NotFoundMarker = " (folder not found)";

    private HarnessFolder(string harness, string name)
    {
        Harness = harness;
        Name = name;
    }

    /// <summary>The harness id, such as <c>claude-code</c>: lowercase letters, digits and dashes.</summary>
    public string Harness { get; }

    /// <summary>The folder's name in the harness's projects folder, exactly as the harness wrote it.</summary>
    public string Name { get; }

    /// <summary>A stand-in for this folder's origin: the name as written, with <see cref="NotFoundMarker"/>.</summary>
    /// <remarks>
    /// Display only, never matched on. The leading dashes an absolute path leaves are dropped; the rest stays as written,
    /// because splitting it on <c>-</c> to pick out a last segment would guess (<c>-src-my-repo</c> is not always
    /// <c>repo</c>). The stand-in's short name does guess, since a person can rename it: <see cref="ProjectName.DefaultForStandIn"/>.
    /// </remarks>
    public string DisplayName => (Name.TrimStart('-') is { Length: > 0 } trimmed ? trimmed : Name) + NotFoundMarker;

    /// <summary>Validates a harness id of 1 to 40 of <c>a-z</c>, <c>0-9</c> and <c>-</c>, and a single folder name of at most <see cref="MaxNameLength"/> characters.</summary>
    /// <remarks>A name with a path separator, a control character, or that is <c>.</c> or <c>..</c>, is not one folder and is refused.</remarks>
    public static bool TryCreate(string? harness, string? name, out HarnessFolder folder)
    {
        folder = null!;
        if (harness is null || !HarnessPattern().IsMatch(harness))
            return false;
        if (string.IsNullOrEmpty(name) || name.Length > MaxNameLength || name is "." or ".." ||
            name.Any(c => c is '/' or '\\' || char.IsControl(c)))
            return false;
        folder = new HarnessFolder(harness, name);
        return true;
    }

    /// <summary>The key of this folder on <paramref name="machineId"/>: <c>&lt;machine id&gt;:&lt;harness&gt;:&lt;folder name&gt;</c>.</summary>
    public string KeyOn(Guid machineId) => $"{machineId}:{Harness}:{Name}";

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,39}$")]
    private static partial Regex HarnessPattern();
}
