using Yawble.Core.Bus;

namespace Yawble.Core.Board;

/// <summary>
/// A tester's card reaches Done only once that tester has tested it, or with a reason on the card.
/// <list type="bullet">
/// <item>Who is a tester (<see cref="IsTester"/>): a member other than the Manager whose name starts with "Tester"
///   ("Tester Wren" is TesterWren), or whose role or job title has one of the words test, tester, testers, testing or QA,
///   any case. The job title is the job text before its first colon ("Tester: builds and tests" is "Tester"), or its
///   first line when it has no colon. Whole words only, so "latest", "contest" or "attestation" are not hits; and
///   "tests" / "tested" are not tester words, so "Writes the code and its unit tests" is not a tester.</item>
/// <item>Whose card it is: the card's member now, or any member it was assigned to ("Assigned to X:" on the trail).</item>
/// <item>Has it been tested (<see cref="UntestedTester"/>): one tester of the card is enough, and only its own hand-back or finished run
///   ("handed back" / "run ended" under its name) after the card's latest assignment counts, and a finished run only
///   when that run handed back (a run cut off after its final answer still ends "completed", exit -1). A
///   failed (crashed) run, a run that ended without a hand-back, a run before the card was last assigned or told new work, its progress, questions and board comments do not.
///   A wake-up the tester asked for (wake_me) or the app's reminder is not new work: the run it starts, ending with no
///   hand-back, leaves an earlier hand-back counting.
///   A verdict line (kind "verdict": the tester's hand-back on another card named this one) counts too; a hand-back here
///   that gave its verdicts to other cards only (the board's "No verdict on this card in ..." note) does not.</item>
/// </list>
/// </summary>
public static class TesterRule
{
    private static readonly HashSet<string> TesterWords = new(["test", "tester", "testers", "testing", "qa"], StringComparer.OrdinalIgnoreCase);

    /// <summary>The trail text of a finished run that handed back: the only "run ended" that counts as tested.</summary>
    public const string RanAndHandedBack = "run ended (handed back)";

    /// <summary>
    /// The trail text of a finished run (agent.completed), from its payload's <c>handedBack</c> and <c>run.exitCode</c>.
    /// A run killed after its final answer is still recorded as completed (exit -1), so only <c>handedBack: true</c>
    /// says the run finished its work; a missing <c>handedBack</c> (the Manager's runs, old messages) is not a hand-back.
    /// </summary>
    public static string RunEndedText(System.Text.Json.Nodes.JsonObject? payload)
    {
        var handedBack = payload?["handedBack"] is System.Text.Json.Nodes.JsonValue h && h.TryGetValue<bool>(out var b) && b;
        if (handedBack) return RanAndHandedBack;
        var exit = payload?["run"]?["exitCode"] is System.Text.Json.Nodes.JsonValue x && x.TryGetValue<int>(out var code) && code != 0
            ? $", exit {code}" : "";
        return $"run ended (no hand-back{exit})";
    }

    /// <summary>The trail text of a run that ended by itself (exit code 0) without a hand-back.</summary>
    public const string RanWithoutHandBack = "run ended (no hand-back)";

    /// <summary>Whether a trail entry means the tester's work on the card is finished: its hand-back, or its run's end
    /// when that run handed back. A "run ended" with any other text (no hand-back, cut off, or from before this rule)
    /// does not count.</summary>
    private static bool Ran(TrailRow t) =>
        t.Kind == "handed back" || (t.Kind == "run ended" && t.Text == RanAndHandedBack);

    public static bool IsTester(MemberRow m) =>
        !string.Equals(m.Role, "manager", StringComparison.OrdinalIgnoreCase) && IsTester(m.Name, m.Role, m.Instructions);

    public static bool IsTester(string? name, string? role, string? job) =>
        (name ?? "").TrimStart().StartsWith("Tester", StringComparison.OrdinalIgnoreCase)
        || HasTesterWord(role) || HasTesterWord(JobTitle(job));

    /// <summary>The job's title: the text before its first colon, or its first line when it has none.</summary>
    public static string JobTitle(string? job)
    {
        var t = (job ?? "").Trim();
        var colon = t.IndexOf(':');
        if (colon >= 0) return t[..colon];
        var nl = t.IndexOf('\n');
        return nl >= 0 ? t[..nl] : t;
    }

    private static bool HasTesterWord(string? s)
    {
        if (string.IsNullOrEmpty(s)) return false;
        var start = -1;
        for (var i = 0; i <= s.Length; i++)
        {
            var letter = i < s.Length && char.IsLetter(s[i]);
            if (letter && start < 0) start = i;
            else if (!letter && start >= 0)
            {
                if (TesterWords.Contains(s[start..i])) return true;
                start = -1;
            }
        }
        return false;
    }

    /// <summary>Each team's testers, by team name (any case).</summary>
    public static Dictionary<string, HashSet<string>> ByTeam(IEnumerable<MemberRow> members)
    {
        var map = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in members.Where(IsTester))
        {
            if (!map.TryGetValue(m.Team, out var set)) map[m.Team] = set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            set.Add(m.Name);
        }
        return map;
    }

    /// <summary>
    /// The tester the card waits for: null when it is no tester's card, or when any tester it was ever assigned to has
    /// tested it since its latest assignment; else its member when that is a tester, or the first tester it was assigned to.
    /// </summary>
    public static string? UntestedTester(CardRow card, IReadOnlyList<TrailRow> trail, IReadOnlySet<string> testers)
    {
        var forWhom = TestersFor(card, trail, testers);
        if (forWhom.Count == 0) return null;
        var from = LatestAssignment(trail) + 1;
        return forWhom.Any(tester => Tested(trail, from, tester)) ? null : forWhom[0];
    }

    /// <summary>
    /// A tester of the card whose newest run on it since the latest assignment ended by itself (handed back, or not, with
    /// exit code 0); null when none. A run that was cut off or failed carries its exit code in the trail text.
    /// </summary>
    public static string? FinishedRunTester(CardRow card, IReadOnlyList<TrailRow> trail, IReadOnlySet<string> testers)
    {
        var from = LatestAssignment(trail) + 1;
        return TestersFor(card, trail, testers).FirstOrDefault(tester => LastRunEnd(trail, from, tester) is RanAndHandedBack or RanWithoutHandBack);
    }

    /// <summary>The text of the member's newest "run ended" line from trail line <paramref name="from"/> on; null when none.</summary>
    public static string? LastRunEnd(IReadOnlyList<TrailRow> trail, int from, string member) =>
        trail.Skip(Math.Max(0, from))
            .LastOrDefault(t => t.Kind == "run ended" && string.Equals(t.Source, member, StringComparison.OrdinalIgnoreCase))?.Text;

    private static List<string> TestersFor(CardRow card, IReadOnlyList<TrailRow> trail, IReadOnlySet<string> testers) =>
        testers.Count == 0 ? [] : [.. trail.Where(t => t.Kind == "assigned" && t.Text.StartsWith("Assigned to ", StringComparison.Ordinal))
            .Select(t => t.Text["Assigned to ".Length..].Split(':')[0].Trim())
            .Prepend(card.Member ?? "")
            .Where(testers.Contains).Distinct(StringComparer.OrdinalIgnoreCase)];

    /// <summary>The kind of a trail line that records a tester's verdict named for this card in a hand-back on another card.</summary>
    public const string VerdictKind = "verdict";

    /// <summary>How the board's note starts when a tester's hand-back on this card gave its verdicts to other cards only.</summary>
    public const string NoVerdictPrefix = "No verdict on this card in ";

    /// <summary>
    /// Whether <paramref name="tester"/> tested the card from trail line <paramref name="from"/> on: a verdict line from it
    /// (its hand-back on another card named this one), its hand-back here, or its run's end that handed back. A hand-back
    /// here the board noted as giving no verdict on this card (<see cref="NoVerdictPrefix"/>, the line right after it)
    /// does not count, nor does the end of that run.
    /// </summary>
    private static bool Tested(IReadOnlyList<TrailRow> trail, int from, string tester)
    {
        var noVerdict = false;
        for (var i = Math.Max(0, from); i < trail.Count; i++)
        {
            var t = trail[i];
            if (!string.Equals(t.Source, tester, StringComparison.OrdinalIgnoreCase)) continue;
            if (t.Kind == VerdictKind) return true;
            if (t.Kind == "handed back")
            {
                noVerdict = i + 1 < trail.Count && IsNoVerdictNote(trail[i + 1]);
                if (!noVerdict) return true;
            }
            else if (Ran(t) && !noVerdict) return true;
        }
        return false;
    }

    /// <summary>The board's note that the hand-back just before it gave this card no verdict.</summary>
    public static bool IsNoVerdictNote(TrailRow t) =>
        t.Kind == "comment" && t.Source == BoardProjector.BoardSource && t.Text.StartsWith(NoVerdictPrefix, StringComparison.Ordinal);

    /// <summary>
    /// The index of the card's latest assignment: a claim ("assigned") or new work told to its member by a teammate
    /// ("told" from anyone but the person, the schedule or a wake-up - those are answers, notices and reminders, not new
    /// work, so a reminder run that ends without a hand-back keeps the tester's earlier verdict). -1 when none.
    /// </summary>
    public static int LatestAssignment(IReadOnlyList<TrailRow> trail)
    {
        for (var i = trail.Count - 1; i >= 0; i--)
        {
            var t = trail[i];
            if (t.Kind == "assigned") return i;
            if (t.Kind == "told" && t.Source is not ("you" or "schedule" or BusEngine.WakeSource)) return i;
        }
        return -1;
    }
}
