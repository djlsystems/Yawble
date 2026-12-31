using System.Globalization;
using System.Text.RegularExpressions;

namespace Yawble.Core.Board;

/// <summary>
/// Finds the backlog numbers a text names, as a person writes them (B005, B1005): the capital B and a label's digits, not part
/// of a word, a path, a branch or file name, a link, a web address, code or a quotation.
/// </summary>
public static partial class BacklogNumbers
{
    private const char Hidden = '\uE000';

    // Spans never read, in the order they are hidden: fenced code, quoted lines, inline code (any run of backticks), a whole
    // link (text and target), a web address, text in straight or curly double quotes.
    private static readonly Regex[] Spans =
    [
        FencedCode(), QuotedLine(), InlineCode(), Link(), Address(), StraightQuotes(), CurlyQuotes(),
    ];

    [GeneratedRegex("```.*?```", RegexOptions.Singleline)] private static partial Regex FencedCode();
    [GeneratedRegex(@"^[ \t]*>.*$", RegexOptions.Multiline)] private static partial Regex QuotedLine();
    [GeneratedRegex(@"(?<!`)(`+)(?!`).+?(?<!`)\1(?!`)")] private static partial Regex InlineCode();
    [GeneratedRegex(@"\[[^\]\r\n]*\]\([^)\r\n]*\)")] private static partial Regex Link();
    [GeneratedRegex(@"\b(?:https?|ftp|file)://\S+", RegexOptions.IgnoreCase)] private static partial Regex Address();
    [GeneratedRegex("\"[^\"\\r\\n]*\"")] private static partial Regex StraightQuotes();
    [GeneratedRegex("\u201C[^\u201D\\r\\n]*\u201D")] private static partial Regex CurlyQuotes();

    // B and three digits (a label is padded to three) or more without a leading zero, not glued to what comes before or after.
    [GeneratedRegex(@"(?<![\w/\\.#@:-])B(0\d\d|[1-9]\d{2,})(?![\w/\\-]|\.\w|:\w)")] private static partial Regex Number();

    /// <summary>The numbers the text names, one entry per place it stands (a number named twice is listed twice).</summary>
    public static IEnumerable<long> In(string? text)
    {
        if (string.IsNullOrEmpty(text) || !text.Contains('B')) yield break;
        var work = text;
        foreach (var span in Spans)
            work = span.Replace(work, m => new string(Hidden, m.Length));
        foreach (Match m in Number().Matches(work))
            if (long.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n > 0)
                yield return n;
    }

    /// <summary>How often each number the <paramref name="wanted"/> accepts stands in the texts together.</summary>
    public static Dictionary<long, int> Count(Func<long, bool> wanted, params string?[] texts)
    {
        var counts = new Dictionary<long, int>();
        foreach (var text in texts)
            foreach (var n in In(text))
                if (wanted(n)) counts[n] = counts.GetValueOrDefault(n) + 1;
        return counts;
    }
}
