using System.Text;
using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Gateway;
using Yawble.Core.Integrations;
using Yawble.Core.Launch;
using Yawble.Core.Policy;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Gateway;
using Yawble.Core.Tests.Policy;
using Xunit;

namespace Yawble.Core.Tests.Launch;

/// <summary>
/// A run whose programs are refused a website over and over: the launcher on the real per-run gateway, MCP bus server
/// and network asks, with a scripted sandbox and a clock the test moves (no real waiting).
/// </summary>
public sealed class RefusedHostRunTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Rig : IAsyncDisposable
    {
        public required GatewayFixture Gateway { get; init; }
        public required LaunchKit Launch { get; init; }
        public required SteppedTimeProvider Clock { get; init; }
        public required NetworkAskService Asks { get; init; }
        public required StoreNetworkPolicy Policy { get; init; }

        public static async Task<Rig> StartAsync()
        {
            var f = await GatewayFixture.StartAsync();
            var clock = new SteppedTimeProvider();
            var launch = await LaunchKit.StartAsync(idleSec: 1800, wallSec: 86400, db: f.Db, gateways: new GatewayRunFactory(f.Host), timeProvider: clock);
            var layout = PolicyFixtures.Layout(TargetOs.Windows, AgentCli.Claude);
            var policy = new StoreNetworkPolicy(new PolicyStore(f.Db.ConnectionString), (_, _) => Task.FromResult(layout), _ => Task.FromResult<RunLayout?>(layout));
            var asks = new NetworkAskService(f.Db.ConnectionString, policy, (_, _, _, _, _) => Task.CompletedTask, f.Clock);
            f.Host.Refusals = asks;
            return new Rig { Gateway = f, Launch = launch, Clock = clock, Asks = asks, Policy = policy };
        }

        /// <summary>Runs <paramref name="script"/> as dev1's CLI and returns how the run ended.</summary>
        public async Task<(string Type, string? Reason)> RunAsync(Func<Cli, FakeProcess, Task> script)
        {
            Exception? failed = null;
            Launch.Backend.Script = async (req, p) =>
            {
                // A finished run may wake others: only dev1's first run is scripted.
                if (!LaunchKit.IsFor(req.ToJsonString(), "dev1")) { p.Exit(0); return; }
                try
                {
                    var cli = new Cli(req);
                    await cli.BusAsync("tools/list");
                    await script(cli, p);
                }
                catch (Exception e)
                {
                    failed = e;
                    p.Exit(99);
                }
            };
            await Launch.Bus.PersonTellAsync("alpha", "dev1", "build the site", ct: Ct);
            // Longer than the usual wait: a script makes a couple of hundred requests through the gateway, one by one.
            await Wait.UntilAsync(() => Launch.Messages().Any(m => m.Source == "alpha/dev1" && m.Type is MessageTypes.Completed or MessageTypes.Failed),
                "dev1's run to end", TimeSpan.FromMinutes(3));
            var outcome = Launch.Outcome("dev1");
            Assert.True(failed is null, failed?.ToString());
            return (outcome.Type, Payload.Field(outcome, "reason"));
        }

        public async ValueTask DisposeAsync()
        {
            await Launch.DisposeAsync();
            await Gateway.DisposeAsync();
        }
    }

    /// <summary>The sandbox's side: programs that go through the run's proxy, and the agent's MCP client.</summary>
    private sealed class Cli(JsonObject request)
    {
        private readonly Uri _proxy = new(request["runtimeConfig"]!["networkProxy"]!.GetValue<string>());

        public async Task RefusedAsync(string host)
        {
            await using var s = await ProxyClient.ConnectAsync(_proxy.Port);
            await s.WriteAsync(Encoding.ASCII.GetBytes($"CONNECT {host}:443 HTTP/1.1\r\nHost: {host}:443\r\n" + ProxyClient.ProxyAuthorizationLine(_proxy) + "\r\n"), Ct);
            using var reader = new StreamReader(s);
            Assert.StartsWith("HTTP/1.1 403", await reader.ReadLineAsync(Ct));
        }

        public async Task<string> BusAsync(string method, JsonObject? p = null)
        {
            using var http = ProxyClient.ForUrl(_proxy);
            var body = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = method };
            if (p is not null) body["params"] = p;
            using var msg = new HttpRequestMessage(HttpMethod.Post, "http://bus.yawble.internal/mcp")
            {
                Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
            };
            msg.Headers.Authorization = new("Bearer", LaunchKit.Env(request)["YAWBLE_RUN_TOKEN"]);
            using var resp = await http.SendAsync(msg, Ct);
            Assert.Equal(200, (int)resp.StatusCode);
            return await resp.Content.ReadAsStringAsync(Ct);
        }
    }

    private const string Pending =
        "It is not allowed for this agent. The person is asked to allow it (Needs you); an allow counts only from your next run. " +
        "Stop the command that keeps asking for it and go on without the site, or say what you need it for with request_host and hand back blocked on it.";

    /// <summary>A tool call's text, as the agent reads it.</summary>
    private static async Task<string> ToolAsync(Cli cli, string tool, JsonObject arguments)
    {
        var reply = await cli.BusAsync("tools/call", new JsonObject { ["name"] = tool, ["arguments"] = arguments });
        return JsonNode.Parse(reply)!["result"]!["content"]![0]!["text"]!.GetValue<string>();
    }

    private static Task<string> ProgressAsync(Cli cli) => ToolAsync(cli, "progress", new JsonObject { ["status"] = "building" });

    private static async Task RefusedAsync(Cli cli, string host, int times)
    {
        for (var i = 0; i < times; i++) await cli.RefusedAsync(host);
    }

    /// <summary>Moves to the idle end; <paramref name="stillRefused"/> are refused once more 5 minutes before it.</summary>
    private static async Task IdleEndAsync(Rig rig, Cli cli, FakeProcess p, params string[] stillRefused)
    {
        rig.Clock.Advance(TimeSpan.FromSeconds(1500));
        foreach (var host in stillRefused) await cli.RefusedAsync(host);
        rig.Clock.Advance(TimeSpan.FromSeconds(300));
        await Wait.UntilAsync(() => p.TryWait() is not null, "the idle end");
    }

    [Fact]
    public async Task ManyRefusalsWhileOtherWorkGoesOn_EndNothingEarly_AndEachHostIsToldOnce()
    {
        await using var rig = await Rig.StartAsync();
        var answers = new List<string>();
        string[] together = [];

        var (type, reason) = await rig.RunAsync(async (cli, p) =>
        {
            for (var round = 0; round < 12; round++) // an hour, twice the idle limit
            {
                await RefusedAsync(cli, "api.iconify.design", 5);
                rig.Clock.Advance(TimeSpan.FromSeconds(300));
                answers.Add(await ProgressAsync(cli));
                Assert.Null(p.TryWait());
            }
            await RefusedAsync(cli, "fonts.example.com", 10);
            together = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => ProgressAsync(cli)));
            p.Exit(0);
        });

        Assert.Equal("completed", type.Split('.')[^1]);
        Assert.Null(reason);
        Assert.StartsWith("ok: ", answers[0]); // 5 refusals: nothing to tell yet
        Assert.StartsWith($"[refused website] api.iconify.design: refused 10 times in this run. {Pending}\n\nok: ", answers[1]);
        Assert.All(answers.Skip(2), a => Assert.StartsWith("ok: ", a));
        var told = Assert.Single(together, a => a.Contains("[refused website]"));
        Assert.StartsWith($"[refused website] fonts.example.com: refused 10 times in this run. {Pending}\n\nok: ", told);
        Assert.Equal(60, Assert.Single(rig.Asks.Asks(), a => a.Host == "api.iconify.design").Count);
    }

    [Fact]
    public async Task TwoRefusedHosts_AreToldInOneNotice_AndNamedMostRefusedFirst()
    {
        await using var rig = await Rig.StartAsync();
        string notice = "", after = "";

        var (_, reason) = await rig.RunAsync(async (cli, p) =>
        {
            await RefusedAsync(cli, "b.example.com", 11);
            await RefusedAsync(cli, "a.example.com", 14);
            await RefusedAsync(cli, "rare.example.com", 9);
            // A call refused for its arguments carries the notice too: it is not lost there.
            notice = await ToolAsync(cli, "blocked", new JsonObject { ["reason"] = "no", ["requests"] = "host:1" });
            after = await ProgressAsync(cli);
            await IdleEndAsync(rig, cli, p, "a.example.com", "b.example.com");
        });

        Assert.StartsWith($"[refused website] a.example.com: refused 14 times in this run. {Pending}\nb.example.com: refused 11 times in this run. {Pending}\n\nrequests is a list", notice);
        Assert.StartsWith("ok: ", after);
        Assert.Equal("idle: no progress for 1800 s; last seen: a team tool call at 2026-01-01 00:00 UTC; possible cause: a.example.com (refused 15 times) and b.example.com (refused 12 times) are not allowed for this agent", reason);
    }

    [Fact]
    public async Task AHostAllowedWhileTheRunGoes_IsToldOnceMore_AndTheEndReasonStaysTrue()
    {
        await using var rig = await Rig.StartAsync();
        string first = "", allowed = "", then = "";

        var (_, reason) = await rig.RunAsync(async (cli, p) =>
        {
            await RefusedAsync(cli, "api.iconify.design", 12);
            first = await ProgressAsync(cli);
            var ask = Assert.Single(rig.Asks.Asks());
            await rig.Asks.AnswerAsync(ask.Id, NetworkAskChoices.Agent, null, Ct);
            await cli.RefusedAsync("api.iconify.design"); // this run's list is the one it started with
            allowed = await ProgressAsync(cli);
            then = await ProgressAsync(cli);
            await IdleEndAsync(rig, cli, p, "api.iconify.design");
        });

        Assert.StartsWith($"[refused website] api.iconify.design: refused 12 times in this run. {Pending}\n\nok: ", first);
        Assert.StartsWith("[refused website] api.iconify.design: refused 13 times in this run. It is allowed now, but only from your next run: it stays refused in this one. " +
                          "Stop the command that keeps asking for it and hand back blocked on api.iconify.design, so the work is retried in a new run.\n\nok: ", allowed);
        Assert.StartsWith("ok: ", then);
        Assert.Equal("idle: no progress for 1800 s; last seen: a team tool call at 2026-01-01 00:00 UTC; possible cause: api.iconify.design was not allowed for this run and was refused 14 times", reason);
    }

    [Fact]
    public async Task AnIdleEndWithNoHostRefusedOften_KeepsItsWords()
    {
        await using var rig = await Rig.StartAsync();
        var answer = "";

        var (_, reason) = await rig.RunAsync(async (cli, p) =>
        {
            await RefusedAsync(cli, "api.iconify.design", 9);
            answer = await ProgressAsync(cli);
            await IdleEndAsync(rig, cli, p);
        });

        Assert.StartsWith("ok: ", answer);
        Assert.Equal("idle: no progress for 1800 s; last seen: a team tool call at 2026-01-01 00:00 UTC", reason);
    }

    [Fact]
    public async Task ManyRefusalsThatStoppedBeforeTheLastFiveMinutes_KeepTheIdleWords()
    {
        await using var rig = await Rig.StartAsync();

        var (_, reason) = await rig.RunAsync(async (cli, p) =>
        {
            rig.Clock.Advance(TimeSpan.FromSeconds(1230));
            await RefusedAsync(cli, "api.iconify.design", 169);
            Assert.Null(p.TryWait());
            rig.Clock.Advance(TimeSpan.FromSeconds(570));
            await Wait.UntilAsync(() => p.TryWait() is not null, "the idle end");
        });

        Assert.Equal("idle: no progress for 1800 s; last seen: a team tool call at 2026-01-01 00:00 UTC", reason);
    }

    [Fact]
    public async Task ABuildThatRetriesARefusedHostUntilTheIdleEnd_NamesItAsThePossibleCause()
    {
        await using var rig = await Rig.StartAsync();

        var (type, reason) = await rig.RunAsync(async (cli, p) =>
        {
            for (var i = 0; i < 169; i++)
            {
                await cli.RefusedAsync("api.iconify.design");
                rig.Clock.Advance(TimeSpan.FromSeconds(10));
            }
            Assert.Null(p.TryWait()); // 1690 s without a bus call: still inside the limit
            rig.Clock.Advance(TimeSpan.FromSeconds(110));
            await Wait.UntilAsync(() => p.TryWait() is not null, "the idle end");
        });

        Assert.Equal("failed", type.Split('.')[^1]);
        Assert.Equal("idle: no progress for 1800 s; last seen: a team tool call at 2026-01-01 00:00 UTC; possible cause: api.iconify.design is not allowed for this agent and was refused 169 times", reason);
        var ask = Assert.Single(rig.Asks.Asks());
        Assert.Equal(("alpha/dev1", "api.iconify.design", 169), (ask.Member, ask.Host, ask.Count));
    }
}
