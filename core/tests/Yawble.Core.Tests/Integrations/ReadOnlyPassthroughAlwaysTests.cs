using System.Collections.Concurrent;
using System.Text;
using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Gateway;
using Yawble.Core.Integrations;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Teams;
using Xunit;

namespace Yawble.Core.Tests.Integrations;

/// <summary>
/// "Always allow this exact line" for a passthrough line that can only read the team's own repository: a GET (no method, -X GET,
/// --method GET) with no field, body, file or stdin, no graphql, on the origin's host. The ask offers it (canAlways), the approval
/// remembers the exact line, and that rule allows the identical line only: the same line with a method, a field or any other
/// word added, or its words split differently, asks again. A fake gh that prints its arguments; the team's repository is a real
/// local git repository whose origin is an address only.
/// </summary>
public class ReadOnlyPassthroughAlwaysTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Origin = "https://github.com/djlsystems/DJLWebsites.git";
    private const string RefPath = "repos/djlsystems/DJLWebsites/git/refs/heads/master";
    private const string Read = $"api {RefPath} --jq .object.sha";

    private static string[] W(string line) => line.Split(' ');

    /// <summary>Each way a read-only line stops being one, as words added to <see cref="Read"/>.</summary>
    public static TheoryData<string[]> Additions() => new(
        ["-X", "PATCH"], ["-XPATCH"], ["-X=PATCH"], ["--method", "POST"], ["--method=POST"], ["--meth", "POST"], ["-iX", "POST"],
        ["-f", "x=1"], ["-F", "x=1"], ["-fx=1"], ["--field", "x=1"], ["--field=x=1"], ["--raw-field", "x=1"], ["--FIELD", "x=1"],
        ["--input", "body.json"], ["--input=body.json"], ["--input", "-"], ["--in", "body.json"], ["-"], ["@body.json"],
        ["--hostname", "evil.example"], ["https://evil.example/" + RefPath], ["repos/someone/else/git/refs/heads/master"],
        ["-f", "query=mutation{x}"], ["graphql"], ["-F", "force=true"], ["--force"]);

    // ------------------------------------------------------------------ the words

    [Theory]
    [InlineData(Read)]
    [InlineData($"api -X GET {RefPath}")]
    [InlineData($"api -X get {RefPath}")]
    [InlineData($"api -XGET {RefPath}")]
    [InlineData($"api --method GET {RefPath}")]
    [InlineData($"api --method=GET {RefPath} --paginate")]
    [InlineData($"api --hostname github.com {RefPath}")]
    [InlineData($"api https://api.github.com/{RefPath} -H Accept:application/vnd.github+json")]
    public void ReadOnlyLine_True(string line) => Assert.True(CommitRules.ReadOnlyLine(W(line)));

    [Theory]
    [InlineData($"api -X PATCH {RefPath}")]
    [InlineData($"api --method POST {RefPath}")]
    [InlineData($"api {RefPath} -X")] // no method after -X
    [InlineData($"api {RefPath} --method")]
    [InlineData($"api {RefPath} -f sha=abc")]
    [InlineData($"api {RefPath} -F sha=abc")]
    [InlineData($"api {RefPath} --field sha=abc")]
    [InlineData($"api {RefPath} --raw-field sha=abc")]
    [InlineData($"api {RefPath} --input body.json")]
    [InlineData($"api {RefPath} --input -")]
    [InlineData($"api {RefPath} -")]
    [InlineData($"api {RefPath} @body.json")]
    [InlineData($"api {RefPath} -if")] // a bundled field flag
    [InlineData($"api {RefPath} -b x")] // az rest's body
    [InlineData($"api {RefPath} --body=x")]
    [InlineData("api graphql -f query=query{repository(owner:\"o\",name:\"r\"){id}} -f r=/repos/o/r")]
    [InlineData("api graphql -f query=mutation{x} -f r=/repos/o/r")]
    [InlineData("api user")] // names no repository
    [InlineData("api repos/o/r/x repos/p/q/x")] // two repositories
    [InlineData($"api --hostname evil.example https://github.com/{RefPath}")] // two hosts
    [InlineData($"api {RefPath} --jq .a*")]
    [InlineData($"api {RefPath} -F force=true")]
    [InlineData($"pr view 1 -R {RefPath}")] // not a passthrough
    public void ReadOnlyLine_False(string line) => Assert.False(CommitRules.ReadOnlyLine(W(line)));

    [Fact]
    public void ReadOnlyLine_False_ForAWordWithASpaceOrNothing()
    {
        Assert.False(CommitRules.ReadOnlyLine(["api", RefPath, "--jq", ".a -X PATCH"]));
        Assert.False(CommitRules.ReadOnlyLine([]));
        Assert.False(CommitRules.ReadOnlyLine(["api", RefPath, null!]));
    }

    [Fact]
    public void Decide_AReadOnlyExactLine_AllowsTheIdenticalLineOnly()
    {
        var rules = new[] { new CliRule(Read, Decisions.Allow, "team") };
        var gh = CliCatalog.Of("gh");
        Assert.Equal(Decisions.Allow, CliRules.Decide(W(Read), gh, rules, []).Decision);
        // as the global rule too
        Assert.Equal(Decisions.Allow, CliRules.Decide(W(Read), gh, [], rules).Decision);
        // another letter case, or the same text split into other arguments, is not the same line
        Assert.Equal(Decisions.Ask, CliRules.Decide(W(Read.Replace("master", "MASTER")), gh, rules, []).Decision);
        Assert.Equal(Decisions.Ask, CliRules.Decide(["api", RefPath + " --jq", ".object.sha"], gh, rules, []).Decision);
        Assert.Equal(Decisions.Ask, CliRules.Decide(["api", RefPath, "--jq .object.sha"], gh, rules, []).Decision);
        // a word fewer
        Assert.Equal(Decisions.Ask, CliRules.Decide(["api", RefPath], gh, rules, []).Decision);
    }

    [Theory]
    [MemberData(nameof(Additions))]
    public void Decide_AReadOnlyExactLine_DoesNotMatchItWithAnythingAdded(string[] added)
    {
        var rules = new[] { new CliRule(Read, Decisions.Allow, "team") };
        Assert.NotEqual(Decisions.Allow, CliRules.Decide([.. W(Read), .. added], CliCatalog.Of("gh"), rules, []).Decision);
        Assert.NotEqual(Decisions.Allow, CliRules.Decide([.. added, .. W(Read)], CliCatalog.Of("gh"), rules, []).Decision);
        Assert.NotEqual(Decisions.Allow, CliRules.Decide([W(Read)[0], .. added, .. W(Read)[1..]], CliCatalog.Of("gh"), rules, []).Decision);
    }

    // ------------------------------------------------------------------ the ask, the approval, the rule, a later call

    [Theory]
    [InlineData(Read)]
    [InlineData($"api -X GET {RefPath}")]
    [InlineData($"api --method GET {RefPath}")]
    public async Task AGetOfTheTeamsRepo_CanBeAlwaysAllowed_AndTheRuleAllowsTheIdenticalLine(string line)
    {
        await using var rig = await Rig.Make(Origin);
        Assert.StartsWith("asked:", await rig.Gh(W(line)));
        var json = await rig.AsksJson();
        Assert.True(json["canAlways"]!.GetValue<bool>());
        Assert.Null(json["commitShape"]);

        var r = await rig.Integrations.DispatchAsync("integrations.approve", new JsonObject { ["id"] = json["id"]!.GetValue<long>(), ["remember"] = "always" }, Ct);
        Assert.Null(r!["remembered"]); // the exact line, not a row
        var rule = Assert.Single(await rig.Rules(), x => x["pattern"]!.GetValue<string>() == line);
        Assert.Equal(rig.Alpha, rule["teamId"]!.GetValue<long>());
        Assert.Equal("allow", rule["decision"]!.GetValue<string>());

        Assert.Contains("gh ran api", await rig.Gh(W(line)));
        Assert.Empty(rig.Pending);
    }

    [Fact]
    public async Task AlwaysForEveryTeam_SavesTheExactLineForEveryTeam()
    {
        await using var rig = await Rig.Make(Origin);
        await rig.Gh(W(Read));
        await rig.Integrations.DispatchAsync("integrations.approve", new JsonObject { ["id"] = Assert.Single(rig.Pending).Id, ["remember"] = "always", ["scope"] = "all" }, Ct);
        var rule = Assert.Single(await rig.Rules(), x => x["pattern"]!.GetValue<string>() == Read);
        Assert.Null(rule["teamId"]);
        Assert.Contains("gh ran api", await rig.Gh(W(Read)));
        Assert.Empty(rig.Pending);
    }

    [Fact]
    public async Task AfterAlways_TheLineWithAnythingAdded_AsksAgain()
    {
        await using var rig = await Rig.Make(Origin);
        await rig.Gh(W(Read));
        await rig.Integrations.DispatchAsync("integrations.approve", new JsonObject { ["id"] = Assert.Single(rig.Pending).Id, ["remember"] = "always" }, Ct);
        foreach (var added in Additions().Select(d => d.Data))
        {
            var reply = await rig.Gh([.. W(Read), .. added]);
            Assert.False(reply.Contains("gh ran", StringComparison.Ordinal), $"{string.Join(' ', added)}: {reply}");
            rig.Resolve();
        }
        Assert.DoesNotContain(await rig.Calls(), c => c["decision"]!.GetValue<string>() == "allow");
    }

    [Theory]
    [MemberData(nameof(Additions))]
    public async Task AWriteAFileOrStdinAnotherHostOrRepo_IsNotAlwaysAllowable(string[] added)
    {
        await using var rig = await Rig.Make(Origin);
        var reply = await rig.Gh([.. W(Read), .. added]);
        if (reply.StartsWith("refused:", StringComparison.Ordinal)) return; // a floor refused it at once: nothing to remember
        Assert.StartsWith("asked:", reply);
        Assert.False((await rig.AsksJson())["canAlways"]!.GetValue<bool>());
    }

    [Fact]
    public async Task ALineReadingAnotherHostsCopy_OrNoTeamRepo_IsNotAlwaysAllowable()
    {
        await using var rig = await Rig.Make("https://ghe.example/djlsystems/DJLWebsites.git");
        Assert.StartsWith("asked:", await rig.Gh(W(Read))); // github.com: not the origin's host
        Assert.False((await rig.AsksJson())["canAlways"]!.GetValue<bool>());
        rig.Resolve();
        Assert.StartsWith("asked:", await rig.Gh(["api", "--hostname", "ghe.example", RefPath]));
        Assert.True((await rig.AsksJson())["canAlways"]!.GetValue<bool>());
        rig.Resolve();
        // an ask stored for an MCP server with the same words: not a CLI line
        var mcp = rig.InsertAsk("mcp:server", W(Read));
        Assert.False((await rig.AsksJson(mcp))["canAlways"]!.GetValue<bool>());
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
            AgentGit.Host(r.MainDir, "-c", "user.name=p", "-c", "user.email=p@x", "commit", "-q", "--allow-empty", "-m", "first");
            AgentGit.Host(r.MainDir, "remote", "add", "origin", origin);
            await r.Repos.UseExistingRepoAsync(r.Alpha, "Alpha", r.MainDir, Ct);
            await r.AddFakeGh();
            await r.Engine.StartAsync(Ct);
            return r;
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

        /// <summary>A pending ask stored as is (as another kind of integration left it).</summary>
        public long InsertAsk(string integration, string[] args) => Exec(
            """
            INSERT INTO integration_asks (at, integration, team_id, member, args, reason, deliverable, causation_seq)
            VALUES ('2026-01-01', $i, $t, 'Alpha/Ada', $a, 'r', 0, 0) RETURNING id;
            """,
            ("$i", integration), ("$t", Alpha), ("$a", System.Text.Json.JsonSerializer.Serialize(args)));

        /// <summary>Declines every pending ask, so the next one stands alone.</summary>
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

        public Task<string> Gh(string[] args) => Call("gh", new { args, reason = "read where master is" });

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
