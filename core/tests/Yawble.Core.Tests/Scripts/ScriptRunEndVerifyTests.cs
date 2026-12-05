using System.Text;
using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Launch;
using Yawble.Core.Scripts;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Launch;
using Xunit;

namespace Yawble.Core.Tests.Scripts;

/// <summary>
/// A run whose script returned (run.end) and whose sandbox then reports a code other than 0: the inputs beyond
/// ScriptRunnerTests. A Test run and a scheduled run end the same; stderr before the return does not fail it; a stop, a
/// timeout or a hard limit after the return keeps its own end and reason; a run.end that is not a clean 0 changes
/// nothing; and what stderr after the return does today. A fake launcher: no Node.js, no sandbox.
/// </summary>
public sealed class ScriptRunEndVerifyTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly TempDb _db = new();
    private readonly ScriptStore _store;
    private readonly ScriptFolders _folders;
    private readonly Fake _launcher = new();
    private readonly long _team;

    public ScriptRunEndVerifyTests()
    {
        _store = new ScriptStore(_db.ConnectionString);
        ScriptTestKit.OffsetUseIds(_db);
        _folders = new ScriptFolders(Path.Combine(_db.Dir, "scripts"), new HostGit(Path.Combine(_db.Dir, "gitconfig-empty")));
        _team = ScriptTestKit.Team(_db, "ops");
    }

    public void Dispose() => _db.Dispose();

    private ScriptRunner Runner(TimeProvider? clock = null) =>
        new(_store, _folders, _launcher, new FakeNode("/usr/bin/node", new Version(22, 0)), () => 4, Path.Combine(_db.Dir, "exports"), clock);

    private async Task<ScriptUse> Script(string key, int? timeoutMin = null)
    {
        var member = ScriptTestKit.Member(_db, _team, key);
        await _folders.CreateAsync(key, ScriptManifest.New(key, ""), "// " + key + "\n", Ct);
        var row = ScriptTestKit.Enabled(_store, _team, key, key, "", member);
        _store.Saved(row.ScriptId, await _folders.SaveAsync(key, new ScriptSaver("person", "test"), Ct));
        if (timeoutMin is not null) _store.Limits(row.Id, timeoutMin, 20);
        return _store.Use(row.Id)!;
    }

    private static async Task<JsonNode?> Ask(LaunchRequest request, string method, JsonObject? args = null)
    {
        var body = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = method, ["params"] = args }.ToJsonString();
        var reply = await request.Tools!.HandleAsync(Encoding.UTF8.GetBytes(body), Ct);
        return JsonNode.Parse(reply.Json!)!["result"];
    }

    private static Task<JsonNode?> End(LaunchRequest request, JsonNode? code) => Ask(request, "run.end", new JsonObject { ["exitCode"] = code });
    private static void Out(LaunchRequest request, string text) => request.Probe!.Output!(Encoding.UTF8.GetBytes(text));
    private static void Err(LaunchRequest request, string text) => request.Probe!.ErrorOutput!(Encoding.UTF8.GetBytes(text));

    private async Task<ScriptRunRow> RunAsync(ScriptRunner runner, ScriptUse script, bool test, Func<LaunchRequest, Task<LaunchOutcome>> run)
    {
        _launcher.Run = (request, _) => run(request);
        var start = test
            ? runner.Start(script.Id, "test", new JsonObject { ["kind"] = "person" }, new ScriptRunOptions(Test: true, Working: true))
            : runner.Start(script.Id, "trigger:7", new JsonObject { ["kind"] = "every" });
        await runner.WhenIdleAsync();
        return _store.Run(start.RunId!.Value)!;
    }

    private const string Note = "[yawble] the script returned normally";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ATestRunAndAScheduledRun_EndTheSame(bool test)
    {
        var script = await Script("watcher");
        var runner = Runner();

        // Logs many lines, output(), returns; the sandbox says 1 with no message.
        var returned = await RunAsync(runner, script, test, async r =>
        {
            await Ask(r, "run.start");
            for (var i = 0; i < 200; i++) Out(r, $"line {i}\n");
            await Ask(r, "output", new JsonObject { ["value"] = new JsonObject { ["state"] = "done" } });
            await End(r, 0);
            return Fake.Done(RunEnd.Failed, exit: 1);
        });
        Assert.Equal((ScriptRunStatus.Succeeded, 0, null, test), (returned.Status, returned.ExitCode, returned.Reason, returned.Test));
        Assert.Contains(Note, returned.Log);
        Assert.Equal("done", returned.Result!["state"]!.GetValue<string>());

        // Throws after logging: never run.end.
        var thrown = await RunAsync(runner, script, test, async r =>
        {
            await Ask(r, "run.start");
            Out(r, "RESULT: uploaded 3 files\n");
            Err(r, "file:///x/main.js:3\nthrow new Error('check');\n^\n\nError: check\n    at file:///x/main.js:3:7\n\nNode.js v24.20.0\n");
            return Fake.Done(RunEnd.Failed, exit: 1);
        });
        Assert.Equal((ScriptRunStatus.Failed, 1, "Error: check"), (thrown.Status, thrown.ExitCode, thrown.Reason));
        Assert.DoesNotContain(Note, thrown.Log);

        // An unhandled rejection: never run.end.
        var rejected = await RunAsync(runner, script, test, async r =>
        {
            await Ask(r, "run.start");
            Out(r, "v1 has its linux files\n");
            Err(r, "file:///x/main.js:2\nPromise.reject(new Error('nope'));\n               ^\n\nError: nope\n    at file:///x/main.js:2:16\n\nNode.js v24.20.0\n");
            return Fake.Done(RunEnd.Failed, exit: 1);
        });
        Assert.Equal((ScriptRunStatus.Failed, 1, "Error: nope"), (rejected.Status, rejected.ExitCode, rejected.Reason));
    }

    [Fact]
    public async Task ConsoleErrorThenReturn_Succeeds_AndProcessExit0AfterLog_Succeeds()
    {
        var script = await Script("watcher");
        var runner = Runner();

        // console.error before the return (stderr arrives before run.end): the sandbox's late 1 does not fail it.
        var warned = await RunAsync(runner, script, false, async r =>
        {
            await Ask(r, "run.start");
            Out(r, "checking\n");
            Err(r, "no linux files yet, will look again\n");
            await End(r, 0);
            return Fake.Done(RunEnd.Failed, exit: 1);
        });
        Assert.Equal((ScriptRunStatus.Succeeded, 0, null), (warned.Status, warned.ExitCode, warned.Reason));

        // console.error then return, the sandbox says 0: plain success, no note.
        var clean = await RunAsync(runner, script, false, async r =>
        {
            await Ask(r, "run.start");
            Err(r, "no linux files yet\n");
            await End(r, 0);
            return Fake.Done(RunEnd.Completed, exit: 0);
        });
        Assert.Equal((ScriptRunStatus.Succeeded, 0, null), (clean.Status, clean.ExitCode, clean.Reason));
        Assert.DoesNotContain(Note, clean.Log);

        // process.exit(0) after log(): no run.end, the sandbox says 0.
        var exited = await RunAsync(runner, script, false, async r =>
        {
            await Ask(r, "run.start");
            Out(r, "done\n");
            return Fake.Done(RunEnd.Completed, exit: 0);
        });
        Assert.Equal((ScriptRunStatus.Succeeded, 0, null), (exited.Status, exited.ExitCode, exited.Reason));
    }

    [Fact]
    public async Task ARunEndThatIsNotACleanZero_ChangesNothing()
    {
        var script = await Script("watcher");
        var runner = Runner();
        foreach (var code in new JsonNode?[] { 3, -1, null, "0", 0.5, JsonValue.Create(true) })
        {
            var run = await RunAsync(runner, script, false, async r =>
            {
                await Ask(r, "run.start");
                Out(r, "v1 has its linux files\n");
                await End(r, code?.DeepClone());
                return Fake.Done(RunEnd.Failed, exit: 1);
            });
            Assert.Equal((ScriptRunStatus.Failed, 1, "it ended with exit code 1"), (run.Status, run.ExitCode, run.Reason));
            Assert.DoesNotContain(Note, run.Log);
        }

        // The first run.end counts: 3, then a second 0, stays failed.
        var twice = await RunAsync(runner, script, false, async r =>
        {
            await Ask(r, "run.start");
            await End(r, 3);
            await End(r, 0);
            return Fake.Done(RunEnd.Failed, exit: 3);
        });
        Assert.Equal((ScriptRunStatus.Failed, 3), (twice.Status, twice.ExitCode));
    }

    [Fact]
    public async Task AStopAfterTheReturn_EndsStopped()
    {
        var script = await Script("watcher");
        var runner = Runner();
        var returned = new TaskCompletionSource();
        _launcher.Run = async (r, ct) =>
        {
            await Ask(r, "run.start");
            await End(r, 0);
            returned.SetResult();
            try { await Task.Delay(Timeout.Infinite, ct); } catch (OperationCanceledException) { }
            return Fake.Done(RunEnd.Failed, exit: 1);
        };
        var start = runner.Start(script.Id, "trigger:7", new JsonObject { ["kind"] = "every" });
        await returned.Task.WaitAsync(Ct);
        Assert.True(runner.Stop(start.RunId!.Value));
        await runner.WhenIdleAsync();
        var run = _store.Run(start.RunId.Value)!;
        Assert.Equal((ScriptRunStatus.Stopped, "stopped"), (run.Status, run.Reason));
        Assert.DoesNotContain(Note, run.Log);
    }

    [Fact]
    public async Task ATimeoutAfterTheReturn_EndsTimedOut()
    {
        var script = await Script("watcher", timeoutMin: 1);
        var runner = Runner(new ScaledTimeProvider(60));
        _launcher.Run = async (r, ct) =>
        {
            await Ask(r, "run.start");
            await End(r, 0);
            try { await Task.Delay(Timeout.Infinite, ct); } catch (OperationCanceledException) { }
            return Fake.Done(RunEnd.Failed, exit: 1);
        };
        var start = runner.Start(script.Id, "trigger:7", new JsonObject { ["kind"] = "every" });
        await runner.WhenIdleAsync();
        var run = _store.Run(start.RunId!.Value)!;
        Assert.Equal((ScriptRunStatus.TimedOut, "it passed its timeout of 1 min"), (run.Status, run.Reason));
        Assert.DoesNotContain(Note, run.Log);
    }

    [Theory]
    [InlineData(SandboxLimitKind.Memory, 512, true)]
    [InlineData(SandboxLimitKind.Processes, 64, false)]
    [InlineData(SandboxLimitKind.Disk, 1024, true)]
    public async Task AHardLimit_IsTheReason_WithOrWithoutAReturn(SandboxLimitKind kind, long limit, bool returned)
    {
        var script = await Script("watcher");
        var runner = Runner();
        var hit = new SandboxLimitHit(kind, limit);
        var run = await RunAsync(runner, script, false, async r =>
        {
            await Ask(r, "run.start");
            Out(r, "building\n");
            Err(r, "Error: spawn EAGAIN\n");
            if (returned) await End(r, 0);
            return new LaunchOutcome("r-test", RunEnd.Failed, hit.Reason, new SupervisedExit(RunEnd.Failed, 137, false, TimeSpan.Zero, null, false, Limit: hit), []);
        });
        Assert.Equal((ScriptRunStatus.Failed, hit.Reason), (run.Status, run.Reason));
        Assert.DoesNotContain(Note, run.Log);
    }

    /// <summary>
    /// The rule "nothing on stderr after run.end": a Node.js process warning that arrives after the return (teardown) keeps
    /// the run failed today, with "it ended with exit code 1" (the warning itself is never the reason). Recorded as it is.
    /// </summary>
    [Theory]
    [InlineData("(node:4242) [UNDICI-EHPA] Warning: EnvHttpProxyAgent is experimental, expect them to change at any time.\n(Use `node --trace-warnings ...` to show where the warning was created)\n")]
    [InlineData("(node:4242) ExperimentalWarning: something is an experimental feature and might change at any time\n")]
    public async Task ANodeWarningOnStderrAfterTheReturn_KeepsTheRunFailed_WithTheExitCodeAsReason(string warning)
    {
        var script = await Script("watcher");
        var runner = Runner();
        var run = await RunAsync(runner, script, false, async r =>
        {
            await Ask(r, "run.start");
            Out(r, "github answered 200\n");
            await End(r, 0);
            Err(r, warning);
            return Fake.Done(RunEnd.Failed, exit: 1);
        });
        Assert.Equal((ScriptRunStatus.Failed, 1, "it ended with exit code 1"), (run.Status, run.ExitCode, run.Reason));
        Assert.DoesNotContain(Note, run.Log);
    }

    private sealed class Fake : IScriptLauncher
    {
        public Func<LaunchRequest, CancellationToken, Task<LaunchOutcome>> Run { get; set; } = (_, _) => Task.FromResult(Done(RunEnd.Completed));

        public static LaunchOutcome Done(RunEnd end, int? exit = 0, string? reason = null) =>
            new("r-test", end, reason, exit is null ? null : new SupervisedExit(end, exit, false, TimeSpan.Zero, null, false), []);

        public Task<LaunchOutcome> RunAsync(LaunchRequest request, CancellationToken ct) => Run(request, ct);

        public bool Stop(string runKey) => false;
    }
}
