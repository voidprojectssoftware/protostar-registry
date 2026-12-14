using System.Text.RegularExpressions;
using Protostar.Registry.Api.Common;

namespace Protostar.Registry.Api.Projects;

/// <summary>A project's short name: the handle a person types for it, unique among the owner's projects (ADR 0010).</summary>
/// <remarks>
/// <para>
/// <see cref="PlainName"/>'s rule in lowercase: 1 to 64 of <c>a-z</c>, <c>0-9</c>, <c>.</c>, <c>_</c> and <c>-</c>, starting with a
/// letter or digit, so it needs no quoting in a shell or a URL. What a person types is folded to lowercase first, so names are
/// unique and matched ignoring case while only one spelling is stored. A name that reads as a project id is refused: an id
/// always means the project it is.
/// </para>
/// <para>
/// A project the registry creates gets a default (<see cref="DefaultFor"/>, <see cref="DefaultForStandIn"/>), made unique with
/// <c>-2</c>, <c>-3</c> and so on (<see cref="FirstFree"/>). The migration that introduced names (<c>ProjectNames</c>) applies the
/// same rule in SQL; change one and the other must change with it.
/// </para>
/// </remarks>
public sealed partial record ProjectName
{
    /// <summary>The longest name.</summary>
    public const int MaxLength = PlainName.MaxLength;

    /// <summary>What a stand-in's default name ends with (ADR 0008), so no one takes it for a checkout's.</summary>
    public const string UnplacedMarker = "-unplaced";

    /// <summary>The rule in words, to follow "A project's name is".</summary>
    public const string Rule = "1 to 64 letters, digits, '.', '_' or '-', starting with a letter or digit, and not a project id; uppercase is stored as lowercase";

    /// <summary>The default when nothing usable is left of what a name is made from.</summary>
    private const string Fallback = "project";

    private ProjectName(string value) => Value = value;

    /// <summary>The name, in lowercase.</summary>
    public string Value { get; }

    public override string ToString() => Value;

    /// <summary>Reads a name a person typed, folding it to lowercase; <c>false</c> when it breaks the rule (<see cref="Rule"/>).</summary>
    public static bool TryCreate(string? text, out ProjectName name)
    {
        name = null!;
        var folded = Fold(text?.Trim() ?? "");
        if (!PlainName.IsValid(folded) || LooksLikeId(folded))
            return false;
        name = new ProjectName(folded);
        return true;
    }

    /// <summary>Rehydrates a name already stored; for the persistence layer only.</summary>
    public static ProjectName FromTrusted(string value) => new(value);

    /// <summary>The default name for a project whose origin (ADR 0002's display name: a remote URL or a folder) is <paramref name="origin"/>.</summary>
    /// <remarks>
    /// The last path segment of the origin, so <c>github.com/acme/protostar-cli</c> and <c>/home/me/src/protostar-cli</c> both
    /// give <c>protostar-cli</c>: lowercased, every run of other characters made one <c>-</c>, and <c>-</c>, <c>.</c> and <c>_</c>
    /// trimmed from both ends. Nothing left gives <c>project</c>; something that reads as an id gets <c>project-</c> in front.
    /// </remarks>
    public static ProjectName DefaultFor(string origin)
    {
        var slug = Slug(LastSegment(origin), MaxLength);
        return new ProjectName(LooksLikeId(slug) ? $"{Fallback}-{slug}" : slug);
    }

    /// <summary>The default name for the stand-in of the harness folder <paramref name="folderName"/> (ADR 0008).</summary>
    /// <remarks>
    /// The part after the folder name's last <c>-</c>, made a name as <see cref="DefaultFor"/> does, then <see cref="UnplacedMarker"/>:
    /// <c>-home-me-src-zoe</c> gives <c>zoe-unplaced</c>. Picking that part guesses where the folder's last segment starts
    /// (<c>-src-my-repo</c> gives <c>repo-unplaced</c>), which ADR 0002 rule 6 forbids for a path or an identity. A default name is
    /// neither: it only has to be short and recognisable, the person can rename it, and the origin keeps the folder name whole.
    /// </remarks>
    public static ProjectName DefaultForStandIn(string folderName)
    {
        var last = folderName.Split('-').LastOrDefault(s => s.Length > 0) ?? "";
        return new ProjectName(Slug(last, MaxLength - UnplacedMarker.Length) + UnplacedMarker);
    }

    /// <summary>This name, or the first of <c>name-2</c>, <c>name-3</c>, ... that is not in <paramref name="taken"/>.</summary>
    /// <remarks>A suffix that would pass <see cref="MaxLength"/> shortens the name before it, never the suffix.</remarks>
    public ProjectName FirstFree(IReadOnlySet<string> taken)
    {
        if (!taken.Contains(Value))
            return this;
        for (var n = 2; ; n++)
        {
            var candidate = NumberedForm(n);
            if (!taken.Contains(candidate))
                return new ProjectName(candidate);
        }
    }

    /// <summary>Whether <paramref name="name"/> is this name or one of the numbered forms <see cref="FirstFree"/> makes of it.</summary>
    /// <remarks>Tells a project still named by the registry's default from one a person renamed.</remarks>
    public bool IsOrNumbers(string name)
    {
        if (name == Value)
            return true;
        var dash = name.LastIndexOf('-');
        return dash > 0 && int.TryParse(name.AsSpan(dash + 1), System.Globalization.NumberStyles.None, null, out var n) && n >= 2 &&
            name == NumberedForm(n);
    }

    private string NumberedForm(int n)
    {
        var suffix = $"-{n}";
        return TrimEnds(Value[..Math.Min(Value.Length, MaxLength - suffix.Length)], bothEnds: false) + suffix;
    }

    // Only A to Z: char.ToLowerInvariant maps a few other characters (the Kelvin sign) to ASCII letters, which SQL's translate does not.
    private static string Fold(string text) => string.Create(text.Length, text, (span, source) =>
    {
        for (var i = 0; i < source.Length; i++)
            span[i] = source[i] is >= 'A' and <= 'Z' ? (char)(source[i] + 32) : source[i];
    });

    private static string Slug(string text, int maxLength)
    {
        var slug = TrimEnds(Disallowed().Replace(Fold(text), "-"), bothEnds: true);
        slug = TrimEnds(slug[..Math.Min(slug.Length, maxLength)], bothEnds: false);
        return slug.Length == 0 ? Fallback : slug;
    }

    private static string TrimEnds(string text, bool bothEnds) => bothEnds ? text.Trim('-', '.', '_') : text.TrimEnd('-', '.', '_');

    // After the last separator, once separators at the end are dropped; the whole text when there is none.
    private static string LastSegment(string path)
    {
        var trimmed = path.TrimEnd('/', '\\');
        return trimmed[(trimmed.LastIndexOfAny(['/', '\\']) + 1)..];
    }

    // The two forms of a Guid a name could take once lowercase and free of braces: Guid.TryParse would read either.
    private static bool LooksLikeId(string name) => IdShaped().IsMatch(name);

    [GeneratedRegex("[^a-z0-9._-]+")]
    private static partial Regex Disallowed();

    [GeneratedRegex("^([0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}|[0-9a-f]{32})$")]
    private static partial Regex IdShaped();
}
