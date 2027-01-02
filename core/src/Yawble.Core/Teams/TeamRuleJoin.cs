using System.Diagnostics;
using System.Text.RegularExpressions;
using Yawble.Core.Integrations;

namespace Yawble.Core.Teams;

/// <summary>A rule as the join reads and writes it: a pattern and what happens (allow, ask or deny).</summary>
public sealed record RuleRow(string Pattern, string Decision);

/// <summary>A row that is not carried: <see cref="Because"/> is the pattern that caused it.</summary>
public sealed record RuleLeftOut(string Pattern, string Decision, string Because);

/// <summary>A row that is carried with a stricter decision than it had: <see cref="Because"/> is the pattern that caused it.</summary>
public sealed record RuleStricter(string Pattern, string From, string To, string Because);

/// <summary>What <see cref="TeamRuleJoin.Join"/> made: the rows to write for the moved team, what was left out or made stricter, and how many rows of the all-teams rules here were copied.</summary>
public sealed record RuleJoinResult(IReadOnlyList<RuleRow> Rows, IReadOnlyList<RuleLeftOut> LeftOut, IReadOnlyList<RuleStricter> Stricter, int Copied);

/// <summary>
/// Joins the rules of a moved team: the layers are read in order (team, all teams, the CLI's preset) and the first layer with a match decides, so a row
/// written for the moved team beats every all-teams row on this computer, and two old layers written into one layer compete by length. The old team's
/// rows and the old all-teams rows, and the all-teams rows here, are turned into one list for the team layer such that: what the old computer's rules,
/// preset or default made ask or refuse is never allowed here without asking; what a rule of the old computer refused is refused; what the all-teams
/// rules here refuse is refused. The price is that a pattern that overlaps another only partly can get stricter. Pure: no database, no clock but the
/// join's own time budget.
/// </summary>
public static class TeamRuleJoin
{
    /// <summary>All the time "covers" may take for one entry; a timeout or a used-up budget means "does not cover", which only makes the result stricter.</summary>
    public static readonly TimeSpan CoverBudget = TimeSpan.FromSeconds(2);

    private enum From { Team, OldAll, HereDeny, HereCopy }

    private sealed class Item(string pattern, string decision, From from)
    {
        public string Pattern { get; } = pattern;
        public string Decision { get; set; } = decision;
        public From From { get; } = from;
        public string First { get; } = decision;
    }

    /// <param name="exact">An API or website: patterns are exact action ids. False: a CLI or an MCP server, whose patterns are words with <c>*</c>.</param>
    public static RuleJoinResult Join(bool exact, IReadOnlyList<RuleRow> oldTeam, IReadOnlyList<RuleRow> oldAll, IReadOnlyList<RuleRow> hereAll)
    {
        var m = new Matcher(exact);
        var leftOut = new List<RuleLeftOut>();
        var stricter = new List<RuleStricter>();

        // (0) The rules are stored and matched trimmed; the steps compare the text itself.
        var team = Clean(oldTeam, From.Team);
        var all = Clean(oldAll, From.OldAll);
        var here = Clean(hereAll, From.HereDeny);

        // (1) every row of the old team
        var list = new List<Item>(team);

        // (2) each old all-teams row that no old team row covers; if it outranks an old team row, an allow is left out and an ask becomes a deny
        foreach (var r in all)
        {
            if (team.Any(t => m.Covers(t.Pattern, r.Pattern) && !(m.IsKind(t.Pattern) && Rank(r.Decision) > Rank(t.Decision)))) continue;
            if (team.FirstOrDefault(t => m.Outranks(r, t)) is { } cause)
            {
                if (r.Decision == Decisions.Allow) { leftOut.Add(new RuleLeftOut(r.Pattern, r.Decision, cause.Pattern)); continue; }
                Strengthen(r, Decisions.Deny, cause, stricter);
            }
            list.Add(r);
        }

        // a rule for read-only lookups gives way to any ask or deny that may be about such a line, which a move would otherwise mark as one that it beats
        foreach (var x in list.Where(x => x.Decision == Decisions.Allow && m.IsKind(x.Pattern)).ToList())
        {
            if (list.FirstOrDefault(s => s.Decision != Decisions.Allow && m.Overlap(x.Pattern, s.Pattern)) is not { } cause) continue;
            list.Remove(x);
            leftOut.Add(new RuleLeftOut(x.Pattern, x.Decision, cause.Pattern));
        }

        // (3) any row taken so far that outranks a deny of the all-teams rules here: an allow is left out, an ask becomes a deny
        var denies = here.Where(h => h.Decision == Decisions.Deny).ToList();
        foreach (var x in list.ToList())
        {
            if (denies.FirstOrDefault(d => m.Outranks(x, d)) is not { } cause) continue;
            if (x.Decision == Decisions.Allow) { list.Remove(x); leftOut.Add(new RuleLeftOut(x.Pattern, x.Decision, cause.Pattern)); }
            else Strengthen(x, Decisions.Deny, cause, stricter);
        }

        // (4) every deny of the all-teams rules here
        var fromOld = list.ToList();
        foreach (var d in denies) list.Add(new Item(d.Pattern, d.Decision, From.HereDeny));

        // (5) each allow and ask of the all-teams rules here that no row still in the list from steps 1 to 3 covers, as an ask; as a deny when it outranks a deny from steps 1 to 3
        var oldDenies = fromOld.Where(x => x.Decision == Decisions.Deny).ToList();
        foreach (var h in here.Where(h => h.Decision != Decisions.Deny))
        {
            if (fromOld.Any(x => m.Covers(x.Pattern, h.Pattern))) continue;
            var copy = new Item(h.Pattern, Decisions.Ask, From.HereCopy);
            if (oldDenies.FirstOrDefault(d => m.Outranks(h, d)) is { } cause)
            {
                stricter.Add(new RuleStricter(h.Pattern, h.Decision, Decisions.Deny, cause.Pattern));
                copy.Decision = Decisions.Deny;
            }
            list.Add(copy);
        }

        // (6) one row per pattern: the strictest stays (a tie keeps the first)
        var kept = new List<Item>();
        var byPattern = new Dictionary<string, Item>(exact ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
        foreach (var x in list)
        {
            if (!byPattern.TryGetValue(x.Pattern, out var have)) { byPattern[x.Pattern] = x; kept.Add(x); continue; }
            if (Rank(x.Decision) > Rank(have.Decision))
            {
                kept[kept.IndexOf(have)] = x;
                byPattern[x.Pattern] = x;
                Lost(have, x, stricter);
            }
            else Lost(x, have, stricter);
        }

        return new RuleJoinResult([.. kept.Select(k => new RuleRow(k.Pattern, k.Decision))], leftOut, stricter, kept.Count(k => k.From is From.HereDeny or From.HereCopy));
    }

    /// <summary>A row of the old computer that lost its place to a stricter row of the same pattern is, in effect, made stricter.</summary>
    private static void Lost(Item gone, Item stays, List<RuleStricter> stricter)
    {
        if (gone.From is From.HereDeny or From.HereCopy || Rank(gone.Decision) >= Rank(stays.Decision)) return;
        stricter.Add(new RuleStricter(gone.Pattern, gone.Decision, stays.Decision, stays.Pattern));
    }

    private static void Strengthen(Item x, string to, Item cause, List<RuleStricter> stricter)
    {
        stricter.Add(new RuleStricter(x.Pattern, x.Decision, to, cause.Pattern));
        x.Decision = to;
    }

    private static List<Item> Clean(IReadOnlyList<RuleRow> rows, From from) =>
        [.. rows.Select(r => (Pattern: (r.Pattern ?? "").Trim(), Decision: (r.Decision ?? "").Trim().ToLowerInvariant()))
            .Where(r => r.Pattern.Length > 0 && Decisions.All.Contains(r.Decision))
            .Select(r => new Item(r.Pattern, r.Decision, from))];

    /// <summary>Allow, ask, deny in rising strictness.</summary>
    private static int Rank(string decision) => decision switch { Decisions.Deny => 2, Decisions.Ask => 1, _ => 0 };

    private static int Literal(string pattern) => pattern.Count(c => c != '*');

    private sealed class Matcher(bool exact)
    {
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private readonly Dictionary<string, Regex> _regexes = new(StringComparer.Ordinal);

        /// <summary>The same expression as <see cref="CliRules.Matches"/>, built once per pattern.</summary>
        private Regex RegexOf(string pattern)
        {
            if (_regexes.TryGetValue(pattern, out var have)) return have;
            var p = pattern.Trim();
            var words = p.Length > 2 && p.EndsWith(" *", StringComparison.Ordinal);
            var body = words ? p[..^2] : p;
            var regex = "^" + string.Join(".*", body.Split('*').Select(Regex.Escape)) + (words ? "( .*)?" : "") + "$";
            return _regexes[pattern] = new Regex(regex, RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromMilliseconds(200));
        }

        private bool Matches(string pattern, string text)
        {
            if (_clock.Elapsed > CoverBudget) return false;
            try { return RegexOf(pattern).IsMatch(text); }
            catch (RegexMatchTimeoutException) { return false; }
        }

        /// <summary>Whether a pattern is a rule for read-only lookups (<see cref="ReadOnlyLookups"/>): it stands for lines that start with "api ", never for its own text.</summary>
        public bool IsKind(string pattern) => !exact && ReadOnlyLookups.KindOf(pattern) is not null;

        private const string KindHead = "api ";

        /// <summary>Whether <paramref name="a"/> decides every line that <paramref name="b"/> decides (one direction only).</summary>
        public bool Covers(string a, string b)
        {
            if (exact) return string.Equals(a, b, StringComparison.Ordinal);
            // a shape with <commit> and a read-only exact line cover only the identical pattern
            if (CommitRules.IsCommitPattern(a) || CommitRules.IsReadOnlyPattern(a)) return string.Equals(a, b, StringComparison.Ordinal);
            if (IsKind(a)) return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
            // only a pattern of every line that starts with "api " covers a rule for read-only lookups, whatever its text says
            if (IsKind(b)) return Read(a) is var all && all.IndexOf('*') == all.Length - 1 && KindHead.StartsWith(all[..^1], StringComparison.OrdinalIgnoreCase);
            if (!Matches(a, b)) return false;
            // "a *" also stands for the line "a"
            return !(b.Length > 2 && b.EndsWith(" *", StringComparison.Ordinal)) || Matches(a, b[..^2]);
        }

        public bool Overlap(string a, string b)
        {
            if (exact) return string.Equals(a, b, StringComparison.Ordinal);
            if (CommitRules.IsCommitPattern(a) || CommitRules.IsCommitPattern(b)) return true;
            if (IsKind(a) || IsKind(b))
            {
                if (IsKind(a) && IsKind(b)) return true;
                var other = Head(Read(IsKind(a) ? b : a));
                return KindHead.StartsWith(other, StringComparison.OrdinalIgnoreCase) || other.StartsWith(KindHead, StringComparison.OrdinalIgnoreCase);
            }
            a = Read(a);
            b = Read(b);
            var a0 = Head(a);
            var b0 = Head(b);
            var a1 = a[(a.LastIndexOf('*') + 1)..];
            var b1 = b[(b.LastIndexOf('*') + 1)..];
            var head = a0.StartsWith(b0, StringComparison.OrdinalIgnoreCase) || b0.StartsWith(a0, StringComparison.OrdinalIgnoreCase);
            var tail = a1.EndsWith(b1, StringComparison.OrdinalIgnoreCase) || b1.EndsWith(a1, StringComparison.OrdinalIgnoreCase);
            return head && tail;
        }

        /// <summary>A trailing " *" read as "*": it only widens what the two may share.</summary>
        private static string Read(string p) => p.Length > 2 && p.EndsWith(" *", StringComparison.Ordinal) ? p[..^2] + "*" : p;

        /// <summary>R outranks S: R is less strict, they may overlap, and R has more characters other than <c>*</c> (a <c>&lt;commit&gt;</c> pattern and a rule for read-only lookups always count as having more): R would win where S must.</summary>
        public bool Outranks(Item r, Item s)
        {
            if (Rank(r.Decision) >= Rank(s.Decision) || !Overlap(r.Pattern, s.Pattern)) return false;
            return More(r.Pattern, s.Pattern);
        }

        /// <summary>The text before the first <c>*</c>, or all of it.</summary>
        private static string Head(string p) => p.IndexOf('*') is >= 0 and var i ? p[..i] : p;

        private bool More(string r, string s) =>
            IsKind(r) || IsKind(s) ||
            (!CommitRules.IsCommitPattern(s) && (CommitRules.IsCommitPattern(r) || Literal(r) > Literal(s)));
    }
}
