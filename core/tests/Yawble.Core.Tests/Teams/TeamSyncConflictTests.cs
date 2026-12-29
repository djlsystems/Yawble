using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Ipc;
using Yawble.Core.Link;
using Yawble.Core.Policy;
using Yawble.Core.Storage;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Ui;
using Yawble.Core.Ui.Routes;
using Xunit;
using MemberRef = Yawble.Core.Bus.MemberRef;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// A member's work that does not merge with its synced branch is the member's to resolve: the team is told, the person
/// only when it is escalated (unresolved over two hours, or nobody works it). Each conflict keeps the time it was first
/// seen and goes on the next read once its branch has the work. Local repositories in temp dirs, a manual clock.
/// </summary>
public class TeamSyncConflictTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly DateTimeOffset Start = new(2026, 12, 6, 9, 0, 0, TimeSpan.Zero);

    private class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    /// <summary>A clock whose timers never run by themselves: each is kept with its wait, and a test fires it.</summary>
    private sealed class TimerClock(DateTimeOffset now) : Clock(now)
    {
        public List<ManualTimer> Timers { get; } = [];

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var t = new ManualTimer(callback, state, dueTime);
            lock (Timers) Timers.Add(t);
            return t;
        }

        /// <summary>The timer armed last that is not disposed.</summary>
        public ManualTimer Armed() { lock (Timers) return Timers.Last(t => !t.Disposed); }
    }

    private sealed class ManualTimer(TimerCallback callback, object? state, TimeSpan due) : ITimer
    {
        public TimeSpan Due { get; private set; } = due;
        public bool Disposed { get; private set; }
        public void Fire() => callback(state);
        public bool Change(TimeSpan dueTime, TimeSpan period) { Due = dueTime; return true; }
        public void Dispose() => Disposed = true;
        public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    }

    private static Func<long, CancellationToken, Task<IReadOnlySet<string>>> Busy(params string[] names) =>
        (_, _) => Task.FromResult<IReadOnlySet<string>>(names.ToHashSet(StringComparer.OrdinalIgnoreCase));

    /// <summary>A member clone's new commit on shared.txt, the file the sync brought from main: its fetch-back conflicts.</summary>
    private static async Task<FetchResult> ConflictingWorkAsync(TeamsFixture f, MemberRef member, MemberCheckout clone, string content)
    {
        File.WriteAllText(Path.Combine(clone.ClonePath, "shared.txt"), content);
        AgentGit.Ok(clone, "add", "shared.txt");
        AgentGit.Ok(clone, "commit", "-q", "-m", member.Name + " changes shared.txt");
        return await f.Repos.FetchBackAsync(member, Ct);
    }

    /// <summary>Ada with a parked conflict on members/alpha/ada left by a real fetch-back (needs git's local transport).</summary>
    private static async Task<(TeamsFixture F, MemberRef Ada, MemberCheckout Clone, string Repo, Clock Clock)> AdaInConflictByFetchBackAsync()
    {
        var clock = new Clock(Start);
        var (f, ada, clone, repo, _) = await TeamSyncTests.SyncedWhileTheCloneWasNot(baseChange: "shared.txt", clock: clock);
        var fetched = await ConflictingWorkAsync(f, ada, clone, "ada's version\n");
        Assert.Contains("does not merge cleanly", fetched.Error);
        return (f, ada, clone, repo, clock);
    }

    /// <summary>
    /// Parks a member's work in the team repository as a fetch-back that could not land leaves it: the member's branch
    /// changes shared.txt one way, the work at the staging ref another. No clone, no transport between folders.
    /// </summary>
    private static void Park(TeamsFixture f, string repo, MemberRef member)
    {
        var branch = TeamRepos.BranchFor("Alpha", member.Name);
        TeamSyncTests.BranchWithWork(repo, branch, "shared.txt", "synced\n");
        var work = TeamSyncTests.BranchWithWork(repo, "park/tmp", "shared.txt", member.Name + "'s version\n");
        AgentGit.Host(repo, "update-ref", TeamRepos.FetchStagingPrefix + branch, work);
        AgentGit.Host(repo, "update-ref", "-d", "refs/heads/park/tmp");
        using var c = Db.Open(f.Db.ConnectionString);
        c.Exec("INSERT OR REPLACE INTO member_clones (member_id, path, branch, created_at) VALUES ($m, $p, $b, $c);",
            ("$m", member.Id), ("$p", Path.Combine(f.Db.Dir, "clone-" + member.Name)), ("$b", branch), ("$c", Start.ToString("O", System.Globalization.CultureInfo.InvariantCulture)));
    }

    /// <summary>Ada with a parked conflict on members/alpha/ada, first seen at <see cref="Start"/> (a read of teams.syncToBase notes it).</summary>
    private static async Task<(TeamsFixture F, MemberRef Ada, MemberRef Ben, string Repo, Clock Clock)> AdaInConflictAsync(Clock? clock = null)
    {
        clock ??= new Clock(Start);
        var f = new TeamsFixture(clock);
        var (_, ada, ben) = f.Team();
        var repo = (await f.Repos.EnsureTeamRepoAsync(ada.TeamId, "Alpha", Ct)).Path;
        TeamSyncTests.Commit(repo, "shared.txt", "one\n", "base has shared.txt");
        Park(f, repo, ada);
        Assert.Single((await f.Repos.SyncStateAsync(ada.TeamId, Ct)).Members);
        return (f, ada, ben, repo, clock);
    }

    [Fact]
    public async Task AMemberOnlyConflict_IsKeptForTheTeam_WithItsFilesAndSince_AndNeedsYouDoesNotCountIt()
    {
        var (f, ada, _, _, _) = await AdaInConflictAsync();
        using var _f = f;
        f.Repos.BusyMembers = Busy("Ada"); // Ada is at work

        var state = await f.Repos.SyncStateAsync(ada.TeamId, Ct);

        Assert.Null(state.Note);
        var m = Assert.Single(state.Members);
        Assert.Equal("Ada", m.Member);
        Assert.Equal("members/alpha/ada", m.Branch);
        Assert.Null(m.Repo);
        Assert.Equal(["shared.txt"], m.Files);
        Assert.Equal(Start, m.Since);
        Assert.False(m.Escalated);
        Assert.Null(m.Reason);
        Assert.Contains("Ada's new work on members/alpha/ada does not merge cleanly", m.Line);
        Assert.Empty(await f.Repos.SyncNotesAsync(Ct));
        Assert.Null(f.Repos.SyncNote(ada.TeamId)); // never written to the person's note
    }

    [Fact]
    public async Task OneOfTwoMembersMerges_AndItsFetchBackLands_TheNextReadShowsOnlyTheOther_WithoutASync()
    {
        SandboxGit.RequireLocalTransport();
        using var f = new TeamsFixture(new Clock(Start));
        var (_, ada, ben) = f.Team();
        f.Repos.BusyMembers = Busy("Ada", "Ben");
        var repo = (await f.Repos.EnsureTeamRepoAsync(ada.TeamId, "Alpha", Ct)).Path;
        TeamSyncTests.Commit(repo, "shared.txt", "one\n", "base has shared.txt");
        var clones = new Dictionary<string, MemberCheckout>();
        foreach (var m in new[] { ada, ben })
        {
            var clone = await f.Repos.PrepareAsync(m, Ct);
            File.WriteAllText(Path.Combine(clone.ClonePath, m.Name + ".txt"), m.Name + "\n");
            AgentGit.Ok(clone, "add", m.Name + ".txt");
            AgentGit.Ok(clone, "commit", "-q", "-m", m.Name + "'s first work");
            Assert.True((await f.Repos.FetchBackAsync(m, Ct)).Fetched);
            clones[m.Name] = clone;
        }
        TeamSyncTests.Commit(repo, "shared.txt", "main\n", "base changes shared.txt");
        await f.Repos.SyncBranchesAsync(ada.TeamId, "Alpha", "6", Ct);
        Assert.Contains("does not merge cleanly", (await ConflictingWorkAsync(f, ada, clones["Ada"], "ada's\n")).Error);
        Assert.Contains("does not merge cleanly", (await ConflictingWorkAsync(f, ben, clones["Ben"], "ben's\n")).Error);
        Assert.Equal(2, (await f.Repos.SyncStateAsync(ada.TeamId, Ct)).Members.Count);

        // Ada merges her synced branch from the team bundle (keeping her shared.txt) and her next fetch-back lands it.
        var bundle = Path.Combine(f.Repos.SharedRepoPath("Alpha"), TeamRepos.SharedBundleFile);
        AgentGit.Ok(clones["Ada"], "fetch", "-q", bundle, "members/alpha/ada");
        AgentGit.Ok(clones["Ada"], "merge", "-q", "-s", "ours", "-m", "merge the synced branch", "FETCH_HEAD");
        var changed = 0;
        f.Repos.SyncNotesChanged = () => changed++;
        Assert.Null((await f.Repos.FetchBackAsync(ada, Ct)).Error);
        Assert.True(changed > 0, "a cleared conflict says so at once");

        var state = await f.Repos.SyncStateAsync(ada.TeamId, Ct);
        Assert.Equal("Ben", Assert.Single(state.Members).Member);

        // Ben's is resolved in the team repository itself (the person merged his work in): the next read drops it, no sync.
        var benTip = AgentGit.Host(repo, "rev-parse", "refs/heads/members/alpha/ben");
        var parked = AgentGit.Host(repo, "rev-parse", TeamRepos.FetchStagingPrefix + "members/alpha/ben");
        var merged = AgentGit.Host(repo, "-c", "user.name=Person", "-c", "user.email=p@example.invalid",
            "commit-tree", benTip + "^{tree}", "-p", benTip, "-p", parked, "-m", "take ben's work");
        AgentGit.Host(repo, "update-ref", "refs/heads/members/alpha/ben", merged, benTip);
        changed = 0;
        Assert.Empty((await f.Repos.SyncStateAsync(ada.TeamId, Ct)).Members);
        Assert.True(changed > 0);
    }

    [Fact]
    public async Task TwoMembersInConflict_OneBranchGetsItsWork_TheNextReadShowsOnlyTheOther_WithoutASync()
    {
        var (f, ada, ben, repo, _) = await AdaInConflictAsync();
        using var _f = f;
        f.Repos.BusyMembers = Busy("Ada", "Ben");
        Park(f, repo, ben);
        Assert.Equal(["Ada", "Ben"], (await f.Repos.SyncStateAsync(ada.TeamId, Ct)).Members.Select(m => m.Member).Order());

        // Ada's branch now contains her parked work (merged, as her next fetch-back lands it).
        var tip = AgentGit.Host(repo, "rev-parse", "refs/heads/members/alpha/ada");
        var parked = AgentGit.Host(repo, "rev-parse", TeamRepos.FetchStagingPrefix + "members/alpha/ada");
        var merged = AgentGit.Host(repo, "-c", "user.name=Ada", "-c", "user.email=a@example.invalid",
            "commit-tree", parked + "^{tree}", "-p", tip, "-p", parked, "-m", "merge the synced branch");
        AgentGit.Host(repo, "update-ref", "refs/heads/members/alpha/ada", merged, tip);
        var changed = 0;
        f.Repos.SyncNotesChanged = () => changed++;

        var state = await f.Repos.SyncStateAsync(ada.TeamId, Ct);

        Assert.Equal("Ben", Assert.Single(state.Members).Member);
        Assert.True(changed > 0, "a cleared conflict says so at once");
        changed = 0;
        Assert.Single((await f.Repos.SyncStateAsync(ada.TeamId, Ct)).Members);
        Assert.Equal(0, changed); // nothing more cleared, nothing said
    }

    [Fact]
    public async Task ATeamBranchConflict_IsThePersonsAtOnce_AndTheRunsNoteStillCarriesTheMembersLine()
    {
        var (f, ada, _, repo, _) = await AdaInConflictAsync();
        using var _f = f;
        f.Repos.BusyMembers = Busy("Ada");
        Assert.Empty(await f.Repos.SyncNotesAsync(Ct));

        TeamSyncTests.BranchWithWork(repo, "team/alpha", "shared.txt", "team version\n");
        TeamSyncTests.Commit(repo, "shared.txt", "main again\n", "base changes shared.txt again");
        var r = await f.Repos.SyncBranchesAsync(ada.TeamId, "Alpha", "8", Ct);

        Assert.Equal("conflict", r.Outcome);
        Assert.Contains("Ada's new work on members/alpha/ada does not merge cleanly", r.Note); // the team is still told
        var counted = Assert.Single(await f.Repos.SyncNotesAsync(Ct)).Note;
        Assert.StartsWith("team/alpha is 1 commit behind main", counted);
        Assert.DoesNotContain("does not merge cleanly", counted);
        Assert.Equal(counted, (await f.Repos.SyncStateAsync(ada.TeamId, Ct)).Note);
    }

    [Fact]
    public async Task AFailedFetchBack_IsThePersonsAtOnce_TheMembersConflictStaysTheTeams()
    {
        var (f, ada, clone, repo, _) = await AdaInConflictByFetchBackAsync();
        using var _f = f;
        f.Repos.BusyMembers = Busy("Ada");
        Assert.Empty(await f.Repos.SyncNotesAsync(Ct));

        // A fetch-back that fails for another reason (the branch is checked out in the team repository with uncommitted work).
        AgentGit.Host(repo, "checkout", "-q", "members/alpha/ada");
        File.WriteAllText(Path.Combine(repo, "person-notes.txt"), "mine");
        File.WriteAllText(Path.Combine(clone.ClonePath, "more.txt"), "more\n");
        AgentGit.Ok(clone, "add", "more.txt");
        AgentGit.Ok(clone, "commit", "-q", "-m", "more");
        var failed = await f.Repos.FetchBackAsync(ada, Ct);
        Assert.Contains("is checked out in", failed.Error);
        var note = Assert.Single(await f.Repos.SyncNotesAsync(Ct)).Note;
        Assert.Contains("is checked out in", note);
        Assert.DoesNotContain("does not merge cleanly", note); // the member's conflict is still the team's
        var state = await f.Repos.SyncStateAsync(ada.TeamId, Ct);
        Assert.Equal(note, state.Note);
        Assert.Single(state.Members);
        AgentGit.Host(repo, "checkout", "-q", "main");
    }

    [Fact]
    public async Task AConflictUnresolvedOverTwoHours_IsEscalatedStale_AndCounted_At119MinutesItIsNot()
    {
        var (f, ada, _, _, clock) = await AdaInConflictAsync();
        using var _f = f;
        f.Repos.BusyMembers = Busy("Ada");
        Assert.Equal(Start + TeamRepos.IdleGrace, f.Repos.NextEscalationAt()); // the timer's first time: the idle grace
        await f.Repos.CheckEscalationsAsync(Ct);

        clock.Now = Start + TimeSpan.FromMinutes(119);
        Assert.Equal(Start + TeamRepos.StaleAfter, f.Repos.NextEscalationAt()); // then the stale limit
        Assert.Empty(await f.Repos.SyncNotesAsync(Ct));
        Assert.False(Assert.Single((await f.Repos.SyncStateAsync(ada.TeamId, Ct)).Members).Escalated);
        Assert.False(await f.Repos.CheckEscalationsAsync(Ct));

        clock.Now = Start + TimeSpan.FromMinutes(121);
        var fired = 0;
        f.Repos.SyncNotesChanged = () => fired++;
        Assert.True(await f.Repos.CheckEscalationsAsync(Ct), "passing the limit changes the counts without a sync");
        Assert.True(fired > 0);
        var counted = Assert.Single(await f.Repos.SyncNotesAsync(Ct));
        Assert.EndsWith("Unresolved for over 2 hours.", counted.Note);
        Assert.Equal(Start + TeamRepos.StaleAfter, counted.At);
        var state = await f.Repos.SyncStateAsync(ada.TeamId, Ct);
        var m = Assert.Single(state.Members);
        Assert.True(m.Escalated);
        Assert.Equal("stale", m.Reason);
        Assert.Equal(m.Line + " Unresolved for over 2 hours.", state.Note);
        Assert.Null(f.Repos.NextEscalationAt()); // nothing left to wait for
    }

    [Fact]
    public async Task AConflictWhoseMemberIsIdle_IsEscalatedIdle_OneWithWorkWaitingIsNot()
    {
        var (f, ada, _, _, clock) = await AdaInConflictAsync();
        using var _f = f;
        clock.Now = Start + TeamRepos.IdleGrace;

        f.Repos.BusyMembers = Busy("ADA"); // a queued run or instruction: still being handled (any letter case)
        Assert.Empty(await f.Repos.SyncNotesAsync(Ct));
        await f.Repos.CheckEscalationsAsync(Ct);

        f.Repos.BusyMembers = Busy("Ben"); // Ada's run ended with nothing queued
        Assert.True(await f.Repos.CheckEscalationsAsync(Ct));
        var note = Assert.Single(await f.Repos.SyncNotesAsync(Ct)).Note;
        Assert.EndsWith("Ada has no run going or queued, so the team has stopped handling it.", note);
        var m = Assert.Single((await f.Repos.SyncStateAsync(ada.TeamId, Ct)).Members);
        Assert.True(m.Escalated);
        Assert.Equal("idle", m.Reason);

        // Not knowing who works is not "nobody works".
        f.Repos.BusyMembers = null;
        Assert.Empty(await f.Repos.SyncNotesAsync(Ct));
    }

    [Fact]
    public void BusyMembers_AreThoseRunningQueuedOrWithAnInstructionWaiting()
    {
        static AgentCard Card(string name, string state, int queued = 0) =>
            new(new MemberRow(1, 1, "Alpha", name, "member", "claude", "", "", ""), state, state == "queued" ? 1 : null, 0, queued, null, null, null, null, null);

        var busy = TeamRepos.BusyMemberNames([
            Card("Idle", "idle"), Card("Running", "running"), Card("Queued", "queued", 1), Card("Pending", "pending", 1),
            Card("Held", "held", 1), Card("Waits", WaitStates.WaitsForRun, 1), Card("IdleWithWork", "idle", 1),
        ]);

        Assert.DoesNotContain("Idle", busy);
        foreach (var name in new[] { "Running", "Queued", "Pending", "Held", "Waits", "IdleWithWork" }) Assert.Contains(name, busy);
        Assert.True(busy.Contains("running")); // any letter case
    }

    [Fact]
    public async Task Since_SurvivesTwoSyncsThatSeeTheSameConflict_AndReopeningTheStore()
    {
        var (f, ada, _, _, clock) = await AdaInConflictAsync();
        using var _f = f;
        f.Repos.BusyMembers = Busy("Ada");

        clock.Now = Start + TimeSpan.FromMinutes(30);
        Assert.Contains("does not merge cleanly", (await f.Repos.SyncBranchesAsync(ada.TeamId, "Alpha", "9", Ct)).Note);
        clock.Now = Start + TimeSpan.FromMinutes(40);
        await f.Repos.SyncBranchesAsync(ada.TeamId, "Alpha", "10", Ct);
        Assert.Equal(Start, Assert.Single((await f.Repos.SyncStateAsync(ada.TeamId, Ct)).Members).Since);

        var reopened = new TeamRepos(f.AppRoot, f.Db.ConnectionString, clock) { BusyMembers = Busy("Ada") };
        Assert.Equal(Start, Assert.Single((await reopened.SyncStateAsync(ada.TeamId, Ct)).Members).Since);
    }

    [Fact]
    public async Task TurningTheSettingOff_ClearsTheMemberConflicts_AndAnArchivedTeamCountsNothing()
    {
        var (f, ada, _, _, clock) = await AdaInConflictAsync();
        using var _f = f;
        f.Repos.BusyMembers = Busy();
        clock.Now = Start + TeamRepos.IdleGrace;
        Assert.Single(await f.Repos.SyncNotesAsync(Ct)); // idle past the grace: escalated

        using (var c = Yawble.Core.Storage.Db.Open(f.Db.ConnectionString))
            c.Exec("UPDATE teams SET archived_at = $a WHERE id = $t;", ("$a", Start.ToString("O", System.Globalization.CultureInfo.InvariantCulture)), ("$t", ada.TeamId));
        Assert.Empty(await f.Repos.SyncNotesAsync(Ct));
        using (var c = Yawble.Core.Storage.Db.Open(f.Db.ConnectionString))
            c.Exec("UPDATE teams SET archived_at = NULL WHERE id = $t;", ("$t", ada.TeamId));

        f.Repos.SetSyncsToBase(ada.TeamId, false);
        var off = await f.Repos.SyncStateAsync(ada.TeamId, Ct);
        Assert.Null(off.Note);
        Assert.Empty(off.Members); // and a read with the setting off does not bring it back
        Assert.Empty(await f.Repos.SyncNotesAsync(Ct));
    }

    [Fact]
    public async Task AnOlderNotesParkedLines_AreNotCounted()
    {
        var (f, ada, _, _, _) = await AdaInConflictAsync();
        using var _f = f;
        f.Repos.BusyMembers = Busy("Ada");
        var line = Assert.Single((await f.Repos.SyncStateAsync(ada.TeamId, Ct)).Members).Line;
        using (var c = Yawble.Core.Storage.Db.Open(f.Db.ConnectionString))
            c.Exec("UPDATE teams SET sync_note = $n, sync_note_at = $a WHERE id = $t;", ("$n", line), ("$a", Start.ToString("O", System.Globalization.CultureInfo.InvariantCulture)), ("$t", ada.TeamId));

        Assert.Empty(await f.Repos.SyncNotesAsync(Ct));
        Assert.Null((await f.Repos.SyncStateAsync(ada.TeamId, Ct)).Note);
    }

    [Fact]
    public async Task TheOverviewAndTheOrgSummary_CountAMemberConflictOnlyOnceEscalated_AndSyncToBaseAnswersTheShape()
    {
        var (f, ada, _, _, clock) = await AdaInConflictAsync();
        using var _f = f;
        await using var engine = Engine(f);
        var rpc = Rpc(f, engine);
        async Task<JsonObject> Org() =>
            OrgSummary.Build(await new AppOrgSummarySource(engine, null, null, null, null, null, () => null, Start).ReadAsync(Ct), DateTimeOffset.UtcNow)["needsYou"]!.AsObject();

        // Handled: Ada is at work.
        f.Repos.BusyMembers = Busy("Ada");
        var overview = await rpc.DispatchAsync("app.overview", null, Ct);
        Assert.Equal(0, overview!["needsYou"]!.GetValue<int>());
        Assert.Empty(overview["alerts"]!.AsArray());
        Assert.Equal(0, (await Org())["total"]!.GetValue<int>());
        var sync = (await rpc.DispatchAsync("teams.syncToBase", new JsonObject { ["teamId"] = ada.TeamId }, Ct))!.AsObject();
        Assert.Null(sync["note"]);
        Assert.Equal(120, sync["staleAfterMinutes"]!.GetValue<int>());
        var entry = Assert.Single(sync["members"]!.AsArray())!.AsObject();
        Assert.Equal(["member", "branch", "repo", "files", "since", "escalated", "reason", "line"], entry.Select(kv => kv.Key));
        Assert.Equal("Ada", entry["member"]!.GetValue<string>());
        Assert.Equal("members/alpha/ada", entry["branch"]!.GetValue<string>());
        Assert.Null(entry["repo"]);
        Assert.Equal(["shared.txt"], entry["files"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Equal("2026-12-06T09:00:00.0000000Z", entry["since"]!.GetValue<string>());
        Assert.False(entry["escalated"]!.GetValue<bool>());
        Assert.Null(entry["reason"]);
        Assert.Contains("does not merge cleanly", entry["line"]!.GetValue<string>());
        Assert.True(sync["on"]!.GetValue<bool>());
        Assert.True(sync.ContainsKey("error"));
        Assert.Null(sync["error"]); // git was read

        // As the app reads it: Ada has no run going or queued and nothing waiting, so once the grace has passed it is the person's.
        f.Repos.BusyMembers = async (teamId, ct) => TeamRepos.BusyMemberNames(await engine.AgentCardsForScreenAsync(teamId, ct));
        clock.Now = Start + TeamRepos.IdleGrace - TimeSpan.FromMinutes(1);
        Assert.Equal(0, (await rpc.DispatchAsync("app.overview", null, Ct))!["needsYou"]!.GetValue<int>());
        clock.Now = Start + TeamRepos.IdleGrace;
        overview = await rpc.DispatchAsync("app.overview", null, Ct);
        Assert.Equal(1, overview!["needsYou"]!.GetValue<int>());
        var alert = Assert.Single(overview["alerts"]!.AsArray())!;
        Assert.Equal("sync", alert["kind"]!.GetValue<string>());
        Assert.Equal("Alpha", alert["team"]!.GetValue<string>());
        var org = await Org();
        Assert.Equal(1, org["total"]!.GetValue<int>());
        Assert.Equal(1, org["syncNotes"]!.GetValue<int>());
        sync = (await rpc.DispatchAsync("teams.syncToBase", new JsonObject { ["teamId"] = ada.TeamId }, Ct))!.AsObject();
        Assert.EndsWith("Ada has no run going or queued, so the team has stopped handling it.", sync["note"]!.GetValue<string>());
        entry = Assert.Single(sync["members"]!.AsArray())!.AsObject();
        Assert.True(entry["escalated"]!.GetValue<bool>());
        Assert.Equal("idle", entry["reason"]!.GetValue<string>());
    }

    private static BusEngine Engine(TeamsFixture f) =>
        new(f.Db.OpenStore(), new ScriptedRunner(), new BusOptions { IdleOffer = false, Repos = f.Repos });

    /// <summary>The RPCs exactly as UiRpc answers them (the RpcDispatcher a window calls).</summary>
    private static RpcDispatcher Rpc(TeamsFixture f, BusEngine engine)
    {
        var terminals = new TerminalHub(new AppEvents());
        var home = OperatingSystem.IsWindows() ? @"C:\Users\pat" : "/home/pat";
        var dataDir = OperatingSystem.IsWindows() ? @"C:\Users\pat\AppData\Local\Yawble\data" : "/home/pat/.local/share/yawble/data";
        var install = OperatingSystem.IsWindows() ? @"C:\Program Files\Yawble" : "/opt/yawble";
        var ui = new UiRpc(engine, new PolicyStore(f.Db.ConnectionString), new MemberLayouts(dataDir, install, home), new FakeModelCredentials(),
            new FakeHostTerminals(terminals, TimeSpan.FromMilliseconds(5)), new FakeInteractiveSessions(terminals, engine), terminals, 16_384);
        return new RpcDispatcher(new Yawble.Core.Sandboxing.SandboxPlatformInfo(), () => [], ui: ui);
    }

    [Fact]
    public async Task AGitReadThatFails_StillAnswersTheStoredNoteAndMembers_WithGitsMessageInError()
    {
        var (f, ada, _, repo, _) = await AdaInConflictAsync();
        using var _f = f;
        f.Repos.BusyMembers = Busy("Ada");
        const string stored = "team/alpha is 1 commit behind main and could not be synced automatically (conflicts in: shared.txt).";
        using (var c = Db.Open(f.Db.ConnectionString))
            c.Exec("UPDATE teams SET sync_note = $n, sync_note_at = $a WHERE id = $t;",
                ("$n", stored), ("$a", Start.ToString("O", System.Globalization.CultureInfo.InvariantCulture)), ("$t", ada.TeamId));
        await using var engine = Engine(f);
        var rpc = Rpc(f, engine);

        // The team repository is no git repository now: its .git points nowhere.
        var dotGit = Path.Combine(repo, ".git");
        var away = Path.Combine(repo, ".git-away");
        Directory.Move(dotGit, away);
        File.WriteAllText(dotGit, "gitdir: " + Path.Combine(repo, "no-such-dir") + "\n");
        try
        {
            var state = await f.Repos.SyncStateAsync(ada.TeamId, Ct);
            Assert.Equal(stored, state.Note);
            var m = Assert.Single(state.Members); // what is kept is not dropped
            Assert.Equal("Ada", m.Member);
            Assert.Equal(Start, m.Since);
            Assert.NotNull(state.Error);
            Assert.Contains("failed", state.Error);

            var sync = (await rpc.DispatchAsync("teams.syncToBase", new JsonObject { ["teamId"] = ada.TeamId }, Ct))!.AsObject();
            Assert.Equal(stored, sync["note"]!.GetValue<string>());
            Assert.Equal("Ada", Assert.Single(sync["members"]!.AsArray())!["member"]!.GetValue<string>());
            Assert.Equal(state.Error, sync["error"]!.GetValue<string>());
            Assert.True(sync["on"]!.GetValue<bool>());
            Assert.Equal(120, sync["staleAfterMinutes"]!.GetValue<int>());

        }
        finally
        {
            File.Delete(dotGit);
            Directory.Move(away, dotGit);
        }

        var again = await f.Repos.SyncStateAsync(ada.TeamId, Ct);
        Assert.Null(again.Error);
        Assert.Equal(stored, again.Note);
        Assert.Equal(Start, Assert.Single(again.Members).Since);
    }

    [Fact]
    public async Task SettingOnWhileGitFails_StillApplies_AndAnswers()
    {
        var (f, ada, _, repo, _) = await AdaInConflictAsync();
        using var _f = f;
        await using var engine = Engine(f);
        var rpc = Rpc(f, engine);
        f.Repos.SetSyncsToBase(ada.TeamId, false); // nothing kept, nothing read
        var dotGit = Path.Combine(repo, ".git");
        var away = Path.Combine(repo, ".git-away");
        Directory.Move(dotGit, away);
        File.WriteAllText(dotGit, "gitdir: " + Path.Combine(repo, "no-such-dir") + "\n");
        try
        {
            var sync = (await rpc.DispatchAsync("teams.syncToBase", new JsonObject { ["teamId"] = ada.TeamId, ["on"] = true }, Ct))!.AsObject();
            Assert.True(sync["on"]!.GetValue<bool>());
            Assert.True(f.Repos.SyncsToBase(ada.TeamId));
            Assert.Empty(sync["members"]!.AsArray());
            Assert.Null(sync["note"]);
            Assert.Contains("failed", sync["error"]!.GetValue<string>());
        }
        finally
        {
            File.Delete(dotGit);
            Directory.Move(away, dotGit);
        }
    }

    [Fact]
    public async Task AnIdleMembersConflict_IsNotEscalatedAt9Minutes_IsAt10_AndTheTimerFiresAtTheGrace()
    {
        var clock = new TimerClock(Start);
        var (f, ada, _, _, _) = await AdaInConflictAsync(clock);
        using var _f = f;
        f.Repos.BusyMembers = Busy(); // Ada's run ended with nothing queued: the fetch-back found the conflict
        var fired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // Armed when the conflict was first kept: a second past the grace.
        Assert.Equal(Start + TeamRepos.IdleGrace, f.Repos.NextEscalationAt());
        var timer = clock.Armed();
        Assert.Equal(TeamRepos.IdleGrace + TimeSpan.FromSeconds(1), timer.Due);

        clock.Now = Start + TimeSpan.FromMinutes(9);
        Assert.Empty(await f.Repos.SyncNotesAsync(Ct));
        var m = Assert.Single((await f.Repos.SyncStateAsync(ada.TeamId, Ct)).Members);
        Assert.False(m.Escalated);
        Assert.Null(m.Reason);
        await f.Repos.CheckEscalationsAsync(Ct);
        Assert.False(await f.Repos.CheckEscalationsAsync(Ct));
        Assert.Same(timer, clock.Armed()); // still waiting for the grace

        // At exactly the grace it counts.
        clock.Now = Start + TeamRepos.IdleGrace;
        m = Assert.Single((await f.Repos.SyncStateAsync(ada.TeamId, Ct)).Members);
        Assert.True(m.Escalated);
        Assert.Equal(TeamRepos.ReasonIdle, m.Reason);

        // The timer fires: the idle escalation arrives without another read.
        clock.Now = Start + TeamRepos.IdleGrace + TimeSpan.FromSeconds(1);
        f.Repos.SyncNotesChanged = () => fired.TrySetResult();
        timer.Fire();
        await fired.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        var counted = Assert.Single(await f.Repos.SyncNotesAsync(Ct));
        Assert.EndsWith("Ada has no run going or queued, so the team has stopped handling it.", counted.Note);
        Assert.Equal(Start + TeamRepos.IdleGrace, counted.At);
        Assert.Equal(Start + TeamRepos.StaleAfter, f.Repos.NextEscalationAt()); // next: the stale limit
        Assert.Equal(TeamRepos.StaleAfter - TeamRepos.IdleGrace, clock.Armed().Due);
    }

    // ------------------------------------------------------------------ a branch moved by hand, and Sync now looking at the clone

    private static string Staged(string repo, string branch) => AgentGit.Host(repo, "rev-parse", TeamRepos.FetchStagingPrefix + branch);

    private const string AdaBranch = "members/alpha/ada";

    private static string? LastError(TeamsFixture f, MemberRef member)
    {
        using var c = Db.Open(f.Db.ConnectionString);
        return c.Scalar("SELECT last_error FROM member_clones WHERE member_id = $m;", ("$m", member.Id)) as string;
    }

    [Fact]
    public async Task ARealign_AfterAParkedConflict_LeavesNoNoticeAndNoMember_AndSyncNowBringsNothingBack()
    {
        var (f, ada, clone, repo, _) = await AdaInConflictByFetchBackAsync();
        using var _f = f;
        var cloneSha = AgentGit.Ok(clone, "rev-parse", "HEAD");
        Assert.Equal(cloneSha, Staged(repo, AdaBranch));
        Assert.Single((await f.Repos.SyncStateAsync(ada.TeamId, Ct)).Members);
        Assert.Contains("does not merge cleanly", LastError(f, ada));

        var done = await f.Repos.GitBranchRealignAsync(ada.TeamId, "Alpha", null, "Ada", null, ct: Ct);

        Assert.True(done.Changed);
        Assert.Equal(cloneSha, AgentGit.Host(repo, "rev-parse", "refs/heads/" + AdaBranch));
        Assert.Equal(cloneSha, Staged(repo, AdaBranch));
        var state = await f.Repos.SyncStateAsync(ada.TeamId, Ct);
        Assert.Empty(state.Members);
        Assert.Null(state.Note);
        Assert.Null(LastError(f, ada));
        Assert.Null(done.ConflictNote);
        Assert.DoesNotContain("conflict notice", done.Message);
        Assert.False(GitRoutes.RealignJson(done).ContainsKey("conflictNote"));
        await f.Repos.SyncNowAsync(ada.TeamId, "Alpha", Ct);
        Assert.Empty((await f.Repos.SyncStateAsync(ada.TeamId, Ct)).Members);
        Assert.Equal(cloneSha, Staged(repo, AdaBranch));
    }

    [Fact]
    public async Task ARealign_WhereTheTeamsCopyIsAlreadyAtTheClone_StillClearsTheConflict()
    {
        var (f, ada, clone, repo, _) = await AdaInConflictByFetchBackAsync();
        using var _f = f;
        // Her clone's tip is amended to another conflicting commit, and the team's copy is already there.
        File.WriteAllText(Path.Combine(clone.ClonePath, "shared.txt"), "ada's other version\n");
        AgentGit.Ok(clone, "add", "shared.txt");
        AgentGit.Ok(clone, "commit", "-q", "--amend", "-m", "amended");
        var amended = AgentGit.Ok(clone, "rev-parse", "HEAD");
        AgentGit.Host(repo, "fetch", "-q", Path.Combine(clone.ClonePath, ".git"), "+refs/heads/" + AdaBranch + ":refs/heads/" + AdaBranch);
        Assert.Equal(amended, AgentGit.Host(repo, "rev-parse", "refs/heads/" + AdaBranch));
        Assert.Single((await f.Repos.SyncStateAsync(ada.TeamId, Ct)).Members);

        var done = await f.Repos.GitBranchRealignAsync(ada.TeamId, "Alpha", null, "Ada", null, ct: Ct);

        Assert.False(done.Changed);
        Assert.Contains("already", done.Message);
        Assert.Null(done.ConflictNote);
        Assert.DoesNotContain("conflict notice", done.Message);
        Assert.False(GitRoutes.RealignJson(done).ContainsKey("conflictNote"));
        Assert.Equal(amended, Staged(repo, AdaBranch));
        Assert.Empty((await f.Repos.SyncStateAsync(ada.TeamId, Ct)).Members);
    }

    /// <summary>A stale .lock beside the parked ref: git cannot update that ref.</summary>
    private static string LockParked(string repo)
    {
        var lockPath = AgentGit.Host(repo, "rev-parse", "--git-path", TeamRepos.FetchStagingPrefix + AdaBranch + ".lock").Trim();
        if (!Path.IsPathRooted(lockPath)) lockPath = Path.GetFullPath(Path.Combine(repo, lockPath));
        Directory.CreateDirectory(Path.GetDirectoryName(lockPath)!);
        File.WriteAllText(lockPath, "");
        return lockPath;
    }

    /// <summary>The answer carries only the sentence about the conflict notice, trimmed, as its own field; the message ends with it.</summary>
    private static void AssertConflictNote(TeamGitRealign done)
    {
        Assert.NotNull(done.ConflictNote);
        Assert.StartsWith("The conflict notice for this branch may stay, because ", done.ConflictNote);
        Assert.EndsWith("; if it does, Sync now tries again.", done.ConflictNote);
        Assert.Equal(done.ConflictNote.Trim(), done.ConflictNote);
        Assert.EndsWith(done.ConflictNote, done.Message);
        Assert.DoesNotContain("restore with", done.ConflictNote);
        Assert.Equal(done.ConflictNote, GitRoutes.RealignJson(done)["conflictNote"]!.GetValue<string>());
    }

    [Fact]
    public void TheRealignAnswer_HasConflictNoteOnlyWhenThereIsOne_AndItsMessageIsUnchanged()
    {
        var without = new TeamGitRealign("main", "x", "Ada", "a", "b", null, false, true, "realigned x.");
        var json = GitRoutes.RealignJson(without);
        Assert.False(json.ContainsKey("conflictNote"));
        Assert.Equal("realigned x.", json["message"]!.GetValue<string>());
        Assert.Equal(["oldSha", "newSha", "branch", "repo", "member", "originOldSha", "originUpdated", "changed", "message"], json.Select(p => p.Key));

        var note = "The conflict notice for this branch may stay, because the ref is locked; if it does, Sync now tries again.";
        var with = without with { Message = "realigned x. " + note, ConflictNote = note };
        var shown = GitRoutes.RealignJson(with);
        Assert.Equal(note, shown["conflictNote"]!.GetValue<string>());
        Assert.Equal("realigned x. " + note, shown["message"]!.GetValue<string>());

        Assert.False(GitRoutes.RealignJson(without with { ConflictNote = "" }).ContainsKey("conflictNote"));
    }

    [Fact]
    public async Task ARealign_WhenTheParkedRefCannotBeSet_StillRealigns_KeepsTheConflict_AndSaysWhy()
    {
        var (f, ada, clone, repo, _) = await AdaInConflictByFetchBackAsync();
        using var _f = f;
        var cloneSha = AgentGit.Ok(clone, "rev-parse", "HEAD");
        var parked = Staged(repo, AdaBranch);
        LockParked(repo);

        var done = await f.Repos.GitBranchRealignAsync(ada.TeamId, "Alpha", null, "Ada", null, ct: Ct);

        Assert.True(done.Changed);
        Assert.Equal(cloneSha, AgentGit.Host(repo, "rev-parse", "refs/heads/" + AdaBranch));
        Assert.Equal(parked, Staged(repo, AdaBranch));
        // The parked commit is the clone's tip, so the realigned branch holds it and the next look drops the conflict.
        Assert.Empty((await f.Repos.SyncStateAsync(ada.TeamId, Ct)).Members);
        Assert.Contains("could not be set", done.Message);
        Assert.Contains("conflict notice", done.Message);
        Assert.Contains("may stay", done.Message);
        Assert.Contains("Sync now tries again", done.Message);
        AssertConflictNote(done);
        lock (f.Log) Assert.Contains(f.Log, l => l.Contains("could not be set"));
    }

    [Fact]
    public async Task ARealign_WhenTheParkedRefCannotBeSet_AndTheClonesNoLongerHasTheParkedCommit_KeepsTheConflict_AndSaysWhy()
    {
        var (f, ada, clone, repo, _) = await AdaInConflictByFetchBackAsync();
        using var _f = f;
        File.WriteAllText(Path.Combine(clone.ClonePath, "shared.txt"), "ada's other version\n");
        AgentGit.Ok(clone, "add", "shared.txt");
        AgentGit.Ok(clone, "commit", "-q", "--amend", "-m", "amended");
        var amended = AgentGit.Ok(clone, "rev-parse", "HEAD");
        var parked = Staged(repo, AdaBranch);
        Assert.NotEqual(amended, parked);
        LockParked(repo);

        var done = await f.Repos.GitBranchRealignAsync(ada.TeamId, "Alpha", null, "Ada", null, ct: Ct);

        Assert.True(done.Changed);
        Assert.Equal(amended, AgentGit.Host(repo, "rev-parse", "refs/heads/" + AdaBranch));
        Assert.Equal(parked, Staged(repo, AdaBranch));
        Assert.Single((await f.Repos.SyncStateAsync(ada.TeamId, Ct)).Members);
        Assert.Contains("does not merge cleanly", LastError(f, ada));
        Assert.Contains("could not be set", done.Message);
        Assert.Contains("may stay", done.Message);
        Assert.Contains("Sync now tries again", done.Message);
        lock (f.Log) Assert.Contains(f.Log, l => l.Contains("could not be set"));
    }

    [Fact]
    public async Task ARealign_WhereTheTeamsCopyIsAlreadyAtTheClone_AndTheParkedRefCannotBeSet_KeepsTheConflict_AndSaysWhy()
    {
        var (f, ada, clone, repo, _) = await AdaInConflictByFetchBackAsync();
        using var _f = f;
        File.WriteAllText(Path.Combine(clone.ClonePath, "shared.txt"), "ada's other version\n");
        AgentGit.Ok(clone, "add", "shared.txt");
        AgentGit.Ok(clone, "commit", "-q", "--amend", "-m", "amended");
        var amended = AgentGit.Ok(clone, "rev-parse", "HEAD");
        AgentGit.Host(repo, "fetch", "-q", Path.Combine(clone.ClonePath, ".git"), "+refs/heads/" + AdaBranch + ":refs/heads/" + AdaBranch);
        var parked = Staged(repo, AdaBranch);
        LockParked(repo);

        var done = await f.Repos.GitBranchRealignAsync(ada.TeamId, "Alpha", null, "Ada", null, ct: Ct);

        Assert.False(done.Changed);
        Assert.Equal(amended, AgentGit.Host(repo, "rev-parse", "refs/heads/" + AdaBranch));
        Assert.Equal(parked, Staged(repo, AdaBranch));
        Assert.Single((await f.Repos.SyncStateAsync(ada.TeamId, Ct)).Members);
        Assert.Contains("already at", done.Message);
        Assert.Contains("could not be set", done.Message);
        Assert.Contains("may stay", done.Message);
        Assert.Contains("Sync now tries again", done.Message);
        AssertConflictNote(done);
        lock (f.Log) Assert.Contains(f.Log, l => l.Contains("could not be set"));
    }

    [Fact]
    public async Task APlanOnlyRealign_AndARefusedOne_LeaveTheRefAndTheConflictAsTheyWere()
    {
        var (f, ada, clone, repo, _) = await AdaInConflictByFetchBackAsync();
        using var _f = f;
        var parked = Staged(repo, AdaBranch);
        var cloneSha = AgentGit.Ok(clone, "rev-parse", "HEAD");

        await f.Repos.GitBranchRealignAsync(ada.TeamId, "Alpha", null, "Ada", null, planOnly: true, ct: Ct);
        var stale = await Assert.ThrowsAsync<TeamGitRefusal>(() =>
            f.Repos.GitBranchRealignAsync(ada.TeamId, "Alpha", null, "Ada", null, expectOld: cloneSha, expectNew: cloneSha, ct: Ct));
        Assert.Equal("stale", stale.Code);
        var running = await Assert.ThrowsAsync<TeamGitRefusal>(() =>
            f.Repos.GitBranchRealignAsync(ada.TeamId, "Alpha", null, "Ada", _ => Task.FromResult<string?>("run 4"), ct: Ct));
        Assert.Equal("running", running.Code);

        Assert.Equal(parked, Staged(repo, AdaBranch));
        Assert.Single((await f.Repos.SyncStateAsync(ada.TeamId, Ct)).Members);
        Assert.Contains("does not merge cleanly", LastError(f, ada));
    }

    [Fact]
    public async Task ARealignOfAClone_ThatCannotBeRead_IsRefused_AndKeepsTheConflict()
    {
        var (f, ada, _, repo, _) = await AdaInConflictAsync();
        using var _f = f;
        var parked = Staged(repo, AdaBranch);

        var refused = await Assert.ThrowsAsync<TeamGitRefusal>(() => f.Repos.GitBranchRealignAsync(ada.TeamId, "Alpha", null, "Ada", null, ct: Ct));

        Assert.Equal("clone", refused.Code);
        Assert.Equal(parked, Staged(repo, AdaBranch));
        Assert.Single((await f.Repos.SyncStateAsync(ada.TeamId, Ct)).Members);
    }

    [Fact]
    public async Task SyncNow_WithAClone_ThatCannotBeRead_KeepsTheConflict()
    {
        var (f, ada, _, repo, _) = await AdaInConflictAsync();
        using var _f = f;
        var parked = Staged(repo, AdaBranch);

        var now = await f.Repos.SyncNowAsync(ada.TeamId, "Alpha", Ct);

        Assert.Equal(parked, Staged(repo, AdaBranch));
        Assert.Single((await f.Repos.SyncStateAsync(ada.TeamId, Ct)).Members);
        // Remaining says why the conflict stays, and what clears it.
        var line = Assert.Single(now.Remaining);
        Assert.StartsWith("Sync now cannot clear Ada's conflict on members/alpha/ada: Ada's clone could not be looked at (", line);
        Assert.Contains("Ada can merge members/alpha/ada from the team bundle and resolve the conflicts, or in Git, Tidy branches, you can realign the branch to the clone or start it again from main.", line);
        // A plain sync (the one before a deliverable) leaves the field empty.
        Assert.Empty((await f.Repos.SyncBranchesAsync(ada.TeamId, "Alpha", "9", Ct, force: true)).Remaining);
    }

    [Fact]
    public async Task SyncNow_WhereTheCloneStillHasTheParkedCommit_KeepsTheConflict()
    {
        var (f, ada, _, repo, _) = await AdaInConflictByFetchBackAsync();
        using var _f = f;
        var parked = Staged(repo, AdaBranch);

        var now = await f.Repos.SyncNowAsync(ada.TeamId, "Alpha", Ct);

        Assert.StartsWith("Sync now cannot clear Ada's conflict on members/alpha/ada: Ada's clone still has that work. Ada can merge", Assert.Single(now.Remaining));
        Assert.Equal(parked, Staged(repo, AdaBranch));
        Assert.Single((await f.Repos.SyncStateAsync(ada.TeamId, Ct)).Members);
        Assert.Equal("", AgentGit.Host(repo, "for-each-ref", "refs/sandbox/lookat/")); // the temporary ref is gone
    }

    [Fact]
    public async Task SyncNow_AfterTheCloneWasResetByHand_DropsTheNotice_ButTheStateReadAloneNeverLooksAtTheClone()
    {
        var (f, ada, clone, repo, _) = await AdaInConflictByFetchBackAsync();
        using var _f = f;
        var parked = Staged(repo, AdaBranch);
        AgentGit.Ok(clone, "reset", "-q", "--hard", "HEAD~1");
        var tip = AgentGit.Ok(clone, "rev-parse", "HEAD");

        Assert.Single((await f.Repos.SyncStateAsync(ada.TeamId, Ct)).Members); // a plain read leaves the clone alone
        Assert.Equal(parked, Staged(repo, AdaBranch));

        await f.Repos.SyncNowAsync(ada.TeamId, "Alpha", Ct);

        Assert.Equal(tip, Staged(repo, AdaBranch));
        var state = await f.Repos.SyncStateAsync(ada.TeamId, Ct);
        Assert.Empty(state.Members);
        Assert.Null(state.Note);
    }

    [Fact]
    public async Task SyncNow_AfterTheCloneWasAmendedToAnotherConflictingCommit_KeepsTheConflict_NowAboutTheNewCommit()
    {
        var (f, ada, clone, repo, _) = await AdaInConflictByFetchBackAsync();
        using var _f = f;
        File.WriteAllText(Path.Combine(clone.ClonePath, "shared.txt"), "ada's amended version\n");
        AgentGit.Ok(clone, "add", "shared.txt");
        AgentGit.Ok(clone, "commit", "-q", "--amend", "-m", "amended");
        var amended = AgentGit.Ok(clone, "rev-parse", "HEAD");

        await f.Repos.SyncNowAsync(ada.TeamId, "Alpha", Ct);

        Assert.Equal(amended, Staged(repo, AdaBranch));
        var kept = Assert.Single((await f.Repos.SyncStateAsync(ada.TeamId, Ct)).Members);
        Assert.Equal(["shared.txt"], kept.Files);
    }

    private static string ExtraGit(string cwd, string home, params string[] args)
    {
        var r = AgentGit.Run(cwd, home, args);
        Assert.True(r.ExitCode == 0, $"git {string.Join(' ', args)}: {r.Stderr}");
        return r.Stdout;
    }

    /// <summary>Ada's work in the writable extra "cloud" is parked as a conflict: the team's copy there is another commit on the same file.</summary>
    private static async Task<(TeamsFixture F, MemberRef Ada, ExtraCheckout Extra, string Workspace, string Cloud, string Parked)> AdaInExtraConflictAsync()
    {
        SandboxGit.RequireLocalTransport();
        var f = new TeamsFixture();
        var (_, ada, _) = f.Team();
        var dir = Path.Combine(f.Db.Dir, "cloud");
        Directory.CreateDirectory(dir);
        var (cloud, _) = TeamReposTests.PersonsRepoWithOrigin(dir);
        await f.Repos.AddExtraAsync(ada.TeamId, "Alpha", "cloud", cloud, null, writable: true, Ct);
        var checkout = await f.Repos.PrepareAsync(ada, Ct);
        var extra = Assert.Single(checkout.Extras);
        File.WriteAllText(Path.Combine(extra.Path, "README.md"), "ada's readme\n");
        ExtraGit(extra.Path, checkout.Workspace, "add", "README.md");
        ExtraGit(extra.Path, checkout.Workspace, "-c", "user.name=a", "-c", "user.email=a@x", "commit", "-q", "-m", "ada readme");
        var parked = ExtraGit(extra.Path, checkout.Workspace, "rev-parse", "HEAD");
        Assert.Null((await f.Repos.FetchBackAsync(ada, Ct)).Error);
        // The team's copy in cloud moves to a conflicting commit of its own; Ada's commit is what is parked.
        TeamSyncTests.BranchWithWork(cloud, AdaBranch, "README.md", "the team's readme\n");
        AgentGit.Host(cloud, "update-ref", TeamRepos.FetchStagingPrefix + AdaBranch, parked);
        var state = await f.Repos.SyncStateAsync(ada.TeamId, Ct);
        Assert.Equal("cloud", Assert.Single(state.Members).Repo);
        return (f, ada, extra, checkout.Workspace, cloud, parked);
    }

    [Fact]
    public async Task InAWritableExtra_ARealignClearsTheConflict()
    {
        var (f, ada, extra, _, cloud, parked) = await AdaInExtraConflictAsync();
        using var _f = f;

        var done = await f.Repos.GitBranchRealignAsync(ada.TeamId, "Alpha", "cloud", "Ada", null, ct: Ct);

        Assert.True(done.Changed);
        Assert.Equal(parked, Staged(cloud, AdaBranch));
        Assert.Equal(parked, AgentGit.Host(cloud, "rev-parse", "refs/heads/" + AdaBranch));
        Assert.Empty((await f.Repos.SyncStateAsync(ada.TeamId, Ct)).Members);
    }

    [Fact]
    public async Task InAWritableExtra_SyncNowDropsTheConflictOfAClonesResetWork_AndKeepsOneItStillHas()
    {
        var (f, ada, extra, workspace, cloud, parked) = await AdaInExtraConflictAsync();
        using var _f = f;

        await f.Repos.SyncNowAsync(ada.TeamId, "Alpha", Ct); // the clone still has it
        Assert.Equal(parked, Staged(cloud, AdaBranch));
        Assert.Single((await f.Repos.SyncStateAsync(ada.TeamId, Ct)).Members);

        ExtraGit(extra.Path, workspace, "reset", "-q", "--hard", "HEAD~1");
        await f.Repos.SyncNowAsync(ada.TeamId, "Alpha", Ct);

        Assert.Empty((await f.Repos.SyncStateAsync(ada.TeamId, Ct)).Members);
        Assert.NotEqual(parked, Staged(cloud, AdaBranch));
    }
}
