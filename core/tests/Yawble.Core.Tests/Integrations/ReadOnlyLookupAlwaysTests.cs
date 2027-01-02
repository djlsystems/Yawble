using System.Collections.Concurrent;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;
using Yawble.Core.Bus;
using Yawble.Core.Gateway;
using Yawble.Core.Integrations;
using Yawble.Core.Ipc;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Teams;

namespace Yawble.Core.Tests.Integrations;

/// <summary>
/// "Always allow read-only lookups" from the ask to a later call: what the ask offers (readOnlyLookup, alwaysReason), what the approval saves and refuses,
/// which later calls run, and what the child process is given. A fake gh that prints GH_HOST and its arguments; the team's two repositories are real
/// local git repositories whose origins are addresses only.
/// </summary>
public class ReadOnlyLookupAlwaysTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Origin = "https://github.com/Octo-Made/Widgets.git";
    private const string Extra = "git@github.com:octo-made/gadgets.git";
    private const string Path1 = "repos/{owner}/{repo}/git/matching-refs/heads/main";

    private static readonly string[] Real = ["api", Path1, "--jq", ".[0].ref, .[0].object.sha"];
    private static readonly string[] Elsewhere = ["api", "repos/someone/else/branches"];

    [Fact]
    public async Task TheRealLine_IsOffered_AndOneAnswerAllowsEveryLookupOfTheTeamsRepositories()
    {
        await using var rig = await Rig.Make();
        Assert.StartsWith("asked:", await rig.Gh(Real));
        var ask = await rig.Ask();
        Assert.False(ask["canAlways"]!.GetValue<bool>());
        Assert.Null(ask["commitShape"]);
        Assert.Equal("""{"repo":"Octo-Made/Widgets","teamRepo":true}""", ask["readOnlyLookup"]!.ToJsonString());
        Assert.True(ask.ContainsKey("alwaysReason"));
        Assert.Null(ask["alwaysReason"]);

        var r = await rig.Approve("always-read-team");
        Assert.Equal("api <read-only:team>", r["remembered"]!.GetValue<string>());
        var rule = Assert.Single(await rig.Rules(), x => x["readOnly"] is not null);
        Assert.Equal(("team", "api <read-only:team>", "allow", rig.Alpha),
            (rule["readOnly"]!.GetValue<string>(), rule["pattern"]!.GetValue<string>(), rule["decision"]!.GetValue<string>(), rule["teamId"]!.GetValue<long>()));

        foreach (var args in new string[][]
                 {
                     Real, ["api", "repos/{owner}/{repo}/branches"], ["api", "repos/octo-made/widgets/git/refs/heads/main"], ["api", "/repos/octo-made/gadgets/commits?per_page=5"],
                     ["api", "repos/octo-made/gadgets/contents/README.md", "--jq", ".name, .sha"], ["api", "repos/{owner}/{repo}/compare/v1...main"],
                     ["api", "https://api.github.com/repos/octo-made/widgets/branches"],
                 })
            Assert.Contains("gh ran", await rig.Gh(args));
        Assert.Contains("gh ran", await rig.Gh(Real, "gadgets"));
        Assert.Empty(rig.Pending);
        var logged = (await rig.Calls()).Where(c => c["decision"]!.GetValue<string>() == "allow").ToList();
        Assert.Equal(8, logged.Count);
        Assert.All(logged, c => Assert.Equal("team: api <read-only:team>", c["rule"]!.GetValue<string>()));
        Assert.Contains(logged, c => c["args"]!.GetValue<string>().Contains("{owner}", StringComparison.Ordinal)); // logged as the agent wrote it

        // another repository, and a change, still ask
        Assert.StartsWith("asked:", await rig.Gh(Elsewhere));
        Assert.StartsWith("asked:", await rig.Gh(["api", "-X", "DELETE", "repos/octo-made/widgets/git/refs/heads/main"]));
    }

    [Fact]
    public async Task TheChild_GetsTheCheckedRepositoryAndHost_NotPlaceholders()
    {
        await using var rig = await Rig.Make(origin: "git@ghe.example:octo-made/widgets.git");
        await rig.Gh(Real);
        await rig.Approve("always-read-team");
        await Wait.UntilAsync(() => rig.Scalar("SELECT count(*) FROM integration_calls WHERE decision = 'approved'") == 1, "the approved call ran");
        Assert.Contains("host ghe.example gh ran api repos/octo-made/widgets/git/matching-refs/heads/main", await rig.Gh(Real));
        // the ask's repository is the one the call names
        Assert.Contains("host github.com gh ran api repos/octo-made/gadgets/git/matching-refs/heads/main", await rig.Gh(Real, "gadgets"));
        // a plain name with no host is github.com's, where the team has no such repository
        Assert.StartsWith("asked:", await rig.Gh(["api", "repos/octo-made/widgets/branches"]));
        Assert.Contains("host ghe.example gh ran", await rig.Gh(["api", "--hostname", "ghe.example", "repos/octo-made/widgets/branches"]));
    }

    [Fact]
    public async Task AnyRepository_ForEveryTeam_CoversOthersToo_ButNoOtherHost()
    {
        await using var rig = await Rig.Make();
        Assert.StartsWith("asked:", await rig.Gh(Elsewhere));
        Assert.Equal("""{"repo":"someone/else","teamRepo":false}""", (await rig.Ask())["readOnlyLookup"]!.ToJsonString());
        await rig.Approve("always-read-any", "all");
        var rule = Assert.Single(await rig.Rules(), x => x["readOnly"] is not null);
        Assert.Equal("any", rule["readOnly"]!.GetValue<string>());
        Assert.Null(rule["teamId"]);
        Assert.Contains("gh ran", await rig.Gh(Elsewhere));
        Assert.Contains("gh ran", await rig.Gh(Real));
        foreach (var args in new string[][] { ["api", "--hostname", "ghe.example", "repos/o/r"], ["api", "https://ghe.example/api/v3/repos/o/r"], ["api", "user"], ["api", "graphql"] })
            Assert.StartsWith("asked:", await rig.Gh(args));

        // removed like any other rule
        rig.Resolve();
        await rig.Integrations.DispatchAsync("integrations.deleteRule", new JsonObject { ["id"] = rule["id"]!.GetValue<long>() }, Ct);
        Assert.StartsWith("asked:", await rig.Gh(Real));
    }

    [Fact]
    public async Task TheChecklistsOtherRules_SayWhichKindARuleIs_AndOneIsRemovedByItsId()
    {
        await using var rig = await Rig.Make();
        const string commit = "api repos/octo-made/widgets/commits/<commit>";
        await rig.Save(rig.Alpha, ReadOnlyLookups.TeamPattern, "allow");
        await rig.Save(null, ReadOnlyLookups.AnyPattern, "allow");
        await rig.Save(rig.Alpha, commit, "allow");
        await rig.Save(rig.Alpha, "pr *", "ask");

        foreach (var view in new long?[] { rig.Alpha, null })
        {
            var rules = await rig.OtherRules(view);
            JsonObject Of(string pattern) => Assert.Single(rules, x => x["pattern"]!.GetValue<string>() == pattern);
            Assert.Equal("team", Of(ReadOnlyLookups.TeamPattern)["readOnly"]!.GetValue<string>());
            Assert.Equal("any", Of(ReadOnlyLookups.AnyPattern)["readOnly"]!.GetValue<string>());
            Assert.True(Of(commit)["commit"]!.GetValue<bool>());
            // a field that does not apply is absent, not null
            Assert.False(Of(ReadOnlyLookups.TeamPattern).ContainsKey("commit"));
            Assert.False(Of(ReadOnlyLookups.AnyPattern).ContainsKey("commit"));
            Assert.False(Of(commit).ContainsKey("readOnly"));
            Assert.Equal(["id", "teamId", "pattern", "decision"], Of("pr *").Select(f => f.Key));
        }

        foreach (var pattern in new[] { ReadOnlyLookups.TeamPattern, ReadOnlyLookups.AnyPattern })
        {
            Assert.Contains("gh ran", await rig.Gh(Real));
            var rule = Assert.Single(await rig.OtherRules(rig.Alpha), x => x["pattern"]!.GetValue<string>() == pattern);
            await rig.Integrations.DispatchAsync("integrations.deleteRule", new JsonObject { ["id"] = rule["id"]!.GetValue<long>() }, Ct);
            Assert.DoesNotContain(await rig.OtherRules(rig.Alpha), x => x["pattern"]!.GetValue<string>() == pattern);
        }
        Assert.StartsWith("asked:", await rig.Gh(Real));
        Assert.Equal(2, (await rig.OtherRules(rig.Alpha)).Count);
    }

    [Fact]
    public async Task TheOffer_IsRefused_WhereItDoesNotApply_AndTheRequestKeepsWaiting()
    {
        await using var rig = await Rig.Make();
        async Task Refused(string remember)
        {
            var before = rig.Scalar("SELECT count(*) FROM integration_rules");
            var e = await Assert.ThrowsAsync<RpcException>(() => rig.Approve(remember));
            Assert.Equal("bad_params", e.Code);
            Assert.Single(rig.Pending);
            Assert.Equal(before, rig.Scalar("SELECT count(*) FROM integration_rules"));
            Assert.Equal(0, rig.Scalar("SELECT count(*) FROM integration_calls WHERE decision = 'approved'"));
        }
        await rig.Gh(Elsewhere);
        await Refused("always-read-team"); // not the team's
        rig.Resolve();
        await rig.Gh(["api", "-X", "POST", "repos/octo-made/widgets/issues"]);
        await Refused("always-read-team");
        await Refused("always-read-any");
        rig.Resolve();
        rig.InsertAsk("mcp:made", Real);
        await Refused("always-read-any");
    }

    [Fact]
    public async Task ADeny_AndAnAskThePersonWrote_BeatIt_AndAFloorStillRefuses()
    {
        await using var rig = await Rig.Make();
        await rig.Save(null, ReadOnlyLookups.AnyPattern, "allow");
        Assert.Contains("gh ran", await rig.Gh(Real));
        Assert.StartsWith("refused:", await rig.Gh(["api", "repos/octo-made/widgets/actions/secrets"]));
        await rig.Save(rig.Alpha, "api *matching-refs*", "deny");
        Assert.StartsWith("refused:", await rig.Gh(Real));
        await rig.Save(rig.Alpha, "api *matching-refs*", "ask");
        Assert.StartsWith("asked:", await rig.Gh(Real));
        Assert.Contains("gh ran", await rig.Gh(Elsewhere));
    }

    private const string Widgets = "repos/octo-made/widgets";

    [Fact]
    public async Task AnEncodedCredentialWord_IsRefusedAsThePlainOne_WithTheRuleAndWithNone_AndNeverOffered()
    {
        await using var rig = await Rig.Make();
        string[] paths =
        [
            "/actions/secrets", "/actions/s%65crets", "/actions/s%65crets%20", "/secret-scanning/alerts", "/s%65cret-scanning/alerts", "/secret-scanning/alerts/1",
            "/%73ecret-scanning/alerts/1", "/actions/runners/token", "/actions/runners/t%6fken",
        ];
        foreach (var allowed in new[] { false, true })
        {
            if (allowed) await rig.Save(rig.Alpha, ReadOnlyLookups.TeamPattern, "allow");
            foreach (var path in paths)
            {
                var said = await rig.Gh(["api", Widgets + path]);
                Assert.True(said.StartsWith("refused:", StringComparison.Ordinal) && said.Contains("the person's sign-in", StringComparison.Ordinal), $"{path}: {said}");
            }
        }
        Assert.Empty(rig.Pending);

        // one that already waits
        foreach (var path in new[] { "/actions/s%65crets", "/contents/a%20-%2Dweb" })
        {
            var ask = await rig.Ask(rig.InsertAsk("gh", ["api", Widgets + path]));
            Assert.Null(ask["readOnlyLookup"]);
            Assert.False(ask["canAlways"]!.GetValue<bool>());
            Assert.Equal("This reveals or changes a sign-in.", ask["alwaysReason"]!.GetValue<string>());
            await Assert.ThrowsAsync<RpcException>(() => rig.Approve("always-read-any"));
            Assert.Single(rig.Pending);
            rig.Resolve();
        }
    }

    [Fact]
    public async Task ADeny_RefusesEverySpellingOfTheLine_NamingTheRule_AndTheLogKeepsWhatWasTyped()
    {
        await using var rig = await Rig.Make();
        async Task Refused(string rule, string[] args, string? repo = null)
        {
            var said = await rig.Gh(args, repo);
            Assert.True(said.StartsWith("refused:", StringComparison.Ordinal) && said.Contains($"(rule \"{rule}\")", StringComparison.Ordinal), $"{string.Join(' ', args)}: {said}");
        }
        const string refs = "api *matching-refs*", gadgets = "api repos/octo-made/gadgets/*", widgets = "*repos/octo-made/widgets*";
        await rig.Save(rig.Alpha, refs, "deny");
        await Refused(refs, ["api", Widgets + "/git/matching%2Drefs/heads/main"]); // also with no rule for lookups
        await rig.Save(rig.Alpha, ReadOnlyLookups.TeamPattern, "allow");
        await Refused(refs, ["api", Widgets + "/git/matching-refs/heads/main"]);
        await Refused(refs, ["api", Widgets + "/git/matching%2Drefs/heads/main"]);
        await Refused(refs, ["api", "repos/{owner}/{repo}/git/matching%2Drefs/heads/main"]);
        Assert.Contains(await rig.Calls(), c => c["decision"]!.GetValue<string>() == "deny" && c["args"]!.GetValue<string>().Contains("{repo}/git/matching%2Drefs", StringComparison.Ordinal));

        await rig.Save(null, gadgets, "deny");
        await Refused(gadgets, ["api", "repos/octo-made/gadgets/branches"]);
        await Refused(gadgets, ["api", "/repos/octo-made/gadgets/branches"]);
        await Refused(gadgets, ["api", "https://api.github.com/repos/octo-made/gadgets/branches"]);
        await Refused(gadgets, ["api", "--paginate", "repos/octo-made/gadgets/branches"]);
        await Refused(gadgets, ["api", "repos/{owner}/{repo}/branches"], "gadgets");
        Assert.Contains("gh ran", await rig.Gh(["api", "repos/{owner}/{repo}/branches"])); // the main repository is not what it is about

        await rig.Save(rig.Alpha, widgets, "deny");
        await Refused(widgets, ["api", Widgets + "/branches"]);
        await Refused(widgets, ["api", "repos/{owner}/{repo}/branches"]);
    }

    [Fact]
    public async Task AnAskRule_KeepsEverySpellingAsking()
    {
        await using var rig = await Rig.Make();
        await rig.Save(rig.Alpha, ReadOnlyLookups.TeamPattern, "allow");
        await rig.Save(rig.Alpha, "*gadgets*", "ask");
        await rig.Save(null, "api repos/octo-made/widgets/pulls*", "ask");
        Assert.StartsWith("asked:", await rig.Gh(["api", "repos/octo-made/gadgets/branches"]));
        Assert.StartsWith("asked:", await rig.Gh(["api", "repos/{owner}/{repo}/branches"], "gadgets"));
        Assert.StartsWith("asked:", await rig.Gh(["api", "--paginate", "/" + Widgets + "/p%75lls"]));
        Assert.Contains("gh ran", await rig.Gh(["api", "repos/{owner}/{repo}/branches"]));
    }

    private const string Asked = "repos/{owner}/{repo}";

    /// <summary>The ways an agent writes the lookup of the main repository's pull requests.</summary>
    private static readonly string[][] PullLines =
    [
        ["api", Asked + "/pulls"], ["api", Widgets + "/pulls"], ["api", "/" + Widgets + "/pulls"], ["api", "https://api.github.com/" + Widgets + "/pulls"],
        ["api", "/" + Asked + "/pulls"], ["api", "https://api.github.com/" + Asked + "/pulls"], ["api", Asked + "/p%75lls"], ["api", "--paginate", Asked + "/pulls"],
    ];

    [Fact]
    public async Task ARuleAboutALookup_IsMet_HoweverTheRuleAndTheLineWriteItsAddress()
    {
        await using var rig = await Rig.Make();
        await rig.Save(rig.Alpha, ReadOnlyLookups.TeamPattern, "allow");
        var missed = new List<string>();
        foreach (var rule in new[] { $"api {Asked}/pulls*", $"api {Asked}/pulls", $"api {Widgets}/pulls", $"api /{Widgets}/pulls", $"api https://api.github.com/{Widgets}/pulls" })
        {
            foreach (var (decision, answer) in new[] { ("deny", "refused:"), ("ask", "asked:") })
            {
                await rig.Save(rig.Alpha, rule, decision);
                foreach (var line in PullLines)
                    if (!(await rig.Gh(line)).StartsWith(answer, StringComparison.Ordinal)) missed.Add($"{decision} \"{rule}\": {string.Join(' ', line)}");
                Assert.Contains("gh ran", await rig.Gh(["api", Asked + "/branches"])); // not what the rule is about
            }
            rig.Scalar("DELETE FROM integration_rules WHERE pattern = $p;", ("$p", rule));
        }
        Assert.True(missed.Count == 0, "ran without asking, or asked under a deny:\n" + string.Join('\n', missed));
        Assert.Contains("gh ran", await rig.Gh(PullLines[0])); // no rule left
    }

    [Theory]
    [InlineData(null)]
    [InlineData(".[0].number * 2")] // the rule is saved without the *
    public async Task KeepAsking_OnALineWithPlaceholders_KeepsItsOtherFormsAsking(string? jq)
    {
        await using var rig = await Rig.Make();
        string[] options = jq is null ? [] : ["--jq", jq];
        Assert.StartsWith("asked:", await rig.Gh(["api", Asked + "/pulls", .. options]));
        await rig.Approve("ask");
        Assert.Contains(await rig.Rules(), r => r["decision"]!.GetValue<string>() == "ask" && r["pattern"]!.GetValue<string>().StartsWith($"api {Asked}/pulls", StringComparison.Ordinal));
        await rig.Save(rig.Alpha, ReadOnlyLookups.TeamPattern, "allow");
        foreach (var line in PullLines)
        {
            string[] args = [.. line, .. options];
            if (jq is not null && line.Contains("--paginate")) continue; // a rule that names options is about a line with those options
            var said = await rig.Gh(args);
            Assert.True(said.StartsWith("asked:", StringComparison.Ordinal), $"{string.Join(' ', args)}: {said}");
        }
        Assert.Contains("gh ran", await rig.Gh(["api", Asked + "/branches"]));
    }

    [Fact]
    public async Task APlaceholderRule_IsAboutEachOfTheTeamsRepositories_AndNoOther()
    {
        await using var rig = await Rig.Make();
        await rig.Save(null, ReadOnlyLookups.AnyPattern, "allow");
        await rig.Save(rig.Alpha, $"api {Asked}/branches*", "deny");
        Assert.StartsWith("refused:", await rig.Gh(["api", "repos/octo-made/gadgets/branches"]));
        Assert.StartsWith("refused:", await rig.Gh(["api", "--paginate", "/" + Asked + "/br%61nches"], "gadgets"));
        Assert.Contains("gh ran", await rig.Gh(Elsewhere)); // somebody else's repository
    }

    [Fact]
    public async Task ARepositoryWhoseOwnNameHoldsAFloorWord_IsNotRefused_WhenTheAppFillsItIn()
    {
        await using var rig = await Rig.Make(origin: "https://github.com/octo-made/token-tools.git");
        await rig.Save(rig.Alpha, ReadOnlyLookups.TeamPattern, "allow");
        Assert.Contains("gh ran api repos/octo-made/token-tools/branches", await rig.Gh(["api", "repos/{owner}/{repo}/branches"]));
        Assert.StartsWith("refused:", await rig.Gh(["api", "repos/{owner}/{repo}/actions/s%65crets"]));
    }

    [Fact]
    public async Task AnEncodedPathNoRuleIsAbout_Runs_AndTheChildGetsItEncoded()
    {
        // Windows: a .cmd takes no %, so Node.js stands in for gh
        var node = OperatingSystem.IsWindows() ? NodeExe() : null;
        if (OperatingSystem.IsWindows() && node is null) Assert.Skip("Node.js is not installed here (the stand-in for gh)");
        await using var rig = await Rig.Make(node: node);
        await rig.Save(rig.Alpha, ReadOnlyLookups.TeamPattern, "allow");
        await rig.Save(rig.Alpha, "*matching-refs*", "deny");
        Assert.Contains("host github.com gh ran api repos/octo-made/widgets/contents/a%20b.txt", await rig.Gh(["api", Widgets + "/contents/a%20b.txt"]));
        Assert.Contains("gh ran api repos/Octo-Made/Widgets/contents/a%20b.txt", await rig.Gh(["api", "repos/{owner}/{repo}/contents/a%20b.txt"]));
    }

    private static string? NodeExe() => (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
        .Select(d => Path.Combine(d.Trim('"'), "node.exe")).FirstOrDefault(File.Exists);

    [Fact]
    public async Task WithNoReadableOrigin_ThePlaceholdersAsk()
    {
        await using var rig = await Rig.Make(origin: null);
        await rig.Save(null, ReadOnlyLookups.AnyPattern, "allow");
        Assert.StartsWith("asked:", await rig.Gh(Real));
        var ask = await rig.Ask();
        Assert.Null(ask["readOnlyLookup"]);
        Assert.StartsWith("The address of the team's repository could not be read", ask["alwaysReason"]!.GetValue<string>());
        Assert.Contains("gh ran", await rig.Gh(Elsewhere));
    }

    [Fact]
    public async Task AlwaysReason_IsSetForEachKind_ExactlyWhenNothingLastingIsOffered()
    {
        await using var rig = await Rig.Make();
        rig.Scalar("INSERT INTO mcp_servers (name, command, created_at, updated_at) VALUES ('made', 'node', 't', 't')");
        rig.Scalar("INSERT INTO apis (name, base_url, created_at, updated_at) VALUES ('pets', 'https://p.example', 't', 't')");
        async Task<string?> Reason(string integration, params string[] args)
        {
            var id = rig.InsertAsk(integration, args);
            var ask = await rig.Ask(id);
            var offered = ask["canAlways"]!.GetValue<bool>() || ask["readOnlyLookup"] is not null || ask["commitShape"] is not null;
            var reason = ask["alwaysReason"]?.GetValue<string>();
            Assert.Equal(offered, reason is null);
            return reason;
        }
        const string signIn = "This reveals or changes a sign-in.";
        Assert.Equal(ReadOnlyLookups.MaySend, await Reason("gh", "api", "-X", "POST", "repos/octo-made/widgets/issues"));
        Assert.Equal(ReadOnlyLookups.NotOneRepository, await Reason("gh", "api", "user"));
        Assert.Equal(ReadOnlyLookups.UnknownPart, await Reason("gh", "api", Path1, "--jq", "env"));
        Assert.Equal("This goes to a host that is neither github.com nor the host of one of the team's repositories.", await Reason("gh", "api", "--hostname", "ghe.example", "repos/o/r"));
        Assert.Equal(signIn, await Reason("gh", "auth", "token"));
        Assert.Equal("The app cannot tell exactly which command this is.", await Reason("gh", "--made-up"));
        Assert.Equal("This command line tool is no longer set up.", await Reason("made-cli", "list"));
        Assert.Null(await Reason("gh", "pr", "merge", "4"));
        Assert.Null(await Reason("gh", Elsewhere));
        Assert.Equal("This MCP server is no longer set up.", await Reason("mcp:gone", "list"));
        Assert.Equal(signIn, await Reason("mcp:made", "get_token"));
        Assert.Null(await Reason("mcp:made", "list_files"));
        Assert.Equal("This API is no longer set up.", await Reason("api:gone", "GET /a"));
        Assert.Equal("This API no longer has this action.", await Reason("api:pets", "GET /a"));
        Assert.StartsWith("Each email is approved on its own", await Reason("email:box", "send"));
    }

    // ------------------------------------------------------------------ the rig

    private sealed class Rig : IAsyncDisposable
    {
        public readonly TempDb Db = new();
        public BusEngine Engine = null!;
        public IntegrationService Integrations = null!;
        public TeamRepos Repos = null!;
        public long Alpha;
        private readonly ConcurrentDictionary<int, (object Args, TaskCompletionSource<string> Done)> _calls = new();
        private int _next;

        /// <param name="node">node.exe to run in gh's place, or null for the script.</param>
        public static async Task<Rig> Make(string? origin = Origin, string? node = null)
        {
            var r = new Rig();
            r.Repos = new TeamRepos(Path.Combine(r.Db.Dir, "app"), r.Db.ConnectionString);
            var runner = new ScriptedRunner { Default = r.Handle };
            r.Engine = new BusEngine(r.Db.OpenStore(), runner, new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(100), IdleOffer = false, Repos = r.Repos });
            r.Integrations = new IntegrationService(r.Db.ConnectionString, r.Engine);
            r.Engine.Integrations = r.Integrations;
            r.Alpha = await r.Engine.CreateTeamAsync("Alpha", ct: Ct);
            await r.Engine.AddMemberAsync("Alpha", "Ada", ct: Ct);
            await r.Repos.UseExistingRepoAsync(r.Alpha, "Alpha", r.Repository("main-repo", origin), Ct);
            await r.Repos.AddExtraAsync(r.Alpha, "Alpha", "gadgets", r.Repository("gadgets", Extra), null, writable: true, Ct);
            await r.AddFakeGh(node);
            await r.Engine.StartAsync(Ct);
            return r;
        }

        private string Repository(string name, string? origin)
        {
            var dir = Path.Combine(Db.Dir, name);
            Directory.CreateDirectory(dir);
            AgentGit.Host(dir, "init", "-q", "-b", "main");
            AgentGit.Host(dir, "-c", "user.name=p", "-c", "user.email=p@x", "commit", "-q", "--allow-empty", "-m", "first");
            if (origin is not null) AgentGit.Host(dir, "remote", "add", "origin", origin);
            return dir;
        }

        private async Task AddFakeGh(string? node)
        {
            string path;
            if (node is not null)
            {
                // "node api ..." runs api.js of the folder it starts in: the checkout
                path = node;
                foreach (var checkout in new[] { "main-repo", "gadgets" })
                    File.WriteAllText(Path.Combine(Db.Dir, checkout, "api.js"), "console.log('host', process.env.GH_HOST, 'gh ran api', process.argv.slice(2).join(' '))");
            }
            else if (OperatingSystem.IsWindows())
            {
                path = Path.Combine(Db.Dir, "gh.cmd");
                File.WriteAllText(path, "@echo off\r\necho host %GH_HOST% gh ran %*\r\n");
            }
            else
            {
                path = Path.Combine(Db.Dir, "gh");
                File.WriteAllText(path, "#!/bin/sh\necho host \"$GH_HOST\" gh ran \"$@\"\n");
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            Scalar("INSERT INTO integrations (kind, name, path, created_at, updated_at) VALUES ('cli', 'gh', $p, '2026-01-01', '2026-01-01');", ("$p", path));
            await Integrations.DispatchAsync("integrations.enable", new JsonObject { ["name"] = "gh", ["teamId"] = Alpha, ["on"] = true }, Ct);
        }

        public long Scalar(string sql, params (string Name, object? Value)[] ps)
        {
            using var c = new Microsoft.Data.Sqlite.SqliteConnection(Db.ConnectionString);
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = sql;
            foreach (var (n, v) in ps) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
            return Convert.ToInt64(cmd.ExecuteScalar() ?? 0L, System.Globalization.CultureInfo.InvariantCulture);
        }

        /// <summary>A pending ask stored as is.</summary>
        public long InsertAsk(string integration, string[] args) => Scalar(
            """
            INSERT INTO integration_asks (at, integration, team_id, member, args, reason, deliverable, causation_seq)
            VALUES ('2026-01-01', $i, $t, 'Alpha/Ada', $a, 'r', 0, 0) RETURNING id;
            """,
            ("$i", integration), ("$t", Alpha), ("$a", System.Text.Json.JsonSerializer.Serialize(args)));

        /// <summary>Declines every pending ask, so the next one stands alone.</summary>
        public void Resolve() => Scalar("UPDATE integration_asks SET state = 'declined' WHERE state = 'pending';");

        private async Task<RunResult> Handle(RunContext run, CancellationToken ct)
        {
            foreach (var (id, call) in _calls)
            {
                if (!run.Items.Any(m => m.Payload.Contains($"call#{id}#", StringComparison.Ordinal))) continue;
                _calls.TryRemove(id, out _);
                try { call.Done.TrySetResult(await CallGh(run, call.Args)); }
                catch (Exception e) { call.Done.TrySetException(e); }
            }
            return RunResult.Ok;
        }

        private static async Task<string> CallGh(RunContext run, object args)
        {
            var body = new JsonObject
            {
                ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "tools/call",
                ["params"] = new JsonObject { ["name"] = "gh", ["arguments"] = System.Text.Json.JsonSerializer.SerializeToNode(args) },
            };
            var reply = await new McpBusServer(run).HandleAsync(Encoding.UTF8.GetBytes(body.ToJsonString()), Ct);
            return JsonNode.Parse(reply.Json!)!["result"]!["content"]![0]!["text"]!.GetValue<string>();
        }

        public async Task<string> Gh(string[] args, string? repo = null)
        {
            var id = Interlocked.Increment(ref _next);
            var done = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            _calls[id] = (repo is null ? (object)new { args, reason = "see where main is" } : new { args, reason = "see where main is", repo }, done);
            await Engine.PersonTellAsync("Alpha", "Ada", $"call#{id}#", ct: Ct);
            return await done.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        }

        public IReadOnlyList<AskRow> Pending => Integrations.Asks(Alpha, pendingOnly: true);

        /// <summary>The one pending ask approved with this answer.</summary>
        public async Task<JsonObject> Approve(string remember, string? scope = null) => (await Integrations.DispatchAsync("integrations.approve",
            new JsonObject { ["id"] = Assert.Single(Pending).Id, ["remember"] = remember, ["scope"] = scope }, Ct))!.AsObject();

        public Task Save(long? team, string pattern, string decision) => Integrations.DispatchAsync("integrations.saveRule",
            new JsonObject { ["name"] = "gh", ["teamId"] = team, ["pattern"] = pattern, ["decision"] = decision }, Ct);

        public async Task<JsonObject> Ask(long? id = null)
        {
            var list = (await Integrations.DispatchAsync("integrations.asks", new JsonObject { ["teamId"] = Alpha }, Ct))!.AsArray();
            return (id is null ? list[^1] : list.First(a => a!["id"]!.GetValue<long>() == id))!.AsObject();
        }

        public async Task<IReadOnlyList<JsonObject>> Rules()
        {
            var list = (await Integrations.DispatchAsync("integrations.list", null, Ct))!["integrations"]!.AsArray();
            return list.First(i => i!["name"]!.GetValue<string>() == "gh")!["rules"]!.AsArray().Select(x => x!.AsObject()).ToList();
        }

        /// <summary>The checklist's other rules as the app gets them: a team's view, or every team's (null).</summary>
        public async Task<IReadOnlyList<JsonObject>> OtherRules(long? team) =>
            (await Integrations.DispatchAsync("integrations.checklist", new JsonObject { ["name"] = "gh", ["teamId"] = team }, Ct))!["otherRules"]!.AsArray().Select(x => x!.AsObject()).ToList();

        public async Task<IReadOnlyList<JsonObject>> Calls() =>
            (await Integrations.DispatchAsync("integrations.calls", new JsonObject { ["limit"] = 100 }, Ct))!.AsArray().Select(x => x!.AsObject()).ToList();

        public async ValueTask DisposeAsync()
        {
            await Engine.DisposeAsync();
            Db.Dispose();
        }
    }
}
