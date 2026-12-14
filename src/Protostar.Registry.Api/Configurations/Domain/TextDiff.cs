using System.Text;

namespace Protostar.Registry.Api.Configurations;

/// <summary>A unified line diff of two texts, as <c>diff -u</c> prints it, for showing how a file differs between two documents.</summary>
/// <remarks>
/// Lines are matched by a longest common subsequence, with three lines of context around each change. Line endings are
/// normalised to <c>\n</c> first, so a file checked out with CRLF on Windows and LF elsewhere does not differ on every line;
/// the hashes still say the bytes differ. Texts whose line counts multiply past <see cref="MaxCells"/> get no line diff,
/// since the table would cost more than the files are worth to read.
/// </remarks>
public static class TextDiff
{
    /// <summary>The most cells (left lines times right lines) a diff is computed over.</summary>
    public const long MaxCells = 4_000_000;

    private const int Context = 3;

    /// <summary>The unified diff from <paramref name="left"/> to <paramref name="right"/>.</summary>
    /// <returns>The diff with <c>---</c> and <c>+++</c> headers; an empty string when the texts have the same lines; <c>null</c> when too large.</returns>
    public static string? Unified(string left, string right, string leftName, string rightName)
    {
        var a = Lines(left);
        var b = Lines(right);
        if ((long)a.Length * b.Length > MaxCells)
            return null;

        var ops = Script(a, b);
        if (ops.All(o => o.Kind == ' '))
            return "";

        var output = new StringBuilder().Append("--- ").Append(leftName).Append('\n').Append("+++ ").Append(rightName).Append('\n');
        var i = 0;
        while (i < ops.Count)
        {
            if (ops[i].Kind == ' ')
            {
                i++;
                continue;
            }

            // A hunk: from up to Context lines before this change to Context lines after the last change within reach.
            var start = Math.Max(0, i - Context);
            var end = i;
            while (end < ops.Count)
            {
                if (ops[end].Kind != ' ')
                {
                    end++;
                    continue;
                }

                var next = end;
                while (next < ops.Count && ops[next].Kind == ' ')
                    next++;
                if (next == ops.Count || next - end > 2 * Context)
                    break;
                end = next;
            }

            end = Math.Min(ops.Count, end + Context);
            var hunk = ops.GetRange(start, end - start);
            var leftStart = ops[start].LeftLine;
            var rightStart = ops[start].RightLine;
            var leftCount = hunk.Count(o => o.Kind != '+');
            var rightCount = hunk.Count(o => o.Kind != '-');
            output.Append("@@ -").Append(Range(leftStart, leftCount)).Append(" +").Append(Range(rightStart, rightCount)).Append(" @@\n");
            foreach (var op in hunk)
                output.Append(op.Kind).Append(op.Text).Append('\n');
            i = end;
        }

        return output.ToString();
    }

    private readonly record struct Op(char Kind, string Text, int LeftLine, int RightLine);

    private static string Range(int start, int count) => count == 0 ? $"{start - 1},0" : count == 1 ? $"{start}" : $"{start},{count}";

    private static string[] Lines(string text)
    {
        var normalised = text.Replace("\r\n", "\n", StringComparison.Ordinal);
        if (normalised.Length == 0)
            return [];
        if (normalised.EndsWith('\n'))
            normalised = normalised[..^1];
        return normalised.Split('\n');
    }

    // The edit script, each op with the 1-based line it is at on each side.
    private static List<Op> Script(string[] a, string[] b)
    {
        var lcs = new int[a.Length + 1, b.Length + 1];
        for (var i = a.Length - 1; i >= 0; i--)
        {
            for (var j = b.Length - 1; j >= 0; j--)
                lcs[i, j] = a[i] == b[j] ? lcs[i + 1, j + 1] + 1 : Math.Max(lcs[i + 1, j], lcs[i, j + 1]);
        }

        var ops = new List<Op>();
        int x = 0, y = 0;
        while (x < a.Length || y < b.Length)
        {
            if (x < a.Length && y < b.Length && a[x] == b[y])
            {
                ops.Add(new Op(' ', a[x], x + 1, y + 1));
                x++;
                y++;
            }
            else if (x < a.Length && (y == b.Length || lcs[x + 1, y] >= lcs[x, y + 1]))
            {
                // Removals before additions, as diff -u prints them.
                ops.Add(new Op('-', a[x], x + 1, y + 1));
                x++;
            }
            else
            {
                ops.Add(new Op('+', b[y], x + 1, y + 1));
                y++;
            }
        }

        return ops;
    }
}
