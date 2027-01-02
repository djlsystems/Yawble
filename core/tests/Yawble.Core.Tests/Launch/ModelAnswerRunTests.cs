using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Yawble.Core.Bus;
using Yawble.Core.Credentials;
using Yawble.Core.Gateway;
using Yawble.Core.Launch;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Gateway;
using Xunit;

namespace Yawble.Core.Tests.Launch;

/// <summary>
/// The idle limit and the model: only a complete answer restarts it. The launcher on the real per-run gateway with a
/// scripted sandbox, a scripted model API and a clock the test moves (no real waiting). Every run starts 00:00 UTC.
/// </summary>
public sealed class ModelAnswerRunTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Start = "the run's start at 2026-01-01 00:00 UTC";
    private const string AnswerAt10 = "an answer from the model at 2026-01-01 00:10 UTC";

    private static readonly string Answer = Sse(
        """{"type":"message_start","message":{"role":"assistant","content":[]}}""",
        """{"type":"content_block_start","index":0,"content_block":{"type":"tool_use","name":"Bash","input":{}}}""",
        """{"type":"message_delta","delta":{"stop_reason":"tool_use"}}""",
        """{"type":"message_stop"}""");

    private static string Sse(params string[] data) => string.Concat(data.Select(d => $"data: {d}\n\n"));

    private static Func<HttpContext, Task> Reply(string body, int status = 200, bool gzip = false) => async http =>
    {
        http.Response.StatusCode = status;
        http.Response.ContentType = "text/event-stream";
        var bytes = Encoding.UTF8.GetBytes(body);
        if (gzip)
        {
            var packed = new MemoryStream();
            using (var z = new GZipStream(packed, CompressionLevel.Fastest, leaveOpen: true)) z.Write(bytes);
            bytes = packed.ToArray();
            http.Response.Headers.ContentEncoding = "gzip";
        }
        await http.Response.Body.WriteAsync(bytes);
    };

    private sealed class Rig : IAsyncDisposable
    {
        public required GatewayFixture Gateway { get; init; }
        public required LaunchKit Launch { get; init; }
        public required SteppedTimeProvider Clock { get; init; }

        public static async Task<Rig> StartAsync(int wallSec = 86400)
        {
            var f = await GatewayFixture.StartAsync();
            f.Credentials.Set(CredentialSlot.ClaudeSetupToken, FakeSecrets.SetupToken);
            var clock = new SteppedTimeProvider();
            var launch = await LaunchKit.StartAsync(idleSec: 1800, wallSec: wallSec, db: f.Db, gateways: new GatewayRunFactory(f.Host), timeProvider: clock);
            return new Rig { Gateway = f, Launch = launch, Clock = clock };
        }

        public async Task<string?> RunAsync(Func<Cli, FakeProcess, Task> script)
        {
            Exception? failed = null;
            Launch.Backend.Script = async (req, p) =>
            {
                if (!LaunchKit.IsFor(req.ToJsonString(), "dev1")) { p.Exit(0); return; }
                try
                {
                    await script(new Cli(req, Gateway.Upstream), p);
                }
                catch (Exception e)
                {
                    failed = e;
                    p.Exit(99);
                }
            };
            await Launch.Bus.PersonTellAsync("alpha", "dev1", "build the site", ct: Ct);
            // Longer than the usual wait: a script moves the clock and waits for the supervisor several times over.
            await Wait.UntilAsync(() => Launch.Messages().Any(m => m.Source == "alpha/dev1" && m.Type is MessageTypes.Completed or MessageTypes.Failed),
                "dev1's run to end", TimeSpan.FromMinutes(3));
            var outcome = Launch.Outcome("dev1");
            Assert.True(failed is null, failed?.ToString());
            return Payload.Field(outcome, "reason");
        }

        /// <summary>Moves the clock and asserts the run still goes on after the supervisor has looked at it again.</summary>
        public async Task GoesOnAsync(FakeProcess p, int seconds)
        {
            Clock.Advance(TimeSpan.FromSeconds(seconds));
            await Clock.PolledAfterAsync();
            Assert.Null(p.TryWait());
        }

        public async Task EndsAsync(FakeProcess p, int seconds)
        {
            Clock.Advance(TimeSpan.FromSeconds(seconds));
            await Wait.UntilAsync(() => p.TryWait() is not null, "the run's end");
        }

        public async ValueTask DisposeAsync()
        {
            await Launch.DisposeAsync();
            await Gateway.DisposeAsync();
        }
    }

    private sealed class Cli(JsonObject request, FakeUpstream upstream)
    {
        private readonly Uri _proxy = new(request["runtimeConfig"]!["networkProxy"]!.GetValue<string>());

        /// <summary>One request to the model host, its answer read to the end (or to where it broke off).</summary>
        public async Task<int> SendAsync(string path = "/v1/messages", HttpMethod? method = null)
        {
            using var http = ProxyClient.ForUrl(_proxy);
            using var msg = new HttpRequestMessage(method ?? HttpMethod.Post, $"http://{Vhosts.Model}{path}");
            if (msg.Method == HttpMethod.Post) msg.Content = new StringContent("{\"model\":\"fake\"}", Encoding.UTF8, "application/json");
            msg.Headers.Authorization = new("Bearer", LaunchKit.Env(request)["YAWBLE_RUN_TOKEN"]);
            using var resp = await http.SendAsync(msg, Ct);
            await resp.Content.ReadAsStringAsync(Ct);
            return (int)resp.StatusCode;
        }

        /// <summary>The CLI loads the team tools, as every real one does: a run that completes without is failed for it.</summary>
        public async Task LoadToolsAsync()
        {
            using var http = ProxyClient.ForUrl(_proxy);
            using var msg = new HttpRequestMessage(HttpMethod.Post, $"http://{Vhosts.Bus}/mcp")
            {
                Content = new StringContent("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""", Encoding.UTF8, "application/json"),
            };
            msg.Headers.Authorization = new("Bearer", LaunchKit.Env(request)["YAWBLE_RUN_TOKEN"]);
            using var resp = await http.SendAsync(msg, Ct);
            Assert.Equal(200, (int)resp.StatusCode);
        }

        public Task<int> ModelAsync(Func<HttpContext, Task> reply)
        {
            upstream.ModelReply = reply;
            return SendAsync();
        }
    }

    [Fact]
    public async Task ARunThatWorksWithItsModelForOver30Minutes_WithNoTeamToolCall_IsNotEnded()
    {
        await using var rig = await Rig.StartAsync();

        var reason = await rig.RunAsync(async (cli, p) =>
        {
            await cli.LoadToolsAsync();
            for (var i = 0; i < 6; i++) // an hour
            {
                await rig.GoesOnAsync(p, 600);
                Assert.Equal(200, await cli.ModelAsync(Reply(Answer)));
            }
            p.Exit(0);
        });

        Assert.Null(reason);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARunStuckOnACommand_Ends1800SecondsAfterItsLastAnswer_AndNamesIt(bool gzip)
    {
        await using var rig = await Rig.StartAsync();

        var reason = await rig.RunAsync(async (cli, p) =>
        {
            await rig.GoesOnAsync(p, 600);
            await cli.ModelAsync(Reply(Answer, gzip: gzip));
            await rig.GoesOnAsync(p, 1799);
            await rig.EndsAsync(p, 1);
        });

        Assert.Equal($"idle: no progress for 1800 s; last seen: {AnswerAt10}", reason);
    }

    [Theory]
    [InlineData("529", "status 529")]
    [InlineData("429", "status 429")]
    [InlineData("no connection", "no connection")]
    [InlineData("error event", "status 200, an error in the answer")]
    [InlineData("stream without its end", "status 200, no complete answer")]
    [InlineData("cut off", "status 200, no complete answer")]
    [InlineData("empty", "status 200, no complete answer")]
    public async Task FailingModelRequests_DoNotRestartTheIdleTime_AndTheLastIsNamed(string kind, string words)
    {
        await using var rig = await Rig.StartAsync();
        var start = """{"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}""";
        Func<HttpContext, Task> failing = kind switch
        {
            "529" => Reply("""{"type":"error","error":{"type":"overloaded_error"}}""", 529),
            "429" => Reply("""{"type":"error","error":{"type":"rate_limit_error"}}""", 429),
            "no connection" => http => { http.Abort(); return Task.CompletedTask; },
            "error event" => Reply(Sse(start) + "event: error\ndata: {\"type\":\"error\",\"error\":{\"type\":\"overloaded_error\"}}\n\n"),
            "stream without its end" => Reply(Sse(start)),
            "cut off" => async http =>
            {
                http.Response.ContentType = "text/event-stream";
                await http.Response.WriteAsync(Sse(start));
                await http.Response.Body.FlushAsync();
                http.Abort();
            },
            _ => Reply(""),
        };

        var reason = await rig.RunAsync(async (cli, p) =>
        {
            await rig.GoesOnAsync(p, 600);
            await cli.ModelAsync(Reply(Answer));
            await rig.GoesOnAsync(p, 1200);
            try { await cli.ModelAsync(failing); }
            catch (Exception e) when (e is HttpRequestException or IOException) { } // the broken-off answer
            await rig.GoesOnAsync(p, 599);
            await rig.EndsAsync(p, 1);
        });

        Assert.Equal($"idle: no progress for 1800 s; last seen: a model request that failed ({words}) at 2026-01-01 00:30 UTC; last progress: {AnswerAt10}", reason);
    }

    [Fact]
    public async Task AModelRequestStillWithoutAnAnswer_IsNamed_NotAsTheFailureTheKillMakesOfIt()
    {
        await using var rig = await Rig.StartAsync();
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var reason = await rig.RunAsync(async (cli, p) =>
        {
            await rig.GoesOnAsync(p, 600);
            var open = cli.ModelAsync(async _ =>
            {
                asked.TrySetResult();
                await release.Task;
            });
            await asked.Task.WaitAsync(Ct);
            await rig.GoesOnAsync(p, 1199);
            await rig.EndsAsync(p, 1);
            release.TrySetResult();
            try { await open; }
            catch (Exception e) when (e is HttpRequestException or IOException or TaskCanceledException) { }
        });

        Assert.Equal($"idle: no progress for 1800 s; last seen: a model request still without an answer at 2026-01-01 00:10 UTC; last progress: {Start}", reason);
    }

    [Fact]
    public async Task TokenCountsAndModelLists_DoNotRestartTheIdleTime()
    {
        await using var rig = await Rig.StartAsync();

        var reason = await rig.RunAsync(async (cli, p) =>
        {
            await rig.GoesOnAsync(p, 900);
            Assert.Equal(200, await cli.SendAsync("/v1/messages/count_tokens"));
            Assert.Equal(200, await cli.SendAsync("/v1/models", HttpMethod.Get));
            await rig.GoesOnAsync(p, 899);
            await rig.EndsAsync(p, 1);
        });

        Assert.Equal($"idle: no progress for 1800 s; last seen: {Start}", reason);
    }

    [Fact]
    public async Task AnswersThatKeepComing_DoNotMoveTheWallLimit()
    {
        await using var rig = await Rig.StartAsync(wallSec: 3600);

        var reason = await rig.RunAsync(async (cli, p) =>
        {
            for (var i = 0; i < 5; i++)
            {
                await rig.GoesOnAsync(p, 600);
                await cli.ModelAsync(Reply(Answer));
            }
            // The work time is counted from the supervisor's start, which may be after the first step above: go well past
            // the limit, still inside the idle limit of the last answer.
            await rig.EndsAsync(p, 1200);
        });

        Assert.Equal("timeout: ended at the 3600 s wall-clock limit", reason);
    }
}
