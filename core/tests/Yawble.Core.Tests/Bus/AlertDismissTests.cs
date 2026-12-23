using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Xunit;
using Yawble.Core.Board;
using Yawble.Core.Bus;
using Yawble.Core.Gateway;
using Yawble.Core.Integrations;
using Yawble.Core.Ipc;
using Yawble.Core.Policy;
using Yawble.Core.Tasks;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Gateway;
using Yawble.Core.Tests.Policy;
using Yawble.Core.Tests.Tasks;
using Yawble.Core.Ui;
using MemberRef = Yawble.Core.Bus.MemberRef;

namespace Yawble.Core.Tests.Bus;

/// <summary>
/// alerts.dismiss and alerts.dismissed for each bell kind a person can dismiss over a real engine, the window's UiRpc and
/// RpcDispatcher: approval, program, host, tool, release, card and sync. A dismissal hides the alert from app.overview
/// (alerts and needsYou) and is listed by alerts.dismissed; dismissing again keeps one record; a stale fingerprint, an
/// unknown id or another team's id hides nothing; a bad kind or an empty id is refused; and it never approves, denies,
/// answers, runs, retries or tells anyone: the thing underneath is read before and after and is the same. A new ask, or
/// a changed release check, sync note or card list, shows again. Fakes only: a temp database, a temp git checkout for
/// the host task fixture, fake hosts, no process and no network.
/// </summary>
[Trait("Speed", "Slow")]
public sealed class AlertDismissTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string> Kinds() => new("approval", "program", "host", "tool", "release", "card", "sync");

    // ------------------------------------------------------------------ what a dismissal does

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task ADismissal_HidesTheAlertAndCountIt_ListsIt_AndChangesNothingUnderneath(string kind)
    {
        await using var rig = await Rig.Make();
        var baseline = await rig.NeedsYou();
        await rig.Raise(kind);
        var alert = rig.Alert(await rig.Overview(), kind);
        Assert.Equal(baseline + 1, await rig.NeedsYou());
        var before = rig.Snapshot(kind);

        var kept = (await rig.Rpc("alerts.dismiss", new { kind, id = alert.Id, fingerprint = alert.Fingerprint }))!.AsObject();

        Assert.Equal((kind, alert.Id, alert.Fingerprint), (kept["kind"]!.GetValue<string>(), kept["id"]!.GetValue<string>(), kept["fingerprint"]!.GetValue<string>()));
        var overview = await rig.Overview();
        Assert.Empty(rig.Alerts(overview, kind));
        Assert.Equal(baseline, overview["needsYou"]!.GetValue<int>());
        var listed = Assert.Single((await rig.Rpc("alerts.dismissed"))!.AsArray())!.AsObject();
        Assert.Equal((kind, alert.Id, alert.Fingerprint), (listed["kind"]!.GetValue<string>(), listed["id"]!.GetValue<string>(), listed["fingerprint"]!.GetValue<string>()));
        Assert.Equal(before, rig.Snapshot(kind)); // the ask, check, card or note is as it was
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task DismissingTwice_KeepsOneRecord_AndStaysHidden(string kind)
    {
        await using var rig = await Rig.Make();
        var baseline = await rig.NeedsYou();
        await rig.Raise(kind);
        var alert = rig.Alert(await rig.Overview(), kind);
        var before = rig.Snapshot(kind);

        var first = await rig.Rpc("alerts.dismiss", new { kind, id = alert.Id, fingerprint = alert.Fingerprint });
        var second = await rig.Rpc("alerts.dismiss", new { kind, id = alert.Id, fingerprint = alert.Fingerprint });

        Assert.Equal(first!.ToJsonString(), second!.ToJsonString());
        Assert.Single((await rig.Rpc("alerts.dismissed"))!.AsArray());
        var overview = await rig.Overview();
        Assert.Empty(rig.Alerts(overview, kind));
        Assert.Equal(baseline, overview["needsYou"]!.GetValue<int>());
        Assert.Equal(before, rig.Snapshot(kind));
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task AStaleFingerprint_AnUnknownId_AndAnotherTeamsId_HideNothing(string kind)
    {
        await using var rig = await Rig.Make();
        await rig.Raise(kind);
        var alert = rig.Alert(await rig.Overview(), kind);
        var needs = await rig.NeedsYou();
        var before = rig.Snapshot(kind);

        // The right id with an older fingerprint, an id nothing has, and another team's id (team 9999) with the right fingerprint.
        await rig.Rpc("alerts.dismiss", new { kind, id = alert.Id, fingerprint = "an older " + alert.Fingerprint });
        await rig.Rpc("alerts.dismiss", new { kind, id = "987654", fingerprint = alert.Fingerprint });
        await rig.Rpc("alerts.dismiss", new { kind, id = "9999/" + alert.Id, fingerprint = alert.Fingerprint });

        var overview = await rig.Overview();
        Assert.Equal((alert.Id, alert.Fingerprint), (rig.Alert(overview, kind).Id, rig.Alert(overview, kind).Fingerprint));
        Assert.Equal(needs, overview["needsYou"]!.GetValue<int>());
        Assert.Equal(before, rig.Snapshot(kind));

        // Only the exact kind, id and fingerprint hides it.
        await rig.Rpc("alerts.dismiss", new { kind = kind == "host" ? "tool" : "host", id = alert.Id, fingerprint = alert.Fingerprint });
        Assert.Equal(alert.Id, rig.Alert(await rig.Overview(), kind).Id);
        await rig.Rpc("alerts.dismiss", new { kind, id = alert.Id, fingerprint = alert.Fingerprint });
        Assert.Empty(rig.Alerts(await rig.Overview(), kind));
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task ADismissedAlert_ShowsAgain_WhenWhatItIsAboutChanges(string kind)
    {
        await using var rig = await Rig.Make();
        var baseline = await rig.NeedsYou();
        await rig.Raise(kind);
        var alert = rig.Alert(await rig.Overview(), kind);
        await rig.Rpc("alerts.dismiss", new { kind, id = alert.Id, fingerprint = alert.Fingerprint });
        Assert.Empty(rig.Alerts(await rig.Overview(), kind));

        await rig.ChangeIt(kind);

        // A new ask, a release check with other failing lines, a new sync note or another left-out deliverable: a new
        // id or fingerprint, so the kept dismissal no longer matches. The first ask stays hidden.
        var overview = await rig.Overview();
        var again = rig.Alert(overview, kind);
        Assert.NotEqual((alert.Id, alert.Fingerprint), (again.Id, again.Fingerprint));
        Assert.Equal(baseline + 1, overview["needsYou"]!.GetValue<int>());
        Assert.Single((await rig.Rpc("alerts.dismissed"))!.AsArray());
    }

    // ------------------------------------------------------------------ nothing is answered

    [Fact]
    public async Task DismissingAnApproval_LeavesItPending_NothingApprovedDeclinedRunOrTold()
    {
        await using var rig = await Rig.Make();
        await rig.Raise("approval");
        var alert = rig.Alert(await rig.Overview(), "approval");
        await rig.Rpc("alerts.dismiss", new { kind = "approval", id = alert.Id, fingerprint = alert.Fingerprint });

        var ask = Assert.Single(rig.Integrations.Asks(null, pendingOnly: true));
        Assert.Equal(alert.Id, ask.Id.ToString());
        Assert.Equal("pending", ask.State);
        Assert.Null(ask.DecidedBy);
        Assert.Equal("0", rig.Scalar("SELECT count(*) FROM integration_calls"));
        Assert.Empty(rig.Told);
    }

    [Fact]
    public async Task DismissingAProgramRequest_LeavesItWaiting_NothingStartedAllowedOrWoken()
    {
        await using var rig = await Rig.Make();
        await rig.Raise("program");
        var alert = rig.Alert(await rig.Overview(), "program");
        await rig.Rpc("alerts.dismiss", new { kind = "program", id = alert.Id, fingerprint = alert.Fingerprint });

        var ask = Assert.Single(rig.F.Svc.Store.PendingAsks());
        Assert.Equal(alert.Id, ask.Id.ToString());
        Assert.Empty(rig.F.Svc.Store.RecentRuns(rig.F.TeamId, 50)); // it did not run
        Assert.Empty(rig.F.Wakes); // nobody was woken with an answer
        Assert.Equal("asks", await rig.F.Svc.ApprovalStateAsync(rig.F.Svc.Store.Task(rig.F.TeamId, "build")!, Ct)); // no Always allow
        // A second request of the same program is still told it waits, so the ask was not closed.
        Assert.Equal(RequestKind.AlreadyWaiting, (await rig.F.Request()).Kind);
    }

    [Fact]
    public async Task DismissingAHostAsk_LeavesItOpen_NoHostAllowedAndNobodyTold()
    {
        await using var rig = await Rig.Make();
        await rig.Raise("host");
        var alert = rig.Alert(await rig.Overview(), "host");
        await rig.Rpc("alerts.dismiss", new { kind = "host", id = alert.Id, fingerprint = alert.Fingerprint });

        var ask = Assert.Single(rig.Network.Asks());
        Assert.Equal(alert.Id, ask.Id.ToString());
        Assert.Equal("example.com", ask.Host);
        Assert.Empty(rig.Told); // no answer, so no Manager or agent was told
        Assert.Equal(1, (await rig.Overview())["networkAsks"]!.GetValue<int>());
        Assert.Equal(HostAskOutcome.Pending, rig.Network.Refused("Alpha/Ada", "example.com", "CONNECT", null)); // refused again: still the same open ask
    }

    [Fact]
    public async Task DismissingAToolAsk_LeavesItOpen_NothingInstalledAndNobodyTold()
    {
        await using var rig = await Rig.Make();
        await rig.Raise("tool");
        var alert = rig.Alert(await rig.Overview(), "tool");
        await rig.Rpc("alerts.dismiss", new { kind = "tool", id = alert.Id, fingerprint = alert.Fingerprint });

        var ask = Assert.Single(rig.Tools.Asks());
        Assert.Equal(alert.Id, ask.Id.ToString());
        Assert.Equal("dotnet-sdk-10", ask.Tool);
        Assert.Empty(rig.ToolHost.Runs); // no installer started
        Assert.Empty(rig.Told);
        Assert.Equal(1, (await rig.Overview())["toolAsks"]!.GetValue<int>());
    }

    [Fact]
    public async Task DismissingAReleaseChecklist_LeavesItOpen_TheCheckIsNotRunAgain()
    {
        await using var rig = await Rig.Make();
        await rig.Raise("release");
        var overview = await rig.Overview();
        var alert = rig.Alert(overview, "release");
        var raw = Assert.Single(overview["alerts"]!.AsArray(), a => a!["kind"]!.GetValue<string>() == "release")!;
        Assert.Null(raw["cardId"]); // the release alert keeps its own words and has no card
        Assert.EndsWith(" release setup: 1 to fix", raw["title"]!.GetValue<string>());
        await rig.Rpc("alerts.dismiss", new { kind = "release", id = alert.Id, fingerprint = alert.Fingerprint });

        var entry = Assert.Single(rig.Release.Entries());
        Assert.Equal(ReleaseChecklistResult.Failing, entry.State);
        Assert.Equal($"{rig.F.TeamId}/mac", alert.Id);
        Assert.Single(rig.ReleaseHost.Calls); // no second run of the check task
        Assert.Equal(1, (await rig.Overview())["releaseChecks"]!.GetValue<int>());
    }

    [Fact]
    public async Task DismissingALeftOutCard_LeavesTheCardWhereItIs_AndTheDeliverableUntouched()
    {
        await using var rig = await Rig.Make();
        await rig.Raise("card");
        var alert = rig.Alert(await rig.Overview(), "card");
        var messages = rig.Scalar("SELECT count(*) FROM messages");
        await rig.Rpc("alerts.dismiss", new { kind = "card", id = alert.Id, fingerprint = alert.Fingerprint });

        var entry = Assert.Single(rig.BoardService.LeftOutEntries());
        var card = rig.BoardStore.Card(Assert.Single(entry.Cards).Id)!;
        Assert.NotEqual(Lanes.Done, card.Lane); // not moved to Done
        Assert.Equal($"Alpha/{entry.Deliverable}", alert.Id);
        Assert.Equal(messages, rig.Scalar("SELECT count(*) FROM messages")); // nothing posted to the deliverable
    }

    [Fact]
    public async Task DismissingASyncNote_KeepsTheNote_AndCreatesNoConflictResolution()
    {
        await using var rig = await Rig.Make();
        await rig.Raise("sync");
        var alert = rig.Alert(await rig.Overview(), "sync");
        await rig.Rpc("alerts.dismiss", new { kind = "sync", id = alert.Id, fingerprint = alert.Fingerprint });

        Assert.Equal(SyncNote, rig.Repos.SyncNote(rig.F.TeamId));
        var attention = Assert.Single(await rig.Repos.SyncNotesAsync(Ct));
        Assert.Equal("Alpha", attention.Team);
        Assert.Equal("Alpha", alert.Id);
    }

    // ------------------------------------------------------------------ what is refused

    [Theory]
    [InlineData("nope", "1")]
    [InlineData("", "1")]
    [InlineData("host", "")]
    [InlineData("host", "   ")]
    public async Task ABadKindOrAnEmptyId_IsRefused_AndKeepsNothing(string kind, string id)
    {
        await using var rig = await Rig.Make();
        await rig.Raise("host");
        var before = rig.Snapshot("host");

        var refused = await Assert.ThrowsAnyAsync<Exception>(() => rig.Rpc("alerts.dismiss", new { kind, id, fingerprint = "x" }));

        Assert.Contains(refused.GetType().Name, new[] { nameof(RpcException), nameof(BusRefusal) });
        Assert.Empty((await rig.Rpc("alerts.dismissed"))!.AsArray());
        Assert.Single(rig.Alerts(await rig.Overview(), "host"));
        Assert.Equal(before, rig.Snapshot("host"));
    }

    [Fact]
    public async Task AMissingIdOrKind_IsRefused()
    {
        await using var rig = await Rig.Make();
        await Assert.ThrowsAsync<RpcException>(() => rig.Rpc("alerts.dismiss", new { kind = "host", fingerprint = "x" }));
        await Assert.ThrowsAsync<RpcException>(() => rig.Rpc("alerts.dismiss", new { id = "1", fingerprint = "x" }));
        Assert.Empty((await rig.Rpc("alerts.dismissed"))!.AsArray());
    }

    [Fact]
    public async Task EveryKindTheBellShows_CanBeDismissed_AndNoOtherCan()
    {
        foreach (var kind in new[] { "approval", "program", "host", "tool", "release", "card", "sync" })
            Assert.Contains(kind, BusStore.DismissableKinds);
        await using var rig = await Rig.Make();
        foreach (var kind in BusStore.DismissableKinds.Where(k => k != "question"))
            Assert.Equal(kind, (await rig.Rpc("alerts.dismiss", new { kind, id = "1", fingerprint = "f" }))!["kind"]!.GetValue<string>());
        await Assert.ThrowsAnyAsync<Exception>(() => rig.Rpc("alerts.dismiss", new { kind = "blocked", id = "1", fingerprint = "f" }));
    }

    // ------------------------------------------------------------------ a finished export or import is a notification

    [Theory]
    [InlineData("export", "done")]
    [InlineData("export", "failed")]
    [InlineData("import", "done")]
    public async Task AFinishedExportOrImport_IsANotification_NotANeed(string op, string state)
    {
        await using var rig = await Rig.Make();
        var opId = rig.FinishedOp(op, state, state == "failed" ? "the disk is full" : null);

        var overview = await rig.Overview();

        Assert.Equal(0, overview["needsYou"]!.GetValue<int>());
        Assert.Equal(1, overview["notifications"]!.GetValue<int>());
        Assert.Null(overview["newest"]);
        var row = Assert.Single(rig.Notices(overview));
        Assert.Equal("package", row["kind"]!.GetValue<string>());
        Assert.Equal(opId, row["id"]!.GetValue<string>());
        Assert.Equal(state, row["outcome"]!.GetValue<string>());
        Assert.True(row["info"]!.GetValue<bool>());
        Assert.True(DateTimeOffset.TryParse(row["fingerprint"]!.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out _));
    }

    [Fact]
    public async Task AnAsksRowsSayInfoFalseAndNoOutcome()
    {
        await using var rig = await Rig.Make();
        await rig.Raise("approval");

        var row = Assert.Single((await rig.Overview())["alerts"]!.AsArray())!.AsObject();

        Assert.False(row["info"]!.GetValue<bool>());
        Assert.True(row.ContainsKey("outcome"));
        Assert.Null(row["outcome"]);
        Assert.Equal(0, (await rig.Overview())["notifications"]!.GetValue<int>());
    }

    [Fact]
    public async Task AQuestionAndAnExport_CountOneAsk_OneNotification_AndTheAskIsTheNewest()
    {
        await using var rig = await Rig.Make();
        await rig.Raise("approval");
        rig.FinishedOp("export", "done"); // finished after the ask: still not the newest

        var overview = await rig.Overview();

        Assert.Equal(1, overview["needsYou"]!.GetValue<int>());
        Assert.Equal(1, overview["notifications"]!.GetValue<int>());
        Assert.Equal("approval", overview["newest"]!["kind"]!.GetValue<string>());

        // Dismissing the notification leaves the ask; dismissing the ask leaves the notification.
        var n = Assert.Single(rig.Notices(overview));
        await rig.Rpc("alerts.dismiss", new { kind = "package", id = n["id"]!.GetValue<string>(), fingerprint = n["fingerprint"]!.GetValue<string>() });
        overview = await rig.Overview();
        Assert.Equal((1, 0), (overview["needsYou"]!.GetValue<int>(), overview["notifications"]!.GetValue<int>()));

        rig.FinishedOp("import", "done");
        var ask = rig.Alert(await rig.Overview(), "approval");
        await rig.Rpc("alerts.dismiss", new { kind = "approval", id = ask.Id, fingerprint = ask.Fingerprint });
        overview = await rig.Overview();
        Assert.Equal((0, 1), (overview["needsYou"]!.GetValue<int>(), overview["notifications"]!.GetValue<int>()));
        Assert.Null(overview["newest"]);
    }

    [Fact]
    public async Task TheX_TakesAFinishedOpOffTheBellAndTheTeamsPage_KeepsNothing_AndASecondCallIsOk()
    {
        await using var rig = await Rig.Make();
        var opId = rig.FinishedOp("export", "done");
        var n = Assert.Single(rig.Notices(await rig.Overview()));

        var first = await rig.Rpc("alerts.dismiss", new { kind = "package", id = opId, fingerprint = n["fingerprint"]!.GetValue<string>() });
        var second = await rig.Rpc("alerts.dismiss", new { kind = "package", id = opId, fingerprint = n["fingerprint"]!.GetValue<string>() });

        Assert.Equal(first!.ToJsonString(), second!.ToJsonString());
        var overview = await rig.Overview();
        Assert.Empty(rig.Notices(overview));
        Assert.Equal(0, overview["notifications"]!.GetValue<int>());
        Assert.DoesNotContain(opId, await rig.OpIds());
        Assert.Empty((await rig.Rpc("alerts.dismissed"))!.AsArray());
    }

    [Fact]
    public async Task Opened_RemovesItFromTheBellForGood_ButTheTeamsPageRowStays_AndItsOwnDismissStillWorks()
    {
        await using var rig = await Rig.Make();
        var opId = rig.FinishedOp("import", "failed", "bad file");
        var n = Assert.Single(rig.Notices(await rig.Overview()));

        await rig.Rpc("alerts.dismiss", new { kind = "package", id = opId, fingerprint = n["fingerprint"]!.GetValue<string>(), opened = true });

        var overview = await rig.Overview();
        Assert.Empty(rig.Notices(overview));
        Assert.Equal(0, overview["notifications"]!.GetValue<int>());
        Assert.Contains(opId, await rig.OpIds());
        Assert.Equal(opId, Assert.Single((await rig.Rpc("alerts.dismissed"))!.AsArray())!["id"]!.GetValue<string>());

        Assert.True((await rig.Rpc("teams.backgroundOp.dismiss", new { opId }))!["ok"]!.GetValue<bool>());
        Assert.DoesNotContain(opId, await rig.OpIds());
        Assert.Empty(rig.Notices(await rig.Overview()));
    }

    [Fact]
    public async Task TheTeamsPageDismiss_RemovesTheBellItem()
    {
        await using var rig = await Rig.Make();
        var opId = rig.FinishedOp("export", "failed", "no space");
        Assert.Single(rig.Notices(await rig.Overview()));

        await rig.Rpc("teams.backgroundOp.dismiss", new { opId });

        var overview = await rig.Overview();
        Assert.Empty(rig.Notices(overview));
        Assert.Equal(0, overview["notifications"]!.GetValue<int>());
    }

    [Fact]
    public async Task ARunningOp_IsRefused_AndStays()
    {
        await using var rig = await Rig.Make();
        var running = rig.Engine.BackgroundOps.Start("export", rig.F.TeamId, "Alpha", @"C:\x\a.yawble-team");

        var refused = await Assert.ThrowsAnyAsync<Exception>(() => rig.Rpc("alerts.dismiss", new { kind = "package", id = running.Id, fingerprint = "" }));

        Assert.Contains(refused.GetType().Name, new[] { nameof(RpcException), nameof(BusRefusal) });
        Assert.Contains(running.Id, await rig.OpIds());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASecondImportOfTheSameTeam_ShowsAgain_AfterTheFirstWasDismissed(bool opened)
    {
        await using var rig = await Rig.Make();
        var first = rig.FinishedOp("import", "done");
        var n = Assert.Single(rig.Notices(await rig.Overview()));
        await rig.Rpc("alerts.dismiss", new { kind = "package", id = first, fingerprint = n["fingerprint"]!.GetValue<string>(), opened });
        Assert.Empty(rig.Notices(await rig.Overview()));

        var second = rig.FinishedOp("import", "done");

        var again = Assert.Single(rig.Notices(await rig.Overview()));
        Assert.Equal(second, again["id"]!.GetValue<string>());
        Assert.NotEqual(first, second);
    }

    [Fact]
    public async Task Notifications_NeverPushAnAskOutOfTheFiftyRows_AndAFailedOnesReasonIsNotCutAt120()
    {
        await using var rig = await Rig.Make();
        await rig.Raise("approval");
        for (var i = 0; i < 60; i++) rig.FinishedOp("export", "done");
        var reason = new string('r', 300);
        rig.FinishedOp("import", "failed", reason);

        var overview = await rig.Overview();

        Assert.Equal(61, overview["notifications"]!.GetValue<int>());
        Assert.Equal(1, overview["needsYou"]!.GetValue<int>());
        Assert.Single(rig.Alerts(overview, "approval"));
        Assert.Equal(50, rig.Notices(overview).Length);
        var failed = rig.Notices(overview).Single(a => a["outcome"]!.GetValue<string>() == "failed");
        Assert.EndsWith(reason, failed["title"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnAskStillHidesOnlyUntilItsFingerprintChanges_WhileANotificationNeverComesBack()
    {
        await using var rig = await Rig.Make();
        await rig.Raise("approval");
        var ask = rig.Alert(await rig.Overview(), "approval");
        await rig.Rpc("alerts.dismiss", new { kind = "approval", id = ask.Id, fingerprint = ask.Fingerprint, opened = true }); // opened changes nothing for an ask
        Assert.Empty(rig.Alerts(await rig.Overview(), "approval"));
        Assert.Single((await rig.Rpc("alerts.dismissed"))!.AsArray());
        await rig.ChangeIt("approval");
        Assert.Single(rig.Alerts(await rig.Overview(), "approval"));
    }

    private const string SyncNote = "Alpha: the team branch could not be brought up to main (conflict in a.txt)";

    // ------------------------------------------------------------------ the rig

    private sealed record AlertRow(string Id, string Fingerprint);

    private sealed class ReleaseHost(Func<long> teamId) : IReleaseCheckHost
    {
        public Queue<ReleaseCheckRun> Runs { get; } = new();
        public List<string> Calls { get; } = [];

        public Task<long?> TeamIdAsync(string team, CancellationToken ct) => Task.FromResult<long?>(team == teamId().ToString() || team == "Alpha" ? teamId() : null);

        public string? TeamName(long id) => id == teamId() ? "Alpha" : null;

        public Task<ReleaseCheckRun> RunAsync(long id, string task, string requester, string reason, CancellationToken ct)
        {
            Calls.Add(task);
            return Task.FromResult(Runs.Dequeue());
        }

        public Task<bool> ScriptChangedAsync(long id, string task, CancellationToken ct) => Task.FromResult(false);

        public Task<string> UpdateCheckoutAsync(long id, string task, CancellationToken ct) => throw new InvalidOperationException("never updated by a dismissal");

        public string OutputOf(TaskWake wake) => "";
    }

    private sealed class ToolHost : IToolHost
    {
        public bool IsWindows => false;
        public bool IsMac => false;
        public List<string> Runs { get; } = [];
        public string? FindWinget() => null;
        public Task<bool> IsInstalledAsync(ToolEntry tool, CancellationToken ct) => Task.FromResult(false);

        public Task<GitResult> RunAsync(string exe, IReadOnlyList<string> args, TimeSpan limit, CancellationToken ct)
        {
            Runs.Add(exe);
            throw new InvalidOperationException("a dismissal installs nothing");
        }
    }

    private sealed class Rig : IAsyncDisposable
    {
        public TaskFixture F = null!;
        public BusEngine Engine = null!;
        public TeamRepos Repos = null!;
        public IntegrationService Integrations = null!;
        public NetworkAskService Network = null!;
        public ToolAskService Tools = null!;
        public ToolHost ToolHost = new();
        public ReleaseSetupChecklist Release = null!;
        public ReleaseHost ReleaseHost = null!;
        public BoardStore BoardStore = null!;
        public BoardService BoardService = null!;
        public readonly List<string> Told = [];
        private RpcDispatcher _rpc = null!;
        private BusStore _bus = null!;
        private long _ada;
        private int _extra;

        public static async Task<Rig> Make()
        {
            var r = new Rig { F = new TaskFixture() };
            var db = r.F.Db;
            r.Repos = new TeamRepos(Path.Combine(db.Dir, "app"), db.ConnectionString);
            r.Engine = new BusEngine(db.OpenStore(), new ScriptedRunner(), new BusOptions { IdleOffer = false, Repos = r.Repos });
            foreach (var (name, role) in new[] { ("Manager", "manager"), ("Ada", "member"), ("TesterWren", "member") })
                r.Exec("INSERT INTO members (team_id, name, role, created_at) VALUES ($t, $n, $r, '2026-12-01T00:00:00Z');", ("$t", r.F.TeamId), ("$n", name), ("$r", role));
            r.Integrations = new IntegrationService(db.ConnectionString, r.Engine) { HostTasks = new HostTaskRpc(r.F.Svc, _ => ["main"]) };
            r.Engine.Integrations = r.Integrations;
            var layout = PolicyFixtures.Layout(TargetOs.Windows, AgentCli.Claude);
            NetworkAskTell tell = (team, member, text, causation, _) =>
            {
                lock (r.Told) r.Told.Add($"{team}/{member}: {text}");
                return Task.CompletedTask;
            };
            r.Network = new NetworkAskService(db.ConnectionString,
                new StoreNetworkPolicy(new PolicyStore(db.ConnectionString), (_, _) => Task.FromResult(layout), _ => Task.FromResult<RunLayout?>(layout)), tell)
            { NoticeWindow = TimeSpan.Zero };
            r.Engine.NetworkAsks = r.Network;
            r.Tools = new ToolAskService(db.ConnectionString, r.ToolHost, tell);
            r.Engine.ToolAsks = r.Tools;
            r.ReleaseHost = new ReleaseHost(() => r.F.TeamId);
            r.Release = new ReleaseSetupChecklist(r.ReleaseHost);
            r.Engine.ReleaseChecklist = r.Release;
            r.BoardStore = new BoardStore(db.ConnectionString);
            r.BoardService = new BoardService(r.BoardStore, r.Engine);
            r.Engine.Board = r.BoardService;
            r._bus = new BusStore(db.ConnectionString);
            r._ada = long.Parse(r.Scalar("SELECT id FROM members WHERE name = 'Ada'"), System.Globalization.CultureInfo.InvariantCulture);
            var terminals = new TerminalHub(new AppEvents());
            var home = OperatingSystem.IsWindows() ? @"C:\Users\pat" : "/home/pat";
            var dataDir = OperatingSystem.IsWindows() ? @"C:\Users\pat\AppData\Local\Yawble\data" : "/home/pat/.local/share/yawble/data";
            var install = OperatingSystem.IsWindows() ? @"C:\Program Files\Yawble" : "/opt/yawble";
            var ui = new UiRpc(r.Engine, new PolicyStore(db.ConnectionString), new MemberLayouts(dataDir, install, home), new FakeModelCredentials(),
                new FakeHostTerminals(terminals, TimeSpan.FromMilliseconds(5)), new FakeInteractiveSessions(terminals, r.Engine), terminals, 16_384);
            ui.ExtraNotices = () => r.Engine.PackageBellEntries().Select(Yawble.Core.Hosting.CoreServices.PackageNotice);
            r._rpc = new RpcDispatcher(new Yawble.Core.Sandboxing.SandboxPlatformInfo(), () => [], ui: ui);
            return r;
        }

        /// <summary>A background export or import that ended in <paramref name="state"/>; its op id.</summary>
        public string FinishedOp(string op, string state, string? error = null)
        {
            var e = Engine.BackgroundOps.Start(op, op == "import" ? null : F.TeamId, "Alpha", @"C:\x\alpha.yawble-team");
            Engine.BackgroundOps.End(e, state, error, state == "done" ? 10 : null, state == "done");
            return e.Id;
        }

        public JsonObject[] Notices(JsonObject overview) =>
            [.. overview["alerts"]!.AsArray().OfType<JsonObject>().Where(a => a["info"]!.GetValue<bool>())];

        public async Task<string[]> OpIds() =>
            [.. (await Rpc("teams.backgroundOps"))!["ops"]!.AsArray().Select(o => o!["opId"]!.GetValue<string>())];

        public async Task<JsonNode?> Rpc(string method, object? args = null) =>
            await _rpc.DispatchAsync(method, args is null ? null : JsonSerializer.SerializeToNode(args)!.AsObject(), Ct);

        public async Task<JsonObject> Overview() => (await Rpc("app.overview"))!.AsObject();

        public async Task<int> NeedsYou() => (await Overview())["needsYou"]!.GetValue<int>();

        public List<AlertRow> Alerts(JsonObject overview, string kind) =>
            [.. overview["alerts"]!.AsArray().Where(a => a!["kind"]!.GetValue<string>() == kind)
                .Select(a => new AlertRow(a!["id"]!.GetValue<string>(), a["fingerprint"]!.GetValue<string>()))];

        public AlertRow Alert(JsonObject overview, string kind) => Assert.Single(Alerts(overview, kind));

        public string Scalar(string sql)
        {
            using var c = new SqliteConnection(F.Db.ConnectionString);
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = sql;
            return Convert.ToString(cmd.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) ?? "";
        }

        private void Exec(string sql, params (string, object)[] args)
        {
            using var c = new SqliteConnection(F.Db.ConnectionString);
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = sql;
            foreach (var (n, v) in args) cmd.Parameters.AddWithValue(n, v);
            cmd.ExecuteNonQuery();
        }

        /// <summary>Makes one thing of the kind wait for the person.</summary>
        public async Task Raise(string kind)
        {
            switch (kind)
            {
                case "approval": AddApproval(); break;
                case "program":
                    await F.SaveAsync(F.Def("build", watch: ["other.txt"]));
                    Assert.Equal(RequestKind.Asked, (await F.Request()).Kind);
                    break;
                case "host": Assert.Equal(HostAskOutcome.Asked, Network.Refused("Alpha/Ada", "example.com", "CONNECT", null)); break;
                case "tool": await AskTool("dotnet-sdk-10"); break;
                case "release": await Check("notary key"); break;
                case "card": await LeftOutCard("Verify the fix"); break;
                case "sync": SetSyncNote(SyncNote); break;
                default: throw new ArgumentException(kind);
            }
        }

        /// <summary>What makes the dismissed alert's id or fingerprint new: another ask, another failing line, another note, another left-out deliverable.</summary>
        public async Task ChangeIt(string kind)
        {
            _extra++;
            switch (kind)
            {
                case "approval": AddApproval(); break;
                case "program":
                    await F.SaveAsync(F.Def("deploy", watch: ["other.txt"]));
                    Assert.Equal(RequestKind.Asked, (await F.Request("deploy")).Kind);
                    break;
                case "host": Assert.Equal(HostAskOutcome.Asked, Network.Refused("Alpha/Ada", "example.org", "CONNECT", null)); break;
                case "tool": await AskTool("nodejs-lts"); break;
                case "release": await Check("codesign"); break;
                case "card": await LeftOutCard("Verify the second fix"); break;
                case "sync": SetSyncNote(SyncNote + " and b.txt"); break;
                default: throw new ArgumentException(kind);
            }
        }

        private void AddApproval() =>
            Exec("INSERT INTO integration_asks (at, integration, team_id, member, args, reason, deliverable, causation_seq) " +
                 "VALUES ($at, 'gh', $t, 'Alpha/Ada', '[\"api\",\"-X\",\"PATCH\"]', 'change the description', 1, 1);",
                ("$at", DateTimeOffset.UtcNow.AddMinutes(_extra).ToString("O", System.Globalization.CultureInfo.InvariantCulture)), ("$t", F.TeamId));

        private async Task AskTool(string tool) =>
            await Tools.RequestFromAgentAsync(new MemberRef(_ada, F.TeamId, "Alpha", "Ada", MemberRole.Member), tool, "build it", 1, 5, Ct);

        private async Task Check(string failing)
        {
            ReleaseHost.Runs.Enqueue(new ReleaseCheckRun(ReleaseCheckRun.Ran, "started", 1, ReleaseSetupChecklist.SetupExitCode,
                $"ok    git: git version 2.47.1\nFAIL  {failing}: {failing} is not set up\nRESULT: setup has 1 problem(s): {failing}"));
            await Release.RunCheckAsync(F.TeamId.ToString(System.Globalization.CultureInfo.InvariantCulture), "mac", Ct);
        }

        private void SetSyncNote(string note) =>
            Exec("UPDATE teams SET sync_note = $n, sync_note_at = $a WHERE id = $t;",
                ("$n", note), ("$a", DateTimeOffset.UtcNow.AddMinutes(_extra).ToString("O", System.Globalization.CultureInfo.InvariantCulture)), ("$t", F.TeamId));

        private async Task LeftOutCard(string title)
        {
            var verify = BoardStore.AddCard("Alpha", null, null, title, "spec", "queued", Lanes.Todo, null);
            var d = _bus.Append(new NewMessage(MessageTypes.InstructionPrefix + "Alpha/TesterWren",
                new JsonObject { ["text"] = "work card", ["card"] = verify.Id }.ToJsonString(), "Alpha/Manager", null)).Seq;
            _bus.Append(new NewMessage(MessageTypes.Progress, """{"status":"testing"}""", "Alpha/TesterWren", d));
            await BoardService.ProjectAsync(Ct);
            _bus.Append(new NewMessage(MessageTypes.DeliverableCompleted, """{"delivered":"done"}""", "Alpha/Manager", d));
            await BoardService.ProjectAsync(Ct);
        }

        /// <summary>Everything a dismissal must not touch for the kind: the ask rows, the check, the card, the note, what was run, told or posted.</summary>
        public string Snapshot(string kind)
        {
            var common = $"messages={Scalar("SELECT count(*) FROM messages")};calls={Scalar("SELECT count(*) FROM integration_calls")};told={Told.Count}";
            var asks = Scalar("SELECT group_concat(id || '|' || state || '|' || ifnull(decided_by,'') || '|' || ifnull(decided_at,'') || '|' || ifnull(note,''), ';') FROM integration_asks");
            return common + ";" + kind switch
            {
                "approval" => asks,
                "program" => asks + $";runs={F.Svc.Store.RecentRuns(F.TeamId, 50).Count};wakes={F.Wakes.Count};pending={F.Svc.Store.PendingAsks().Count}",
                "host" => JsonSerializer.Serialize(Network.Asks(pendingOnly: false)),
                "tool" => JsonSerializer.Serialize(Tools.Asks(openOnly: false)) + $";installs={ToolHost.Runs.Count}",
                "release" => JsonSerializer.Serialize(Release.Entries(all: true)) + $";checks={ReleaseHost.Calls.Count}",
                "card" => JsonSerializer.Serialize(BoardService.LeftOutEntries()) + ";" + string.Join(",", BoardStore.Cards().Select(c => $"{c.Id}:{c.Lane}:{c.Status}")),
                "sync" => Scalar("SELECT sync_note || '|' || sync_note_at FROM teams WHERE id = " + F.TeamId) + ";conflicts=" + Scalar("SELECT count(*) FROM team_sync_conflicts"),
                _ => throw new ArgumentException(kind),
            };
        }

        public async ValueTask DisposeAsync()
        {
            await Engine.DisposeAsync();
            F.Dispose();
        }
    }
}
