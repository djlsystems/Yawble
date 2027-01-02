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
/// The script runner: what starts a run, one run per script, the run limit, stop, the timeout, restart after the app
/// closed, and the failure decision. A temporary database, a local git and a fake launcher: no Node.js, no sandbox.
/// </summary>
public sealed class ScriptRunnerTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly TempDb _db = new();
    private readonly ScriptStore _store;
    private readonly ScriptFolders _folders;
    private readonly FakeLauncher _launcher = new();
    private readonly long _team;
    private int _limit = 4;

    public ScriptRunnerTests()
    {
        _store = new ScriptStore(_db.ConnectionString);
        Yawble.Core.Tests.Scripts.ScriptTestKit.OffsetUseIds(_db);
        _folders = new ScriptFolders(Path.Combine(_db.Dir, "scripts"), new HostGit(Path.Combine(_db.Dir, "gitconfig-empty")));
        _team = ScriptTestKit.Team(_db, "ops");
    }

    public void Dispose() => _db.Dispose();

    private ScriptRunner Runner(TimeProvider? clock = null) =>
        new(_store, _folders, _launcher, new FakeNode("/usr/bin/node", new Version(22, 0)), () => _limit, Path.Combine(_db.Dir, "exports"), clock);

    private async Task<ScriptUse> Script(string key, bool saved = true, int? timeoutMin = null)
    {
        var member = ScriptTestKit.Member(_db, _team, key);
        var manifest = ScriptManifest.New(key, "") with { Settings = [new ScriptSetting("threshold", "float", "Confidence", JsonValue.Create(0.6))] };
        await _folders.CreateAsync(key, manifest, "// " + key + "\n", Ct);
        var row = ScriptTestKit.Enabled(_store, _team, key, key, "", member);
        if (saved) _store.Saved(row.ScriptId, await _folders.SaveAsync(key, new ScriptSaver("person", "test"), Ct));
        if (timeoutMin is not null) _store.Limits(row.Id, timeoutMin, 20);
        return _store.Use(row.Id)!;
    }

    private MemberRef Member(ScriptUse s) => new(s.MemberId, s.TeamId, s.Team, s.Member, MemberRole.Member);

    private static async Task<JsonNode> Ask(LaunchRequest request, string method, JsonObject? args = null)
    {
        var body = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = method, ["params"] = args }.ToJsonString();
        var reply = await request.Tools!.HandleAsync(Encoding.UTF8.GetBytes(body), Ct);
        return JsonNode.Parse(reply.Json!)!["result"]!;
    }

    private static void Print(LaunchRequest request, string text) => request.Probe!.Output!(Encoding.UTF8.GetBytes(text));

    private static void PrintError(LaunchRequest request, string text) => request.Probe!.ErrorOutput!(Encoding.UTF8.GetBytes(text));

    private const string ProxyWarning =
        "(node:4242) [UNDICI-EHPA] Warning: EnvHttpProxyAgent is experimental, expect them to change at any time.\n(Use `node --trace-warnings ...` to show where the warning was created)\n";

    /// <summary>One scheduled run of the script with the launch the fake does; the run as stored when it ended.</summary>
    private async Task<ScriptRunRow> RunOnceAsync(ScriptRunner runner, ScriptUse script, Func<LaunchRequest, Task<LaunchOutcome>> run)
    {
        _launcher.Run = (request, _) => run(request);
        var start = runner.Start(script.Id, "trigger:7", new JsonObject { ["kind"] = "every" });
        await runner.WhenIdleAsync();
        return _store.Run(start.RunId!.Value)!;
    }

    [Fact]
    public async Task AScheduledRunThatLogsAndReturns_WhoseProcessThenEndsWithExitCode1AndNoMessage_Succeeds()
    {
        // As seen on Linux: saved.set, log(), output(), the script returns, and the sandbox reports exit code 1 with
        // nothing more on either stream.
        var script = await Script("watcher");
        var runner = Runner();
        _launcher.Run = async (request, _) =>
        {
            await Ask(request, "run.start");
            await Ask(request, "saved.set", new JsonObject { ["name"] = "done:v1", ["value"] = true });
            Print(request, "v2026.12.04.4 has its linux files\n");
            await Ask(request, "output", new JsonObject { ["value"] = new JsonObject { ["state"] = "done" } });
            await Ask(request, "run.end", new JsonObject { ["exitCode"] = 0 });
            return FakeLauncher.Done(RunEnd.Failed, exit: 1);
        };
        var start = runner.Start(script.Id, "trigger:7", new JsonObject { ["kind"] = "every" });
        await runner.WhenIdleAsync();

        var run = _store.Run(start.RunId!.Value)!;
        Assert.Equal((ScriptRunStatus.Succeeded, 0, null), (run.Status, run.ExitCode, run.Reason));
        Assert.Contains("[yawble] the script returned normally; the sandbox then reported exit code 1 with no message, so the run counts as succeeded", run.Log);
        Assert.Equal("done", run.Result!["state"]!.GetValue<string>());
    }

    [Fact]
    public async Task AReturnedScriptWithNodesProxyWarningOnStandardError_Succeeds_AndTheWarningIsNeverAReason()
    {
        var script = await Script("watcher");
        var runner = Runner();
        var ok = await RunOnceAsync(runner, script, async request =>
        {
            await Ask(request, "run.start");
            PrintError(request, ProxyWarning);
            Print(request, "RESULT: uploaded 3 files\n");
            await Ask(request, "run.end", new JsonObject { ["exitCode"] = 0 });
            return FakeLauncher.Done(RunEnd.Failed, exit: 1);
        });
        Assert.Equal((ScriptRunStatus.Succeeded, 0), (ok.Status, ok.ExitCode));

        // The same output without the script having returned: failed, and neither the warning nor the log() line is the reason.
        var failed = await RunOnceAsync(runner, script, async request =>
        {
            await Ask(request, "run.start");
            PrintError(request, ProxyWarning);
            Print(request, "RESULT: uploaded 3 files\n");
            return FakeLauncher.Done(RunEnd.Failed, exit: 1);
        });
        Assert.Equal((ScriptRunStatus.Failed, 1, "it ended with exit code 1"), (failed.Status, failed.ExitCode, failed.Reason));
    }

    [Fact]
    public async Task RealFailuresStillFail_WithTheirOwnErrorLine_NeverALogLine()
    {
        var script = await Script("watcher");
        var runner = Runner();

        // A throw: Node.js prints the error on standard error and never says the script returned.
        var thrown = await RunOnceAsync(runner, script, async request =>
        {
            await Ask(request, "run.start");
            Print(request, "checking releases\n");
            PrintError(request, "file:///x/main.js:31\n  if (!res.ok) throw new Error(`GitHub answered 503`);\n                     ^\n\nError: GitHub answered 503\n    at main (file:///x/main.js:31:22)\n\nNode.js v24.11.1\n");
            return FakeLauncher.Done(RunEnd.Failed, exit: 1);
        });
        Assert.Equal((ScriptRunStatus.Failed, 1, "Error: GitHub answered 503"), (thrown.Status, thrown.ExitCode, thrown.Reason));

        // process.exit(1) after console.error: its own line is the reason.
        var exited = await RunOnceAsync(runner, script, async request =>
        {
            await Ask(request, "run.start");
            Print(request, "reading settings\n");
            PrintError(request, "the platform setting is empty\n");
            return FakeLauncher.Done(RunEnd.Failed, exit: 1);
        });
        Assert.Equal((ScriptRunStatus.Failed, 1, "the platform setting is empty"), (exited.Status, exited.ExitCode, exited.Reason));

        // process.exit(1) with nothing on standard error: the exit code, not the last log() line.
        var silent = await RunOnceAsync(runner, script, async request =>
        {
            await Ask(request, "run.start");
            Print(request, "v1 has its linux files\n");
            return FakeLauncher.Done(RunEnd.Failed, exit: 1);
        });
        Assert.Equal((ScriptRunStatus.Failed, 1, "it ended with exit code 1"), (silent.Status, silent.ExitCode, silent.Reason));

        // The script set process.exitCode and returned: the module passes the code on, and the run fails with it.
        var exitCode = await RunOnceAsync(runner, script, async request =>
        {
            await Ask(request, "run.start");
            Print(request, "2 of 3 uploads failed\n");
            await Ask(request, "run.end", new JsonObject { ["exitCode"] = 3 });
            return FakeLauncher.Done(RunEnd.Failed, exit: 3);
        });
        Assert.Equal((ScriptRunStatus.Failed, 3, "it ended with exit code 3"), (exitCode.Status, exitCode.ExitCode, exitCode.Reason));

        // Node.js wrote to standard error after the script returned (a top-level await that never settled): failed, with that line.
        var unsettled = await RunOnceAsync(runner, script, async request =>
        {
            await Ask(request, "run.start");
            await Ask(request, "run.end", new JsonObject { ["exitCode"] = 0 });
            PrintError(request, "Warning: Detected unsettled top-level await at file:///x/main.js:9\nawait new Promise(() => {});\n^\n\n");
            return FakeLauncher.Done(RunEnd.Failed, exit: 13);
        });
        Assert.Equal((ScriptRunStatus.Failed, 13), (unsettled.Status, unsettled.ExitCode));
        Assert.StartsWith("Warning: Detected unsettled top-level await", unsettled.Reason);
        Assert.DoesNotContain("[yawble] the script returned normally", unsettled.Log);

        // A run stopped on a hard limit fails with the limit, even after the script returned.
        var limited = await RunOnceAsync(runner, script, async request =>
        {
            await Ask(request, "run.start");
            Print(request, "building\n");
            await Ask(request, "run.end", new JsonObject { ["exitCode"] = 0 });
            var hit = new SandboxLimitHit(SandboxLimitKind.Disk, 512);
            return new LaunchOutcome("r-test", RunEnd.Failed, hit.Reason, new SupervisedExit(RunEnd.Failed, 137, false, TimeSpan.Zero, null, false, Limit: hit), []);
        });
        Assert.Equal(ScriptRunStatus.Failed, limited.Status);
        Assert.Equal(new SandboxLimitHit(SandboxLimitKind.Disk, 512).Reason, limited.Reason);
    }

    [Fact]
    public void TheReasonLine_IsFromStandardError_SkippingNodesWarningsStackFramesAndVersionLine()
    {
        Assert.Null(ScriptRunner.LastErrorLine(""));
        Assert.Null(ScriptRunner.LastErrorLine(ProxyWarning));
        Assert.Equal("TypeError: x is not a function", ScriptRunner.LastErrorLine(ProxyWarning + "TypeError: x is not a function\n    at main (file:///x/main.js:3:1)\n\nNode.js v24.11.1\n"));
        Assert.Equal("disk full", ScriptRunner.LastErrorLine("disk full\n\nNode.js v24.11.1\n"));
        Assert.Equal("boom", ScriptRunner.LastErrorLine("node:internal/modules/run_main:123\n    triggerUncaughtException(\n    ^\nboom\n    ^\n"));
        Assert.Equal(300, ScriptRunner.LastErrorLine(new string('e', 400) + "\n")!.Length);
    }

    [Fact]
    public async Task ATrigger_StartsARunOfTheSavedVersion_AsTheScriptsMember_WithItsTriggerAndSettings()
    {
        var script = await Script("logger");
        _folders.Write("logger", "main.js", "// unsaved edit\n");
        JsonNode? start = null;
        string? mainAtLaunch = null;
        _launcher.Run = async (request, _) =>
        {
            start = await Ask(request, "run.start");
            mainAtLaunch = File.ReadAllText(Path.Combine(_db.Dir, "exports", _store.RunningRuns().Single().Id.ToString(), "main.js"));
            Print(request, "checking 1 file\n");
            Print(request, "done\n");
            return FakeLauncher.Done(RunEnd.Completed);
        };
        var runner = Runner();
        var changed = new List<long>();
        var printed = new StringBuilder();
        runner.RunChanged += id => { lock (changed) changed.Add(id); };
        runner.Output += (_, text) => { lock (printed) printed.Append(text); };

        var fire = runner.FireScript(Member(script), "trigger:4", ScriptPayloads.FolderChange(@"C:\photos", ["a.jpg"], [], []));
        await runner.WhenIdleAsync();

        Assert.Equal("fired", fire.Outcome);
        var run = _store.Run(fire.ScriptRunId!.Value)!;
        Assert.Equal((ScriptRunStatus.Succeeded, "trigger:4", script.SavedCommit, false, false), (run.Status, run.StartedBy, run.Commit, run.Test, run.Working));
        Assert.Equal("checking 1 file\ndone\n", run.Log);
        Assert.Equal("checking 1 file\ndone\n", printed.ToString());
        Assert.Equal([run.Id, run.Id], changed);
        Assert.Equal("// logger\n", mainAtLaunch); // the saved version, not the unsaved edit
        Assert.Equal(("folder", "a.jpg", 0.6), (start!["trigger"]!["kind"]!.GetValue<string>(), start["trigger"]!["added"]![0]!.GetValue<string>(), start["settings"]!["threshold"]!.GetValue<double>()));
        var request = _launcher.Requests.Single();
        Assert.Equal(("ops", "logger", Yawble.Core.Sandboxing.RunKind.Headless), (request.Team, request.Member, request.Kind));
        Assert.IsType<ScriptLaunch>(request.Probe);
        Assert.False(Directory.Exists(Path.Combine(_db.Dir, "exports", run.Id.ToString())));
        Assert.False(runner.IsRunning(script.Id));
    }

    [Fact]
    public async Task AScriptWithNoSavedVersion_FailsWithThatReason_ARunOfItsWorkingFilesGoes_WithThatRunsOwnSettings()
    {
        var script = await Script("draft", saved: false);
        var runner = Runner();
        var none = runner.Start(script.Id, "trigger:1", null);
        Assert.Equal((false, ScriptRunner.NoSavedVersion), (none.Started, none.Reason));
        Assert.Equal((ScriptRunStatus.Failed, ScriptRunner.NoSavedVersion), (_store.Run(none.RunId!.Value)!.Status, _store.Run(none.RunId.Value)!.Reason));
        Assert.Empty(_launcher.Requests);

        JsonNode? start = null;
        _launcher.Run = async (request, _) => { start = await Ask(request, "run.start"); return FakeLauncher.Done(RunEnd.Completed); };
        var test = runner.Start(script.Id, "test", new JsonObject { ["kind"] = "person" },
            new ScriptRunOptions(Test: true, Working: true, Settings: new JsonObject { ["threshold"] = 0.9 }));
        await runner.WhenIdleAsync();
        var run = _store.Run(test.RunId!.Value)!;
        Assert.Equal((ScriptRunStatus.Succeeded, true, true, null), (run.Status, run.Test, run.Working, run.Commit));
        Assert.Equal((0.9, true), (start!["settings"]!["threshold"]!.GetValue<double>(), start["test"]!.GetValue<bool>()));
    }

    [Fact]
    public async Task WhileARunGoes_AnotherStartIsRecordedAsSkipped_AndFolderFiresAreQueuedAndMergedIntoOneRun()
    {
        var script = await Script("logger");
        var gate = new TaskCompletionSource();
        var triggers = new List<JsonNode>();
        _launcher.Run = async (request, _) =>
        {
            var start = await Ask(request, "run.start");
            lock (triggers) triggers.Add(start["trigger"]!.DeepClone());
            if (triggers.Count == 1) await gate.Task;
            return FakeLauncher.Done(RunEnd.Completed);
        };
        var runner = Runner();
        Assert.Equal("fired", runner.FireScript(Member(script), "trigger:4", ScriptPayloads.FolderChange(@"C:\p", ["a.jpg"], [], []), queueWhileBusy: true).Outcome);
        await Wait.UntilAsync(() => triggers.Count == 1, "the first run to start");

        var skipped = runner.FireScript(Member(script), "trigger:9", ScriptPayloads.TriggerFired(9, "every", DateTimeOffset.UnixEpoch));
        Assert.Equal(("skipped", ScriptRunner.AlreadyRunning), (skipped.Outcome, skipped.Reason));
        Assert.Equal(ScriptRunStatus.Skipped, _store.Run(skipped.ScriptRunId!.Value)!.Status);
        Assert.Equal("queued", runner.FireScript(Member(script), "trigger:4", ScriptPayloads.FolderChange(@"C:\p", ["b.jpg"], [], []), queueWhileBusy: true).Outcome);
        Assert.Equal("queued", runner.FireScript(Member(script), "trigger:4", ScriptPayloads.FolderChange(@"C:\p", ["c.jpg"], [], []), queueWhileBusy: true).Outcome);

        gate.SetResult();
        await runner.WhenIdleAsync();
        Assert.Equal(2, triggers.Count);
        Assert.Equal(["b.jpg", "c.jpg"], triggers[1]["added"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Equal("folder", triggers[1]["kind"]!.GetValue<string>());
        Assert.Equal(2, _store.Runs(script.Id, 10).Count(r => r.Status == ScriptRunStatus.Succeeded));
    }

    [Fact]
    public async Task StopEndsTheRunAsStopped_AndAnExitCodeThatIsNotZeroIsFailedWithItsLastErrorLine()
    {
        var script = await Script("logger");
        var started = new TaskCompletionSource();
        _launcher.Run = async (_, ct) =>
        {
            started.SetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return FakeLauncher.Done(RunEnd.Completed);
        };
        var runner = Runner();
        var start = runner.Start(script.Id, "person", null);
        await started.Task.WaitAsync(Ct);
        Assert.True(runner.Stop(start.RunId!.Value));
        await runner.WhenIdleAsync();
        Assert.Equal((ScriptRunStatus.Stopped, "stopped"), (_store.Run(start.RunId.Value)!.Status, _store.Run(start.RunId.Value)!.Reason));
        Assert.False(runner.Stop(start.RunId.Value));

        _launcher.Run = (request, _) =>
        {
            PrintError(request, "file:///x/main.js:14\n    pipes.forEach(p => p.name.trim());\nTypeError: Cannot read properties of undefined (reading 'trim')\n    at main.js:14:30\n\nNode.js v22.11.0\n");
            return Task.FromResult(FakeLauncher.Done(RunEnd.Failed, exit: 1));
        };
        var failed = runner.Start(script.Id, "person", null);
        await runner.WhenIdleAsync();
        var run = _store.Run(failed.RunId!.Value)!;
        Assert.Equal((ScriptRunStatus.Failed, 1, "TypeError: Cannot read properties of undefined (reading 'trim')"), (run.Status, run.ExitCode, run.Reason));

        _launcher.Run = (_, _) => Task.FromResult(FakeLauncher.Done(RunEnd.StartFailed, exit: null, reason: NodeProgram.MissingMessage));
        var noNode = runner.Start(script.Id, "person", null);
        await runner.WhenIdleAsync();
        Assert.Equal((ScriptRunStatus.Failed, NodeProgram.MissingMessage), (_store.Run(noNode.RunId!.Value)!.Status, _store.Run(noNode.RunId.Value)!.Reason));
    }

    [Fact]
    public async Task PastTheLimit_ARunWaitsItsTurn()
    {
        _limit = 1;
        var a = await Script("a");
        var b = await Script("b");
        var gate = new TaskCompletionSource();
        var launched = new List<string>();
        _launcher.Run = async (request, _) =>
        {
            lock (launched) launched.Add(request.Member);
            if (request.Member == "a") await gate.Task;
            return FakeLauncher.Done(RunEnd.Completed);
        };
        var runner = Runner();
        runner.Start(a.Id, "person", null);
        await Wait.UntilAsync(() => launched.Count == 1, "a to launch");
        var second = runner.Start(b.Id, "person", null);
        await Wait.UntilAsync(() => _store.Run(second.RunId!.Value)!.Log.Contains("waiting for a script slot") || launched.Count == 2, "b to wait");
        Assert.Equal(["a"], launched);
        gate.SetResult();
        await runner.WhenIdleAsync();
        Assert.Equal(["a", "b"], launched);
        Assert.StartsWith("waiting for a script slot\n", _store.Run(second.RunId!.Value)!.Log);
        Assert.Equal(ScriptRunStatus.Succeeded, _store.Run(second.RunId.Value)!.Status);
    }

    [Fact]
    public async Task OverTheMemoryBudget_ARunWithAFreeSlotWaitsForMemory_AndStartsWhenARunEndsOrMemoryFrees()
    {
        _limit = 4;
        var scripts = new[] { await Script("a"), await Script("b"), await Script("c") };
        var gates = scripts.ToDictionary(s => s.Member, _ => new TaskCompletionSource());
        var launched = new List<string>();
        var going = 0;
        long budget = 1024;
        _launcher.Run = async (request, _) =>
        {
            lock (launched) launched.Add(request.Member);
            Interlocked.Increment(ref going);
            try { await gates[request.Member].Task; }
            finally { Interlocked.Decrement(ref going); }
            return FakeLauncher.Done(RunEnd.Completed);
        };
        var runner = Runner();
        // A fake budget over fake usage: each going run uses 1 GB.
        runner.MemoryGate = () => Yawble.Core.Scheduling.RunMemoryGate.Check(
            new Yawble.Core.Scheduling.RunMemoryUse(Volatile.Read(ref going), Volatile.Read(ref going) * 1024.0), Interlocked.Read(ref budget));
        var runs = new List<long> { runner.Start(scripts[0].Id, "person", null).RunId!.Value };
        await Wait.UntilAsync(() => Volatile.Read(ref going) == 1, "a to go");
        // One at a time: runs started together queue in no fixed order.
        foreach (var s in scripts.Skip(1))
        {
            var id = runner.Start(s.Id, "person", null).RunId!.Value;
            runs.Add(id);
            await Wait.UntilAsync(() => _store.Run(id)!.Log.Contains("waiting for memory"), s.Member + " to wait for memory");
        }
        Assert.Equal(["a"], launched);
        Assert.StartsWith("waiting for memory (1 GB of 1 GB in use)\n", _store.Run(runs[1])!.Log);

        // a ends: its memory is gone, b starts; c waits behind b's memory.
        gates["a"].SetResult();
        await Wait.UntilAsync(() => launched.Count == 2, "b to launch");
        await Task.Delay(100, Ct);
        Assert.Equal(["a", "b"], launched);

        // Memory frees with no run ending (here: a raised budget): the next measure starts c.
        Interlocked.Exchange(ref budget, 4096);
        runner.LimitChanged();
        await Wait.UntilAsync(() => launched.Count == 3, "c to launch");
        gates["b"].SetResult();
        gates["c"].SetResult();
        await runner.WhenIdleAsync();
        Assert.All(runs, r => Assert.Equal(ScriptRunStatus.Succeeded, _store.Run(r)!.Status));
    }

    [Fact]
    public async Task AtTheKernelMemoryHold_AScriptRunWaitsWithTheReason_EvenWithNoRunGoing_AndStartsAfterRunAnywayOrBelowHold()
    {
        _limit = 4;
        var scripts = new[] { await Script("a"), await Script("b"), await Script("c") };
        var gates = scripts.ToDictionary(s => s.Member, _ => new TaskCompletionSource());
        var launched = new List<string>();
        _launcher.Run = async (request, _) =>
        {
            lock (launched) launched.Add(request.Member);
            await gates[request.Member].Task;
            return FakeLauncher.Done(RunEnd.Completed);
        };
        // A watchdog over a fake source at 10% of RAM (ok), wired as the core wires it; the memory gate is counted.
        var (dog, source) = Yawble.Core.Tests.Scheduling.KernelMemoryHoldTests.Watchdog(10);
        using var dogScope = dog;
        var memoryAsks = 0;
        var runner = Runner();
        runner.KernelHold = Yawble.Core.Scheduling.KernelHoldGate.Of(dog);
        runner.MemoryGate = () => { Interlocked.Increment(ref memoryAsks); return null; };
        Yawble.Core.Scheduling.KernelHoldGate.ReadmitOnChange(dog, runner.LimitChanged);
        var runs = new List<long> { runner.Start(scripts[0].Id, "person", null).RunId!.Value };
        await Wait.UntilAsync(() => launched.Count == 1, "a to go");

        // Hold: a keeps going; b waits with the hold's reason although three slots are free, and the memory gate is not asked.
        source.At(45);
        dog.Sample();
        var asked = Volatile.Read(ref memoryAsks);
        runs.Add(runner.Start(scripts[1].Id, "person", null).RunId!.Value);
        await Wait.UntilAsync(() => _store.Run(runs[1])!.Log.Contains("held: the kernel paged pool"), "b to be held");
        Assert.StartsWith(dog.HoldReason!.Text + "\n", _store.Run(runs[1])!.Log);
        Assert.Equal(asked, Volatile.Read(ref memoryAsks));

        // a ends: no run goes, and still nothing starts at hold.
        gates["a"].SetResult();
        await Wait.UntilAsync(() => _store.Run(runs[0])!.Status == ScriptRunStatus.Succeeded, "a to end");
        await Task.Delay(100, Ct);
        lock (launched) Assert.Equal(["a"], launched);

        // Run anyway starts b at once.
        dog.Override();
        await Wait.UntilAsync(() => launched.Count == 2, "b after Run anyway");

        // A new hold holds c; the pool falling below hold starts it.
        source.At(20);
        dog.Sample();
        source.At(50);
        dog.Sample();
        runs.Add(runner.Start(scripts[2].Id, "person", null).RunId!.Value);
        await Wait.UntilAsync(() => _store.Run(runs[2])!.Log.Contains("held: the kernel paged pool"), "c to be held");
        await Task.Delay(100, Ct);
        lock (launched) Assert.Equal(2, launched.Count);
        source.At(30);
        dog.Sample();
        await Wait.UntilAsync(() => launched.Count == 3, "c below hold");
        gates["b"].SetResult();
        gates["c"].SetResult();
        await runner.WhenIdleAsync();
        Assert.All(runs, r => Assert.Equal(ScriptRunStatus.Succeeded, _store.Run(r)!.Status));
    }

    [Fact]
    public async Task WhileAMemoryBudgetIsSet_ABurstFarBelowItStartsAtOnce_AndOneNearItStopsAtTheEstimates()
    {
        _limit = 4;
        var scripts = new[] { await Script("a"), await Script("b"), await Script("c") };
        var gates = scripts.ToDictionary(s => s.Member, _ => new TaskCompletionSource());
        var launched = new List<string>();
        var going = 0;
        _launcher.Run = async (request, _) =>
        {
            lock (launched) launched.Add(request.Member);
            Interlocked.Increment(ref going);
            try { await gates[request.Member].Task; }
            finally { Interlocked.Decrement(ref going); }
            return FakeLauncher.Done(RunEnd.Completed);
        };
        // A fake 10 GB budget; each going run uses 1 GB: all three start at once, no measure needed.
        var budget = new Yawble.Core.Tests.Scheduling.FakeRunMemoryBudget(10_240);
        var measuredMb = -1.0; // below zero: each going run's 1 GB
        var gate = new Yawble.Core.Scheduling.RunMemoryGate(budget,
            () => new Yawble.Core.Scheduling.RunMemoryUse(Volatile.Read(ref going), measuredMb < 0 ? Volatile.Read(ref going) * 1024.0 : measuredMb));
        var runner = Runner();
        runner.MemoryGate = gate.TryStart;
        var runs = scripts.Select(s => runner.Start(s.Id, "person", null).RunId!.Value).ToList();
        await Wait.UntilAsync(() => launched.Count == 3, "all three at once");
        Assert.DoesNotContain(runs, r => _store.Run(r)!.Log.StartsWith("waiting for memory", StringComparison.Ordinal));
        foreach (var g in gates.Values) g.SetResult();
        await runner.WhenIdleAsync();
        Assert.All(runs, r => Assert.Equal(ScriptRunStatus.Succeeded, _store.Run(r)!.Status));

        // Near the budget: 1 GB, nothing measured yet. The first starts (none goes), the second is counted at the 512 MB
        // estimate, and the two estimates reach the budget: the third waits for memory until the next measure.
        gate.Measured();
        budget.Mb = 1024;
        measuredMb = 0;
        launched.Clear();
        gates = scripts.ToDictionary(s => s.Member, _ => new TaskCompletionSource());
        runs = [.. scripts.Select(s => runner.Start(s.Id, "person", null).RunId!.Value)];
        await Wait.UntilAsync(() => launched.Count == 2, "two to go");
        await Wait.UntilAsync(() => runs.Count(r => _store.Run(r)!.Log.StartsWith("waiting for memory", StringComparison.Ordinal)) == 1, "one to wait");
        await Task.Delay(100, Ct);
        Assert.Equal(2, launched.Count);

        // What the run-process keeper's tick does: the gate counts the new runs at their measured size, the runner tries again.
        gate.Measured();
        runner.LimitChanged();
        await Wait.UntilAsync(() => launched.Count == 3, "the third after the measure");
        foreach (var g in gates.Values) g.SetResult();
        await runner.WhenIdleAsync();
        Assert.All(runs, r => Assert.Equal(ScriptRunStatus.Succeeded, _store.Run(r)!.Status));
    }

    [Fact]
    public async Task AChangedLimit_AppliesAtOnce_ARaisedOneStartsWaitingRuns_ALoweredOneLetsTheGoingRunsFinish()
    {
        _limit = 1;
        var scripts = new[] { await Script("a"), await Script("b"), await Script("c") };
        var gates = scripts.ToDictionary(s => s.Member, _ => new TaskCompletionSource());
        var launched = new List<string>();
        _launcher.Run = async (request, _) =>
        {
            lock (launched) launched.Add(request.Member);
            await gates[request.Member].Task;
            return FakeLauncher.Done(RunEnd.Completed);
        };
        var runner = Runner();
        // One at a time: runs started together take the slot and queue in no fixed order, and a launch follows its slot later.
        var runs = new List<long> { runner.Start(scripts[0].Id, "person", null).RunId!.Value };
        await Wait.UntilAsync(() => launched.Count == 1, "a to launch");
        foreach (var s in scripts.Skip(1))
        {
            var id = runner.Start(s.Id, "person", null).RunId!.Value;
            runs.Add(id);
            await Wait.UntilAsync(() => _store.Run(id)!.Log.Contains("waiting for a script slot"), s.Member + " to wait");
        }
        Assert.Equal(["a"], launched);

        // Raised to 2: the first waiting run starts with no run ending.
        _limit = 2;
        runner.LimitChanged();
        await Wait.UntilAsync(() => launched.Count == 2, "b to launch");
        Assert.Equal(["a", "b"], launched);

        // Lowered to 1 while two go: both finish; the one that waits starts only when fewer go than the limit.
        _limit = 1;
        runner.LimitChanged();
        gates["a"].SetResult();
        await Wait.UntilAsync(() => _store.Run(runs[0])!.Status == ScriptRunStatus.Succeeded, "a to end");
        await Task.Delay(100, Ct);
        Assert.Equal(["a", "b"], launched);
        gates["b"].SetResult();
        await Wait.UntilAsync(() => launched.Count == 3, "c to launch");
        gates["c"].SetResult();
        await runner.WhenIdleAsync();
        Assert.All(runs, r => Assert.Equal(ScriptRunStatus.Succeeded, _store.Run(r)!.Status));
    }

    [Fact]
    public async Task AScriptsTimeout_EndsARunThatWorksPastIt_AndDoesNotCountTimeSpentWaiting()
    {
        // The clock runs 60 times as fast: a 1 min timeout passes in a second.
        var clock = new ScaledTimeProvider(60);
        var script = await Script("logger", timeoutMin: 1);
        var runner = Runner(clock);
        runner.Calls = new WaitingCalls(TimeSpan.FromSeconds(3));

        _launcher.Run = async (request, _) => { await Ask(request, "tell", new JsonObject { ["text"] = "hi" }); return FakeLauncher.Done(RunEnd.Completed); };
        var waited = runner.Start(script.Id, "person", null);
        await runner.WhenIdleAsync();
        Assert.Equal(ScriptRunStatus.Succeeded, _store.Run(waited.RunId!.Value)!.Status);

        _launcher.Run = async (_, ct) => { await Task.Delay(Timeout.Infinite, ct); return FakeLauncher.Done(RunEnd.Completed); };
        var worked = runner.Start(script.Id, "person", null);
        await runner.WhenIdleAsync();
        var run = _store.Run(worked.RunId!.Value)!;
        Assert.Equal((ScriptRunStatus.TimedOut, "it passed its timeout of 1 min"), (run.Status, run.Reason));
    }

    [Theory]
    [InlineData(5)]
    [InlineData(-5)]
    public async Task ClockSet_AScriptsTimeoutIsTheTimeItWorked(int hours)
    {
        var clock = new SteppedTimeProvider();
        var script = await Script("logger", timeoutMin: 1);
        var runner = Runner(clock);
        _launcher.Run = async (_, ct) => { await Task.Delay(Timeout.Infinite, ct); return FakeLauncher.Done(RunEnd.Completed); };
        var id = runner.Start(script.Id, "person", null).RunId!.Value;
        try
        {
            await clock.RunForAsync(TimeSpan.FromSeconds(30));
            clock.JumpWall(TimeSpan.FromHours(hours));
            await clock.RunForAsync(TimeSpan.FromSeconds(28)); // checked each second
            Assert.Equal(ScriptRunStatus.Running, _store.Run(id)!.Status);

            var ended = runner.WhenIdleAsync();
            for (var i = 0; i < 100 && !ended.IsCompleted; i++)
            {
                clock.Advance(TimeSpan.FromSeconds(1));
                await Task.Delay(20, Ct);
            }
            Assert.True(ended.IsCompleted, "the run ends at its timeout");
            var run = _store.Run(id)!;
            Assert.Equal((ScriptRunStatus.TimedOut, "it passed its timeout of 1 min"), (run.Status, run.Reason));
        }
        finally { await runner.StopAsync(); }
    }

    [Fact]
    public async Task AfterTheAppClosed_ATriggerRunStartsAgainFromTheTop_ARunFromTheDesignerDoesNot_AndAFourthRestartInARowFails()
    {
        var script = await Script("logger");
        var other = await Script("other");
        var input = new JsonObject { ["kind"] = "every", ["triggerId"] = "4" };
        var cut = _store.StartRun(script.Id, "trigger:4", input, script.SavedCommit, false, false, restarts: 1);
        var designer = _store.StartRun(other.Id, "person", null, null, false, true);

        var runner = Runner();
        var restarted = runner.ResumeInterrupted();
        await runner.WhenIdleAsync();

        Assert.Equal(ScriptRunStatus.Interrupted, _store.Run(cut)!.Status);
        Assert.Contains("starts again from the top", _store.Run(cut)!.Reason);
        Assert.Equal(ScriptRunStatus.Interrupted, _store.Run(designer)!.Status);
        var again = _store.Run(Assert.Single(restarted))!;
        Assert.Equal((script.Id, "trigger:4", 2, ScriptRunStatus.Succeeded, "every"), (again.UseId, again.StartedBy, again.Restarts, again.Status, again.Input!["kind"]!.GetValue<string>()));

        var tired = _store.StartRun(script.Id, "tell", null, script.SavedCommit, false, false, restarts: ScriptRunner.MaxRestarts);
        Assert.Empty(runner.ResumeInterrupted());
        Assert.Equal(ScriptRunStatus.Failed, _store.Run(tired)!.Status);
        Assert.Equal(6, ScriptRunner.MaxRestarts);
        Assert.Contains("7 times in a row", _store.Run(tired)!.Reason);
    }

    [Fact]
    public async Task WhenTheAppCloses_AGoingRunStaysRecordedAsGoing()
    {
        var script = await Script("logger");
        var started = new TaskCompletionSource();
        _launcher.Run = async (_, ct) =>
        {
            started.SetResult();
            try { await Task.Delay(Timeout.Infinite, ct); } catch (OperationCanceledException) { }
            return FakeLauncher.Done(RunEnd.Interrupted, exit: null, reason: "interrupted: the core stopped while this run was running");
        };
        var runner = Runner();
        var start = runner.Start(script.Id, "trigger:4", null);
        await started.Task.WaitAsync(Ct);
        await runner.StopAsync();
        Assert.Equal(ScriptRunStatus.Running, _store.Run(start.RunId!.Value)!.Status);
    }

    [Fact]
    public async Task FolderFiresThatWaitedWhenTheAppClosed_RunAtTheNextStart()
    {
        var script = await Script("logger");
        var started = new TaskCompletionSource();
        _launcher.Run = async (_, ct) =>
        {
            started.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, ct); } catch (OperationCanceledException) { }
            return FakeLauncher.Done(RunEnd.Interrupted, exit: null, reason: "interrupted");
        };
        var closing = Runner();
        closing.FireScript(Member(script), "trigger:4", ScriptPayloads.FolderChange(@"C:\p", ["a.jpg"], [], []), queueWhileBusy: true);
        await started.Task.WaitAsync(Ct);
        Assert.Equal("queued", closing.FireScript(Member(script), "trigger:4", ScriptPayloads.FolderChange(@"C:\p", ["b.jpg"], [], []), queueWhileBusy: true).Outcome);
        Assert.Equal("queued", closing.FireScript(Member(script), "trigger:4", ScriptPayloads.FolderChange(@"C:\p", ["c.jpg"], [], []), queueWhileBusy: true).Outcome);
        await closing.StopAsync();
        Assert.NotNull(_store.FolderQueue(script.Id));

        // The next start: the cut-off run starts again, and the waiting changes follow as one run.
        var added = new List<string[]>();
        _launcher.Run = async (request, _) =>
        {
            var trigger = (await Ask(request, "run.start"))["trigger"]!;
            lock (added) added.Add([.. trigger["added"]!.AsArray().Select(n => n!.GetValue<string>())]);
            return FakeLauncher.Done(RunEnd.Completed);
        };
        var next = Runner();
        next.ResumeInterrupted();
        await next.WhenIdleAsync();
        Assert.Equal([["a.jpg"], ["b.jpg", "c.jpg"]], added);
        Assert.Null(_store.FolderQueue(script.Id));
        Assert.Empty(_store.UsesWithFolderQueue());
    }

    [Fact]
    public async Task ThreeFailuresInARow_OpenOneDecision_AndASuccessStartsTheCountAgain()
    {
        var script = await Script("logger");
        var decisions = new FakeDecisions();
        var runner = Runner();
        runner.Decisions = decisions;
        _launcher.Run = (_, _) => Task.FromResult(FakeLauncher.Done(RunEnd.Failed, exit: 2));
        for (var i = 0; i < 4; i++)
        {
            runner.Start(script.Id, "trigger:1", null);
            await runner.WhenIdleAsync();
        }
        var asked = Assert.Single(decisions.Asked);
        Assert.Equal((script.MemberId, "The script logger failed 3 times in a row"), (asked.Member, asked.Summary));
        Assert.Equal(decisions.Seq, _store.FailureDecision(script.Id));

        // A failed run from the designer neither counts nor asks.
        runner.Start(script.Id, "person", null, new ScriptRunOptions(Working: true));
        await runner.WhenIdleAsync();
        Assert.Single(decisions.Asked);

        _launcher.Run = (_, _) => Task.FromResult(FakeLauncher.Done(RunEnd.Completed));
        runner.Start(script.Id, "trigger:1", null);
        await runner.WhenIdleAsync();
        Assert.Null(_store.FailureDecision(script.Id));
    }

    [Fact]
    public async Task TheRunnerIsTheBussSeam_ForAScriptsMember_AndForNoOtherMember()
    {
        var script = await Script("logger");
        var runner = Runner();
        Assert.True(runner.IsScriptMember(script.MemberId));
        Assert.False(runner.IsScriptMember(12345));
        Assert.Equal("fired", runner.FireScript(Member(script), "trigger:1", ScriptPayloads.TriggerFired(1, "every", DateTimeOffset.UnixEpoch)).Outcome);
        await runner.WhenIdleAsync();
        Assert.Equal("trigger", ScriptRunner.TriggerInput(new JsonObject { ["x"] = 1 })["kind"]!.GetValue<string>());
        Assert.Equal("event", ScriptRunner.TriggerInput(ScriptPayloads.EventItem("mail", []))["kind"]!.GetValue<string>());
    }

    [Fact]
    public async Task ARunHasItsMembersCloneOfTheTeamsRepositories_AndItsCommitsAreBroughtBack()
    {
        var script = await Script("build-check");
        var steps = new List<string>();
        var repos = new FakeRepos(steps);
        _launcher.Run = (_, _) => { lock (steps) steps.Add("run"); return Task.FromResult(FakeLauncher.Done(RunEnd.Completed)); };
        var runner = Runner();
        runner.Repos = repos;

        var ok = runner.Start(script.Id, "trigger:1", null);
        await runner.WhenIdleAsync();
        Assert.Equal(["prepare build-check", "run", "bring back build-check"], steps);
        Assert.Equal(ScriptRunStatus.Succeeded, _store.Run(ok.RunId!.Value)!.Status);

        // Work that could not be brought in fails a run that otherwise succeeded, and says so in its log.
        repos.NotBroughtIn = "the member's branch has diverged";
        var kept = runner.Start(script.Id, "trigger:1", null);
        await runner.WhenIdleAsync();
        var run = _store.Run(kept.RunId!.Value)!;
        Assert.Equal((ScriptRunStatus.Failed, "its branch was not brought into the team repository: the member's branch has diverged"), (run.Status, run.Reason));
        Assert.Contains("[yawble] the script's branch was not brought into the team repository: the member's branch has diverged", run.Log);

        // A clone that cannot be made ready: the run fails with the reason and nothing is launched or brought back.
        steps.Clear();
        repos.NotBroughtIn = null;
        repos.CannotPrepare = new GitException("the team repository is locked");
        var none = runner.Start(script.Id, "trigger:1", null);
        await runner.WhenIdleAsync();
        Assert.Equal((ScriptRunStatus.Failed, "the run could not be prepared: the team repository is locked"), (_store.Run(none.RunId!.Value)!.Status, _store.Run(none.RunId.Value)!.Reason));
        Assert.Equal(["prepare build-check"], steps);

        // A launch that never started (no Node.js) has nothing to bring back.
        steps.Clear();
        repos.CannotPrepare = null;
        _launcher.Run = (_, _) => Task.FromResult(FakeLauncher.Done(RunEnd.StartFailed, exit: null, reason: NodeProgram.MissingMessage));
        runner.Start(script.Id, "trigger:1", null);
        await runner.WhenIdleAsync();
        Assert.Equal(["prepare build-check"], steps);
    }

    [Fact]
    public async Task AStartOfAKindTheScriptDoesNotAccept_FailsWithThatReason_ThePersonsOwnRunAlwaysGoes()
    {
        var script = await Script("logger", saved: false);
        var manifest = ScriptManifest.New("logger", "") with { Triggers = ["folder", "tell"] };
        _folders.Write("logger", ScriptManifest.File, manifest.ToJson());
        _store.Saved(script.ScriptId, await _folders.SaveAsync("logger", new ScriptSaver("person", "test"), Ct));
        var runner = Runner();

        var every = runner.Start(script.Id, "trigger:4", new JsonObject { ["kind"] = "every" });
        var agent = runner.Start(script.Id, "agent:Tester", new JsonObject { ["kind"] = "agent" });
        await runner.WhenIdleAsync();
        Assert.Equal((ScriptRunStatus.Failed, "logger does not accept a start by every: its script.json accepts folder, tell"),
            (_store.Run(every.RunId!.Value)!.Status, _store.Run(every.RunId.Value)!.Reason));
        Assert.Equal(ScriptRunStatus.Skipped, _store.Run(agent.RunId!.Value)!.Status); // the first was still going
        Assert.Empty(_launcher.Requests);

        foreach (var (by, input) in new[] { ("trigger:4", new JsonObject { ["kind"] = "folder" }), ("tell", new JsonObject { ["kind"] = "tell" }), ("person", new JsonObject { ["kind"] = "person" }) })
        {
            var ok = runner.Start(script.Id, by, input);
            await runner.WhenIdleAsync();
            Assert.Equal(ScriptRunStatus.Succeeded, _store.Run(ok.RunId!.Value)!.Status);
        }
        Assert.Equal(["tell", "agent", "folder", null, null],
            new[] { ("tell", "x"), ("agent:Dev", "agent"), ("trigger:1", "folder"), ("trigger:1", "odd"), ("concierge", "every") }
                .Select(p => ScriptRunner.StartKind(p.Item1, new JsonObject { ["kind"] = p.Item2 })));
    }

    // ------------------------------------------------------------------ fakes

    private sealed class FakeRepos(List<string> steps) : IScriptRepos
    {
        public string? NotBroughtIn { get; set; }
        public Exception? CannotPrepare { get; set; }

        public Task PrepareAsync(ScriptUse script, CancellationToken ct)
        {
            lock (steps) steps.Add("prepare " + script.Key);
            return CannotPrepare is { } e ? Task.FromException(e) : Task.CompletedTask;
        }

        public Task<string?> BringBackAsync(ScriptUse script, CancellationToken ct)
        {
            lock (steps) steps.Add("bring back " + script.Key);
            return Task.FromResult(NotBroughtIn);
        }
    }

    private sealed class FakeLauncher : IScriptLauncher
    {
        public Func<LaunchRequest, CancellationToken, Task<LaunchOutcome>> Run { get; set; } = (_, _) => Task.FromResult(Done(RunEnd.Completed));
        public List<LaunchRequest> Requests { get; } = [];

        public static LaunchOutcome Done(RunEnd end, int? exit = 0, string? reason = null) =>
            new("r-test", end, reason, exit is null ? null : new SupervisedExit(end, exit, false, TimeSpan.Zero, null, false), []);

        public Task<LaunchOutcome> RunAsync(LaunchRequest request, CancellationToken ct)
        {
            lock (Requests) Requests.Add(request);
            return Run(request, ct);
        }

        public bool Stop(string runKey) => false;
    }

    /// <summary>A tell that waits for a while, marked as waiting.</summary>
    private sealed class WaitingCalls(TimeSpan wait) : IScriptCalls
    {
        public bool Knows(string method) => method == "tell";

        public async Task<JsonNode?> CallAsync(ScriptRunContext run, string method, JsonObject args, IScriptWaits waits, CancellationToken ct)
        {
            using (waits.Waiting()) await Task.Delay(wait, ct);
            return JsonValue.Create("done");
        }
    }

    private sealed class FakeDecisions : IScriptDecisions
    {
        public long Seq => 77;
        public List<(long Member, string Summary)> Asked { get; } = [];

        public Task<long?> OpenFailureDecisionAsync(long memberId, string summary, string details, CancellationToken ct)
        {
            Asked.Add((memberId, summary));
            return Task.FromResult<long?>(Seq);
        }
    }
}
