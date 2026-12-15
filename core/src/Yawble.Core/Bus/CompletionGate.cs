using System.Text.RegularExpressions;

namespace Yawble.Core.Bus;

/// <summary>
/// What deliverable_complete checks before it accepts a declaration: the backlog item's cards are all Done, and the
/// declaration does not itself list work as left. A declaration that begins "Partially done" is accepted and marked as such
/// (the person then accepts it, continues it or closes it).
/// </summary>
public static partial class CompletionGate
{
    public const string PartialPrefix = "Partially done";

    public static bool IsPartial(string delivered) =>
        delivered.TrimStart().StartsWith(PartialPrefix, StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex(@"still\s+(open|outstanding|to\s+do)|not\s+(yet\s+)?(done|run|tested|verified|built|finished)|needs?\s+(a\s+)?host\s+run|\bremaining\b|\bremains\b|left\s+(open|to\s+do)|\bunfinished\b|\bnot\s+implemented\b",
        RegexOptions.IgnoreCase)]
    private static partial Regex OpenWork();

    [GeneratedRegex(@"\b(no|nothing|none|without|zero)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Negation();

    /// <summary>The first line of <paramref name="delivered"/> that lists work as open, not done, remaining or needing a host run; null when none does.</summary>
    public static string? OpenWorkLine(string delivered)
    {
        foreach (var raw in delivered.Split('\n'))
        {
            var line = raw.Trim();
            foreach (Match m in OpenWork().Matches(line))
            {
                // "nothing remaining", "no work left to do": a negation just before the words is not open work.
                var before = line[..m.Index];
                if (Negation().IsMatch(before.Length > 40 ? before[^40..] : before)) continue;
                return line.Length > 160 ? line[..160] + "..." : line;
            }
        }
        return null;
    }

    /// <summary>The refusal text when <paramref name="notDone"/> cards of the item are not Done or the text lists open work; null when the declaration may go through as it is.</summary>
    public static string? Problem(string? itemLabel, IReadOnlyList<(long Id, string Title, string Lane)> notDone, string delivered)
    {
        var reasons = new List<string>();
        if (notDone.Count != 0)
        {
            reasons.Add($"{itemLabel ?? "the backlog item"} still has cards that are not Done: " +
                string.Join(", ", notDone.Select(c => $"card {c.Id} \"{c.Title}\" ({c.Lane})")));
        }
        if (OpenWorkLine(delivered) is { } line) reasons.Add($"the completion text lists work as left: \"{line}\"");
        if (reasons.Count == 0) return null;
        return "deliverable completion refused: " + string.Join("; ", reasons) + ". Finish the work, or declare it again with the text starting " +
            $"\"{PartialPrefix}:\" and what is left, so the person can accept it, continue it or close it.";
    }
}
