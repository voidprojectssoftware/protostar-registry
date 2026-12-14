using System.Text;
using Protostar.Registry.Api.Search;

namespace Protostar.Registry.Api.Common;

/// <summary>One replacement an agent asks for: text it read, and what to put in its place.</summary>
/// <param name="OldText">Text from the redacted read, to be found exactly once in it.</param>
/// <param name="NewText">What replaces it; may be empty to delete it.</param>
public sealed record TextReplacement(string? OldText, string? NewText);

/// <summary>Why an edit through a redacted read was refused.</summary>
public enum RedactedEditRefusal
{
    None,

    /// <summary>The edit is malformed: no replacements, an empty <c>old_text</c>, or replacements that overlap one another.</summary>
    Invalid,

    /// <summary>An <c>old_text</c> is not in the text that was read.</summary>
    NotFound,

    /// <summary>An <c>old_text</c> is in the text that was read more than once.</summary>
    Ambiguous,

    /// <summary>An <c>old_text</c> covers part of a <c>[redacted:...]</c> marker, so it would change a secret the agent never saw.</summary>
    TouchesSecret,

    /// <summary>The new text holds <c>[redacted:</c>, which can only have come from a redacted read.</summary>
    Placeholder,

    /// <summary>A whole-content edit of a text that has redacted secrets, which would replace them with nothing the agent saw.</summary>
    WholeContentOverSecret,

    /// <summary>The stored file is not UTF-8 text, so it cannot be edited as text.</summary>
    NotText,
}

/// <summary>The stored text after an edit, or why the edit was refused.</summary>
/// <param name="Text">The new stored text; <c>null</c> when refused.</param>
/// <param name="Refusal">Why it was refused; <see cref="RedactedEditRefusal.None"/> when applied.</param>
/// <param name="Message">For a refusal, why, in words that name the file.</param>
public sealed record RedactedEditResult(string? Text, RedactedEditRefusal Refusal, string? Message)
{
    public static RedactedEditResult Refused(RedactedEditRefusal refusal, string message) => new(null, refusal, message);
}

/// <summary>Edits a stored text through its redacted view, so a secret the editor was only ever shown as a marker survives (ADR 0007).</summary>
/// <remarks>
/// <para>
/// An agent reads skills, agents and memory through redacted tools and never holds a secret's value. If it wrote back a whole
/// file, every <c>[redacted:...]</c> marker it was shown would replace the value it stood for. So an edit is a list of
/// replacements: each <see cref="TextReplacement.OldText"/> is found exactly once in the <b>redacted</b> view of the stored text,
/// must not cover any part of a marker, and is applied to the <b>stored</b> text at the place it maps to. The replacements are
/// all matched against the same view, not one after another, and must not overlap.
/// </para>
/// <para>
/// New text never holds <c>[redacted:</c>: that text can only have come from a redacted read, and storing it would store a
/// placeholder as if it were the value. The check names the file and the line of the result the text would land on. A
/// whole-content write (<see cref="Replace"/>) is allowed only when the stored text has nothing redacted, and is checked
/// the same way; so is a new file (<see cref="PlaceholderProblem"/>).
/// </para>
/// </remarks>
public static class RedactedEdit
{
    /// <summary>The text a marker starts with; new text holding it is refused.</summary>
    public const string Placeholder = "[redacted:";

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary><paramref name="stored"/> as text, or <c>null</c> when it is not UTF-8.</summary>
    /// <remarks>A byte order mark is kept as a character, so encoding the result again gives back every byte.</remarks>
    public static string? Text(byte[] stored)
    {
        try
        {
            return StrictUtf8.GetString(stored);
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }

    /// <summary>Applies <paramref name="replacements"/>, matched in the redacted view of <paramref name="stored"/>, to <paramref name="stored"/>.</summary>
    /// <param name="stored">The stored text of the version the editor read.</param>
    /// <param name="replacements">The replacements, each matched once in the redacted view.</param>
    /// <param name="file">The file's name, for messages.</param>
    public static RedactedEditResult Apply(string stored, IReadOnlyList<TextReplacement>? replacements, string file)
    {
        if (replacements is null || replacements.Count == 0)
            return RedactedEditResult.Refused(RedactedEditRefusal.Invalid, "edits is empty: give at least one { old_text, new_text }.");

        var view = SecretRedactor.RedactWithSpans(stored);
        var found = new List<(int Start, int End, string NewText, int Index)>(replacements.Count);
        for (var i = 0; i < replacements.Count; i++)
        {
            var (oldText, newText) = (replacements[i].OldText, replacements[i].NewText ?? "");
            var which = replacements.Count == 1 ? "old_text" : $"edit {i + 1}'s old_text";
            if (string.IsNullOrEmpty(oldText))
                return RedactedEditResult.Refused(RedactedEditRefusal.Invalid, $"{which} is empty: give text from {file} to replace.");

            var start = view.Text.IndexOf(oldText, StringComparison.Ordinal);
            if (start < 0)
                return RedactedEditResult.Refused(RedactedEditRefusal.NotFound, $"{which} is not in {file} as it was read. Read it again and copy the text exactly.");
            if (view.Text.IndexOf(oldText, start + 1, StringComparison.Ordinal) >= 0)
                return RedactedEditResult.Refused(RedactedEditRefusal.Ambiguous, $"{which} is in {file} more than once. Include more of the text around it so it is found once.");

            var end = start + oldText.Length;
            if (view.Spans.Any(s => start < s.End && s.Start < end))
                return RedactedEditResult.Refused(
                    RedactedEditRefusal.TouchesSecret,
                    $"{which} covers a [redacted:...] marker in {file}. The marker stands for a secret that is kept as it is; replace the text around it, not the marker.");

            found.Add((start, end, newText, i));
        }

        found.Sort((a, b) => a.Start.CompareTo(b.Start));
        for (var i = 1; i < found.Count; i++)
        {
            if (found[i].Start < found[i - 1].End)
                return RedactedEditResult.Refused(RedactedEditRefusal.Invalid, $"Edits {found[i - 1].Index + 1} and {found[i].Index + 1} overlap in {file}: make them one edit.");
        }

        var result = new StringBuilder(stored.Length);
        var at = 0;
        foreach (var (start, end, newText, index) in found)
        {
            // Nothing between a marker's end and this start is redacted, so the stored position is the view's, shifted by how
            // much longer or shorter each earlier secret is than its marker.
            var shift = view.Spans.Where(s => s.End <= start).Sum(s => s.OriginalLength - s.Length);
            var storedStart = start + shift;
            var storedEnd = end + shift;
            result.Append(stored, at, storedStart - at);
            if (LineOf(newText) is { } line)
            {
                var lineInFile = LineAt(result.ToString(), result.Length) + line - 1;
                return PlaceholderRefusal(file, lineInFile);
            }

            result.Append(newText);
            at = storedEnd;
        }

        result.Append(stored, at, stored.Length - at);
        return new RedactedEditResult(result.ToString(), RedactedEditRefusal.None, null);
    }

    /// <summary>Replaces the whole of <paramref name="stored"/> with <paramref name="content"/>, when nothing in it is redacted.</summary>
    public static RedactedEditResult Replace(string stored, string content, string file)
    {
        if (SecretRedactor.RedactWithSpans(stored).Spans.Count > 0)
            return RedactedEditResult.Refused(
                RedactedEditRefusal.WholeContentOverSecret,
                $"{file} holds redacted secrets, so it cannot be replaced whole: the secrets would be lost. Use edits instead.");
        return PlaceholderProblem(content, file) is { } refusal ? refusal : new RedactedEditResult(content, RedactedEditRefusal.None, null);
    }

    /// <summary>The refusal of <paramref name="text"/> when it holds <c>[redacted:</c>, naming <paramref name="file"/> and the line; <c>null</c> when it does not.</summary>
    public static RedactedEditResult? PlaceholderProblem(string text, string file) =>
        LineOf(text) is { } line ? PlaceholderRefusal(file, line) : null;

    private static RedactedEditResult PlaceholderRefusal(string file, int line) => RedactedEditResult.Refused(
        RedactedEditRefusal.Placeholder,
        $"{file} line {line} holds \"{Placeholder}\", which only a redacted read shows. Nothing was stored: storing it would put the placeholder in place of a value. Leave secrets out, or edit around their markers.");

    // The 1-based line of `text` the first placeholder is on, or null when there is none.
    private static int? LineOf(string text)
    {
        var at = text.IndexOf(Placeholder, StringComparison.Ordinal);
        return at < 0 ? null : LineAt(text, at);
    }

    private static int LineAt(string text, int position)
    {
        var line = 1;
        for (var i = 0; i < position; i++)
        {
            if (text[i] == '\n')
                line++;
        }

        return line;
    }
}

/// <summary>Problem <c>type</c> URIs for a write through a redacted read (ADR 0007), the same for skills, agents and memory.</summary>
public static class RedactedEditProblemTypes
{
    /// <summary>An <c>old_text</c> is not in the text read (status <c>409</c>).</summary>
    public const string TextNotFound = "https://protostar.dev/problems/edit-text-not-found";

    /// <summary>An <c>old_text</c> is in the text read more than once (status <c>409</c>).</summary>
    public const string TextAmbiguous = "https://protostar.dev/problems/edit-text-ambiguous";

    /// <summary>An <c>old_text</c> covers part of a <c>[redacted:...]</c> marker (status <c>409</c>).</summary>
    public const string TouchesSecret = "https://protostar.dev/problems/edit-touches-redacted";

    /// <summary>New text holds <c>[redacted:</c>; the title names the file and line (status <c>400</c>).</summary>
    public const string Placeholder = "https://protostar.dev/problems/redacted-placeholder";

    /// <summary>A whole-content edit of a text with redacted secrets (status <c>409</c>).</summary>
    public const string WholeContentOverSecret = "https://protostar.dev/problems/whole-content-over-redacted";

    /// <summary>The file is not UTF-8 text (status <c>400</c>).</summary>
    public const string NotText = "https://protostar.dev/problems/not-text";

    /// <summary>An edit changed an item's <c>name:</c>, which only a rename may (status <c>400</c>).</summary>
    public const string NameChanged = "https://protostar.dev/problems/name-changed";
}
