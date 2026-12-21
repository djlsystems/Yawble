using System.Text.Json.Nodes;
using Xunit;
using Yawble.Core.Ipc;
using Yawble.Core.Link;

namespace Yawble.Core.Tests.Link;

/// <summary>
/// The run handler behind the delivery: each setting (Run and tell me, Ask me first yes / no / no answer, Never) and the
/// lock with the real handler; steps in order through the calls as the requester, stopping at the first failure; the
/// rules checked before a step (method name, params and summary limits, order, the undo's own) failing as step_failed
/// with nothing run; a cancel before a step and after; which steps can be undone and undoUntil; the journal and the
/// Activity lines; and a yawble-agent task's launch (arguments, YAWBLE_INSTANCE_ID) through a stand-in binary.
/// </summary>
public class OrgRunHandlerTests
{
    private const string User = "rené@example.com";

    [Fact]
    public async Task RunAndTellMe_RunsEachStepInOrder_AsTheRequester_AndReportsWhatCanBeUndone()
    {
        using var g = new OrgRunRig();
        await g.R.PinAsync();
        var id = FakeOrgKeys.NewBundleId();
        var result = await g.SendAsync(g.RunOf(id,
            OrgRunRig.Set(1, "storageSense", "on"),
            OrgRunRig.Step(2, "teams.list"),
            OrgRunRig.Step(3, "teams.archive", undo: new JsonObject { ["method"] = "teams.restore", ["params"] = new JsonObject { ["id"] = "t1" } }),
            OrgRunRig.Step(4, "terminal.run", undo: new JsonObject { ["method"] = "terminal.run", ["params"] = new JsonObject() })), id);

        Assert.Equal(["running"], g.R.Acks(id));
        Assert.Equal(["settings.set", "teams.list", "teams.archive", "terminal.run"], g.Calls.Methods);
        Assert.All(g.Calls.Calls, c => Assert.Equal(User, c.User));
        Assert.Equal([$"{id}.1", $"{id}.2", $"{id}.3", $"{id}.4"], g.Calls.Calls.Select(c => c.ActionId));
        Assert.Equal(("done", true, 4), ((string)result["status"]!, (bool)result["ok"]!, (int)result["stepReached"]!));
        Assert.Equal("4 steps done", (string)result["summary"]!);
        // Undoable: journalled here (1), a declared undo (3); not a plain call (2), never terminal.run (4).
        Assert.Equal([true, false, true, false], result["steps"]!.AsArray().Select(s => (bool)s!["undoable"]!));
        Assert.All(result["steps"]!.AsArray(), s => Assert.Null(s!["error"]));
        Assert.Equal(ActionKeyTrust.Stamp(ActionsRig.Start + OrgUndoJournal.KeptFor), (string)result["undoUntil"]!);

        var e1 = g.Journal.Get(id, 1)!;
        Assert.Equal(("settings.set", true), (e1.Method, e1.HasBefore));
        Assert.Null(e1.Before);
        Assert.Equal(OrgUndoJournal.Hash(JsonValue.Create("on")), e1.AfterHash);
        Assert.Equal(ActionsRig.Start + OrgUndoJournal.KeptFor, e1.Until);
        Assert.Equal("teams.restore", (string)g.Journal.Get(id, 3)!.Undo!["method"]!);
        Assert.False(g.Journal.Get(id, 4)!.Undoable);

        var activity = g.R.Client.ToJson()["activity"]!.AsArray().Select(a => (string)a!["text"]!).ToList();
        Assert.Contains("Step 1 (Step 1 summary): done", activity);
        Assert.Contains("Step 4 (Step 4 summary): done (cannot be undone)", activity);
        Assert.Contains(OrgRunHandler.UndoAvailable, activity);
        var undoLine = g.R.Client.ToJson()["activity"]!.AsArray().Single(a => (string)a!["text"]! == OrgRunHandler.UndoAvailable)!;
        Assert.Equal(ActionKeyTrust.Stamp(ActionsRig.Start + OrgUndoJournal.KeptFor), (string)undoLine["undoUntil"]!);
        Assert.Equal("\"Clean up\": done (4 steps done)", activity[^1]);
        var detail = g.R.Client.ToJson()["activity"]!.AsArray().First(a => ((string)a!["text"]!).StartsWith("Step 2", StringComparison.Ordinal))!["detail"];
        Assert.Contains("teams.list", (string)detail!);
    }

    [Fact]
    public async Task NothingUndoable_HasNoUndoUntil_AndSaysSo()
    {
        using var g = new OrgRunRig();
        await g.R.PinAsync();
        var id = FakeOrgKeys.NewBundleId();
        var result = await g.SendAsync(g.RunOf(id, OrgRunRig.Step(1, "teams.list")), id);
        Assert.Equal("done", (string)result["status"]!);
        Assert.Null(result["undoUntil"]);
        Assert.Equal("1 step done", (string)result["summary"]!);
        Assert.Contains("Cannot be undone", g.R.Client.ToJson()["activity"]!.AsArray().Select(a => (string)a!["text"]!));
    }

    [Fact]
    public async Task AFailingStep_StopsTheBundle_StepFailed_AndTheStepsAfterItDoNotRun()
    {
        using var g = new OrgRunRig();
        await g.R.PinAsync();
        g.Calls.Refuse["teams.archive"] = new RpcException("remote_refused", "Teams is not allowed from the cloud on this computer");
        var id = FakeOrgKeys.NewBundleId();
        var result = await g.SendAsync(g.RunOf(id, OrgRunRig.Set(1, "a", "1"), OrgRunRig.Step(2, "teams.archive"), OrgRunRig.Step(3, "teams.list")), id);
        Assert.Equal(("failed", "step_failed", 2, false), ((string)result["status"]!, (string)result["code"]!, (int)result["stepReached"]!, (bool)result["ok"]!));
        Assert.Equal(["settings.set", "teams.archive"], g.Calls.Methods);
        var steps = result["steps"]!.AsArray();
        Assert.Equal(2, steps.Count);
        Assert.True((bool)steps[0]!["ok"]! && (bool)steps[0]!["undoable"]!);
        Assert.Equal(("remote_refused", "Teams is not allowed from the cloud on this computer"), ((string)steps[1]!["error"]!["code"]!, (string)steps[1]!["error"]!["message"]!));
        Assert.Equal("Step 2 failed: Teams is not allowed from the cloud on this computer", (string)result["summary"]!);
        // Step 1 ran and can still be undone by the organization.
        Assert.Equal(ActionKeyTrust.Stamp(ActionsRig.Start + OrgUndoJournal.KeptFor), (string)result["undoUntil"]!);
        Assert.Null(g.Journal.Get(id, 2));
    }

    public static TheoryData<string, JsonObject> BadSteps()
    {
        var data = new TheoryData<string, JsonObject>
        {
            { "its method name is not a valid method name", OrgRunRig.Step(1, "teams..list") },
            { "its method name is not a valid method name", OrgRunRig.Step(1, "1teams.list") },
            { "its method name is not a valid method name", OrgRunRig.Step(1, "a.b.c.d.e") },
            { "its method name is not a valid method name", OrgRunRig.Step(1, "teams.list ") },
            { "its method name is not a valid method name", OrgRunRig.Step(1, "teams.lİst") },
            { "its method name is longer than 80 characters", OrgRunRig.Step(1, "a" + new string('b', 80)) },
            { "its params are longer than 64000 characters", OrgRunRig.Step(1, "teams.list", new JsonObject { ["x"] = new string('y', 64_000 - 8 + 1) }) },
            // Escapes count as the cloud counts them: a newline is 2, a control character 6.
            { "its params are longer than 64000 characters", OrgRunRig.Step(1, "teams.list", new JsonObject { ["x"] = new string('\n', 32_000) }) },
            { "its summary is longer than 500 characters", OrgRunRig.Step(1, "teams.list", summary: new string('s', 501)) },
            { "it has no summary", OrgRunRig.Step(1, "teams.list", summary: "   ") },
            { "it is numbered 2 in place 1", OrgRunRig.Step(2, "teams.list") },
            { "its undo: the method name is not a valid method name", OrgRunRig.Step(1, "teams.list", undo: new JsonObject { ["method"] = "x y", ["params"] = new JsonObject() }) },
            { "its undo's params are longer than 64000 characters", OrgRunRig.Step(1, "teams.list", undo: new JsonObject { ["method"] = "x.y", ["params"] = new JsonObject { ["x"] = new string('y', 64_000) } }) },
        };
        return data;
    }

    [Theory]
    [MemberData(nameof(BadSteps))]
    public async Task AStepThatBreaksARule_RunsNothing_AndFailsAsStepFailed(string why, JsonObject bad)
    {
        using var g = new OrgRunRig();
        await g.R.PinAsync();
        var id = FakeOrgKeys.NewBundleId();
        var result = await g.SendAsync(g.RunOf(id, bad), id);
        Assert.Equal(("failed", "step_failed", 0), ((string)result["status"]!, (string)result["code"]!, (int)result["stepReached"]!));
        Assert.Empty(g.Calls.Methods);
        var error = result["steps"]!.AsArray().Single()!["error"]!;
        Assert.Equal(("bad_step", $"This step was not run: {why}"), ((string)error["code"]!, (string)error["message"]!));
        Assert.Equal(0, g.Journal.Count);
    }

    [Fact]
    public async Task ABadStepAfterGoodOnes_StopsThere()
    {
        using var g = new OrgRunRig();
        await g.R.PinAsync();
        var id = FakeOrgKeys.NewBundleId();
        var result = await g.SendAsync(g.RunOf(id, OrgRunRig.Step(1, "teams.list"), OrgRunRig.Step(2, "bad method"), OrgRunRig.Step(3, "teams.list")), id);
        Assert.Equal(("failed", 1), ((string)result["status"]!, (int)result["stepReached"]!));
        Assert.Equal(["teams.list"], g.Calls.Methods);
        Assert.Equal("bad_step", (string)result["steps"]![1]!["error"]!["code"]!);
    }

    [Fact]
    public async Task TheLimitsThemselves_Pass()
    {
        using var g = new OrgRunRig();
        await g.R.PinAsync();
        var id = FakeOrgKeys.NewBundleId();
        // {"x":"…"} is 8 characters around the text: 64 000 exactly.
        var at = OrgRunRig.Step(1, "a" + new string('b', 79), new JsonObject { ["x"] = new string('y', 64_000 - 8) }, summary: new string('s', 500));
        Assert.Equal(64_000, OrgStepRules.JsonLength(at["params"]));
        var four = OrgRunRig.Step(2, "A1.b_2.c.D", undo: new JsonObject { ["method"] = "x.y", ["params"] = new JsonObject { ["x"] = new string('y', 64_000 - 8) } });
        var result = await g.SendAsync(g.RunOf(id, at, four), id);
        Assert.Equal("done", (string)result["status"]!);
        Assert.Equal(2, g.Calls.Methods.Length);
    }

    [Fact]
    public void ThePrediction_IsTheClouds_OnlyAgentRunWithoutAnUndo_NeverTerminalRun()
    {
        Assert.Equal([OrgUndoMethods.AgentTask], OrgUndoMethods.Predicted.Order(StringComparer.Ordinal));
        JsonObject S(string method, bool undo = false) =>
            OrgRunRig.Step(1, method, undo: undo ? new JsonObject { ["method"] = "x.y", ["params"] = new JsonObject() } : null);
        Assert.True(OrgUndoMethods.Predict(S("agent.run")));
        Assert.False(OrgUndoMethods.Predict(S("settings.set")));
        Assert.False(OrgUndoMethods.Predict(S("files.write")));
        Assert.True(OrgUndoMethods.Predict(S("settings.set", undo: true)));
        Assert.False(OrgUndoMethods.Predict(S("terminal.run", undo: true)));
        Assert.False(OrgUndoMethods.Predict(S("Agent.Run")));
    }

    [Fact]
    public async Task AskMeFirst_RunsNothingUntilYes_NotNowDeclines_AndNoAnswerExpires()
    {
        using var g = new OrgRunRig(setting: OrgActionsSetting.AskFirst);
        await g.R.PinAsync();
        var yes = FakeOrgKeys.NewBundleId();
        await g.R.Handle(g.RunOf(yes, OrgRunRig.Set(1, "k", "v"),
            OrgRunRig.Step(2, "teams.list", undo: new JsonObject { ["method"] = "teams.list", ["params"] = new JsonObject() })));
        Assert.Equal(["asking"], g.R.Acks(yes));
        Assert.Empty(g.Calls.Methods);
        var asking = g.R.Client.ToJson()["asking"]!.AsArray().Single()!;
        // The prompt's prediction is the cloud's: a declared undo (2); settings.set without one is not predicted (1).
        Assert.Equal([2], asking["undoable"]!.AsArray().Select(n => (int)n!));
        await g.R.Client.AnswerAsync(yes, run: true);
        await g.R.Client.IdleAsync();
        Assert.Equal(["settings.set", "teams.list"], g.Calls.Methods);
        Assert.Equal("done", (string)g.R.Result(yes)["status"]!);

        var no = FakeOrgKeys.NewBundleId();
        await g.R.Handle(g.RunOf(no, OrgRunRig.Step(1, "teams.archive")));
        await g.R.Client.AnswerAsync(no, run: false);
        await g.R.Client.IdleAsync();
        Assert.Equal("declined", g.R.Code(no));

        var late = FakeOrgKeys.NewBundleId();
        await g.R.Handle(g.RunOf(late, OrgRunRig.Step(1, "teams.archive")));
        g.R.Clock.Advance(TimeSpan.FromHours(73));
        g.R.Client.Sweep();
        for (var i = 0; i < 200 && g.R.Of("action.result", late).Length == 0; i++) await Task.Delay(20, TestContext.Current.CancellationToken);
        Assert.Equal("expired", g.R.Code(late));
        Assert.Equal(["settings.set", "teams.list"], g.Calls.Methods);
    }

    [Fact]
    public async Task Never_RunsNothing_ButALockRunsAndTellsWhateverWasChosen()
    {
        using var g = new OrgRunRig(setting: OrgActionsSetting.Never);
        await g.R.PinAsync();
        var off = FakeOrgKeys.NewBundleId();
        await g.R.Handle(g.RunOf(off, OrgRunRig.Step(1, "teams.list")));
        Assert.Equal("disabled", g.R.Code(off));
        Assert.Empty(g.Calls.Methods);

        g.R.Store.SetLock(true, "Acme (version 7)");
        var locked = FakeOrgKeys.NewBundleId();
        var result = await g.SendAsync(g.RunOf(locked, OrgRunRig.Step(1, "teams.list")), locked);
        Assert.Equal(["running"], g.R.Acks(locked));
        Assert.Equal("done", (string)result["status"]!);
        Assert.Equal(["teams.list"], g.Calls.Methods);
    }

    [Fact]
    public async Task ACancelBeforeAStepStarted_StopsTheBundle_AfterwardsItIsIgnored()
    {
        using var g = new OrgRunRig();
        await g.R.PinAsync();
        g.Calls.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = FakeOrgKeys.NewBundleId();
        var second = FakeOrgKeys.NewBundleId();
        await g.R.Handle(g.RunOf(first, OrgRunRig.Step(1, "teams.list"), OrgRunRig.Step(2, "teams.list")));
        await g.Calls.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        // The second waits behind the first: none of its steps has started.
        await g.R.Handle(g.RunOf(second, OrgRunRig.Step(1, "teams.archive")));
        await g.R.Handle(new JsonObject { ["type"] = "action.cancel", ["bundleId"] = second });
        // The first has started a step: its cancel is ignored.
        await g.R.Handle(new JsonObject { ["type"] = "action.cancel", ["bundleId"] = first });
        g.Calls.Gate.SetResult();
        await g.R.Client.IdleAsync();
        Assert.Equal("cancelled", (string)g.R.Result(second)["status"]!);
        Assert.Single(g.R.Of("action.result", second));
        Assert.Equal("done", (string)g.R.Result(first)["status"]!);
        Assert.Equal(["teams.list", "teams.list"], g.Calls.Methods);
    }

    [Fact]
    public async Task AnAgentTask_LaunchesYawbleAgent_WithItsAllowList_ActionId_Journal_AndTheInstance()
    {
        var dir = Path.Combine(TestTemp.Root, "yawble-orgagent-" + Guid.NewGuid().ToString("N")[..8]);
        var exe = FakeAgentBinary.Make(dir);
        var work = Directory.CreateDirectory(Path.Combine(dir, "work")).FullName;
        var agent = new YawbleAgentSteps(() => exe, () => ActionsRig.Instance) { Environment = env => { env["FAKE_RUN_EXIT"] = "0"; return null; } };
        using var g = new OrgRunRig(agent: agent);
        await g.R.PinAsync();
        var id = FakeOrgKeys.NewBundleId();
        var result = await g.SendAsync(g.RunOf(id, OrgRunRig.Step(1, "agent.run", new JsonObject
        {
            ["prompt"] = "Tidy the docs folder", ["allowTools"] = new JsonArray("read", "write", "edit"), ["folder"] = work,
        })), id);
        Assert.Equal("done", (string)result["status"]!);
        Assert.True((bool)result["steps"]![0]!["undoable"]!);
        // The stand-in writes its command line as it got it (a cmd script keeps the quotes of the prompt; sh drops them).
        Assert.Equal(
            $"--no-update-check --output-format stream-json --allow-tools read,write,edit --action-id {id}.1 --journal -p Tidy the docs folder",
            FakeAgentBinary.Read(dir, "args.txt").Replace("\"", "", StringComparison.Ordinal));
        Assert.Equal(ActionsRig.Instance, FakeAgentBinary.Read(dir, "instance.txt"));
        Assert.Equal(Path.GetFullPath(work).TrimEnd(Path.DirectorySeparatorChar), FakeAgentBinary.Read(dir, "cwd.txt").TrimEnd(Path.DirectorySeparatorChar));
        var entry = g.Journal.Get(id, 1)!;
        Assert.True(entry.Agent && entry.Undoable);
        Assert.Contains("Edited 2 files", (string)g.R.Client.ToJson()["activity"]!.AsArray().First(a => ((string)a!["text"]!).StartsWith("Step 1", StringComparison.Ordinal))!["detail"]!);
    }

    [Fact]
    public async Task AnAgentTaskThatFails_OrIsNotInstalled_FailsTheStep()
    {
        var dir = Path.Combine(TestTemp.Root, "yawble-orgagent-" + Guid.NewGuid().ToString("N")[..8]);
        var exe = FakeAgentBinary.Make(dir);
        var agent = new YawbleAgentSteps(() => exe, () => ActionsRig.Instance) { Environment = env => { env["FAKE_RUN_EXIT"] = "2"; return null; } };
        using var g = new OrgRunRig(agent: agent);
        await g.R.PinAsync();
        var id = FakeOrgKeys.NewBundleId();
        var result = await g.SendAsync(g.RunOf(id, OrgRunRig.Step(1, "agent.run", new JsonObject { ["prompt"] = "Tidy" })), id);
        Assert.Equal(("failed", "agent_failed", "Edited 2 files"), ((string)result["status"]!, (string)result["steps"]![0]!["error"]!["code"]!, (string)result["steps"]![0]!["error"]!["message"]!));
        Assert.Equal(0, g.Journal.Count);

        var missing = new YawbleAgentSteps(() => Path.Combine(dir, "nope.exe"), () => ActionsRig.Instance);
        var o = await missing.RunAsync("ab_x.1", new OrgAgentTask("x", [], null), TestContext.Current.CancellationToken);
        Assert.Equal((-1, "Yawble Agent is not installed on this computer"), (o.ExitCode, o.Summary));
    }

    public static TheoryData<string, JsonObject> BadAgentParams() => new()
    {
        { "agent.run needs a prompt", new JsonObject() },
        { "agent.run needs a prompt", new JsonObject { ["prompt"] = "  " } },
        { "agent.run's prompt is longer than 20000 characters", new JsonObject { ["prompt"] = new string('p', 20_001) } },
        { "agent.run's allowTools holds a name that is not a tool name", new JsonObject { ["prompt"] = "x", ["allowTools"] = new JsonArray("read", "--yolo x") } },
        { "agent.run's allowTools is a list of at most 50 tool names", new JsonObject { ["prompt"] = "x", ["allowTools"] = "read" } },
        { "agent.run's folder is not an absolute path", new JsonObject { ["prompt"] = "x", ["folder"] = "docs" } },
    };

    [Theory]
    [MemberData(nameof(BadAgentParams))]
    public async Task AnAgentTaskWithBadParams_LaunchesNothing(string why, JsonObject p)
    {
        using var g = new OrgRunRig();
        await g.R.PinAsync();
        var id = FakeOrgKeys.NewBundleId();
        var result = await g.SendAsync(g.RunOf(id, OrgRunRig.Step(1, "agent.run", p)), id);
        Assert.Equal(("failed", "bad_step", why), ((string)result["status"]!, (string)result["steps"]![0]!["error"]!["code"]!, (string)result["steps"]![0]!["error"]!["message"]!));
        Assert.Empty(g.FakeAgent.Runs);
    }

    [Fact]
    public async Task TheCloudLinksStepCalls_RunAsTheRequesterWithFullAccess_CheckedAndAudited()
    {
        var dir = Directory.CreateDirectory(Path.Combine(TestTemp.Root, "yawble-orgcall-" + Guid.NewGuid().ToString("N")[..8])).FullName;
        Yawble.Core.Provenance.Actor? seen = null;
        var dispatched = new List<string>();
        await using var link = new CloudLink(dir, (method, _, _) =>
        {
            seen = Yawble.Core.Provenance.Actor.Current;
            dispatched.Add(method);
            return Task.FromResult<JsonNode?>(new JsonObject { ["product"] = "Yawble" });
        }, new Yawble.Core.Ui.AppEvents());
        IOrgStepCalls calls = link;
        var answer = await calls.CallAsync("core.getInfo", new JsonObject(), User, "ab_x.1", TestContext.Current.CancellationToken);
        Assert.Equal("Yawble", (string)answer!["product"]!);
        Assert.Equal((User, "full", CloudLink.OrgActionSession), (seen!.User, seen.Access, seen.Session));
        var refused = await Assert.ThrowsAsync<RpcException>(() => calls.CallAsync("device.enroll", new JsonObject(), User, "ab_x.2", TestContext.Current.CancellationToken));
        Assert.Equal("remote_refused", refused.Code);
        Assert.Equal(["core.getInfo"], dispatched);
        var audit = File.ReadAllText(link.AuditFile);
        Assert.Contains("core.getInfo\torg action ab_x.1: done", audit);
        Assert.Contains("device.enroll\torg action ab_x.2: refused:", audit);
    }

    /// <summary>A step call that does not stop when cancelled: it waits for the test, then succeeds.</summary>
    private sealed class StubbornCalls : IOrgStepCalls
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<JsonNode?> CallAsync(string method, JsonObject parameters, string user, string actionId, CancellationToken ct)
        {
            Entered.TrySetResult();
            await Release.Task;
            return new JsonObject { ["ok"] = true };
        }
    }

    [Fact]
    public async Task AStepThatEndsAfterADetach_IsNotJournalled_AndTheBundleReportsNothing()
    {
        using var g = new OrgRunRig();
        var calls = new StubbornCalls();
        g.R.Client.SetHandler(OrgActionKind.Run, new OrgRunHandler(g.R.Client, calls, g.Journal, g.Agent));
        await g.R.PinAsync();
        var id = FakeOrgKeys.NewBundleId();
        await g.R.Handle(g.RunOf(id, OrgRunRig.Step(1, "teams.archive",
            undo: new JsonObject { ["method"] = "teams.restore", ["params"] = new JsonObject { ["id"] = "t1" } })));
        await calls.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        g.R.Client.Disconnected();
        g.R.Store.Forget();
        g.R.Connect();
        calls.Release.SetResult();
        await g.R.Client.IdleAsync();

        Assert.Equal(0, g.Journal.Count);
        Assert.Null(g.Journal.Get(id, 1));
        lock (g.R.Store.Gate) Assert.Empty(g.R.Store.Data.Results);
        Assert.Empty(g.R.Of("action.result", id));
    }

    [Fact]
    public void TheJournal_KeepsNothingAddedWithAnEpochFromBeforeADetach()
    {
        using var g = new OrgRunRig();
        var before = g.Journal.Epoch;
        g.R.Store.Forget();
        g.Journal.Add(new OrgUndoEntry { BundleId = "ab_x", N = 1, Method = "teams.list", Params = new JsonObject(), Ran = ActionsRig.Start }, before);
        Assert.Equal(0, g.Journal.Count);
        g.Journal.Add(new OrgUndoEntry { BundleId = "ab_x", N = 1, Method = "teams.list", Params = new JsonObject(), Ran = ActionsRig.Start }, g.Journal.Epoch);
        Assert.Equal(1, g.Journal.Count);
    }

    [Fact]
    public void TheLaunchArguments_PutThePromptLast_AfterTheFlags()
    {
        var args = YawbleAgentSteps.RunArguments("ab_x.3", new OrgAgentTask("--yolo", ["read"], null));
        Assert.Equal(["--no-update-check", "--output-format", "stream-json", "--allow-tools", "read", "--action-id", "ab_x.3", "--journal", "-p", "--yolo"], args);
        Assert.Equal(["undo", "--action", "ab_x.3"], YawbleAgentSteps.UndoArguments("ab_x.3"));
    }
}
