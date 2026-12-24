using System.Diagnostics;
using Xunit;
using Yawble.Core.Integrations;
using Yawble.Core.Teams;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// <c>TeamRuleJoin.Join</c>, decided with the real <c>CliRules.Decide</c> (with and without a preset) and <c>CliRules.DecideExact</c>: the three guarantees
/// hold for every line of a generated set of rule sets, and each named case reads as the design says.
/// </summary>
public class TeamRuleJoinTests
{
    private static readonly string[] Patterns = ["*", "a*", "*b*", "a b*", "a *", "* b", "a b", "a **", "a *  ", " a b", "A*"];
    private static readonly string[] Words = ["a", "b", "A"];

    private static CliEntry Entry((string, string)[] preset) => new("x", "x", "d", [], [], preset);

    private static readonly (string, string)[][] Presets = [[], [("a*", "allow")], [("*", "allow")], [("a *", "ask"), ("b*", "allow"), ("a b", "deny")]];

    private static List<RuleRow> Pick(Random rnd) =>
        [.. Enumerable.Range(0, rnd.Next(0, 4)).Select(_ => new RuleRow(Patterns[rnd.Next(Patterns.Length)], Decisions.All[rnd.Next(3)]))];

    /// <summary>The rows as a computer stores them: trimmed, one per pattern (a row of the same pattern, ignoring case, replaces the earlier).</summary>
    private static List<CliRule> Stored(IEnumerable<RuleRow> rows, string layer)
    {
        var list = new List<CliRule>();
        foreach (var r in rows)
        {
            var p = r.Pattern.Trim();
            list.RemoveAll(x => string.Equals(x.Pattern, p, StringComparison.OrdinalIgnoreCase));
            list.Add(new CliRule(p, r.Decision, layer));
        }
        return list;
    }

    private static IEnumerable<string[]> Lines()
    {
        yield return [];
        foreach (var a in Words) yield return [a];
        foreach (var a in Words) foreach (var b in Words) yield return [a, b];
        foreach (var a in Words) foreach (var b in Words) foreach (var c in Words) yield return [a, b, c];
    }

    private static string Show(IEnumerable<RuleRow> rows) => string.Join("; ", rows.Select(r => r.Decision + " \"" + r.Pattern + "\""));

    [Fact]
    public void TheThreeGuarantees_HoldForEveryLine_OfManyGeneratedRuleSets_DecidedByTheRealRules()
    {
        var rnd = new Random(20261224);
        var watch = Stopwatch.StartNew();
        var sets = 0;
        for (var n = 0; n < 2500; n++)
        {
            var oldTeam = Pick(rnd);
            var oldAll = Pick(rnd);
            var hereAll = Pick(rnd);
            var entry = Entry(Presets[n % Presets.Length]);
            var joined = TeamRuleJoin.Join(false, oldTeam, oldAll, hereAll);
            var oldTeamRules = Stored(oldTeam, "team");
            var oldAllRules = Stored(oldAll, "global");
            var hereRules = Stored(hereAll, "global");
            var teamRules = joined.Rows.Select(r => new CliRule(r.Pattern, r.Decision, "team")).ToList();
            foreach (var line in Lines())
            {
                var before = CliRules.Decide(line, entry, oldTeamRules, oldAllRules);
                var here = CliRules.Decide(line, entry, [], hereRules);
                var after = CliRules.Decide(line, entry, teamRules, hereRules);
                var why = $"line [{string.Join(' ', line)}], preset {n % Presets.Length}, old team {{{Show(oldTeam)}}}, old all {{{Show(oldAll)}}}, here {{{Show(hereAll)}}}, joined {{{Show(joined.Rows)}}}: old {before.Decision}, here {here.Decision}, after {after.Decision}";
                // 1: what the old computer made ask or refuse is never allowed here without asking
                if (before.Decision != Decisions.Allow) Assert.True(after.Decision != Decisions.Allow, "guarantee 1: " + why);
                // 2: what a rule of the old computer refused is refused
                if (before.Decision == Decisions.Deny && before.Rule is { Layer: "team" or "global" }) Assert.True(after.Decision == Decisions.Deny, "guarantee 2: " + why);
                // 3: what the all-teams rules here refuse is refused
                if (here.Decision == Decisions.Deny && here.Rule is { Layer: "global" }) Assert.True(after.Decision == Decisions.Deny, "guarantee 3: " + why);
            }
            sets++;
        }
        Assert.Equal(2500, sets);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(60), $"took {watch.Elapsed}");
    }

    private static readonly string[] Ids = ["GET /a", "GET /b", "POST /a"];

    [Fact]
    public void TheThreeGuarantees_HoldForEveryAction_OfGeneratedApiRuleSets_DecidedByDecideExact()
    {
        var rnd = new Random(20261225);
        List<RuleRow> PickExact() => [.. Enumerable.Range(0, rnd.Next(0, 4)).Select(_ => new RuleRow(Ids[rnd.Next(Ids.Length)], Decisions.All[rnd.Next(3)]))];
        List<CliRule> StoredExact(IEnumerable<RuleRow> rows) => [.. rows.GroupBy(r => r.Pattern).Select(g => g.Last()).Select(r => new CliRule(r.Pattern, r.Decision, "x"))];
        for (var n = 0; n < 3000; n++)
        {
            var oldTeam = PickExact();
            var oldAll = PickExact();
            var hereAll = PickExact();
            var joined = TeamRuleJoin.Join(true, oldTeam, oldAll, hereAll);
            // the writer stores one row per pattern; a row whose decision equals what applies already is the same as none: the decision is the same
            var teamRules = joined.Rows.Select(r => new CliRule(r.Pattern, r.Decision, "team")).ToList();
            foreach (var id in Ids)
            {
                var before = CliRules.DecideExact(id, StoredExact(oldTeam), StoredExact(oldAll));
                var here = CliRules.DecideExact(id, [], StoredExact(hereAll));
                var after = CliRules.DecideExact(id, teamRules, StoredExact(hereAll));
                var why = $"{id}, old team {{{Show(oldTeam)}}}, old all {{{Show(oldAll)}}}, here {{{Show(hereAll)}}}, joined {{{Show(joined.Rows)}}}: old {before.Decision}, here {here.Decision}, after {after.Decision}";
                if (before.Decision != Decisions.Allow) Assert.True(after.Decision != Decisions.Allow, "guarantee 1: " + why);
                if (before.Decision == Decisions.Deny && before.Rule is not null) Assert.True(after.Decision == Decisions.Deny, "guarantee 2: " + why);
                if (here.Decision == Decisions.Deny && here.Rule is not null) Assert.True(after.Decision == Decisions.Deny, "guarantee 3: " + why);
            }
        }
    }

    // ---- the named cases of the design

    private static string After(IReadOnlyList<RuleRow> joined, IReadOnlyList<RuleRow> hereAll, string line, (string, string)[]? preset = null) =>
        CliRules.Decide(line.Split(' ', StringSplitOptions.RemoveEmptyEntries), Entry(preset ?? []),
            [.. joined.Select(r => new CliRule(r.Pattern, r.Decision, "team"))], [.. hereAll.Select(r => new CliRule(r.Pattern.Trim(), r.Decision, "global"))]).Decision;

    private static RuleRow R(string decision, string pattern) => new(pattern, decision);

    [Fact]
    public void AnAskThatOutranksADenyHere_BecomesADeny_AndTheReadyDataNamesItAndItsCause()
    {
        var here = new[] { R("deny", "*web*") };
        var joined = TeamRuleJoin.Join(false, [R("ask", "pr list*")], [], here);
        Assert.Equal("deny", After(joined.Rows, here, "pr list", [("pr list*", "allow")]));
        var s = Assert.Single(joined.Stricter);
        Assert.Equal(("pr list*", "ask", "deny", "*web*"), (s.Pattern, s.From, s.To, s.Because));
        Assert.Empty(joined.LeftOut);
    }

    [Fact]
    public void ARowWithADoubleStar_DoesNotCoverTheLineItsPrefixStandsFor_SoTheAllTeamsAskStays()
    {
        var oldAll = new[] { R("ask", "a *") };
        var joined = TeamRuleJoin.Join(false, [R("allow", "a **")], oldAll, []);
        Assert.Equal("ask", After(joined.Rows, [], "a", [("a*", "allow")]));
        Assert.Equal(2, joined.Rows.Count);
    }

    [Fact]
    public void PatternsAreTrimmed_SoTrailingSpacesNeverGiveARowMoreCharacters()
    {
        var joined = TeamRuleJoin.Join(false, [R("deny", "a b")], [R("allow", "a *  ")], []);
        Assert.Equal("deny", After(joined.Rows, [], "A b"));
        Assert.Contains(joined.Rows, r => r.Pattern == "a *" && r.Decision == "allow");
        Assert.DoesNotContain(joined.Rows, r => r.Pattern.EndsWith(' '));
    }

    [Fact]
    public void ACarriedAllow_AgainstAnAllTeamsDeny_IsRefused_AndTheDenyIsCopied()
    {
        var here = new[] { R("deny", "*merge*") };
        var joined = TeamRuleJoin.Join(false, [R("allow", "pr *")], [], here);
        Assert.Equal("deny", After(joined.Rows, here, "pr merge 4"));
        Assert.Equal("allow", After(joined.Rows, here, "pr view 4"));
        Assert.Equal(1, joined.Copied);
        Assert.Empty(joined.LeftOut);
        Assert.Empty(joined.Stricter);
    }

    [Fact]
    public void ACarriedAsk_AgainstAnAllTeamsAllow_StillAsks_BecauseTheAllowIsCopiedAsAnAsk()
    {
        var here = new[] { R("allow", "pr merge*") };
        var joined = TeamRuleJoin.Join(false, [R("ask", "pr merge 12*")], [], here);
        Assert.Equal("ask", After(joined.Rows, here, "pr merge 99"));
        Assert.Equal("ask", After(joined.Rows, here, "pr merge 12"));
        Assert.Contains(joined.Rows, r => r.Pattern == "pr merge*" && r.Decision == "ask");
        Assert.Equal(1, joined.Copied);
    }

    [Fact]
    public void AnAllTeamsAllowOfEverything_IsCopiedAsAnAsk_AndItsDenyStaysADeny()
    {
        var here = new[] { R("allow", "*"), R("deny", "delete*") };
        var joined = TeamRuleJoin.Join(false, [], [], here);
        Assert.Equal("deny", After(joined.Rows, here, "delete x"));
        Assert.Equal("ask", After(joined.Rows, here, "list"));
        Assert.Equal(2, joined.Copied);
    }

    [Fact]
    public void AnOldAllTeamsAllow_ThatOutranksAnOldTeamDeny_IsLeftOut_WithItsCause()
    {
        var joined = TeamRuleJoin.Join(false, [R("deny", "*force*")], [R("allow", "pr merge*")], []);
        Assert.Equal("deny", After(joined.Rows, [], "pr merge 1 --force", [("pr merge*", "allow")]));
        var left = Assert.Single(joined.LeftOut);
        Assert.Equal(("pr merge*", "*force*"), (left.Pattern, left.Because));
        Assert.Equal(["*force*"], joined.Rows.Select(r => r.Pattern));
    }

    [Fact]
    public void AnMcpServersPatterns_AreJoinedTheSameWay()
    {
        var here = new[] { R("deny", "*delete*") };
        var joined = TeamRuleJoin.Join(false, [R("allow", "files_read*"), R("ask", "files_delete_all*")], [R("allow", "*")], here);
        Assert.Equal("deny", After(joined.Rows, here, "files_delete_all now"));
        Assert.Equal("allow", After(joined.Rows, here, "files_read x"));
        Assert.Equal("allow", After(joined.Rows, here, "other"));   // the old all-teams "*" allow is carried: it has fewer characters than the deny, which still wins where it matches
    }

    [Fact]
    public void OneRowPerPattern_TheStrictestStays_IgnoringCaseForWords_ButNotForActionIds()
    {
        var joined = TeamRuleJoin.Join(false, [R("allow", "PR view*"), R("deny", "pr VIEW*")], [], []);
        Assert.Equal(("deny", 1), (Assert.Single(joined.Rows).Decision, joined.Rows.Count));
        Assert.Single(joined.Stricter);
        var exact = TeamRuleJoin.Join(true, [R("allow", "GET /a"), R("deny", "get /a")], [], []);
        Assert.Equal(2, exact.Rows.Count);
    }

    [Fact]
    public void AnEmptyOrUnknownRow_IsDropped_AndAnApiRowOfAnAllTeamsAllowBecomesAnAsk()
    {
        var joined = TeamRuleJoin.Join(true, [R("allow", "  "), R("maybe", "GET /a")], [], [R("allow", " GET /b ")]);
        Assert.Equal([R("ask", "GET /b")], joined.Rows);
        Assert.Equal(1, joined.Copied);
    }

    [Fact]
    public void AnApiAllTeamsAllow_ThatTheOldTeamAlreadyDecides_IsNotCopied()
    {
        var joined = TeamRuleJoin.Join(true, [R("deny", "GET /a")], [R("allow", "GET /a")], [R("allow", "GET /a"), R("deny", "GET /c")]);
        Assert.Equal(["GET /a", "GET /c"], joined.Rows.Select(r => r.Pattern));
        Assert.Equal("deny", joined.Rows[0].Decision);
        Assert.Equal(1, joined.Copied);
    }

    [Fact]
    public void ACoverTestThatRunsOutOfTime_MeansNotCovered_AndEndsWithinTheBudget()
    {
        var hostile = "*a*a*a*a*a*a*a*a*a*a*b";
        var text = string.Concat(Enumerable.Repeat("a", 400)) + "*";
        var watch = Stopwatch.StartNew();
        var joined = TeamRuleJoin.Join(false, [R("allow", hostile)], [R("ask", text), R("ask", text + "x"), R("ask", text + "y")], []);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(15), $"took {watch.Elapsed}");
        Assert.Contains(joined.Rows, r => r.Pattern == hostile);
        Assert.True(joined.Rows.Count >= 1);
    }
}
