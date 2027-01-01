using Xunit;
using Yawble.Core.Integrations;
using Yawble.Core.Teams;

namespace Yawble.Core.Tests.Integrations;

/// <summary>
/// Which gh api lines are read-only lookups, by their arguments alone (<see cref="ReadOnlyLookups"/>, <see cref="GhExpressions"/>), and how the rules
/// for them stand against other rules (<see cref="CliRules.DecideLookup"/>) and come through a team move (<see cref="TeamRuleJoin"/>).
/// </summary>
public class ReadOnlyLookupsTests
{
    private const string Refs = "repos/octo-made/widgets/git/matching-refs/heads/main";
    private const string Asked = "repos/{owner}/{repo}/git/matching-refs/heads/main";

    private static ReadOnlyLookups.Line? Read(params string[] args) => ReadOnlyLookups.Read(args, out _);

    [Fact]
    public void TheExactLineCheck_RefusesTheRealLine_ForItsBracesAndForASpaceInJq()
    {
        Assert.False(CommitRules.ReadOnlyLine(["api", Asked]));
        Assert.Null(CommitRules.Repo(["api", Asked]));
        Assert.True(CommitRules.ReadOnlyLine(["api", Refs]));
        Assert.False(CommitRules.ReadOnlyLine(["api", Refs, "--jq", ".[] | .ref"]));
    }

    public static TheoryData<string[]> Lookups() => new(
        ["api", Asked], ["api", Asked, "--jq", ".[] | .ref + \" \" + .object.sha"], ["api", "/" + Refs], ["api", Refs, "-q", ".[].ref"],
        ["api", "repos/octo-made/widgets"], ["api", "repos/octo-made/widgets/branches?per_page=100&page=2", "--paginate"],
        ["api", "repos/octo-made/widgets/branches/feature%2Fone"], ["api", "repos/octo-made/widgets/commits/main", "-i"],
        ["api", "repos/{owner}/{repo}/compare/v1.0...main", "--jq=.files | length"], ["api", "repos/octo-made/.github/contents/a%20b.md"],
        ["api", "-X", "GET", Refs], ["api", "-XGET", Refs], ["api", "--method", "get", Refs], ["api", "--method=GET", Refs],
        ["api", "--paginate", "--slurp", Refs], ["api", "--silent", Refs], ["api", "--include", "--cache", "1h30m", Refs],
        ["api", "--hostname", "github.com", Refs], ["api", "https://api.github.com/" + Refs], ["api", "https://ghe.example/api/v3/" + Refs],
        ["api", "-H", "Accept: application/vnd.github.raw+json", "--header", "X-GitHub-Api-Version: 2022-11-28", Refs],
        ["api", Refs, "--template", "{{range .}}{{.ref}} {{end}}"], ["api", Refs, "-t", "{{range $i, $r := .}}{{$r.ref | printf \"%s\"}}{{\"\\n\"}}{{end}}"]);

    [Theory]
    [MemberData(nameof(Lookups))]
    public void AReadOfOneRepository_IsALookup(string[] args) => Assert.NotNull(Read(args));

    public static TheoryData<string[]> NotLookups() => new(
        // another method, or something sent
        ["api", "-X", "POST", Refs], ["api", "--method", "PATCH", Refs], ["api", "--method=DELETE", Refs], ["api", "-XPOST", Refs], ["api", "-X=POST", Refs],
        ["api", "-X", "GET", "--method", "GET", Refs], ["api", "-X", "GET", "-X", "POST", Refs], ["api", Refs, "-X"],
        ["api", Refs, "-f", "a=b"], ["api", Refs, "-F", "a=b"], ["api", Refs, "-fa=b"], ["api", Refs, "--field", "a=b"], ["api", Refs, "--raw-field=a=b"],
        ["api", Refs, "--input", "x.json"], ["api", Refs, "--input=-"], ["api", Refs, "-"],
        // bundled, shortened, unknown
        ["api", Refs, "-if", "a=b"], ["api", Refs, "-iX", "POST"], ["api", Refs, "--meth", "GET"], ["api", Refs, "--verbose"], ["api", Refs, "--new-option"],
        ["api", Refs, "-p", "x"], ["api", Refs, "--"], ["api", Refs, "--paginate=true"], ["api", Refs, "--paginate", "--paginate"], ["api", Refs, "--cache", "x"],
        ["api", Refs, " -f", "a=b"], ["api", Refs, "--JQ", ".a"],
        // not one repository's path
        ["api", "graphql"], ["api", "user"], ["api", "orgs/x/repos"], ["api"], ["api", "--paginate"], ["pr", Refs], ["API", Refs], ["api", Refs, Refs], ["--silent", "api", Refs],
        ["api", "repos/octo-made"], ["api", "repos/o/r/../../x/y"], ["api", "repos/o/r/%2e%2e/%2E%2E/x/y"], ["api", "repos/o/r/..%2f..%2fx"], ["api", "repos/o/r/%252e%252e/x"],
        ["api", "repos/o/r\\..\\x"], ["api", "repos/o/r/a%5c..%5cx"], ["api", "repos/o/r/./x"], ["api", "repos/o/r//x"], ["api", "repos/./r/x"], ["api", "repos/../r/x"],
        ["api", "repos/o/./x"], ["api", "repos/o/../x"], ["api", "repos/o/.."], ["api", "repos/%6f/r"], ["api", "//repos/o/r"], ["api", "repos/o/r#x"], ["api", " " + Refs],
        ["api", Refs + "\n"], ["api", "repos/o/r.git"], ["api", "x/repos/o/r"],
        ["api", "repos/{owner}/widgets/x"], ["api", "repos/octo-made/{repo}/x"], ["api", "repos/{repo}/{owner}/x"], ["api", "repos/{owner}/{repo}/commits/{branch}"],
        ["api", "repos/:owner/:repo/x"], ["api", "repos/o/r/commits/:branch"],
        // another address
        ["api", "http://api.github.com/" + Refs], ["api", "https://github.com/" + Refs], ["api", "https://api.github.com/api/v3/" + Refs], ["api", "https://ghe.example/" + Refs],
        ["api", "https://me@api.github.com/" + Refs], ["api", "https://api.github.com:8443/" + Refs], ["api", "--hostname", "ghe.example", "https://api.github.com/" + Refs],
        ["api", "--hostname", "api.github.com", Refs], ["api", "--hostname", "ghe.example:8443", Refs], ["api", "--hostname", "a", Refs],
        // headers
        ["api", "-H", "X-HTTP-Method-Override: DELETE", Refs], ["api", "-H", "Authorization: x", Refs], ["api", "-H", "Accept: a\nX-HTTP-Method-Override: DELETE", Refs],
        ["api", "-H", "Accept", Refs], ["api", "-HAccept: a", Refs]);

    [Theory]
    [MemberData(nameof(NotLookups))]
    public void WhatIsNotSurelyARead_IsNone(string[] args)
    {
        Assert.Null(ReadOnlyLookups.Read(args, out var why));
        Assert.NotEmpty(why);
    }

    [Theory]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData(".[] | select(.name | test(\"^env\")) | {name, sha: .commit.sha}")]
    [InlineData("[.[] | {env: .a, input: .b, \"x\": 1}] | length")]
    [InlineData(".env, .input_filename, .\"env\"")]
    [InlineData("\"\\(.ref) is at \\(.object.sha[0:7])\"")]
    [InlineData("reduce .[] as $item (0; . + $item.size)")]
    [InlineData(". as {a: $x, b: [$y]} | $x + $y")]
    [InlineData(".content | @base64d")]
    [InlineData("if .a == null then \"none\" elif .b then 1.5 else empty end")]
    [InlineData("{a: (if .x then 1 else 2 end), b: .c // \"z\"}")]
    [InlineData(".[]\n | .a?")]
    public void AHarmlessJqExpression_Passes(string jq) => Assert.True(GhExpressions.JqIsHarmless(jq));

    [Theory]
    [InlineData("")]
    [InlineData("env")]
    [InlineData("env.HOME")]
    [InlineData(". | env")]
    [InlineData("$ENV.X")]
    [InlineData(". as $ENV | $ENV")]
    [InlineData("$__loc__")]
    [InlineData("$other")]
    [InlineData("\"\\(env.X)\"")]
    [InlineData("\"a \\(\"b \\(env)\")\"")]
    [InlineData("\"\\($ENV)\"")]
    [InlineData("@json \"\\(env)\"")]
    [InlineData("{a: env}")]
    [InlineData("{a: 1, b: [1, env]}")]
    [InlineData("{a: (1, env)}")]
    [InlineData("{a: if true then 1, env else 2 end}")]
    [InlineData("{(env | tojson): 1}")]
    [InlineData("..env")]
    [InlineData(". env")]
    [InlineData("1env")]
    [InlineData("input_filename")]
    [InlineData("input")]
    [InlineData("import \"a\" as a; .")]
    [InlineData("include \"a\"; .")]
    [InlineData("def f: env; f")]
    [InlineData("a::b")]
    [InlineData("made_up(.)")]
    [InlineData("@made")]
    [InlineData(".a # env")]
    [InlineData("\"open")]
    [InlineData("(.a")]
    [InlineData(".a)")]
    [InlineData("[.a)")]
    public void AnythingElseInJq_IsRefused(string jq)
    {
        Assert.False(GhExpressions.JqIsHarmless(jq));
        Assert.Null(Read("api", Refs, "--jq", jq));
    }

    [Theory]
    [InlineData("")]
    [InlineData("{{env \"X\"}}")]
    [InlineData("{{call .x}}")]
    [InlineData("{{define \"a\"}}{{end}}")]
    [InlineData("{{$x}}")]
    [InlineData("{{.a")]
    [InlineData("{{/* a */}}")]
    [InlineData("{{made .}}")]
    public void AnUnknownTemplate_IsRefused(string template) => Assert.Null(Read("api", Refs, "-t", template));

    [Fact]
    public void TheReason_SaysWhatKindOfProblemItIs()
    {
        string Why(params string[] args) { Assert.Null(ReadOnlyLookups.Read(args, out var why)); return why; }
        Assert.Equal(ReadOnlyLookups.MaySend, Why("api", "-X", "POST", Refs));
        Assert.Equal(ReadOnlyLookups.MaySend, Why("api", Refs, "-f", "a=b"));
        Assert.Equal(ReadOnlyLookups.UnknownPart, Why("api", Refs, "--jq", "env"));
        Assert.Equal(ReadOnlyLookups.UnknownPart, Why("api", Refs, "--verbose"));
        Assert.Equal(ReadOnlyLookups.NotOneRepository, Why("api", "user"));
    }

    // ------------------------------------------------------------------ against other rules

    private static readonly string[] Call = ["api", Refs, "--jq", ".a * 2"];

    private static CliRule R(string decision, string pattern, bool moved = false) => new(pattern, decision, "team") { Moved = moved };
    private static string? Decided(bool teamRepo, CliRule[] team, params CliRule[] all) => CliRules.DecideLookup(Call, teamRepo, team, all)?.Decision;

    [Theory]
    [InlineData(ReadOnlyLookups.TeamPattern)]
    [InlineData(ReadOnlyLookups.AnyPattern)]
    public void TheTwoPatterns_NeverMatchAsText(string pattern)
    {
        Assert.Equal(Decisions.Ask, CliRules.Decide(pattern.Split(' '), null, [R("allow", pattern)], []).Decision);
        Assert.Equal(Decisions.Ask, CliRules.Decide(Call, CliCatalog.Of("gh"), [R("allow", pattern)], []).Decision);
        Assert.False(CommitRules.IsReadOnlyPattern(pattern));
        Assert.Null(CliRules.Problem(pattern, Decisions.Allow));
    }

    [Fact]
    public void DecideLookup_TeamCoversTheTeamsOwn_AnyCoversAll()
    {
        Assert.Equal("allow", Decided(true, [R("allow", ReadOnlyLookups.TeamPattern)]));
        Assert.Null(Decided(false, [R("allow", ReadOnlyLookups.TeamPattern)]));
        Assert.Equal("allow", Decided(false, [], R("allow", ReadOnlyLookups.AnyPattern)));
        Assert.Null(Decided(true, []));
    }

    [Theory]
    [InlineData("ask", "api *")]
    [InlineData("ask", "api repos/octo-made/*")]
    [InlineData("deny", "*matching-refs*")]
    [InlineData("deny", "api " + Refs + " --jq .a  2")] // how "never" saves this exact line: without its *
    public void AnAskOrDenyThePersonWrote_InEitherLayer_KeepsItAsking(string decision, string pattern)
    {
        Assert.Null(Decided(true, [R("allow", ReadOnlyLookups.AnyPattern), R(decision, pattern)]));
        Assert.Null(Decided(true, [R("allow", ReadOnlyLookups.AnyPattern)], R(decision, pattern)));
        Assert.Equal("allow", Decided(true, [R("allow", ReadOnlyLookups.AnyPattern), R(decision, "pr *")]));
    }

    [Fact]
    public void ADenyOfTheKind_Refuses_AndAMovedAskOnlyStopsTheRulesForEveryTeam()
    {
        Assert.Equal("deny", Decided(true, [R("deny", ReadOnlyLookups.TeamPattern)], R("allow", ReadOnlyLookups.AnyPattern)));
        Assert.Equal("allow", Decided(false, [R("deny", ReadOnlyLookups.TeamPattern)], R("allow", ReadOnlyLookups.AnyPattern)));
        Assert.Null(Decided(true, [R("ask", "api *", moved: true)], R("allow", ReadOnlyLookups.AnyPattern)));
        Assert.Null(Decided(true, [R("ask", ReadOnlyLookups.AnyPattern, moved: true)], R("allow", ReadOnlyLookups.AnyPattern)));
        Assert.Equal("allow", Decided(true, [R("ask", "api *", moved: true), R("allow", ReadOnlyLookups.TeamPattern)]));
        Assert.Null(Decided(true, [R("deny", "api *", moved: true), R("allow", ReadOnlyLookups.TeamPattern)]));
    }

    // ------------------------------------------------------------------ however the line is written

    private const string Plain = "api repos/octo-made/widgets/git/matching-refs/heads/main";

    public static TheoryData<string[]> Spellings() => new(
        ["api", Refs], ["api", Asked], ["api", "/" + Refs], ["api", "https://api.github.com/" + Refs], ["api", "--paginate", Refs], ["api", "--jq", ".[] | .ref", "/" + Asked],
        ["api", "repos/octo-made/widgets/git/matching%2Drefs/heads/main"], ["api", "-X", "GET", "https://api.github.com/repos/{owner}/{repo}/git/m%61tching-refs/heads/main"]);

    /// <summary>A call's decision before the rules for lookups, and after them, in the repository octo-made/widgets.</summary>
    private static (string Text, string? Rule, string? Lookup) Decide(string[] args, CliRule[] team, params CliRule[] all)
    {
        var readings = ReadOnlyLookups.Readings(args, Read(args)!, "github.com", "octo-made/widgets", true);
        var (decision, rule) = CliRules.Decide(args, CliCatalog.Of("gh"), team, all, readings);
        return (decision, rule?.Pattern, CliRules.DecideLookup(args, true, team, all, readings)?.Decision);
    }

    [Theory]
    [MemberData(nameof(Spellings))]
    public void EverySpelling_MeetsTheRulesAboutThePlainLine(string[] args)
    {
        var any = R("allow", ReadOnlyLookups.AnyPattern);
        foreach (var pattern in new[]
                 {
                     Plain, "api repos/octo-made/*", "*matching-refs*", "*widgets/git*", "api repos/octo-made/widgets/git/matching%2Drefs*",
                     "api " + Asked, "api /" + Asked, "api https://api.github.com/" + Asked, "api /" + Refs, "api https://api.github.com/" + Refs,
                     "api repos/{owner}/{repo}/git/matching%2Drefs*", "api repos/:owner/:repo/git/*",
                 })
        {
            Assert.Equal((Decisions.Deny, pattern), (Decide(args, [any, R("deny", pattern)]).Text, Decide(args, [any, R("deny", pattern)]).Rule));
            Assert.Equal(Decisions.Deny, Decide(args, [any], R("deny", pattern)).Text);
            Assert.Equal((Decisions.Ask, pattern, (string?)null), Decide(args, [any, R("ask", pattern)]));
            Assert.Null(Decide(args, [any], R("ask", pattern)).Lookup);
            // one a team move wrote stops the rules for every team only
            Assert.Null(Decide(args, [R("ask", pattern, moved: true)], any).Lookup);
            Assert.Equal("allow", Decide(args, [R("ask", pattern, moved: true), R("allow", ReadOnlyLookups.TeamPattern)]).Lookup);
        }
        Assert.Equal((Decisions.Ask, "api *", "allow"), Decide(args, [any])); // the preset's ask gives way
        Assert.Equal("allow", Decide(args, [any, R("deny", "*branches*"), R("ask", "pr *")]).Lookup);
    }

    [Fact]
    public void Readings_NameThePlaceholdersForATeamRepositoryOnly_AndTheLookupsOwnHost()
    {
        static List<string> Of(string endpoint, string? host, string? repository, bool teamRepo) =>
            [.. ReadOnlyLookups.Readings(["api", endpoint], Read("api", endpoint)!, host, repository, teamRepo).Select(CliRules.Join).Distinct()];
        Assert.DoesNotContain(Of("repos/o/r/pulls", "github.com", "o/r", false), l => l.Contains("owner", StringComparison.Ordinal));
        Assert.Contains("api repos/{owner}/{repo}/pulls", Of("repos/o/r/pulls", "github.com", "o/r", true));

        var own = Of("repos/{owner}/{repo}/pulls", "ghe.example", "o/r", true);
        Assert.Contains("api https://ghe.example/api/v3/repos/o/r/pulls", own);
        Assert.DoesNotContain(own, l => l.Contains("github.com", StringComparison.Ordinal));
        Assert.Contains("api https://api.made.ghe.com/repos/o/r/pulls", Of("repos/o/r/pulls", "made.ghe.com", "o/r", true));

        // a repository that could not be resolved: as typed, with no name or host made up
        var unknown = Of("repos/{owner}/{repo}/p%75lls", null, null, false);
        Assert.Contains("api repos/{owner}/{repo}/p%75lls", unknown);
        Assert.Contains("api repos/{owner}/{repo}/pulls", unknown);
        Assert.DoesNotContain(unknown, l => l.Contains("https:", StringComparison.Ordinal));
    }

    [Fact]
    public void AnotherSpelling_IsNeverReadForAnAllow_AndTheMostSpecificRuleStillWins()
    {
        string[] args = ["api", "--paginate", "repos/{owner}/{repo}/branches"];
        Assert.Equal(Decisions.Ask, Decide(args, [R("allow", "api repos/octo-made/*")]).Text);
        Assert.Equal(Decisions.Allow, Decide(args, [R("allow", "api --paginate repos/{owner}/{repo}/branches"), R("deny", "api repos/*")]).Text);
        // an allow in text does not get an encoded path past a narrower deny
        Assert.Equal(Decisions.Deny, Decide(["api", "repos/octo-made/widgets/%61ctions/runs"], [R("allow", "api repos/octo-made/*"), R("deny", "api repos/octo-made/widgets/actions*")]).Text);
    }

    [Fact]
    public void GhsOwnFloors_ReadALookupsPathDecodedToo()
    {
        var (decision, rule) = CliRules.Decide(["api", "repos/octo-made/widgets/contents/a%20-%2Dweb"], CliCatalog.Of("gh"), [R("allow", "*")], []);
        Assert.Equal((Decisions.Deny, "floor", "*--web*"), (decision, rule!.Layer, rule.Pattern));
        Assert.Equal(Decisions.Allow, CliRules.Decide(["api", "repos/octo-made/widgets/contents/a%20b"], CliCatalog.Of("gh"), [R("allow", "*")], []).Decision);
    }

    // ------------------------------------------------------------------ a team move

    /// <summary>What a gh api lookup does under these rules, as a call decides it.</summary>
    private static string Run(bool teamRepo, IEnumerable<CliRule> team, IEnumerable<CliRule> all)
    {
        var (t, g) = (team.ToList(), all.ToList());
        var decided = CliRules.Decide(Call, CliCatalog.Of("gh"), t, g).Decision;
        return decided == Decisions.Ask ? CliRules.DecideLookup(Call, teamRepo, t, g)?.Decision ?? Decisions.Ask : decided;
    }

    [Fact]
    public void AfterAMove_WhatAskedStillAsks_ForEveryMixOfRules()
    {
        string[] patterns = [ReadOnlyLookups.TeamPattern, ReadOnlyLookups.AnyPattern, "api *", "*read*", "api repos/octo-made/*", "*matching-refs*", "pr *"];
        var rnd = new Random(20270101);
        List<RuleRow> Pick(bool kindsOnlyAllow) => [.. Enumerable.Range(0, rnd.Next(0, 4)).Select(_ => patterns[rnd.Next(patterns.Length)]).Distinct()
            .Select(p => new RuleRow(p, kindsOnlyAllow && ReadOnlyLookups.KindOf(p) is not null ? Decisions.Allow : Decisions.All[rnd.Next(3)]))];
        for (var n = 0; n < 4000; n++)
        {
            var (oldTeam, oldAll, here) = (Pick(false), Pick(false), Pick(true));
            var joined = TeamRuleJoin.Join(false, oldTeam, oldAll, here);
            List<CliRule> Rows(IEnumerable<RuleRow> rows, bool moved = false) => [.. rows.Select(r => R(r.Decision, r.Pattern, moved && r.Decision != Decisions.Allow))];
            foreach (var teamRepo in new[] { true, false })
            {
                var before = Run(teamRepo, Rows(oldTeam), Rows(oldAll));
                var after = Run(teamRepo, Rows(joined.Rows, moved: true), Rows(here));
                static string Show(IEnumerable<RuleRow> rows) => string.Join("; ", rows.Select(r => $"{r.Decision} \"{r.Pattern}\""));
                Assert.False(before != Decisions.Allow && after == Decisions.Allow,
                    $"team repo {teamRepo}: old team {{{Show(oldTeam)}}}, old all {{{Show(oldAll)}}}, here {{{Show(here)}}}, joined {{{Show(joined.Rows)}}}: {before} became {after}");
            }
        }
    }

    [Fact]
    public void AMove_CarriesTheTeamsOwnRule_AndMakesTheOneForEveryTeamHereAnAsk()
    {
        var carried = TeamRuleJoin.Join(false, [new(ReadOnlyLookups.TeamPattern, "allow"), new("pr merge*", "ask")], [], [new("repo delete*", "deny")]);
        Assert.Contains(carried.Rows, r => r is { Pattern: ReadOnlyLookups.TeamPattern, Decision: "allow" });
        Assert.Empty(carried.LeftOut);

        var copied = TeamRuleJoin.Join(false, [new("*read*", "allow")], [], [new(ReadOnlyLookups.AnyPattern, "allow")]);
        Assert.Contains(copied.Rows, r => r is { Pattern: ReadOnlyLookups.AnyPattern, Decision: "ask" });

        var beaten = TeamRuleJoin.Join(false, [new(ReadOnlyLookups.AnyPattern, "allow")], [], [new("*matching-refs*", "deny")]);
        Assert.Equal("*matching-refs*", Assert.Single(beaten.LeftOut).Because);
    }
}
