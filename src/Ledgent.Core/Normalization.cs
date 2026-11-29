using System.Globalization;
using System.Text;
using Ledgent.Core.Model;

namespace Ledgent.Core;

/// <summary>Body normalization. SPEC.md §3.6, applied before length validation and classification.</summary>
public static class Normalization
{
    public const int MaxFenceLines = 10;

    /// <summary>
    /// Normalizes a body: NFC, CRLF to LF, trailing whitespace stripped per line,
    /// runs of three or more blank lines collapsed to one.
    /// </summary>
    /// <exception cref="LedgentException">
    /// If the result contains a control character other than LF, or a fenced code block
    /// longer than <see cref="MaxFenceLines"/> lines.
    /// </exception>
    public static string NormalizeBody(string body)
    {
        ArgumentNullException.ThrowIfNull(body);

        var text = body.Normalize(NormalizationForm.FormC)
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace("\r", "\n", StringComparison.Ordinal);

        var lines = text.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            lines[i] = lines[i].TrimEnd();
        }

        var collapsed = CollapseBlankRuns(lines);
        var result = string.Join('\n', collapsed).Trim('\n');

        // §3.6 rejects on "the result", so these run last: a trailing tab is stripped by
        // the step above and must not cause a rejection, while an interior one must.
        RejectControlCharacters(result);
        RejectLongFences(result);
        return result;
    }

    /// <summary>
    /// Longest fenced code block in the text, in lines of content. Shared by §3.6 and
    /// classifier rule R6 so the two cannot disagree.
    /// </summary>
    public static int LongestFenceLength(string text)
    {
        var longest = 0;
        var current = -1;

        foreach (var line in text.Split('\n'))
        {
            var isFence = line.TrimStart().StartsWith("```", StringComparison.Ordinal);
            if (isFence)
            {
                if (current < 0)
                {
                    current = 0;
                }
                else
                {
                    longest = Math.Max(longest, current);
                    current = -1;
                }
            }
            else if (current >= 0)
            {
                current++;
            }
        }

        // An unterminated fence still counts: its content is code regardless.
        if (current > 0)
        {
            longest = Math.Max(longest, current);
        }

        return longest;
    }

    private static void RejectControlCharacters(string text)
    {
        foreach (var c in text)
        {
            if (c == '\n')
            {
                continue;
            }

            if (char.GetUnicodeCategory(c) == UnicodeCategory.Control)
            {
                throw new LedgentException(
                    ErrorCode.InvalidEntry,
                    $"body contains control character U+{(int)c:X4}; only LF is permitted",
                    "body");
            }
        }
    }

    private static void RejectLongFences(string text)
    {
        var longest = LongestFenceLength(text);
        if (longest > MaxFenceLines)
        {
            throw new LedgentException(
                ErrorCode.InvalidEntry,
                $"body contains a {longest}-line fenced code block; the limit is {MaxFenceLines}. "
                    + "Reference a commit and path instead of embedding code (SPEC.md R6)",
                "body");
        }
    }

    private static List<string> CollapseBlankRuns(string[] lines)
    {
        var output = new List<string>(lines.Length);
        var blankRun = 0;

        foreach (var line in lines)
        {
            if (line.Length == 0)
            {
                blankRun++;
                continue;
            }

            AppendBlankRun(output, blankRun);
            blankRun = 0;
            output.Add(line);
        }

        AppendBlankRun(output, blankRun);
        return output;
    }

    private static void AppendBlankRun(List<string> output, int blankRun)
    {
        // Runs of three or more collapse to a single blank line; one or two are kept.
        var emit = blankRun >= 3 ? 1 : blankRun;
        for (var i = 0; i < emit; i++)
        {
            output.Add(string.Empty);
        }
    }
}
