using System.Text.Json.Nodes;
using Xunit;
using Yawble.Core.Link;

namespace Yawble.Core.Tests.Link;

/// <summary>
/// The undo journal and the rollback handler: a run then its rollback puts the state back (journal round trip, also
/// after a restart); a state changed since stops with changed_since and touches nothing; an entry past its 30 days (or
/// missing) stops with undo_unavailable; the journal prunes after 30 days and a detach forgets it; steps are undone in
/// the bundle's reverse order and the first stop leaves the rest; a declared undo is called as a step; a yawble-agent
/// step goes through yawble-agent undo, whose exit codes 0 / 3 / 4 a stand-in binary gives.
/// </summary>
public class OrgRollbackTests
{
    private static async Task<(OrgRunRig G, string Run)> RanAsync(OrgRunRig g, params JsonObject[] steps)
    {
        await g.R.PinAsync();
        var run = FakeOrgKeys.NewBundleId();
        var result = await g.SendAsync(g.RunOf(run, steps), run);
        Assert.Equal("done", (string)result["status"]!);
        return (g, run);
    }

    [Fact]
    public async Task ARunAndItsRollback_PutTheStateBack_ThroughTheJournal_EvenAfterARestart()
    {
        using var g = new OrgRunRig();
        g.Settings.Set("plan", "balanced");
        var (_, run) = await RanAsync(g, OrgRunRig.Set(1, "plan", "fast"), OrgRunRig.Set(2, "sense", "on"));
        Assert.Equal(("fast", "on"), ((string)g.Settings.Get("plan")!, (string)g.Settings.Get("sense")!));
        Assert.True(File.Exists(Path.Combine(g.R.Dir, OrgUndoJournal.FileName)));

        g.Restart();
        var rb = FakeOrgKeys.NewBundleId();
        var result = await g.SendAsync(g.RollbackOf(rb, run, OrgRunRig.UndoStep(2), OrgRunRig.UndoStep(1)), rb);
        Assert.Equal(("undone", true, 2), ((string)result["status"]!, (bool)result["ok"]!, (int)result["stepReached"]!));
        Assert.Null(result["code"]);
        Assert.Equal([2, 1], result["steps"]!.AsArray().Select(s => (int)s!["n"]!));
        Assert.Equal("balanced", (string)g.Settings.Get("plan")!);
        Assert.Null(g.Settings.Get("sense"));
        Assert.Equal(["sense", "plan"], g.Settings.Restored);
        // Undone once: never again.
        Assert.Null(g.Journal.Get(run, 1));
        Assert.Contains("Undo of \"Clean up\": undone (Undone)", g.R.Client.ToJson()["activity"]!.AsArray().Select(a => (string)a!["text"]!));
    }

    [Fact]
    public async Task AStateChangedSince_StopsWithChangedSince_AndUndoesNothingOfThatStep()
    {
        using var g = new OrgRunRig();
        var (_, run) = await RanAsync(g, OrgRunRig.Set(1, "plan", "fast"), OrgRunRig.Set(2, "sense", "on"), OrgRunRig.Set(3, "log", "yes"));
        g.Settings.Set("sense", "off"); // someone changed it since
        var rb = FakeOrgKeys.NewBundleId();
        var result = await g.SendAsync(g.RollbackOf(rb, run, OrgRunRig.UndoStep(3), OrgRunRig.UndoStep(2), OrgRunRig.UndoStep(1)), rb);
        Assert.Equal(("undo_failed", "changed_since", 2, false), ((string)result["status"]!, (string)result["code"]!, (int)result["stepReached"]!, (bool)result["ok"]!));
        var steps = result["steps"]!.AsArray();
        Assert.Equal([(3, true), (2, false)], steps.Select(s => ((int)s!["n"]!, (bool)s["ok"]!)));
        Assert.Equal("changed_since", (string)steps[1]!["error"]!["code"]!);
        Assert.Equal("Step 2 changed since the action ran: not undone. Step 3 was undone", (string)result["summary"]!);
        Assert.Null(g.Settings.Get("log"));
        Assert.Equal("off", (string)g.Settings.Get("sense")!);
        Assert.Equal("fast", (string)g.Settings.Get("plan")!); // step 1 not attempted
        Assert.Equal(["log"], g.Settings.Restored);
    }

    [Fact]
    public async Task PastThirtyDays_OrNeverJournalled_StopsWithUndoUnavailable()
    {
        using var g = new OrgRunRig();
        var (_, run) = await RanAsync(g, OrgRunRig.Set(1, "plan", "fast"), OrgRunRig.Step(2, "teams.list"));
        // Step 2 is in the journal but cannot be undone; step 5 never ran.
        var rb = FakeOrgKeys.NewBundleId();
        var r1 = await g.SendAsync(g.RollbackOf(rb, run, OrgRunRig.UndoStep(2)), rb);
        Assert.Equal(("undo_failed", "undo_unavailable"), ((string)r1["status"]!, (string)r1["code"]!));
        Assert.Equal("Step 2 not undone: this computer no longer has the undo data for it", (string)r1["summary"]!);
        var rb2 = FakeOrgKeys.NewBundleId();
        Assert.Equal("undo_unavailable", (string)(await g.SendAsync(g.RollbackOf(rb2, run, OrgRunRig.UndoStep(5)), rb2))["code"]!);

        g.R.Clock.Advance(OrgUndoJournal.KeptFor + TimeSpan.FromMinutes(1));
        var rb3 = FakeOrgKeys.NewBundleId();
        var r3 = await g.SendAsync(g.RollbackOf(rb3, run, OrgRunRig.UndoStep(1)), rb3);
        Assert.Equal(("undo_failed", "undo_unavailable", 1), ((string)r3["status"]!, (string)r3["code"]!, (int)r3["stepReached"]!));
        Assert.Equal("fast", (string)g.Settings.Get("plan")!);
        Assert.Empty(g.Settings.Restored);
    }

    [Fact]
    public void TheJournal_PrunesEntriesAfterThirtyDays_AtEveryReadAndWrite_AndOnOpening()
    {
        var dir = Directory.CreateDirectory(Path.Combine(TestTemp.Root, "yawble-orgjournal-" + Guid.NewGuid().ToString("N")[..8])).FullName;
        var clock = new OrgClock(ActionsRig.Start);
        var journal = new OrgUndoJournal(dir, clock);
        journal.Add(new OrgUndoEntry { BundleId = "ab_old", N = 1, Method = "settings.set", Ran = clock.Now, Undoable = true });
        clock.Advance(TimeSpan.FromDays(10));
        journal.Add(new OrgUndoEntry { BundleId = "ab_new", N = 1, Method = "settings.set", Ran = clock.Now, Undoable = true });
        Assert.Equal(2, journal.Count);
        clock.Advance(TimeSpan.FromDays(20)); // the old one is exactly 30 days old: still kept
        Assert.NotNull(journal.Get("ab_old", 1));
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(2, new OrgUndoJournal(dir, new OrgClock(ActionsRig.Start.AddDays(29))).Count);
        var reopened = new OrgUndoJournal(dir, clock);
        Assert.Equal(1, reopened.Count);
        Assert.Null(reopened.Get("ab_old", 1));
        Assert.NotNull(reopened.Get("ab_new", 1));
        clock.Advance(TimeSpan.FromDays(10));
        reopened.Prune();
        Assert.Equal(0, reopened.Count);
        Assert.DoesNotContain("ab_new", File.ReadAllText(Path.Combine(dir, OrgUndoJournal.FileName)));
    }

    [Fact]
    public async Task ADetach_ForgetsTheJournal()
    {
        using var g = new OrgRunRig();
        var (_, run) = await RanAsync(g, OrgRunRig.Set(1, "plan", "fast"));
        Assert.Equal(1, g.Journal.Count);
        g.R.Store.Forget();
        Assert.Equal(0, g.Journal.Count);
        Assert.Null(g.Journal.Get(run, 1));
    }

    [Fact]
    public async Task StepsAreUndoneInTheBundlesReverseOrder_AndAnOrderThatIsNotReverseUndoesNothing()
    {
        using var g = new OrgRunRig();
        var (_, run) = await RanAsync(g, OrgRunRig.Set(1, "a", "1"), OrgRunRig.Set(2, "b", "2"), OrgRunRig.Set(3, "c", "3"));
        var bad = FakeOrgKeys.NewBundleId();
        var r = await g.SendAsync(g.RollbackOf(bad, run, OrgRunRig.UndoStep(1), OrgRunRig.UndoStep(3)), bad);
        Assert.Equal(("undo_failed", "undo_unavailable", 0), ((string)r["status"]!, (string)r["code"]!, (int)r["stepReached"]!));
        Assert.Equal("Nothing was undone: the steps to undo are not in reverse order", (string)r["summary"]!);
        Assert.Empty(g.Settings.Restored);

        var rb = FakeOrgKeys.NewBundleId();
        var ok = await g.SendAsync(g.RollbackOf(rb, run, OrgRunRig.UndoStep(3), OrgRunRig.UndoStep(2), OrgRunRig.UndoStep(1)), rb);
        Assert.Equal("undone", (string)ok["status"]!);
        Assert.Equal(["c", "b", "a"], g.Settings.Restored);
    }

    [Fact]
    public async Task ADeclaredUndo_IsCalledAsAStep_ByTheRollbacksRequester()
    {
        using var g = new OrgRunRig();
        var declared = new JsonObject { ["method"] = "teams.restore", ["params"] = new JsonObject { ["id"] = "t1" } };
        var (_, run) = await RanAsync(g, OrgRunRig.Step(1, "teams.archive", new JsonObject { ["id"] = "t1" }, undo: declared));
        var rb = FakeOrgKeys.NewBundleId();
        var result = await g.SendAsync(g.RollbackOf(rb, run, OrgRunRig.UndoStep(1, (JsonObject)declared.DeepClone())), rb);
        Assert.Equal("undone", (string)result["status"]!);
        var call = g.Calls.Calls.Last();
        Assert.Equal(("teams.restore", "t1", "rené@example.com", $"{rb}.1"), (call.Method, (string)call.Params["id"]!, call.User, call.ActionId));

        // undo null ("restore from your journal") with no before-state: the undo the step declared when it ran.
        var run2 = FakeOrgKeys.NewBundleId();
        await g.SendAsync(g.RunOf(run2, OrgRunRig.Step(1, "teams.archive", new JsonObject { ["id"] = "t2" },
            undo: new JsonObject { ["method"] = "teams.restore", ["params"] = new JsonObject { ["id"] = "t2" } })), run2);
        var rb2 = FakeOrgKeys.NewBundleId();
        Assert.Equal("undone", (string)(await g.SendAsync(g.RollbackOf(rb2, run2, OrgRunRig.UndoStep(1)), rb2))["status"]!);
        Assert.Equal("t2", (string)g.Calls.Calls.Last().Params["id"]!);
    }

    [Theory]
    [InlineData(0, "undone", null)]
    [InlineData(3, "undo_failed", "changed_since")]
    [InlineData(4, "undo_failed", "undo_unavailable")]
    [InlineData(1, "undo_failed", "undo_unavailable")]
    public async Task AnAgentStep_IsUndoneByYawbleAgentUndo_AndItsExitCodeDecides(int exit, string status, string? code)
    {
        var dir = Path.Combine(TestTemp.Root, "yawble-orgagent-" + Guid.NewGuid().ToString("N")[..8]);
        var exe = FakeAgentBinary.Make(dir);
        var agent = new YawbleAgentSteps(() => exe, () => ActionsRig.Instance)
        {
            Environment = env => { env["FAKE_RUN_EXIT"] = "0"; env["FAKE_UNDO_EXIT"] = exit.ToString(System.Globalization.CultureInfo.InvariantCulture); return null; },
        };
        using var g = new OrgRunRig(agent: agent);
        var (_, run) = await RanAsync(g, OrgRunRig.Step(1, "agent.run", new JsonObject { ["prompt"] = "Tidy" }));
        var rb = FakeOrgKeys.NewBundleId();
        var result = await g.SendAsync(g.RollbackOf(rb, run, OrgRunRig.UndoStep(1)), rb);
        Assert.Equal((status, code), ((string)result["status"]!, (string?)result["code"]));
        Assert.Equal($"undo --action {run}.1", FakeAgentBinary.Read(dir, "args.txt"));
        if (exit != 0) Assert.Equal($"Step 1 {(exit == 3 ? "changed since the action ran: not undone" : $"not undone: undo said {exit}")}", (string)result["summary"]!);
        Assert.Equal(exit == 0, g.Journal.Get(run, 1) is null);
    }
}
