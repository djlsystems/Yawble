using System.Text.Json.Nodes;
using Xunit;
using Yawble.Core.Link;
using Yawble.Core.Provenance;
using Yawble.Core.Tasks;

namespace Yawble.Core.Tests.Tasks;

/// <summary>
/// The release setup checklist in Needs you, over a fake host (no host task runs, no git): the check's lines, the entry
/// per team and platform, Check again, the release watcher's setup failure, and the release script's changed line and
/// its update action.
/// </summary>
public class ReleaseSetupChecklistTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string AllOk = """
        ok    gh signed in: yes
        ok    gh can read djlsystems/Yawble's releases: newest v2026.12.01.1
        ok    git: git version 2.47.1
        ok    Node.js 22 or later: v22.11.0
        ok    npm: 10.9.0
        ok    .NET SDK: 10.0.100
        ok    GitHub token: Connection variable GH_TOKEN
        ok    release key: Connection variable LINUX_RELEASE_SIGNING_KEY
        ok    the release key signs, verified with the key the app pins: release-signing.pem
        ok    a display for the smoke check (xvfb-run): xvfb-run
        RESULT: setup ok for linux releases
        """;

    private const string Mixed = """
        ok    gh signed in: yes
        FAIL  notary key: APPLE_NOTARY_KEY and APPLE_NOTARY_KEY_ID not set (the notary key needs APPLE_NOTARY_KEY, APPLE_NOTARY_KEY_ID, APPLE_NOTARY_ISSUER): Add the Connection Release keys (Mac) with fields key, keyId, issuer, githubToken
        ok    git: git version 2.47.1
        FAIL  codesign uses the Developer ID key without a prompt: codesign cannot sign with the Developer ID Application identity (exit 1): errSecInternalComponent
        RESULT: setup has 2 problem(s): notary key; codesign uses the Developer ID key without a prompt
        """;

    [Fact]
    public async Task EveryLineOk_ClosesTheEntry()
    {
        var host = new FakeHost();
        host.Runs.Enqueue(Ran(0, AllOk));
        var list = new ReleaseSetupChecklist(host);
        var changes = 0;
        list.Changed = () => changes++;

        var r = await list.RunCheckAsync("7", "linux", Ct);

        Assert.Equal(ReleaseChecklistResult.Ok, r.State);
        Assert.False(r.Open);
        Assert.Equal(10, r.Lines.Count);
        Assert.All(r.Lines, l => Assert.Equal(ReleaseCheckLine.Ok, l.State));
        Assert.Equal("setup ok for linux releases", r.Result);
        Assert.Empty(list.Entries());
        Assert.Equal(0, list.OpenCount());
        Assert.Single(list.Entries(all: true));
        Assert.True(changes >= 1);
        // It ran the team's check task once, as the checklist's own requester, with the person's approval rules (the host's).
        var call = Assert.Single(host.Calls);
        Assert.Equal((7L, "release-linux-check", "Site/release-setup-check"), (call.TeamId, call.Task, call.Requester));
    }

    [Fact]
    public async Task MixedLines_EachOkShown_AndEachFailMessageAsWritten()
    {
        var host = new FakeHost();
        host.Runs.Enqueue(Ran(ReleaseSetupChecklist.SetupExitCode, Mixed));
        var list = new ReleaseSetupChecklist(host);

        var r = await list.RunCheckAsync("Site", "mac", Ct);

        Assert.Equal(ReleaseChecklistResult.Failing, r.State);
        Assert.True(r.Open);
        Assert.Equal(["ok", "fail", "ok", "fail"], r.Lines.Select(l => l.State));
        Assert.Equal("notary key", r.Lines[1].What);
        Assert.Equal("APPLE_NOTARY_KEY and APPLE_NOTARY_KEY_ID not set (the notary key needs APPLE_NOTARY_KEY, APPLE_NOTARY_KEY_ID, APPLE_NOTARY_ISSUER): Add the Connection Release keys (Mac) with fields key, keyId, issuer, githubToken", r.Lines[1].Text);
        Assert.Equal("codesign uses the Developer ID key without a prompt", r.Lines[3].What);
        Assert.Equal("codesign cannot sign with the Developer ID Application identity (exit 1): errSecInternalComponent", r.Lines[3].Text);
        Assert.Equal("git version 2.47.1", r.Lines[2].Text);
        Assert.All(r.Lines, l => Assert.Null(l.Action));
        var open = Assert.Single(list.Entries());
        Assert.Equal((7L, "Site", "mac", "release-mac-check"), (open.TeamId, open.Team, open.Platform, open.Task));
        Assert.Equal(1, list.OpenCount());
    }

    [Fact]
    public async Task OneEntryPerTeamAndPlatform_UpdatedInPlace()
    {
        var host = new FakeHost();
        host.Runs.Enqueue(Ran(7, Mixed));
        host.Runs.Enqueue(Ran(7, "FAIL  gh signed in: not logged in"));
        host.Runs.Enqueue(Ran(7, "FAIL  git: not found"));
        var list = new ReleaseSetupChecklist(host);

        await list.RunCheckAsync("7", "mac", Ct);
        await list.RunCheckAsync("7", "mac", Ct);
        await list.RunCheckAsync("7", "linux", Ct);

        Assert.Equal(2, list.Entries().Count);
        Assert.Equal("not logged in", Assert.Single(list.Entry(7, "mac")!.Lines).Text);
        Assert.Equal("not found", Assert.Single(list.Entry(7, "linux")!.Lines).Text);
    }

    [Fact]
    public async Task CheckAgain_TurnsAFailIntoOk_AndTheEntryCloses()
    {
        var host = new FakeHost();
        host.Runs.Enqueue(Ran(7, Mixed));
        var list = new ReleaseSetupChecklist(host);
        await list.RunCheckAsync("7", "mac", Ct);
        Assert.Single(list.Entries());

        // Check again answers at once with the entry as checking; the run's result arrives as the entry's change.
        var gate = new TaskCompletionSource<ReleaseCheckRun>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Pending = gate.Task;
        var shown = list.CheckAgain(7, "mac");
        Assert.Equal("mac", shown.Platform);
        await WaitFor(() => host.Calls.Count == 2);
        Assert.Equal(ReleaseChecklistResult.Checking, list.Entry(7, "mac")!.State);
        Assert.True(list.Entry(7, "mac")!.Open);
        // A second Check again while one runs does not start another.
        list.CheckAgain(7, "mac");
        gate.SetResult(Ran(0, AllOk.Replace("linux", "mac")));
        await WaitFor(() => list.Entry(7, "mac")!.State != ReleaseChecklistResult.Checking);

        Assert.Equal(2, host.Calls.Count);
        Assert.Equal(ReleaseChecklistResult.Ok, list.Entry(7, "mac")!.State);
        Assert.Empty(list.Entries());
    }

    [Fact]
    public async Task AnExitOtherThanZero_WithNoFailLine_IsAFailLine_NeverOk()
    {
        var host = new FakeHost();
        host.Runs.Enqueue(Ran(1, "ok    gh signed in: yes\nRESULT: failed: boom"));
        host.Runs.Enqueue(Ran(0, "nothing in the check's form"));
        var list = new ReleaseSetupChecklist(host);

        var r = await list.RunCheckAsync("7", "linux", Ct);
        Assert.Equal(ReleaseChecklistResult.Failing, r.State);
        Assert.Equal("exited 1: failed: boom", r.Lines.Single(l => l.State == "fail").Text);

        // Exit 0 but no ok line: not the setup check's output, so it does not close.
        var odd = await list.RunCheckAsync("7", "linux", Ct);
        Assert.True(odd.Open);
        Assert.Equal(["other", "fail"], odd.Lines.Select(l => l.State));
        Assert.Equal("nothing in the check's form", odd.Lines[0].Text);
    }

    [Fact]
    public async Task TheCheckAsksThePerson_TheEntryWaits_AndTheRunsWakeUpdatesIt()
    {
        var host = new FakeHost();
        host.Runs.Enqueue(new ReleaseCheckRun(ReleaseCheckRun.Asked, "asked: task release-mac-check waits for the person (request 41).", AskId: 41));
        var list = new ReleaseSetupChecklist(host);

        var r = await list.RunCheckAsync("7", "mac", Ct);
        Assert.Equal(ReleaseChecklistResult.Waiting, r.State);
        Assert.Equal(41L, r.AskId);
        Assert.Contains("waits for your approval in Needs you (request 41)", Assert.Single(r.Lines).Text);

        // The person allowed it: its run ends with a wake-up for the checklist's own requester, never an agent's.
        host.WakeOutput = Mixed;
        Assert.True(list.OnWake(Wake("Site/release-setup-check", Run(90, "release-mac-check", 7))));
        Assert.Equal(ReleaseChecklistResult.Failing, list.Entry(7, "mac")!.State);
        Assert.Equal(90L, list.Entry(7, "mac")!.RunId);
        Assert.Equal(2, list.Entry(7, "mac")!.Lines.Count(l => l.State == "fail"));

        // Another member's wake-up is not the checklist's.
        Assert.False(list.OnWake(Wake("Site/Manager", Run(91, "release-mac-check", 0))));
    }

    [Fact]
    public async Task ADeclinedAsk_SaysSo_AndTheEntryStaysOpen()
    {
        var host = new FakeHost();
        host.Runs.Enqueue(new ReleaseCheckRun(ReleaseCheckRun.Asked, "asked", AskId: 5));
        var list = new ReleaseSetupChecklist(host);
        await list.RunCheckAsync("7", "linux", Ct);

        Assert.True(list.OnWake(new TaskWake(7, "Site/release-setup-check", 0, 0, "The person declined running release-linux-check.") { Declined = true }));

        var e = list.Entry(7, "linux")!;
        Assert.Equal(ReleaseChecklistResult.NotRun, e.State);
        Assert.StartsWith("you declined it", Assert.Single(e.Lines).Text);
    }

    [Fact]
    public async Task NoCheckTask_IsNotRun_WithTheReason()
    {
        var host = new FakeHost();
        host.Runs.Enqueue(new ReleaseCheckRun(ReleaseCheckRun.Refused, "refused: there is no task named 'release-linux-check'. Tasks: none."));
        var list = new ReleaseSetupChecklist(host);

        var r = await list.RunCheckAsync("7", "linux", Ct);

        Assert.Equal(ReleaseChecklistResult.NotRun, r.State);
        Assert.Equal("there is no task named 'release-linux-check'. Tasks: none.", Assert.Single(r.Lines).Text);
        Assert.True(r.Open);
    }

    [Theory]
    [InlineData("windows")]
    [InlineData("")]
    [InlineData("mac linux")]
    public async Task OnlyMacOrLinux_AndAKnownTeam(string platform)
    {
        var list = new ReleaseSetupChecklist(new FakeHost());
        await Assert.ThrowsAsync<ArgumentException>(() => list.RunCheckAsync("7", platform, Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => list.RunCheckAsync("Nobody", "mac", Ct));
        Assert.Equal("mac", (await Record(list, "Site", " MAC ")).Platform);
    }

    private static async Task<ReleaseChecklistResult> Record(ReleaseSetupChecklist list, string team, string platform)
    {
        return await list.RunCheckAsync(team, platform, Ct);
    }

    // ------------------------------------------------------------------ the release watcher

    [Fact]
    public async Task AWatcherRunThatExits7_PostsTheChecklist_WithItsSetupLinesOnly()
    {
        var host = new FakeHost { WakeOutput = "building...\nok    gh signed in: yes\nFAIL  .NET SDK: dotnet not found or failed (exit 127) on PATH /usr/bin\nnpm warn something\nRESULT: setup has 1 problem(s): .NET SDK" };
        var list = new ReleaseSetupChecklist(host);
        var def = HostTaskDef.Make("linux-deploy", "node", ["scripts/release-platform.mjs", "--platform", "linux"]);

        var e = await list.OnWatcherRunAsync(Wake("Site/Release watcher", Run(12, "linux-deploy", 7)), def, Ct);

        Assert.NotNull(e);
        Assert.Equal(("linux", "watcher", ReleaseChecklistResult.Failing), (e.Platform, e.Source, e.State));
        Assert.Equal(["ok", "fail"], e.Lines.Select(l => l.State));
        Assert.Equal("dotnet not found or failed (exit 127) on PATH /usr/bin", e.Lines[1].Text);
        Assert.Same(e, list.Entries().Single());
        Assert.Empty(host.Calls); // nothing was run for it
    }

    [Fact]
    public async Task AWatcherRunThatSaysAFailLine_IsASetupFailure_TooButNotAnOtherFailure()
    {
        var host = new FakeHost { WakeOutput = "FAIL  gh signed in: not logged in to any hosts" };
        var list = new ReleaseSetupChecklist(host);
        var e = await list.OnWatcherRunAsync(Wake("Site/Release watcher", Run(13, "release-mac", 1)), null, Ct);
        Assert.Equal("mac", e!.Platform);

        // A build that failed for another reason (exit 1, no FAIL line) is not the checklist's; neither is a run that passed.
        var other = new FakeHost { WakeOutput = "npm ci in shell failed\nRESULT: failed: npm ci in shell failed" };
        var none = new ReleaseSetupChecklist(other);
        Assert.Null(await none.OnWatcherRunAsync(Wake("Site/Release watcher", Run(14, "release-mac", 1)), null, Ct));
        Assert.Null(await none.OnWatcherRunAsync(Wake("Site/Release watcher", Run(15, "release-mac", 0)), null, Ct));
        Assert.Empty(none.Entries());
    }

    [Fact]
    public async Task AWatcherRunThatExits7_WithNoLines_StillSaysWhat()
    {
        var host = new FakeHost { WakeOutput = "RESULT: failed: notary.json missing" };
        var list = new ReleaseSetupChecklist(host);
        var e = await list.OnWatcherRunAsync(Wake("Site/Release watcher", Run(16, "mac-deploy", 7)), null, Ct);
        Assert.Equal("exited 7: failed: notary.json missing", Assert.Single(e!.Lines).Text);
    }

    [Theory]
    [InlineData(7, "", true)]
    [InlineData(1, "FAIL  git: not found", true)]
    [InlineData(1, "RESULT: failed: tag not on origin/main", false)]
    [InlineData(0, "FAIL  git: not found", false)]
    [InlineData(null, "", false)]
    public void ASetupFailure_IsExit7_OrAFailLine(int? exit, string output, bool setup) =>
        Assert.Equal(setup, ReleaseSetupChecklist.IsSetupFailure(exit, output));

    // ------------------------------------------------------------------ the release script changed

    [Fact]
    public async Task TheScriptChanged_IsALineWithOneAction_ThatUpdatesTheCheckout_ThenChecksAgain()
    {
        var host = new FakeHost { ScriptChanged = true };
        host.Runs.Enqueue(Ran(0, AllOk));
        var list = new ReleaseSetupChecklist(host);

        var r = await list.RunCheckAsync("7", "linux", Ct);

        // Every check line is ok, but the entry stays open on the script's line.
        Assert.Equal(ReleaseChecklistResult.Failing, r.State);
        var line = r.Lines[0];
        Assert.Equal(ReleaseSetupChecklist.ScriptChangedLine, $"{line.What}: {line.Text}");
        Assert.Equal("the release script changed: update the checkout and approve it again", ReleaseSetupChecklist.ScriptChangedLine);
        Assert.Equal(ReleaseSetupChecklist.UpdateCheckoutAction, line.Action);
        Assert.Single(r.Lines, l => l.Action is not null);

        // The action: git_checkout_update on the check task's checkout; the check runs again and its approval is asked as usual.
        host.ScriptChanged = false;
        host.Runs.Enqueue(new ReleaseCheckRun(ReleaseCheckRun.Asked, "asked", AskId: 77));
        var message = await list.UpdateCheckoutAsync(7, "linux", Ct);
        Assert.Equal("Checkout /repo: abc -> def.", message);
        Assert.Equal((7L, "release-linux-check"), Assert.Single(host.Updates));
        await WaitFor(() => list.Entry(7, "linux")!.State == ReleaseChecklistResult.Waiting);
        Assert.DoesNotContain(list.Entry(7, "linux")!.Lines, l => l.Action is not null);
        Assert.Equal(77L, list.Entry(7, "linux")!.AskId);
    }

    [Fact]
    public async Task ARefusedUpdate_SaysWhy_AndTheLineStays()
    {
        var host = new FakeHost { ScriptChanged = true, UpdateRefusal = "checkout not updated: /repo has uncommitted changes on main." };
        host.Runs.Enqueue(Ran(7, Mixed));
        var list = new ReleaseSetupChecklist(host);
        await list.RunCheckAsync("7", "mac", Ct);

        var e = await Assert.ThrowsAsync<ArgumentException>(() => list.UpdateCheckoutAsync(7, "mac", Ct));
        Assert.Contains("uncommitted changes", e.Message);
        Assert.Contains(list.Entry(7, "mac")!.Lines, l => l.Action == ReleaseSetupChecklist.UpdateCheckoutAction);
        Assert.Single(host.Calls); // no check again
    }

    [Fact]
    public async Task AWatcherFailure_AfterTheScriptChanged_CarriesTheLineToo()
    {
        var host = new FakeHost { ScriptChanged = true, WakeOutput = "FAIL  gh signed in: no" };
        var list = new ReleaseSetupChecklist(host);
        var e = await list.OnWatcherRunAsync(Wake("Site/Release watcher", Run(20, "release-linux", 7)), null, Ct);
        Assert.Equal(ReleaseSetupChecklist.UpdateCheckoutAction, e!.Lines[0].Action);
    }

    // ------------------------------------------------------------------ the lines

    [Fact]
    public void UnknownAndGarbledLines_AreShownAsWritten_NeverDropped()
    {
        var output = string.Join("\n",
            "ok    gh signed in: yes",
            "ok    gh signed in",
            "FAIL  a display for the smoke check (xvfb-run): no xvfb-run: sudo dnf install xorg-x11-server-Xvfb",
            "FAIL gh: one space",
            "ok\tgit: tab",
            "FAIL",
            "FAILED  git: not a marker",
            "okay then",
            "ok    ",
            "  indented ok    x: y",
            "\u001b[31mFAIL  coloured: x\u001b[0m",
            "",
            "   ",
            "ok    what: said: with: colons",
            "FAIL  no message:",
            "RESULT: setup has 2 problem(s)");

        var (lines, result) = ReleaseSetupChecklist.ParseWithResult(output.Replace("\n", "\r\n"));

        Assert.Equal("setup has 2 problem(s)", result);
        Assert.Equal(13, lines.Count); // every non-blank line but the RESULT line, which is the summary
        Assert.Equal(new ReleaseCheckLine("ok", "gh signed in", "yes"), lines[0]);
        Assert.Equal(new ReleaseCheckLine("ok", "gh signed in", ""), lines[1]);
        // The message as written, colons and the command the person may run by hand included (the app never runs it).
        Assert.Equal(new ReleaseCheckLine("fail", "a display for the smoke check (xvfb-run)", "no xvfb-run: sudo dnf install xorg-x11-server-Xvfb"), lines[2]);
        Assert.Equal(new ReleaseCheckLine("fail", "gh", "one space"), lines[3]);
        Assert.Equal(new ReleaseCheckLine("ok", "git", "tab"), lines[4]);
        Assert.Equal(new ReleaseCheckLine("other", "", "FAIL"), lines[5]);
        Assert.Equal(new ReleaseCheckLine("other", "", "FAILED  git: not a marker"), lines[6]);
        Assert.Equal(new ReleaseCheckLine("other", "", "okay then"), lines[7]);
        Assert.Equal(new ReleaseCheckLine("other", "", "ok"), lines[8]);
        Assert.Equal(new ReleaseCheckLine("other", "", "  indented ok    x: y"), lines[9]);
        Assert.Equal(new ReleaseCheckLine("other", "", "\u001b[31mFAIL  coloured: x\u001b[0m"), lines[10]);
        Assert.Equal(new ReleaseCheckLine("ok", "what", "said: with: colons"), lines[11]);
        Assert.Equal(new ReleaseCheckLine("fail", "no message", ""), lines[12]);
    }

    [Fact]
    public async Task AGarbledLine_IsShownInTheEntry_AndDoesNotKeepItOpen()
    {
        var host = new FakeHost();
        host.Runs.Enqueue(Ran(0, "ok    gh signed in: yes\n%%% garbled ### \nok    git: 2.47"));
        var list = new ReleaseSetupChecklist(host);
        var r = await list.RunCheckAsync("7", "linux", Ct);
        // Every check line is ok: closed, and the garbled line is still there as written.
        Assert.False(r.Open);
        Assert.Equal("%%% garbled ###", r.Lines[1].Text);
    }

    [Theory]
    [InlineData(new[] { "scripts/release-platform.mjs", "--platform", "mac" }, "mac")]
    [InlineData(new[] { "scripts/release-platform.mjs", "--platform=linux", "--check-setup" }, "linux")]
    [InlineData(new[] { "scripts/release-platform.mjs", "--platform", "windows" }, null)]
    [InlineData(new[] { "--platform" }, null)]
    public void ThePlatform_IsTheTasksPlatformArgument(string[] args, string? platform) =>
        Assert.Equal(platform, ReleaseSetupChecklist.PlatformOfArgs(args));

    [Fact]
    public void OutputOf_ReadsTheRunsLog_ElseTheWakesTail()
    {
        var dir = Directory.CreateTempSubdirectory("release-check-");
        try
        {
            Assert.StartsWith(Path.TrimEndingDirectorySeparator(TestTemp.Root), dir.FullName, StringComparison.OrdinalIgnoreCase);
            var log = Path.Combine(dir.FullName, "run.log");
            File.WriteAllText(log, string.Join("\n", Enumerable.Range(1, 60).Select(i => $"ok    check {i}: yes")) + "\nRESULT: setup ok\n");
            var host = new HostTaskReleaseCheckHost(null!, null!, (_, _) => null, (_, _) => Task.FromResult<long?>(null), (_, _, _, _, _) => throw new InvalidOperationException());
            var all = host.OutputOf(Wake("Site/release-setup-check", Run(1, "release-mac-check", 0) with { LogPath = log }) with { Tail = "only the tail" });
            Assert.Equal(60, ReleaseSetupChecklist.Parse(all).Count); // more than the wake's 40-line tail
            Assert.Equal("only the tail", host.OutputOf(Wake("Site/release-setup-check", Run(2, "release-mac-check", 0)) with { Tail = "only the tail" }));
        }
        finally { dir.Delete(true); }
    }

    // ------------------------------------------------------------------ the screens' methods

    [Fact]
    public void TheMethods_AreAReadAndTwoChanges_ForTheAuditAndTheCloudLink()
    {
        Assert.True(AuditLog.IsReadOnly("teams.releaseChecklists"));
        Assert.False(AuditLog.IsReadOnly("teams.releaseCheckAgain"));
        Assert.False(AuditLog.IsReadOnly("teams.releaseUpdateCheckout"));
        Assert.True(RemoteAccess.Reads("teams.releaseChecklists", null));
        Assert.Null(RemoteAccess.Refusal("teams.releaseChecklists", null, CloudAllows.None, RemoteAccess.Read));
        Assert.Equal(RemoteAccess.ReadOnlyRefusal, RemoteAccess.Refusal("teams.releaseCheckAgain", new JsonObject { ["teamId"] = 1, ["platform"] = "mac" }, CloudAllows.None, RemoteAccess.Read));
        Assert.Equal(RemoteAccess.ReadOnlyRefusal, RemoteAccess.Refusal("teams.releaseUpdateCheckout", null, CloudAllows.None, RemoteAccess.Read));
        // A full viewer may call them (the check is asked for as any program is; the update is a fast-forward).
        Assert.Null(RemoteAccess.Refusal("teams.releaseCheckAgain", new JsonObject { ["teamId"] = 1, ["platform"] = "mac" }, CloudAllows.None, RemoteAccess.Full));
        Assert.Null(RemoteAccess.Refusal("teams.releaseUpdateCheckout", null, CloudAllows.None, RemoteAccess.Full));
    }

    // ------------------------------------------------------------------ helpers

    private static ReleaseCheckRun Ran(int exit, string output) => new(ReleaseCheckRun.Ran, "started", 1, exit, output);

    private static TaskRunRow Run(long id, string task, int? exit) =>
        new(id, 3, 7, task, "done", "2026-12-02T10:00:00Z", "2026-12-02T10:01:00Z", null, null, null, null, null, exit, false, null, 100, false,
            null, null, null, null, null, null);

    private static TaskWake Wake(string member, TaskRunRow run) => new(7, member, 0, 0, $"run {run.Id} of {run.TaskName} ended (exit {run.ExitCode})") { Run = run };

    private static async Task WaitFor(Func<bool> condition)
    {
        var until = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > until) throw new TimeoutException("the condition did not come true");
            await Task.Delay(10, Ct);
        }
    }

    private sealed class FakeHost : IReleaseCheckHost
    {
        public Queue<ReleaseCheckRun> Runs { get; } = new();
        public List<(long TeamId, string Task, string Requester)> Calls { get; } = [];
        public List<(long, string)> Updates { get; } = [];
        public Task<ReleaseCheckRun>? Pending { get; set; }
        public bool ScriptChanged { get; set; }
        public string? UpdateRefusal { get; set; }
        public string WakeOutput { get; set; } = "";

        public Task<long?> TeamIdAsync(string team, CancellationToken ct) =>
            Task.FromResult<long?>(team is "7" or "Site" ? 7 : null);

        public string? TeamName(long teamId) => teamId == 7 ? "Site" : null;

        public async Task<ReleaseCheckRun> RunAsync(long teamId, string task, string requester, string reason, CancellationToken ct)
        {
            lock (Calls) Calls.Add((teamId, task, requester));
            Assert.False(string.IsNullOrWhiteSpace(reason));
            if (Pending is { } pending) { Pending = null; return await pending; }
            return Runs.Count > 0 ? Runs.Dequeue() : throw new InvalidOperationException("no run queued");
        }

        public Task<bool> ScriptChangedAsync(long teamId, string task, CancellationToken ct) => Task.FromResult(ScriptChanged);

        public Task<string> UpdateCheckoutAsync(long teamId, string task, CancellationToken ct)
        {
            if (UpdateRefusal is not null) throw new ArgumentException(UpdateRefusal);
            Updates.Add((teamId, task));
            return Task.FromResult("Checkout /repo: abc -> def.");
        }

        public string OutputOf(TaskWake wake) => WakeOutput;
    }
}
