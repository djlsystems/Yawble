using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Yawble.Core.Bus;
using Yawble.Core.Companion;
using Yawble.Core.Concierge;
using Yawble.Core.Provenance;
using Yawble.Core.Storage;
using Yawble.Core.Tasks;
using Yawble.Core.Ui;
using Xunit;

namespace Yawble.Core.Tests.Tasks;

/// <summary>
/// An allowed host task run whose task or checkout is busy waits its turn instead of being refused: the person's answer is
/// recorded, the run is queued ('queued', with the run it waits for), and it starts by itself when the run ahead ends,
/// whatever way that one ended. A queued run can be taken out of the queue (the person's Cancel, a companion client's
/// request_cancel); one a start-time check refuses ends refused and the next still runs; one left by a closed app ends
/// 'not-run' and its asker is told. Fakes only: a temp git checkout, the test program's stand-in task, a temp database.
/// </summary>
[Trait("Speed", "Slow")]
public class HostTaskQueueTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Ada = "Alpha/Ada";

    /// <summary>A "long" task that waits for the returned flag file (outside the checkout), saved with "build" and "second".</summary>
    private static async Task<string> SetUpAsync(TaskFixture f, string longSteps = "")
    {
        var flag = Path.Combine(f.Db.Dir, "go.flag");
        f.Write("scripts/long.task", $"wait-for {flag} 60\n{longSteps}");
        f.Write("scripts/second.task", "print second");
        f.Commit("scripts");
        await f.SaveAsync(f.Def("long", script: "scripts/long.task"));
        await f.SaveAsync(f.Def("build"));
        await f.SaveAsync(f.Def("second", script: "scripts/second.task"));
        return flag;
    }

    /// <summary>Gives "build" a standing approval (asked, Always allow, run once) while nothing else runs.</summary>
    private static async Task AlwaysAllowBuildAsync(TaskFixture f)
    {
        var ask = await f.Request("build");
        Assert.Equal(RequestKind.Asked, ask.Kind);
        await f.Finish(await f.Svc.ApproveAsync(ask.AskId!.Value, always: true, Ct));
    }

    private static async Task<long> StartLongAsync(TaskFixture f)
    {
        var started = await f.Svc.RunNowAsync(f.TeamId, "long", Ct);
        Assert.Equal(RequestKind.Started, started.Kind);
        return started.RunId!.Value;
    }

    private static TaskRunRow Run(TaskFixture f, long id) => f.Svc.Store.Run(id)!;

    private static async Task<TaskRunRow> Over(TaskFixture f, long id)
    {
        await f.Svc.WaitForRunAsync(id).WaitAsync(TimeSpan.FromSeconds(60), Ct);
        return Run(f, id);
    }

    private static TaskWake[] WakesOf(TaskFixture f) { lock (f.Wakes) return [.. f.Wakes]; }

    private static async Task<JsonNode> Rpc(TaskFixture f, string method, JsonObject p)
    {
        var rpc = new HostTaskRpc(f.Svc, _ => ["main"]);
        using (Actor.Use(Actor.Window)) return (await rpc.DispatchAsync(method, p, Ct))!;
    }

    private static JsonObject ListEntry(JsonNode list, string name) =>
        list["tasks"]!.AsArray().Select(t => t!.AsObject()).Single(t => t["def"]!["name"]!.GetValue<string>() == name);

    // ------------------------------------------------------------------ approving while busy

    [Fact]
    public async Task ApprovingWhileTheCheckoutIsBusy_RecordsTheAnswer_QueuesTheRun_AndRunsItWhenTheFirstEnds()
    {
        using var f = new TaskFixture();
        var flag = await SetUpAsync(f);
        var first = await StartLongAsync(f);

        var ask = await f.Request("build"); // a new ask while busy is made as usual
        Assert.Equal(RequestKind.Asked, ask.Kind);
        var approved = await f.Svc.ApproveAsync(ask.AskId!.Value, always: false, Ct);

        var message = $"Allowed: waits for run {first} (long) to finish";
        Assert.Equal(RequestKind.Queued, approved.Kind);
        Assert.Equal(message, approved.Text);
        Assert.Equal(message, approved.Message);
        var queued = approved.RunId!.Value;
        Assert.Equal("approved", f.Svc.Store.Ask(ask.AskId.Value)!.State); // the answer is recorded, not lost
        Assert.True(f.Svc.Store.Task(f.TeamId, "build")!.Allowed);
        Assert.Null(f.Svc.Store.Approval(f.Svc.Store.Task(f.TeamId, "build")!.Id)); // Allow once stores no standing approval

        var row = Run(f, queued);
        Assert.Equal("queued", row.State);
        Assert.Equal(first, row.WaitsForRunId);
        Assert.Equal("long", row.WaitsForTaskName);
        Assert.Equal(ask.AskId, row.AskId);
        Assert.Equal(Ada, row.RequestedBy);

        // The result as the window gets it, the runs list and the task list.
        var result = HostTaskRpc.Result(approved);
        Assert.Equal("queued", result["kind"]!.GetValue<string>());
        Assert.Equal(queued, result["runId"]!.GetValue<long>());
        Assert.Equal(message, result["text"]!.GetValue<string>());
        Assert.False(result.ContainsKey("message"));
        var runs = await Rpc(f, "tasks.runs", new JsonObject { ["teamId"] = f.TeamId });
        var listed = runs.AsArray().Single(r => r!["id"]!.GetValue<long>() == queued)!;
        Assert.Equal("queued", listed["state"]!.GetValue<string>());
        Assert.Equal(first, listed["waitsForRunId"]!.GetValue<long>());
        Assert.Equal("long", listed["waitsForTaskName"]!.GetValue<string>());
        Assert.Null(listed["notRunReason"]);
        var list = await Rpc(f, "tasks.list", new JsonObject { ["teamId"] = f.TeamId });
        Assert.Equal([queued], ListEntry(list, "build")["queuedRunIds"]!.AsArray().Select(x => x!.GetValue<long>()));
        Assert.Empty(ListEntry(list, "long")["queuedRunIds"]!.AsArray());
        Assert.Equal(first, ListEntry(list, "long")["runningRunId"]!.GetValue<long>());
        Assert.Null(ListEntry(list, "build")["runningRunId"]); // a queued run is not running

        // The asker is told at once, in the same words.
        var told = Assert.Single(WakesOf(f), w => w.Progress);
        Assert.Equal(Ada, told.Member);
        Assert.StartsWith(message + "\n", told.Text);
        Assert.Null(told.Run);

        File.WriteAllText(flag, "go");
        var ran = await Over(f, queued);
        Assert.Equal("done", ran.State);
        Assert.Equal(0, ran.ExitCode);
        Assert.Null(ran.WaitsForRunId);
        Assert.Equal("done", Run(f, first).State);
        Assert.True(string.CompareOrdinal(ran.StartedAt, Run(f, first).EndedAt) >= 0);
        var wakes = WakesOf(f);
        Assert.Contains(wakes, w => w.Progress && w.Text.StartsWith($"started: run {queued} of task build", StringComparison.Ordinal));
        Assert.Contains(wakes, w => !w.Progress && w.Run?.Id == queued && w.Text.Contains("exit 0"));
    }

    [Fact]
    public async Task AlwaysAllowWhileBusy_StoresTheApproval_TheRunWaits_AndThenItRuns()
    {
        using var f = new TaskFixture();
        var flag = await SetUpAsync(f);
        var first = await StartLongAsync(f);
        var ask = await f.Request("build");

        var approved = await f.Svc.ApproveAsync(ask.AskId!.Value, always: true, Ct);
        Assert.Equal(RequestKind.Queued, approved.Kind);
        var build = f.Svc.Store.Task(f.TeamId, "build")!;
        Assert.NotNull(f.Svc.Store.Approval(build.Id)); // stored at once, whatever is running
        Assert.Equal("always", await f.Svc.ApprovalStateAsync(build, Ct));
        Assert.Contains(WakesOf(f), w => w.Progress && w.Text.Contains("(Always for this team)"));

        File.WriteAllText(flag, "go");
        Assert.Equal(0, (await Over(f, approved.RunId!.Value)).ExitCode);
        await Over(f, first);
        Assert.Equal(RequestKind.Started, (await f.Request("build")).Kind); // the stored approval covers the next request
    }

    [Fact]
    public async Task AStandingApprovalWhileBusy_AndRunNow_Queue_InRequestOrder()
    {
        using var f = new TaskFixture();
        var flag = await SetUpAsync(f);
        await AlwaysAllowBuildAsync(f);
        var first = await StartLongAsync(f);

        var agent = await f.Request("build"); // the agent's request on a standing approval
        Assert.Equal(RequestKind.Queued, agent.Kind);
        Assert.StartsWith($"Allowed: waits for run {first} (long) to finish (standing approval). Run {agent.RunId} of task build starts by itself", agent.Text);
        var again = await f.Svc.RunNowAsync(f.TeamId, "build", Ct, runAnyway: true); // the same task once more, a run of its own (else it joins the agent's)
        var other = await f.Svc.RunNowAsync(f.TeamId, "second", Ct); // another task on the same checkout
        Assert.Equal(RequestKind.Queued, again.Kind);
        Assert.Equal(RequestKind.Queued, other.Kind);
        Assert.Equal($"Allowed: waits for run {agent.RunId} (build) to finish", again.Text); // behind the one ahead of it, not the running one
        Assert.Equal($"Allowed: waits for run {again.RunId} (build) to finish", other.Text);
        var list = await Rpc(f, "tasks.list", new JsonObject { ["teamId"] = f.TeamId });
        Assert.Equal([agent.RunId!.Value, again.RunId!.Value], ListEntry(list, "build")["queuedRunIds"]!.AsArray().Select(x => x!.GetValue<long>()));

        File.WriteAllText(flag, "go");
        var a = await Over(f, agent.RunId.Value);
        var b = await Over(f, again.RunId.Value);
        var c = await Over(f, other.RunId!.Value);
        Assert.All([a, b, c], r => Assert.Equal(0, r.ExitCode));
        // One at a time, in the order asked: each started after the one ahead of it ended.
        Assert.True(string.CompareOrdinal(a.StartedAt, Run(f, first).EndedAt) >= 0);
        Assert.True(string.CompareOrdinal(b.StartedAt, a.EndedAt) >= 0);
        Assert.True(string.CompareOrdinal(c.StartedAt, b.EndedAt) >= 0);
        Assert.Empty(f.Svc.Store.QueuedRuns());
    }

    // ------------------------------------------------------------------ cancelling a queued run

    [Fact]
    public async Task ThePersonCancelsAQueuedRun_ItEndsNotRun_TheAskerIsTold_AndTheOthersKeepTheirOrder()
    {
        using var f = new TaskFixture();
        var flag = await SetUpAsync(f);
        await AlwaysAllowBuildAsync(f);
        var first = await StartLongAsync(f);
        var agent = await f.Request("build");
        var other = await f.Svc.RunNowAsync(f.TeamId, "second", Ct);
        var queued = agent.RunId!.Value;
        Assert.Equal(queued, Run(f, other.RunId!.Value).WaitsForRunId);

        var cancelled = await Rpc(f, "tasks.cancel", new JsonObject { ["runId"] = queued });
        Assert.True(cancelled["cancelled"]!.GetValue<bool>());
        var row = Run(f, queued);
        Assert.Equal("not-run", row.State);
        Assert.Equal("cancelled by the person", row.NotRunReason);
        Assert.NotNull(row.EndedAt);
        Assert.Null(row.ExitCode);
        Assert.Equal(first, Run(f, other.RunId.Value).WaitsForRunId); // the next one now waits for the running one
        Assert.Equal("queued", Run(f, other.RunId.Value).State);
        var told = Assert.Single(WakesOf(f), w => w.Run?.Id == queued);
        Assert.Equal(Ada, told.Member);
        Assert.Contains("cancelled by the person", told.Text);
        await f.Svc.WaitForRunAsync(queued).WaitAsync(TimeSpan.FromSeconds(5), Ct); // over, it held nothing
        Assert.False(f.Svc.Cancel(queued)); // not queued any more

        File.WriteAllText(flag, "go");
        Assert.Equal(0, (await Over(f, other.RunId.Value)).ExitCode);
        Assert.Equal("not-run", Run(f, queued).State); // it never started
        Assert.Null(Run(f, queued).LogPath);
    }

    [Fact]
    public async Task ACompanionClientCancelsItsOwnQueuedRun_WithRequestCancel_AndNotAnothers()
    {
        using var f = new TaskFixture();
        var flag = await SetUpAsync(f);
        await AlwaysAllowBuildAsync(f);
        var first = await StartLongAsync(f);
        var mine = await f.Svc.RequestAsync(f.TeamId, "build", "need it", ConciergeHostTasks.CompanionPrefix + "cc", 0, 0, Ct);
        var theirs = await f.Svc.RequestAsync(f.TeamId, "build", "need it", ConciergeHostTasks.CompanionPrefix + "other", 0, 0, Ct);
        Assert.Equal(RequestKind.Queued, mine.Kind);
        Assert.Equal(RequestKind.Queued, theirs.Kind);

        var bus = new BusEngine(f.Db.OpenStore(), new UnavailableRunner(), new BusOptions { IdleOffer = false });
        await bus.StartAsync(Ct);
        var clients = new CompanionClientStore(f.Db.ConnectionString);
        var service = new CompanionService(bus, new ConciergeStore(f.Db.ConnectionString), (_, _, _) => Task.FromResult<JsonNode?>(new JsonObject()),
            (_, _) => null, clients, new AuditLog(f.Db.ConnectionString), new AppEvents()) { HostTasks = f.Svc };
        var cc = clients.Add("cc", CompanionLevel.Read, "tester", out _);

        var refused = await service.CallAsync(cc, "request_cancel", new JsonObject { ["id"] = $"run {theirs.RunId}" }, Ct);
        Assert.True(refused.IsError);
        Assert.Equal("queued", Run(f, theirs.RunId!.Value).State);

        var done = await service.CallAsync(cc, "request_cancel", new JsonObject { ["id"] = $"run {mine.RunId}" }, Ct);
        Assert.False(done.IsError, done.Text);
        Assert.Contains("cancelled by the agent", done.Text);
        var row = Run(f, mine.RunId!.Value);
        Assert.Equal("not-run", row.State);
        Assert.Equal("cancelled by the agent", row.NotRunReason);
        Assert.Equal(first, Run(f, theirs.RunId.Value).WaitsForRunId);

        File.WriteAllText(flag, "go");
        Assert.Equal(0, (await Over(f, theirs.RunId.Value)).ExitCode);
        await bus.DisposeAsync();
    }

    [Theory]
    [InlineData("12", 12L)]
    [InlineData("run 12", 12L)]
    [InlineData(" Run 7 ", 7L)]
    [InlineData("r1", null)]
    [InlineData("run", null)]
    [InlineData("0", null)]
    [InlineData("-3", null)]
    [InlineData("99999999999999999999", null)]
    public void RequestCancelReadsAQueuedRunNumber(string id, long? expected) => Assert.Equal(expected, CompanionService.QueuedRunNumber(id));

    // ------------------------------------------------------------------ the run ahead ends badly, or the queued one is refused

    [Fact]
    public async Task TheRunAheadIsStopped_TheNextStillRuns()
    {
        using var f = new TaskFixture();
        await SetUpAsync(f);
        var first = await StartLongAsync(f);
        var next = await f.Svc.RunNowAsync(f.TeamId, "build", Ct);
        Assert.Equal(RequestKind.Queued, next.Kind);

        Assert.True(f.Svc.Cancel(first)); // the running one: stopped
        Assert.Equal("person", (await Over(f, first)).KilledBy);
        Assert.Equal(0, (await Over(f, next.RunId!.Value)).ExitCode);
    }

    [Fact]
    public async Task TheRunAheadFails_TheNextStillRuns()
    {
        using var f = new TaskFixture();
        var flag = await SetUpAsync(f, longSteps: "exit 3");
        var first = await StartLongAsync(f);
        var next = await f.Svc.RunNowAsync(f.TeamId, "build", Ct);

        File.WriteAllText(flag, "go");
        Assert.Equal(3, (await Over(f, first)).ExitCode);
        Assert.Equal(0, (await Over(f, next.RunId!.Value)).ExitCode);
    }

    [Fact]
    public async Task AQueuedRunAStartCheckRefuses_EndsRefusedWithItsReason_AndTheOneAfterItStillRuns()
    {
        using var f = new TaskFixture();
        var flag = await SetUpAsync(f);
        await AlwaysAllowBuildAsync(f);
        var first = await StartLongAsync(f);
        var refusedOne = await f.Request("build");
        var after = await f.Svc.RunNowAsync(f.TeamId, "second", Ct);
        Assert.Equal(RequestKind.Queued, refusedOne.Kind);
        Assert.Equal(RequestKind.Queued, after.Kind);

        f.Svc.Delete(f.TeamId, "build"); // gone while its run waited

        File.WriteAllText(flag, "go");
        var refused = await Over(f, refusedOne.RunId!.Value);
        Assert.Equal("refused", refused.State);
        Assert.Equal("the task was deleted while the run waited", refused.NotRunReason);
        Assert.Contains(WakesOf(f), w => w.Run?.Id == refused.Id && w.Text.Contains("nothing ran") && w.Text.Contains("deleted"));
        Assert.Equal(0, (await Over(f, after.RunId!.Value)).ExitCode);
        Assert.Equal("done", Run(f, first).State);
    }

    [Fact]
    public async Task QueuedRunsTheCheckoutNoLongerAllows_AreRefused_AndNothingStaysStuck()
    {
        using var f = new TaskFixture();
        var flag = await SetUpAsync(f);
        var first = await StartLongAsync(f);
        var one = await f.Svc.RunNowAsync(f.TeamId, "build", Ct);
        var two = await f.Svc.RunNowAsync(f.TeamId, "second", Ct);

        f.Write("stray.txt", "uncommitted"); // the checkout is not clean when their turn comes
        File.WriteAllText(flag, "go");
        await Over(f, first);
        foreach (var id in new[] { one.RunId!.Value, two.RunId!.Value })
        {
            var r = await Over(f, id);
            Assert.Equal("refused", r.State);
            Assert.Contains("uncommitted or untracked", r.NotRunReason);
        }

        File.Delete(Path.Combine(f.Repo, "stray.txt"));
        var free = await f.Svc.RunNowAsync(f.TeamId, "build", Ct); // the keys were all given back
        Assert.Equal(RequestKind.Started, free.Kind);
        Assert.Equal(0, (await Over(f, free.RunId!.Value)).ExitCode);
    }

    // ------------------------------------------------------------------ a restart

    [Fact]
    public async Task OnRestart_AQueuedRunEndsNotRun_ItsAskerIsTold_AndNothingStarts()
    {
        using var f = new TaskFixture();
        await SetUpAsync(f);
        var build = f.Svc.Store.Task(f.TeamId, "build")!;
        // As the app left them when it closed: a run under way, an agent's run and the person's run queued behind it.
        var running = f.Svc.Store.InsertRun(build, f.Repo, null, Ada, "abc", "d", "f", "p", null, null, 5, 9);
        var agents = f.Svc.Store.InsertQueued(build, f.Repo, null, Ada, "abc", "d", "f", "p", null, running, 5, 9);
        var persons = f.Svc.Store.InsertQueued(build, f.Repo, null, null, "abc", "d", "f", "p", Actor.Window, agents, null, null);
        Assert.Equal("queued", Run(f, agents).State);

        // The app starts again: a fresh service on the same database.
        var wakes = new List<TaskWake>();
        var svc = new HostTaskService(f.Db.ConnectionString, f.Git, (_, name) => name == "main" ? new TaskRepoInfo(f.Repo, "main") : null, _ => f.Docs,
            w => { lock (wakes) wakes.Add(w); return Task.CompletedTask; });
        Assert.Equal(1, svc.Recover()); // the running one is interrupted, as before
        Assert.Equal("interrupted", svc.Store.Run(running)!.State);
        foreach (var id in new[] { agents, persons })
        {
            var r = svc.Store.Run(id)!;
            Assert.Equal("not-run", r.State);
            Assert.Equal(HostTaskService.RestartedReason, r.NotRunReason);
            Assert.Equal("the app restarted before it could start", r.NotRunReason);
            Assert.NotNull(r.EndedAt);
            Assert.Null(r.WaitsForRunId);
        }
        Assert.Empty(svc.Store.QueuedRuns());

        await svc.WakeLeftQueuedAsync();
        // The interrupted run's asker is told it did not finish; the person's own run has nobody to wake.
        Assert.Equal(2, wakes.Count);
        var cut = Assert.Single(wakes, w => w.Run?.Id == running);
        Assert.Equal("interrupted", cut.Run!.State);
        Assert.Contains("interrupted (the app or computer stopped)", cut.Text);
        var told = Assert.Single(wakes, w => w.Run?.Id != running);
        Assert.Equal(Ada, told.Member);
        Assert.Equal(5, told.Deliverable);
        Assert.Equal(9, told.CausationSeq);
        Assert.Equal(agents, told.Run!.Id);
        Assert.Equal("not-run", told.Run.State);
        Assert.Contains("the app restarted before it could start", told.Text);
        await svc.WakeLeftQueuedAsync();
        Assert.Equal(2, wakes.Count); // each told once

        // Nothing was resumed: a run now starts at once.
        var now = await svc.RunNowAsync(f.TeamId, "build", Ct);
        Assert.Equal(RequestKind.Started, now.Kind);
        await svc.WaitForRunAsync(now.RunId!.Value).WaitAsync(TimeSpan.FromSeconds(60), Ct);
    }

    // ------------------------------------------------------------------ the migration

    [Fact]
    public void Migration0086_KeepsEveryRunAndItsId_AndAllowsQueuedAndNotRun()
    {
        var dir = Directory.CreateTempSubdirectory("yawble-0086-").FullName;
        var cs = $"Data Source={Path.Combine(dir, "yawble.db")};Pooling=False";
        try
        {
            using (var c = new SqliteConnection(cs))
            {
                c.Open();
                Exec(c, "CREATE TABLE schema_migrations (name TEXT PRIMARY KEY NOT NULL, applied_at TEXT NOT NULL) STRICT;");
                foreach (var name in SchemaMigrator.Available.Where(n => string.CompareOrdinal(n, "0086") < 0))
                {
                    using var stream = typeof(SchemaMigrator).Assembly.GetManifestResourceStream("Yawble.Core.Migrations." + name + ".sql")!;
                    var sql = new StreamReader(stream).ReadToEnd();
                    Exec(c, sql.Contains(SchemaMigrator.ForeignKeysOffMarker, StringComparison.Ordinal) ? "PRAGMA foreign_keys=OFF;" : "PRAGMA foreign_keys=ON;");
                    Exec(c, "BEGIN;" + sql + ";COMMIT;");
                    Exec(c, $"INSERT INTO schema_migrations (name, applied_at) VALUES ('{name}', 'then');");
                }
                Exec(c, "PRAGMA foreign_keys=ON;");
                Exec(c, """
                    INSERT INTO teams (name, created_at) VALUES ('alpha', 'then');
                    INSERT INTO host_tasks (team_id, name, repo, program, args, workdir, timeout_s, env_names, watch, pin_mode, created_at, updated_at)
                        VALUES (1, 'build', 'main', 'p', '[]', '.', 60, '[]', '[]', 'files', 'then', 'then');
                    INSERT INTO host_task_runs (id, task_id, team_id, task_name, repo_path, ask_id, requested_by, started_at, ended_at, commit_sha, exit_code, killed_by,
                        log_path, missing_env, state, via, user_name)
                        VALUES (5, 1, 1, 'build', 'C:\r', 3, 'alpha/Ada', 's5', 'e5', 'abc', 0, NULL, 'C:\l.log', 'FOO', 'done', 'app', 'me'),
                               (9, NULL, 1, 'gone', 'C:\r', NULL, NULL, 's9', 'e9', NULL, NULL, 'app-exit', NULL, NULL, 'interrupted', NULL, NULL);
                    DELETE FROM host_task_runs WHERE id = 9;
                    INSERT INTO host_task_runs (id, team_id, task_name, repo_path, started_at, state) VALUES (9, 1, 'gone', 'C:\r', 's9', 'refused');
                    UPDATE sqlite_sequence SET seq = 12 WHERE name = 'host_task_runs';
                    """);
            }

            SchemaMigrator.Migrate(cs);

            using var db = new SqliteConnection(cs);
            db.Open();
            Assert.Equal("5|1|build|3|alpha/Ada|s5|e5|abc|0|C:\\l.log|FOO|done|app|me|||||",
                Text(db, "SELECT id||'|'||task_id||'|'||task_name||'|'||ask_id||'|'||requested_by||'|'||started_at||'|'||ended_at||'|'||commit_sha||'|'||exit_code||'|'||log_path||'|'||missing_env||'|'||state||'|'||via||'|'||user_name||'|'||ifnull(waits_for_run_id,'')||'|'||ifnull(not_run_reason,'')||'|'||ifnull(deliverable,'')||'|'||ifnull(causation_seq,'')||'|' FROM host_task_runs WHERE id = 5;"));
            Assert.Equal("refused", Text(db, "SELECT state FROM host_task_runs WHERE id = 9;"));
            Assert.Equal("2", Text(db, "SELECT count(*) FROM host_task_runs;"));
            // Ids are never reused: the counter stayed at 12.
            Assert.Equal("13", Text(db, "INSERT INTO host_task_runs (team_id, task_name, repo_path, started_at, state, waits_for_run_id) VALUES (1, 'build', 'C:\\r', 'now', 'queued', 5) RETURNING id;"));
            Assert.Equal("14", Text(db, "INSERT INTO host_task_runs (team_id, task_name, repo_path, started_at, state, not_run_reason) VALUES (1, 'build', 'C:\\r', 'now', 'not-run', 'why') RETURNING id;"));
            Assert.Throws<SqliteException>(() => Text(db, "INSERT INTO host_task_runs (team_id, task_name, repo_path, started_at, state) VALUES (1, 'b', 'C:\\r', 'now', 'waiting');"));
            // The task's delete still lets go of its runs.
            Exec(db, "DELETE FROM host_tasks WHERE id = 1;");
            Assert.Equal("", Text(db, "SELECT ifnull(task_id, '') FROM host_task_runs WHERE id = 5;"));
            var indexes = Text(db, "SELECT group_concat(name, ',') FROM (SELECT name FROM sqlite_master WHERE type = 'index' AND tbl_name = 'host_task_runs' ORDER BY name);");
            // The rebuild keeps its three indexes; a later step may add more (0106: the per-team number).
            foreach (var index in new[] { "ix_host_task_runs_queued", "ix_host_task_runs_running", "ix_host_task_runs_task" })
                Assert.Contains(index, indexes.Split(','));
            Assert.Equal("", Text(db, "SELECT group_concat(name) FROM sqlite_master WHERE name LIKE '%0086%';"));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static void Exec(SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static string Text(SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToString(cmd.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) ?? "";
    }
}
