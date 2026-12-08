using System.Collections.Concurrent;
using System.Text;
using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Gateway;
using Yawble.Core.Integrations;
using Yawble.Core.Ipc;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Teams;
using Xunit;

namespace Yawble.Core.Tests.Integrations;

/// <summary>
/// integrations.approve refuses "always" (remember "always" at either scope, or an old shell's always: true) for an ask whose card does
/// not offer it (canAlways false), whoever calls it: the request stays waiting, no rule is saved, nothing runs and nobody is told, and
/// approving it once afterwards still works. A line that offers it is still saved. A fake gh that prints its arguments; the team's
/// repository is a real local git repository whose origin is an address only.
/// </summary>
public class ApproveAlwaysRefusedTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Origin = "https://github.com/djlsystems/DJLWebsites.git";
    private const string Patch = "api -X PATCH repos/djlsystems/DJLWebsites -f description=x";
    private const string Read = "api repos/djlsystems/DJLWebsites/git/refs/heads/master --jq .object.sha";

    private static string[] W(string line) => line.Split(' ');

    public static TheoryData<string> Approvals() => new(
        """{"remember":"always"}""", """{"remember":"always","scope":"team"}""", """{"remember":"always","scope":"all"}""", """{"always":true}""");

    [Theory]
    [MemberData(nameof(Approvals))]
    public async Task AlwaysOnALineThatDoesNotOfferIt_IsRefused_AndChangesNothing(string approval)
    {
        await using var rig = await Rig.Make(Origin);
        Assert.StartsWith("asked:", await rig.Gh(W(Patch)));
        var ask = await rig.AsksJson();
        Assert.False(ask["canAlways"]!.GetValue<bool>());
        var id = ask["id"]!.GetValue<long>();
        var rulesBefore = rig.Scalar("SELECT count(*) FROM integration_rules");
        var told = rig.Scalar("SELECT count(*) FROM messages WHERE payload LIKE '%approved your call%'");

        var p = JsonNode.Parse(approval)!.AsObject();
        p["id"] = id;
        var e = await Assert.ThrowsAsync<RpcException>(() => rig.Integrations.DispatchAsync("integrations.approve", p, Ct));
        Assert.Equal("bad_params", e.Code);
        Assert.Equal($"request {id} cannot be always allowed: only a remembered action, or a passthrough line that can only read " +
                     "one of the team's repositories, can; approve it once instead", e.Message);

        // still waiting, no rule, nothing ran, nobody told
        Assert.Equal(id, Assert.Single(rig.Pending).Id);
        Assert.Equal(rulesBefore, rig.Scalar("SELECT count(*) FROM integration_rules"));
        Assert.DoesNotContain(await rig.Rules(), r => r["pattern"]!.GetValue<string>() == Patch);
        Assert.Equal(0, rig.Scalar("SELECT count(*) FROM integration_calls WHERE decision = 'approved'"));
        await Task.Delay(300, Ct);
        Assert.Equal(told, rig.Scalar("SELECT count(*) FROM messages WHERE payload LIKE '%approved your call%'"));

        // approving it once afterwards still runs it, remembering nothing
        var r = await rig.Integrations.DispatchAsync("integrations.approve", new JsonObject { ["id"] = id, ["remember"] = "once" }, Ct);
        Assert.Null(r!["remembered"]);
        await Wait.UntilAsync(() => rig.Scalar("SELECT count(*) FROM integration_calls WHERE decision = 'approved'") == 1
                                    && rig.Scalar("SELECT count(*) FROM messages WHERE payload LIKE '%approved your call%'") > told, "the approved call ran and was told");
        Assert.Empty(rig.Pending);
        Assert.Equal(rulesBefore, rig.Scalar("SELECT count(*) FROM integration_rules"));
        Assert.StartsWith("asked:", await rig.Gh(W(Patch))); // not remembered: it asks again
    }

    [Fact]
    public async Task KeepAsking_IsStillOpenToALineThatDoesNotOfferAlways()
    {
        await using var rig = await Rig.Make(Origin);
        Assert.StartsWith("asked:", await rig.Gh(W(Patch)));
        var id = Assert.Single(rig.Pending).Id;
        await rig.Integrations.DispatchAsync("integrations.approve", new JsonObject { ["id"] = id, ["remember"] = "ask" }, Ct);
        await Wait.UntilAsync(() => rig.Scalar("SELECT count(*) FROM integration_calls WHERE decision = 'approved'") == 1, "the approved call ran");
        Assert.DoesNotContain(await rig.Rules(), r => r["pattern"]!.GetValue<string>() == Patch && r["decision"]!.GetValue<string>() == "allow");
        Assert.StartsWith("asked:", await rig.Gh(W(Patch)));
    }

    [Fact]
    public async Task AlwaysOnAReadOfTheTeamsRepo_IsStillSaved()
    {
        await using var rig = await Rig.Make(Origin);
        Assert.StartsWith("asked:", await rig.Gh(W(Read)));
        var ask = await rig.AsksJson();
        Assert.True(ask["canAlways"]!.GetValue<bool>());
        await rig.Integrations.DispatchAsync("integrations.approve", new JsonObject { ["id"] = ask["id"]!.GetValue<long>(), ["remember"] = "always" }, Ct);
        var rule = Assert.Single(await rig.Rules(), x => x["pattern"]!.GetValue<string>() == Read);
        Assert.Equal("allow", rule["decision"]!.GetValue<string>());
        Assert.Equal(rig.Alpha, rule["teamId"]!.GetValue<long>());
        Assert.Contains("gh ran api", await rig.Gh(W(Read)));
        Assert.Empty(rig.Pending);
    }

    // ------------------------------------------------------------------ the rig

    private sealed class Rig : IAsyncDisposable
    {
        public readonly TempDb Db = new();
        public BusEngine Engine = null!;
        public IntegrationService Integrations = null!;
        public TeamRepos Repos = null!;
        public long Alpha;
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
            var main = Path.Combine(r.Db.Dir, "main-repo");
            Directory.CreateDirectory(main);
            AgentGit.Host(main, "init", "-q", "-b", "main");
            AgentGit.Host(main, "-c", "user.name=p", "-c", "user.email=p@x", "commit", "-q", "--allow-empty", "-m", "first");
            AgentGit.Host(main, "remote", "add", "origin", origin);
            await r.Repos.UseExistingRepoAsync(r.Alpha, "Alpha", main, Ct);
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

        public Task<string> Gh(string[] args) => Call("gh", new { args, reason = "change the description" });

        public IReadOnlyList<AskRow> Pending => Integrations.Asks(Alpha, pendingOnly: true);

        public async Task<JsonObject> AsksJson()
        {
            var list = (await Integrations.DispatchAsync("integrations.asks", new JsonObject { ["teamId"] = Alpha }, Ct))!.AsArray();
            return list[^1]!.AsObject();
        }

        public async Task<IReadOnlyList<JsonObject>> Rules()
        {
            var list = (await Integrations.DispatchAsync("integrations.list", null, Ct))!["integrations"]!.AsArray();
            return list.First(i => i!["name"]!.GetValue<string>() == "gh")!["rules"]!.AsArray().Select(x => x!.AsObject()).ToList();
        }

        public async ValueTask DisposeAsync()
        {
            await Engine.DisposeAsync();
            Db.Dispose();
        }
    }
}
