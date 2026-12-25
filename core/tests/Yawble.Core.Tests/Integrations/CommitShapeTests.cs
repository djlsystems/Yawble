using System.Collections.Concurrent;
using System.Text;
using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Connections;
using Yawble.Core.Gateway;
using Yawble.Core.Integrations;
using Yawble.Core.Ipc;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Connections;
using Yawble.Core.Tests.Teams;
using Xunit;

namespace Yawble.Core.Tests.Integrations;

/// <summary>
/// "Always allow, any commit": a passthrough line whose only changing part is one commit sha is offered as a shape
/// (commitShape), remembered as an allow rule with &lt;commit&gt;, and a later call of the same line with another commit of the
/// team's repository runs without asking and is logged with its sha. A fake gh that prints its arguments; the team's
/// repository is a real local git repository whose origin is an address only (nothing is fetched).
/// </summary>
public class CommitShapeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Origin = "https://github.com/djlsystems/DJLWebsites.git";
    private const string RefPath = "repos/djlsystems/DJLWebsites/git/refs/heads/master";

    private static string[] FastForward(string sha, string path = RefPath, string method = "PATCH", string force = "force=false") =>
        ["api", "-X", method, path, "-f", $"sha={sha}", "-F", force];

    // ------------------------------------------------------------------ the shape, words only

    [Fact]
    public void Shape_OfTheMasterFastForward_ReplacesTheOneSha()
    {
        var s = CommitRules.Shape(FastForward("0123456789abcdef0123456789abcdef01234567"));
        Assert.NotNull(s);
        Assert.Equal("api -X PATCH repos/djlsystems/DJLWebsites/git/refs/heads/master -f sha=<commit> -F force=false", s.Shape);
        Assert.Equal("github.com/djlsystems/djlwebsites", s.Repo);
        // a whole-word sha, and a short one
        Assert.Equal("api repos/o/r/commits/x <commit>", CommitRules.Shape(["api", "repos/o/r/commits/x", "abc1234"])!.Shape);
    }

    [Theory]
    [InlineData("api --hostname github.com repos/o/r/git/refs/heads/master -f sha=abc1234")]
    [InlineData("api --HOSTNAME=GitHub.com repos/o/r/git/refs/heads/master -f sha=abc1234")]
    [InlineData("api https://api.github.com/repos/o/r/git/refs/heads/master -f sha=abc1234")]
    public void Shape_OnGitHubByNameOrUrl_IsTheOriginsRepository(string line)
    {
        var s = CommitRules.Shape(line.Split(' '));
        Assert.NotNull(s);
        Assert.Equal(CommitRules.RepoOfOrigin("https://github.com/o/r.git"), s.Repo);
    }

    [Theory]
    [InlineData("api https://ghe.example/api/v3/repos/o/r/git/refs/heads/master -f sha=abc1234", "https://ghe.example/o/r.git", true)]
    [InlineData("api --hostname ghe.example repos/o/r/git/refs/heads/master -f sha=abc1234", "git@ghe.example:o/r.git", true)]
    [InlineData("api repos/o/r/git/refs/heads/master -f sha=abc1234", "https://ghe.example/o/r.git", false)] // no host is github.com
    [InlineData("api --hostname evil.example repos/o/r/git/refs/heads/master -f sha=abc1234", "https://github.com/o/r.git", false)]
    [InlineData("api https://evil.example/repos/o/r/git/refs/heads/master -f sha=abc1234", "https://github.com/o/r.git", false)]
    public void Shape_HostMustBeTheOrigins(string line, string origin, bool same) =>
        Assert.Equal(same, CommitRules.Shape(line.Split(' '))!.Repo == CommitRules.RepoOfOrigin(origin));

    [Theory]
    [InlineData("api -X PATCH repos/o/r/git/refs/heads/master -f sha=abc1234 -F force=true")]
    [InlineData("api -X PATCH repos/o/r/git/refs/heads/master -f sha=abc1234 -F FORCE=TRUE")]
    [InlineData("api -X PATCH repos/o/r/git/refs/heads/master -f sha=abc1234 -Fforce=true")]
    [InlineData("api -X PATCH repos/o/r/git/refs/heads/master -f sha=abc1234 --field=force=1")]
    [InlineData("api -X PATCH repos/o/r/git/refs/heads/master -f sha=abc1234 --raw-field force=yes")]
    [InlineData("api -X PATCH repos/o/r/git/refs/heads/master -f sha=abc1234 --force")]
    [InlineData("api -X PATCH repos/o/r/git/refs/heads/master -f sha=abc1234 --force-with-lease")]
    [InlineData("api -X POST repos/o/r/git/refs -f ref=+refs/heads/master -f sha=abc1234")]
    [InlineData("api -X PATCH repos/o/r/git/refs/heads/master -f sha=abc1234 -f other=def5678")] // a second sha
    [InlineData("api -X PATCH repos/o/r/git/refs/heads/master -f sha=abc1234 abc1234")] // the same sha twice
    [InlineData("api -X PATCH repos/o/r/git/refs/heads/master -f sha=abc12")] // too short
    [InlineData("api -X PATCH repos/o/r/git/refs/heads/master -f sha=abc1234xyz")] // not hex
    [InlineData("api -X PATCH repos/o/r/git/refs/heads/master -f sha=0123456789abcdef0123456789abcdef012345678")] // 41
    [InlineData("api -X PATCH repos/o/r/git/refs/heads/master")] // no sha
    [InlineData("pr view abc1234 -R repos/o/r")] // not a passthrough
    [InlineData("api -X PATCH git/refs/heads/master -f sha=abc1234")] // no owner/repo
    [InlineData("api -X PATCH repos/{owner}/{repo}/git/refs/heads/master -f sha=abc1234")] // a placeholder
    [InlineData("api repos/o/r/compare/x repos/p/q/x -f sha=abc1234")] // two repositories
    [InlineData("api -X PATCH repos/o/r/git/refs/heads/master --input body.json -f sha=abc1234")] // a body from a file
    [InlineData("api -X PATCH repos/o/r/git/refs/heads/master -f sha=<commit>")] // already a token
    [InlineData("api graphql -f query=mutation($oid:GitObjectID!){updateRef(input:{refId:\"R\",oid:$oid,force:true}){clientMutationId}} -f oid=abc1234 -f r=/repos/o/r")] // GraphQL force
    [InlineData("api -X PATCH repos/o/r/git/refs/heads/master -f sha=abc1234 -F force[]=true")]
    [InlineData("api -X PATCH repos/o/r/git/refs/heads/master -f sha=abc1234 -F Force=false")] // only force=false exactly
    [InlineData("api -X PATCH repos/o/r/git/refs/heads/master -f sha=abc1234 -F x=force")]
    [InlineData("api https://evil.example/repos/o/r/git/refs/heads/master https://github.com/x -f sha=abc1234")] // two hosts
    [InlineData("api --hostname evil.example https://github.com/repos/o/r/git/refs/heads/master -f sha=abc1234")] // two hosts
    [InlineData("api repos/o/r/git/refs/heads/master -f sha=abc1234 --hostname")] // no host after --hostname
    [InlineData("api repos/o/r/git/refs/heads/master -f sha=abc1234 --hostnamex")]
    [InlineData("api graphql -F query=@q.graphql -f oid=abc1234 -f r=/repos/o/r")] // a query read from a file
    [InlineData("api graphql -F query=@- -f oid=abc1234 -f r=/repos/o/r")] // from stdin
    [InlineData("api graphql -Fquery=@q.graphql -f oid=abc1234 -f r=/repos/o/r")]
    [InlineData("api graphql --field query=@q.graphql -f oid=abc1234 -f r=/repos/o/r")]
    [InlineData("api graphql --field=query=@q.graphql -f oid=abc1234 -f r=/repos/o/r")]
    [InlineData("api graphql --FIELD=query=@q.graphql -f oid=abc1234 -f r=/repos/o/r")]
    [InlineData("api graphql --raw-field query=@q.graphql -f oid=abc1234 -f r=/repos/o/r")]
    [InlineData("api graphql -fquery=@q.graphql -f oid=abc1234 -f r=/repos/o/r")]
    [InlineData("api -X PATCH repos/o/r/git/refs/heads/master -f sha=abc1234 @body.json")] // a word starting with '@'
    [InlineData("api -X PATCH repos/o/r/git/refs/heads/master -f sha=abc1234 --INPUT=body.json")]
    public void Shape_IsNull(string line) => Assert.Null(CommitRules.Shape(line.Split(' ')));

    [Fact]
    public void Shape_AndMatch_NeverForALineThatReadsAFile()
    {
        const string plain = "api graphql -f query=q -f oid=abc1234 -f r=/repos/o/r";
        var s = CommitRules.Shape(plain.Split(' '));
        Assert.NotNull(s);
        Assert.Equal("api graphql -f query=q -f oid=<commit> -f r=/repos/o/r", s.Shape);
        Assert.NotNull(CommitRules.Match(s.Shape, "api graphql -f query=q -f oid=def5678 -f r=/repos/o/r".Split(' ')));
        // the plain shape does not match the same line with a field read from a file
        Assert.Null(CommitRules.Match(s.Shape, "api graphql -f query=q -f oid=def5678 -f r=/repos/o/r -F query=@q.graphql".Split(' ')));
        // nor does a shape that itself holds such a field (saved by hand or before this check) match its own line
        const string fromFile = "api graphql -F query=@q.graphql -f oid=<commit> -f r=/repos/o/r";
        Assert.Null(CommitRules.Match(fromFile, "api graphql -F query=@q.graphql -f oid=def5678 -f r=/repos/o/r".Split(' ')));
        Assert.Null(CommitRules.Match("api graphql -Fquery=@- -f oid=<commit> -f r=/repos/o/r", "api graphql -Fquery=@- -f oid=def5678 -f r=/repos/o/r".Split(' ')));
        Assert.Null(CommitRules.Match("api graphql @q -f oid=<commit> -f r=/repos/o/r", "api graphql @q -f oid=def5678 -f r=/repos/o/r".Split(' ')));
        Assert.True(CommitRules.ReadsFile(["api", "--field", "query=@q.graphql"]));
        Assert.False(CommitRules.ReadsFile(["api", "https://api.github.com/repos/o/r", "-f", "a=b@c"]));
    }

    [Fact]
    public void Shape_ForceFalse_IsNotForcing()
    {
        Assert.False(CommitRules.Forces(FastForward("abc1234")));
        Assert.False(CommitRules.Forces(["api", "-Fforce=false"]));
        Assert.True(CommitRules.Forces(FastForward("abc1234", force: "force=true")));
        Assert.True(CommitRules.Forces(["api", "--input", "-", "{\"force\":true}"]));
        Assert.True(CommitRules.Forces(["api", "graphql", "-f", "query={updateRef(input:{FORCE:false})}"]));
    }

    [Theory]
    [InlineData("https://github.com/djlsystems/DJLWebsites.git", "github.com/djlsystems/djlwebsites")]
    [InlineData("https://github.com/djlsystems/DJLWebsites", "github.com/djlsystems/djlwebsites")]
    [InlineData("git@github.com:djlsystems/DJLWebsites.git", "github.com/djlsystems/djlwebsites")]
    [InlineData("ssh://git@github.com/djlsystems/DJLWebsites.git", "github.com/djlsystems/djlwebsites")]
    [InlineData("https://GHE.example/o/r.git", "ghe.example/o/r")]
    [InlineData(@"C:\repos\DJLWebsites", null)]
    [InlineData("file:///C:/repos/o/r", null)]
    [InlineData("", null)]
    public void RepoOfOrigin(string origin, string? expected) => Assert.Equal(expected, CommitRules.RepoOfOrigin(origin));

    [Theory]
    [InlineData("api -X PATCH repos/o/r/git/refs/heads/master -f sha=def5678 -F force=false", "def5678")]
    [InlineData("api -X PATCH repos/o/r/git/refs/heads/master -f sha=team/alpha -F force=false", "team/alpha")]
    [InlineData("api -X PATCH repos/o/r/git/refs/heads/main -f sha=def5678 -F force=false", null)] // another branch
    [InlineData("api -X POST repos/o/r/git/refs/heads/master -f sha=def5678 -F force=false", null)] // another method
    [InlineData("api -X PATCH repos/o/r/git/refs/heads/master -f sha=def5678 -F force=true", null)] // forces
    [InlineData("api -X PATCH repos/o/r/git/refs/heads/master -f sha=def5678", null)] // a flag fewer
    [InlineData("api -X PATCH repos/o/r/git/refs/heads/master -f sha=def5678 -F force=false --verbose", null)] // a flag more
    [InlineData("api -X PATCH repos/o/r/git/refs/heads/master -F force=false -f sha=def5678", null)] // another order
    [InlineData("api -x patch repos/o/r/git/refs/heads/master -f sha=def5678 -F force=false", null)] // another letter case
    [InlineData("api -X PATCH repos/o/r/git/refs/heads/master -f sha= -F force=false", null)] // no value
    [InlineData("api -X PATCH repos/o/r/git/refs/heads/master -f ref=def5678 -F force=false", null)] // another key
    [InlineData("api -X PATCH repos/o/r/git/refs/heads/master -f sha=@path -F force=false", null)] // gh reads a file
    [InlineData("api -X PATCH repos/o/r/git/refs/heads/master -f sha=<commit> -F force=false", null)]
    [InlineData("api -X PATCH repos/o/r/git/refs/heads/master -f sha=a<b -F force=false", null)]
    [InlineData("api -X PATCH repos/o/r/git/refs/heads/master -f sha=a>b -F force=false", null)]
    public void Match(string line, string? value)
    {
        const string shape = "api -X PATCH repos/o/r/git/refs/heads/master -f sha=<commit> -F force=false";
        Assert.Equal(value, CommitRules.Match(shape, line.Split(' '))?.Value);
    }

    [Fact]
    public void Decide_NeverMatchesAShapeAsText()
    {
        var rules = new[] { new CliRule("api -X PATCH repos/o/r/git/refs/heads/master -f sha=<commit>", Decisions.Allow, "team") };
        var args = "api -X PATCH repos/o/r/git/refs/heads/master -f sha=<commit>".Split(' ');
        Assert.Equal(Decisions.Ask, CliRules.Decide(args, CliCatalog.Of("gh"), rules, []).Decision);
    }

    // ------------------------------------------------------------------ the ask, the approval, the rule, a later call

    [Fact]
    public async Task Ask_OffersTheShape_AndAlwaysCommit_RunsAnotherShaOfTheTeamRepo_Audited()
    {
        await using var rig = await Rig.Make(Origin);
        var (first, second) = (rig.Commit("one"), rig.Commit("two"));
        var asked = await rig.Gh(FastForward(first));
        Assert.StartsWith("asked:", asked);
        var ask = Assert.Single(rig.Pending);
        var json = await rig.AsksJson();
        Assert.Equal("api -X PATCH repos/djlsystems/DJLWebsites/git/refs/heads/master -f sha=<commit> -F force=false", json["commitShape"]!.GetValue<string>());

        var r = await rig.Integrations.DispatchAsync("integrations.approve", new JsonObject { ["id"] = ask.Id, ["remember"] = "always-commit" }, Ct);
        Assert.Equal(json["commitShape"]!.GetValue<string>(), r!["remembered"]!.GetValue<string>());
        var rule = Assert.Single(await rig.Rules(), x => x["commit"] is not null);
        Assert.True(rule["commit"]!.GetValue<bool>());
        Assert.Equal(rig.Alpha, rule["teamId"]!.GetValue<long>());
        Assert.Equal("allow", rule["decision"]!.GetValue<string>());

        // another sha of the team's repository: runs, no ask, logged with its full sha
        var ran = await rig.Gh(FastForward(second[..10]));
        Assert.Contains("gh ran api", ran);
        Assert.Empty(rig.Pending);
        var call = (await rig.Calls()).First(c => c["decision"]!.GetValue<string>() == "allow");
        Assert.Equal(second, call["commit"]!.GetValue<string>());
        Assert.Contains("<commit>", call["rule"]!.GetValue<string>());

        // a team branch resolves too
        Assert.Contains("gh ran api", await rig.Gh(FastForward(TeamRepos.TeamBranchFor("Alpha"))));
    }

    [Fact]
    public async Task AlwaysCommit_EveryTeam_SavesTheRuleForEveryTeam()
    {
        await using var rig = await Rig.Make(Origin);
        await rig.Gh(FastForward(rig.Commit("one")));
        var ask = Assert.Single(rig.Pending);
        await rig.Integrations.DispatchAsync("integrations.approve", new JsonObject { ["id"] = ask.Id, ["remember"] = "always-commit", ["scope"] = "all" }, Ct);
        var rule = Assert.Single(await rig.Rules(), x => x["commit"] is not null);
        Assert.Null(rule["teamId"]);
        Assert.Contains("gh ran api", await rig.Gh(FastForward(rig.Commit("two"))));
        Assert.Empty(rig.Pending);
    }

    [Fact]
    public async Task AfterAlwaysCommit_AnUnknownSha_ANonHexValue_AnotherBranchFlagOrMethod_Ask()
    {
        await using var rig = await Rig.Make(Origin);
        await rig.Gh(FastForward(rig.Commit("one")));
        await rig.Integrations.DispatchAsync("integrations.approve", new JsonObject { ["id"] = Assert.Single(rig.Pending).Id, ["remember"] = "always-commit" }, Ct);
        var known = rig.Commit("two");
        foreach (var args in new[]
                 {
                     FastForward("0123456789abcdef0123456789abcdef01234567"), // not a commit of the repository
                     FastForward("nothex-value"), // not a commit, branch or tag
                     FastForward("master"), // a branch that is not the team's (nor a tag)
                     FastForward(known, path: "repos/djlsystems/DJLWebsites/git/refs/heads/release"),
                     FastForward(known, method: "POST"),
                     FastForward(known, force: "force=true"),
                     [.. FastForward(known), "--verbose"],
                     FastForward("@" + known), // gh would read the value from a file
                     FastForward("<" + known + ">"),
                 })
            Assert.StartsWith("asked:", await rig.Gh(args));
        Assert.Equal(9, rig.Pending.Count);
        Assert.DoesNotContain(await rig.Calls(), c => c["commit"] is not null);
    }

    [Fact]
    public async Task Shape_IsNull_ForAnotherRepository_ASignInPath_AndNonCliAsks()
    {
        await using var rig = await Rig.Make(Origin);
        var sha = rig.Commit("one");
        Assert.StartsWith("asked:", await rig.Gh(FastForward(sha, path: "repos/someone/else/git/refs/heads/master")));
        Assert.Null((await rig.AsksJson())["commitShape"]);
        // a floor refuses a sign-in path at once (no ask); an ask stored with one offers no shape either
        Assert.StartsWith("refused:", await rig.Gh(FastForward(sha, path: "repos/djlsystems/DJLWebsites/actions/secrets/X")));
        rig.Resolve();
        var stored = rig.InsertAsk("gh", FastForward(sha, path: "repos/djlsystems/DJLWebsites/actions/secrets/X"));
        Assert.Null((await rig.AsksJson(stored))["commitShape"]);
        var mcp = rig.InsertAsk("mcp:server", FastForward(sha));
        Assert.Null((await rig.AsksJson(mcp))["commitShape"]);
    }

    [Fact]
    public async Task Shape_IsOffered_OnlyForTheOriginsHost()
    {
        await using var rig = await Rig.Make(Origin);
        var sha = rig.Commit("one");
        var masterUrl = "/" + RefPath;
        foreach (var args in new string[][]
                 {
                     ["api", "https://evil.example" + masterUrl, "-f", $"sha={sha}"],
                     ["api", "--hostname", "evil.example", RefPath, "-f", $"sha={sha}"],
                     ["api", "--Hostname=evil.example", RefPath, "-f", $"sha={sha}"],
                     ["api", "graphql", "-f", "query=mutation($oid:GitObjectID!){updateRef(input:{refId:\"R\",oid:$oid,force:true}){clientMutationId}}", "-f", $"oid={sha}", "-f", "r=/" + RefPath],
                 })
        {
            Assert.StartsWith("asked:", await rig.Gh(args));
            Assert.Null((await rig.AsksJson())["commitShape"]);
            rig.Resolve();
        }
        // github.com named by --hostname is the origin's host
        Assert.StartsWith("asked:", await rig.Gh(["api", "--hostname", "github.com", RefPath, "-f", $"sha={sha}"]));
        Assert.Equal($"api --hostname github.com {RefPath} -f sha=<commit>", (await rig.AsksJson())["commitShape"]!.GetValue<string>());
    }

    [Fact]
    public async Task AlwaysCommit_OnANullShape_IsRefused_AndTheRequestStaysWaiting()
    {
        await using var rig = await Rig.Make(Origin);
        await rig.Gh(FastForward(rig.Commit("one"), force: "force=true"));
        var ask = Assert.Single(rig.Pending);
        var e = await Assert.ThrowsAsync<RpcException>(() => rig.Integrations.DispatchAsync("integrations.approve",
            new JsonObject { ["id"] = ask.Id, ["remember"] = "always-commit" }, Ct));
        Assert.Equal("bad_params", e.Code);
        Assert.Single(rig.Pending);
        Assert.DoesNotContain(await rig.Rules(), x => x["commit"] is not null);
        // the same request can still be approved once
        await rig.Integrations.DispatchAsync("integrations.approve", new JsonObject { ["id"] = ask.Id, ["remember"] = "once" }, Ct);
        Assert.Empty(rig.Pending);
    }

    [Fact]
    public async Task ARuleWithACommitWord_IsListed_AndRemovedLikeAnyRule()
    {
        await using var rig = await Rig.Make(Origin);
        await rig.Gh(FastForward(rig.Commit("one")));
        await rig.Integrations.DispatchAsync("integrations.approve", new JsonObject { ["id"] = Assert.Single(rig.Pending).Id, ["remember"] = "always-commit" }, Ct);
        var rule = Assert.Single(await rig.Rules(), x => x["commit"] is not null);
        Assert.All((await rig.Rules()).Where(x => x["commit"] is null), x => Assert.DoesNotContain("<commit>", x["pattern"]!.GetValue<string>()));
        await rig.Integrations.DispatchAsync("integrations.deleteRule", new JsonObject { ["id"] = rule["id"]!.GetValue<long>() }, Ct);
        Assert.DoesNotContain(await rig.Rules(), x => x["commit"] is not null);
        Assert.StartsWith("asked:", await rig.Gh(FastForward(rig.Commit("two"))));
    }

    // ------------------------------------------------------------------ after a team move: an ask of the old computer holds

    private const string MasterShape = "api -X PATCH " + RefPath + " -f sha=<commit> -F force=false";

    /// <summary>What a move writes for the rig's team, by the code of the move: gh is here already and is reused with the old computer's rules.</summary>
    private static LinkRules Move(Rig rig, params SetupRule[] rules)
    {
        var gh = new SetupEntry("cli:1", TeamLinks.Cli, "gh", null) { Rules = rules };
        var made = new TeamLinkCreate(rig.Db.ConnectionString, new ConnectionService(new MemoryCredentialStore(), rig.Db.ConnectionString), integrations: rig.Integrations)
            .Apply(new LinkCreateRequest("move-commit-1", rig.Alpha, new SetupData([gh], []), [], null));
        Assert.Equal("gh", Assert.Single(made.Reused).Name);
        return Assert.Single(made.Rules);
    }

    private static Task Save(Rig rig, long? team, string pattern, string decision) => rig.Integrations.DispatchAsync("integrations.saveRule",
        new JsonObject { ["name"] = "gh", ["teamId"] = team, ["pattern"] = pattern, ["decision"] = decision }, Ct);

    [Theory]
    [InlineData(null, null, false)]              // the old computer had no rule: it asked by default
    [InlineData("api *", "ask", false)]
    [InlineData("api *", "ask", true)]           // a rule for all teams there
    [InlineData("api -X PATCH *", "ask", false)]
    [InlineData("repo delete *", "deny", false)] // a deny there turns the copy of the rule here into a deny
    public async Task AMovedTeam_StillAsks_WhenACommitRuleForAllTeamsIsHere(string? pattern, string? decision, bool allTeams)
    {
        await using var rig = await Rig.Make(Origin);
        await Save(rig, null, MasterShape, "allow");
        Assert.Contains("gh ran api", await rig.Gh(FastForward(rig.Commit("one"))));   // a team that never moved: the rule lets it run

        Move(rig, pattern is null ? [] : [new SetupRule(pattern, decision!, allTeams)]);
        Assert.StartsWith("asked:", await rig.Gh(FastForward(rig.Commit("two"))));
        Assert.Single(rig.Pending);
    }

    [Fact]
    public async Task APersonsOwnAsk_OfATeamThatNeverMoved_DoesNotStopTheRuleForAllTeams()
    {
        await using var rig = await Rig.Make(Origin);
        await Save(rig, null, MasterShape, "allow");
        await Save(rig, rig.Alpha, "api *", "ask");
        Assert.Contains("gh ran api", await rig.Gh(FastForward(rig.Commit("one"))));
        Assert.Empty(rig.Pending);
    }

    [Fact]
    public async Task AMovedAsk_HoldsAlso_WhenAnotherAskDecidesTheCall()
    {
        await using var rig = await Rig.Make(Origin);
        await Save(rig, null, MasterShape, "allow");
        Move(rig, new SetupRule("api *", "ask"));
        await Save(rig, rig.Alpha, "api -X PATCH *", "ask");   // the person's own, longer: it decides
        Assert.StartsWith("asked:", await rig.Gh(FastForward(rig.Commit("one"))));
        // a call no moved rule is about is not held
        Assert.True(CliRules.HeldByMove([new CliRule("api *", "ask", "team") { Moved = true }], FastForward("abc1234")));
        Assert.False(CliRules.HeldByMove([new CliRule("pr *", "ask", "team") { Moved = true }, new CliRule("api *", "ask", "team")], FastForward("abc1234")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheMovedTeam_RunsAgain_AfterThePersonsOwnAlwaysAllowAnyCommit_ForThisTeam(bool withRule)
    {
        await using var rig = await Rig.Make(Origin);
        await Save(rig, null, MasterShape, "allow");
        Move(rig, withRule ? [new SetupRule("api *", "ask")] : []);
        Assert.StartsWith("asked:", await rig.Gh(FastForward(rig.Commit("one"))));
        await rig.Integrations.DispatchAsync("integrations.approve", new JsonObject { ["id"] = Assert.Single(rig.Pending).Id, ["remember"] = "always-commit" }, Ct);
        Assert.Contains("gh ran api", await rig.Gh(FastForward(rig.Commit("two"))));
        Assert.Empty(rig.Pending);
    }

    [Fact]
    public async Task TheMark_StaysWhenTheRuleIsSavedAsItWas_AndGoesWhenThePersonChangesIt()
    {
        await using var rig = await Rig.Make(Origin);
        await Save(rig, null, MasterShape, "allow");
        Move(rig, new SetupRule("api *", "ask"), new SetupRule("pr list *", "allow"));
        Assert.Equal(1, rig.Sql("SELECT count(*) FROM integration_rules WHERE moved = 1 AND team_id IS NOT NULL AND decision = 'ask'"));
        Assert.Equal(1, rig.Sql("SELECT count(*) FROM integration_rules WHERE moved IS NOT NULL"));   // no allow, no rule for all teams

        await Save(rig, rig.Alpha, "API *", "ask");
        Assert.StartsWith("asked:", await rig.Gh(FastForward(rig.Commit("one"))));
        rig.Resolve();
        await Save(rig, rig.Alpha, "api *", "deny");
        await Save(rig, rig.Alpha, "api *", "ask");   // the person's own now
        Assert.Contains("gh ran api", await rig.Gh(FastForward(rig.Commit("two"))));
        Assert.Equal(0, rig.Sql("SELECT count(*) FROM integration_rules WHERE moved IS NOT NULL"));
    }

    [Fact]
    public async Task ASecondMove_KeepsTheAsk_AndTheTeamsOwnCommitRule()
    {
        const string other = "api -X PATCH repos/djlsystems/DJLWebsites/git/refs/heads/release -f sha=<commit> -F force=false";
        await using var second = await Rig.Make(Origin);
        await using var third = await Rig.Make(Origin);
        await Save(second, null, MasterShape, "allow");
        Move(second, new SetupRule("api *", "ask"));
        await Save(second, second.Alpha, other, "allow");   // the person's own on the second computer

        await Save(third, null, MasterShape, "allow");
        using (var c = Yawble.Core.Storage.Db.Open(second.Db.ConnectionString))
        {
            var packed = Assert.Single(TeamLinkSetup.Read(TeamLinkSetup.Collect(c, second.Alpha).Bytes).Entries, e => e.Type == TeamLinks.Cli);
            Move(third, [.. packed.Rules]);
        }
        Assert.StartsWith("asked:", await third.Gh(FastForward(third.Commit("one"))));
        Assert.Contains("gh ran api", await third.Gh(FastForward(third.Commit("two"), path: "repos/djlsystems/DJLWebsites/git/refs/heads/release")));
    }

    // ------------------------------------------------------------------ the rig

    private sealed class Rig : IAsyncDisposable
    {
        public readonly TempDb Db = new();
        public BusEngine Engine = null!;
        public IntegrationService Integrations = null!;
        public TeamRepos Repos = null!;
        public long Alpha;
        public string MainDir = null!;
        private readonly ConcurrentDictionary<int, (string Tool, object Args, TaskCompletionSource<string> Done)> _calls = new();
        private int _next;

        public static async Task<Rig> Make(string origin)
        {
            var r = new Rig();
            r.Repos = new TeamRepos(Path.Combine(r.Db.Dir, "app"), r.Db.ConnectionString);
            var runner = new ScriptedRunner { Default = r.Handle };
            r.Engine = new BusEngine(r.Db.OpenStore(), runner, new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(100), IdleOffer = false, Repos = r.Repos });
            r.Integrations = new IntegrationService(r.Db.ConnectionString, r.Engine);
            r.Engine.Integrations = r.Integrations;
            r.Alpha = await r.Engine.CreateTeamAsync("Alpha", ct: Ct);
            await r.Engine.AddMemberAsync("Alpha", "Ada", ct: Ct);
            r.MainDir = Path.Combine(r.Db.Dir, "main-repo");
            Directory.CreateDirectory(r.MainDir);
            AgentGit.Host(r.MainDir, "init", "-q", "-b", "main");
            r.Commit("first");
            AgentGit.Host(r.MainDir, "remote", "add", "origin", origin);
            await r.Repos.UseExistingRepoAsync(r.Alpha, "Alpha", r.MainDir, Ct);
            if (AgentGit.Run(r.MainDir, Path.GetTempPath(), "rev-parse", "--verify", "-q", "refs/heads/" + TeamRepos.TeamBranchFor("Alpha")).ExitCode != 0)
                AgentGit.Host(r.MainDir, "branch", TeamRepos.TeamBranchFor("Alpha"));
            await r.AddFakeGh();
            await r.Engine.StartAsync(Ct);
            return r;
        }

        /// <summary>A new commit on the main repository's checked-out branch; its full sha.</summary>
        public string Commit(string message)
        {
            AgentGit.Host(MainDir, "-c", "user.name=p", "-c", "user.email=p@x", "commit", "-q", "--allow-empty", "-m", message);
            return AgentGit.Host(MainDir, "rev-parse", "HEAD").Trim();
        }

        private async Task AddFakeGh()
        {
            string path;
            if (OperatingSystem.IsWindows())
            {
                path = Path.Combine(Db.Dir, "gh.cmd");
                File.WriteAllText(path, "@echo off\r\necho gh ran %*\r\n");
            }
            else
            {
                path = Path.Combine(Db.Dir, "gh");
                File.WriteAllText(path, "#!/bin/sh\necho gh ran \"$@\"\n");
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            Exec("INSERT INTO integrations (kind, name, path, created_at, updated_at) VALUES ('cli', 'gh', $p, '2026-01-01', '2026-01-01');", ("$p", path));
            await Integrations.DispatchAsync("integrations.enable", new JsonObject { ["name"] = "gh", ["teamId"] = Alpha, ["on"] = true }, Ct);
        }

        private long Exec(string sql, params (string Name, object? Value)[] ps)
        {
            using var c = new Microsoft.Data.Sqlite.SqliteConnection(Db.ConnectionString);
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = sql;
            foreach (var (n, v) in ps) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
            return Convert.ToInt64(cmd.ExecuteScalar() ?? 0L, System.Globalization.CultureInfo.InvariantCulture);
        }

        public long Sql(string sql) => Exec(sql);

        /// <summary>A pending ask stored as is (as an older version or another kind of integration left it).</summary>
        public long InsertAsk(string integration, string[] args) => Exec(
            """
            INSERT INTO integration_asks (at, integration, team_id, member, args, reason, deliverable, causation_seq)
            VALUES ('2026-01-01', $i, $t, 'Alpha/Ada', $a, 'r', 0, 0) RETURNING id;
            """,
            ("$i", integration), ("$t", Alpha), ("$a", System.Text.Json.JsonSerializer.Serialize(args)));

        /// <summary>Approves every pending ask once, so the next one stands alone.</summary>
        public void Resolve() => Exec("UPDATE integration_asks SET state = 'declined' WHERE state = 'pending';");

        private async Task<RunResult> Handle(RunContext run, CancellationToken ct)
        {
            foreach (var (id, call) in _calls)
            {
                if (!run.Items.Any(m => m.Payload.Contains($"call#{id}#", StringComparison.Ordinal))) continue;
                _calls.TryRemove(id, out _);
                try { call.Done.TrySetResult(await CallTool(run, call.Tool, call.Args)); }
                catch (Exception e) { call.Done.TrySetException(e); }
            }
            return RunResult.Ok;
        }

        private static async Task<string> CallTool(RunContext run, string tool, object args)
        {
            var body = new JsonObject
            {
                ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "tools/call",
                ["params"] = new JsonObject { ["name"] = tool, ["arguments"] = System.Text.Json.JsonSerializer.SerializeToNode(args) },
            };
            var reply = await new McpBusServer(run).HandleAsync(Encoding.UTF8.GetBytes(body.ToJsonString()), Ct);
            return JsonNode.Parse(reply.Json!)!["result"]!["content"]![0]!["text"]!.GetValue<string>();
        }

        private async Task<string> Call(string tool, object args)
        {
            var id = Interlocked.Increment(ref _next);
            var done = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            _calls[id] = (tool, args, done);
            await Engine.PersonTellAsync("Alpha", "Ada", $"call#{id}#", ct: Ct);
            return await done.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        }

        public Task<string> Gh(string[] args) => Call("gh", new { args, reason = "move master to the merged commit" });

        public IReadOnlyList<AskRow> Pending => Integrations.Asks(Alpha, pendingOnly: true);

        /// <summary>The asks JSON of one request (the last pending one by default).</summary>
        public async Task<JsonObject> AsksJson(long? id = null)
        {
            var list = (await Integrations.DispatchAsync("integrations.asks", new JsonObject { ["teamId"] = Alpha }, Ct))!.AsArray();
            return (id is null ? list[^1] : list.First(a => a!["id"]!.GetValue<long>() == id))!.AsObject();
        }

        public async Task<IReadOnlyList<JsonObject>> Rules()
        {
            var list = (await Integrations.DispatchAsync("integrations.list", null, Ct))!["integrations"]!.AsArray();
            return list.First(i => i!["name"]!.GetValue<string>() == "gh")!["rules"]!.AsArray().Select(x => x!.AsObject()).ToList();
        }

        public async Task<IReadOnlyList<JsonObject>> Calls() =>
            (await Integrations.DispatchAsync("integrations.calls", new JsonObject { ["limit"] = 100 }, Ct))!.AsArray().Select(x => x!.AsObject()).ToList();

        public async ValueTask DisposeAsync()
        {
            await Engine.DisposeAsync();
            Db.Dispose();
        }
    }
}
