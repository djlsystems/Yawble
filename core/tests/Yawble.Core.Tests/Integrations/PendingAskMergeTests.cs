using System.Collections.Concurrent;
using System.Text;
using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Gateway;
using Yawble.Core.Integrations;
using Yawble.Core.Tests.Bus;
using Xunit;

namespace Yawble.Core.Tests.Integrations;

/// <summary>
/// End to end through the app's MCP server and a fake program: a call identical to one of its team's asks still waiting (same
/// integration, same args exactly, same action) joins that ask instead of raising a second one. The ask says how many calls it stands
/// for (askedCount, askedBy), and one answer settles them all: approved, the program runs once and every member that asked is woken
/// with what it returned; declined, nothing runs and every member is told. Other args, another team or an ask already answered are
/// never joined.
/// </summary>
public class PendingAskMergeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly string[] Hello = ["communication", "sms", "send", "--sender", "+15550009876", "--recipient", "+15550001234", "--message", "hello"];
    private static readonly string[] Bye = ["communication", "sms", "send", "--sender", "+15550009876", "--recipient", "+15550001234", "--message", "bye"];

    private sealed class Rig : IAsyncDisposable
    {
        public readonly TempDb Db = new();
        public BusEngine Engine = null!;
        public IntegrationService Integrations = null!;
        public long Alpha, Beta;
        private readonly ConcurrentDictionary<int, (string Tool, object Args, TaskCompletionSource<string> Done)> _calls = new();
        private int _next;

        public static async Task<Rig> Make()
        {
            var r = new Rig();
            var runner = new ScriptedRunner { Default = r.Handle };
            r.Engine = new BusEngine(r.Db.OpenStore(), runner, new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(100), IdleOffer = false });
            r.Integrations = new IntegrationService(r.Db.ConnectionString, r.Engine);
            r.Engine.Integrations = r.Integrations;
            r.Alpha = await r.Engine.CreateTeamAsync("Alpha", ct: Ct);
            await r.Engine.AddMemberAsync("Alpha", "Ada", ct: Ct);
            await r.Engine.AddMemberAsync("Alpha", "Bob", ct: Ct);
            r.Beta = await r.Engine.CreateTeamAsync("Beta", ct: Ct);
            await r.Engine.AddMemberAsync("Beta", "Cy", ct: Ct);
            await r.Engine.StartAsync(Ct);
            await r.AddFakeCli("az");
            return r;
        }

        private async Task AddFakeCli(string name)
        {
            string path;
            if (OperatingSystem.IsWindows())
            {
                path = Path.Combine(Db.Dir, name + ".cmd");
                File.WriteAllText(path, "@echo off\r\necho ran %*\r\n");
            }
            else
            {
                path = Path.Combine(Db.Dir, name);
                File.WriteAllText(path, "#!/bin/sh\necho ran \"$@\"\n");
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            using (var c = new Microsoft.Data.Sqlite.SqliteConnection(Db.ConnectionString))
            {
                c.Open();
                using var cmd = c.CreateCommand();
                cmd.CommandText = "INSERT INTO integrations (kind, name, path, created_at, updated_at) VALUES ('cli', $n, $p, '2026-01-01', '2026-01-01');";
                cmd.Parameters.AddWithValue("$n", name);
                cmd.Parameters.AddWithValue("$p", path);
                cmd.ExecuteNonQuery();
            }
            await Rpc("integrations.enable", new JsonObject { ["name"] = name, ["teamId"] = Alpha, ["on"] = true });
            await Rpc("integrations.enable", new JsonObject { ["name"] = name, ["teamId"] = Beta, ["on"] = true });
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

        /// <summary>The member's run calls the az tool with <paramref name="args"/>; returns what the tool answered.</summary>
        public async Task<string> Call(string team, string member, string[] args)
        {
            var id = Interlocked.Increment(ref _next);
            var done = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            _calls[id] = ("az", new { args, reason = "needed" }, done);
            await Engine.PersonTellAsync(team, member, $"call#{id}#", ct: Ct);
            return await done.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        }

        public async Task<JsonNode?> Rpc(string method, JsonObject p) => await Integrations.DispatchAsync(method, p, Ct);

        public async Task<List<JsonObject>> Asks(long? teamId = null) =>
            ((JsonArray)(await Rpc("integrations.asks", teamId is null ? [] : new JsonObject { ["teamId"] = teamId }))!).Select(a => (JsonObject)a!).ToList();

        public long Scalar(string sql)
        {
            using var c = new Microsoft.Data.Sqlite.SqliteConnection(Db.ConnectionString);
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = sql;
            return Convert.ToInt64(cmd.ExecuteScalar());
        }

        /// <summary>How many tells the member got whose text has <paramref name="text"/>.</summary>
        public long Told(string member, string text) =>
            Scalar($"SELECT count(*) FROM messages WHERE type = 'agent.instruction.{member}' AND payload LIKE '%{text}%'");

        public async ValueTask DisposeAsync()
        {
            await Wait.UntilAsync(() => Engine.IsQuiescentAsync(Ct), "the runs ended");
            await Integrations.DisposeAsync();
            await Engine.DisposeAsync();
            Db.Dispose();
        }
    }

    [Fact]
    public async Task TwoIdenticalAsks_AreOneAskAskedTwice_AndOneApprovalRunsItOnceAndWakesBothMembers()
    {
        await using var r = await Rig.Make();
        var first = await r.Call("Alpha", "Ada", Hello);
        Assert.StartsWith("asked:", first);
        Assert.DoesNotContain("the same request", first);
        var second = await r.Call("Alpha", "Bob", Hello);
        Assert.StartsWith("asked:", second);
        Assert.Contains("the same request another run already made", second);

        var ask = Assert.Single(await r.Asks(r.Alpha));
        var id = ask["id"]!.GetValue<long>();
        Assert.Contains($"(request {id})", second); // the joining call names the ask it joined
        Assert.Equal(2, ask["askedCount"]!.GetValue<int>());
        Assert.Equal(["Alpha/Ada", "Alpha/Bob"], ask["askedBy"]!.AsArray().Select(m => m!.GetValue<string>()));
        Assert.Equal(1, r.Integrations.PendingCount());
        Assert.Equal(2, r.Scalar("SELECT count(*) FROM integration_calls WHERE integration = 'az' AND decision = 'asked'")); // both calls are on the record

        await r.Rpc("integrations.approve", new JsonObject { ["id"] = id, ["remember"] = "once" });
        await Wait.UntilAsync(() => r.Told("Alpha/Ada", "approved your call") == 1 && r.Told("Alpha/Bob", "approved your call") == 1, "both members were woken");
        Assert.Equal(0, r.Integrations.PendingCount());
        Assert.Equal(1, r.Scalar("SELECT count(*) FROM integration_calls WHERE integration = 'az' AND decision = 'approved'")); // the program ran once
        Assert.Equal(1, r.Told("Alpha/Bob", "ran communication sms send")); // the joiner got what it returned
        Assert.Empty(await r.Asks(r.Alpha));
    }

    [Fact]
    public async Task OneDecline_RefusesEveryCallThatJoined_AndNothingRuns()
    {
        await using var r = await Rig.Make();
        Assert.StartsWith("asked:", await r.Call("Alpha", "Ada", Hello));
        Assert.StartsWith("asked:", await r.Call("Alpha", "Bob", Hello));
        var ask = Assert.Single(await r.Asks(r.Alpha));
        Assert.Equal(2, ask["askedCount"]!.GetValue<int>());

        await r.Rpc("integrations.decline", new JsonObject { ["id"] = ask["id"]!.GetValue<long>(), ["note"] = "not now" });
        await Wait.UntilAsync(() => r.Told("Alpha/Ada", "declined your call") == 1 && r.Told("Alpha/Bob", "declined your call") == 1, "both members were told");
        Assert.Equal(1, r.Told("Alpha/Bob", "not now"));
        Assert.Equal(0, r.Integrations.PendingCount());
        Assert.Equal(0, r.Scalar("SELECT count(*) FROM integration_calls WHERE integration = 'az' AND decision = 'approved'"));
    }

    [Fact]
    public async Task DifferentArgs_AreTwoAsks()
    {
        await using var r = await Rig.Make();
        Assert.StartsWith("asked:", await r.Call("Alpha", "Ada", Hello));
        var other = await r.Call("Alpha", "Bob", Bye);
        Assert.DoesNotContain("the same request", other);
        var asks = await r.Asks(r.Alpha);
        Assert.Equal(2, asks.Count);
        Assert.All(asks, a => Assert.Equal(1, a["askedCount"]!.GetValue<int>()));
        Assert.Equal(2, r.Integrations.PendingCount());
    }

    [Fact]
    public async Task AnotherTeamsIdenticalLine_IsNeverJoined()
    {
        await using var r = await Rig.Make();
        Assert.StartsWith("asked:", await r.Call("Alpha", "Ada", Hello));
        var cy = await r.Call("Beta", "Cy", Hello);
        Assert.StartsWith("asked:", cy);
        Assert.DoesNotContain("the same request", cy);
        Assert.Equal(1, Assert.Single(await r.Asks(r.Alpha))["askedCount"]!.GetValue<int>());
        Assert.Equal(1, Assert.Single(await r.Asks(r.Beta))["askedCount"]!.GetValue<int>());

        // answering one team's ask leaves the other's waiting, and wakes only its own member
        await r.Rpc("integrations.decline", new JsonObject { ["id"] = (await r.Asks(r.Alpha))[0]["id"]!.GetValue<long>() });
        await Wait.UntilAsync(() => r.Told("Alpha/Ada", "declined your call") == 1, "Ada was told");
        Assert.Equal(0, r.Told("Beta/Cy", "declined your call"));
        Assert.Single(await r.Asks(r.Beta));
    }

    [Fact]
    public async Task AnAskAlreadyAnswered_IsNotJoined_TheSameLineAsksAnew()
    {
        await using var r = await Rig.Make();
        Assert.StartsWith("asked:", await r.Call("Alpha", "Ada", Hello));
        var answered = Assert.Single(await r.Asks(r.Alpha))["id"]!.GetValue<long>();
        await r.Rpc("integrations.decline", new JsonObject { ["id"] = answered });

        var again = await r.Call("Alpha", "Bob", Hello);
        Assert.StartsWith("asked:", again);
        Assert.DoesNotContain("the same request", again);
        var ask = Assert.Single(await r.Asks(r.Alpha));
        Assert.NotEqual(answered, ask["id"]!.GetValue<long>());
        Assert.Equal(1, ask["askedCount"]!.GetValue<int>());
        Assert.Equal(["Alpha/Bob"], ask["askedBy"]!.AsArray().Select(m => m!.GetValue<string>()));
        Assert.Equal(0, r.Scalar($"SELECT count(*) FROM integration_ask_joins WHERE ask_id = {answered}"));
    }

    [Fact]
    public async Task AnIntegrationRemovedWhileAJoinedAskWaits_CancelsEveryCall_AndLeavesNoJoins()
    {
        await using var r = await Rig.Make();
        Assert.StartsWith("asked:", await r.Call("Alpha", "Ada", Hello));
        Assert.StartsWith("asked:", await r.Call("Alpha", "Bob", Hello));
        await r.Rpc("integrations.remove", new JsonObject { ["name"] = "az" });
        Assert.Equal(0, r.Integrations.PendingCount());
        Assert.Equal(0, r.Scalar("SELECT count(*) FROM integration_ask_joins"));
        Assert.Equal(2, r.Scalar("SELECT count(*) FROM integration_calls WHERE integration = 'az' AND decision = 'cancelled'"));
    }
}
