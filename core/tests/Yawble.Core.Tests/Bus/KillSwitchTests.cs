using Microsoft.Data.Sqlite;
using Yawble.Core.Bus;
using Yawble.Core.Tests.Policy;
using Yawble.Core.Ui.Routes;
using Xunit;

namespace Yawble.Core.Tests.Bus;

/// <summary>
/// The Kill Switch, with fakes only: every team paused, every agent run, terminal session, host run and script run stopped,
/// the answer's fields, a second call that changes nothing, and a stop that fails without holding back the others.
/// </summary>
public class KillSwitchTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static BusEngine Engine(TempDb db, ScriptedRunner runner) =>
        new(db.OpenStore(), runner, new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(100), IdleOffer = false });

    /// <summary>A run that goes on until it is cancelled (the Kill Switch's stop).</summary>
    private static ScriptedRunner Stuck() =>
        new ScriptedRunner().On("Alpha/Ada", async (_, ct) =>
        {
            try { await Task.Delay(Timeout.Infinite, ct); }
            catch (OperationCanceledException) { }
            return RunResult.Ok;
        });

    private static async Task<(TempDb Db, BusEngine Engine)> Two(ScriptedRunner runner)
    {
        var db = new TempDb();
        var engine = Engine(db, runner);
        await engine.CreateTeamAsync("Alpha", ct: Ct);
        await engine.AddMemberAsync("Alpha", "Ada", ct: Ct);
        await engine.CreateTeamAsync("Beta", ct: Ct);
        await engine.AddMemberAsync("Beta", "Bea", ct: Ct);
        await engine.StartAsync(Ct);
        return (db, engine);
    }

    private static void Sql(TempDb db, string sql)
    {
        using var c = new SqliteConnection(db.ConnectionString);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static async Task<long> IdOf(BusEngine engine, string team) => (await engine.TeamsAsync(Ct)).Single(t => t.Name == team).Id;

    private static void AddHostRun(TempDb db, long id, long team, string state = "running") =>
        Sql(db, $"INSERT INTO host_task_runs (id, team_id, task_name, repo_path, started_at, state) VALUES ({id}, {team}, 'build', 'r', '2026-12-01T00:00:00Z', '{state}');");

    /// <summary>A session whose body waits until it is cancelled; returns once it holds its slot.</summary>
    private static async Task OpenSession(BusEngine engine, string team, string member)
    {
        var admitted = new TaskCompletionSource();
        await engine.RequestSessionAsync(team, member, async ct =>
        {
            admitted.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, ct); }
            catch (OperationCanceledException) { }
        }, Ct);
        await admitted.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
    }

    [Fact]
    public async Task EveryKindOfRunIsStopped_AndEveryTeamIsPaused()
    {
        var runner = Stuck();
        var (db, engine) = await Two(runner);
        using (db)
        await using (engine)
        {
            var alpha = await IdOf(engine, "Alpha");
            var beta = await IdOf(engine, "Beta");
            await engine.PersonTellAsync("Alpha", "Ada", "long job", ct: Ct);
            await Wait.UntilAsync(() => runner.Admitted.Count == 1, "Ada running");
            await OpenSession(engine, "Beta", "Bea");
            AddHostRun(db, 41, alpha);
            var scripts = new List<long> { 7 };
            var hostStopped = new List<long>();
            engine.StopHostRun = id => { hostStopped.Add(id); Sql(db, $"UPDATE host_task_runs SET state = 'stopped' WHERE id = {id};"); return Task.CompletedTask; };
            engine.ScriptRunIdsOf = t => t == beta ? [.. scripts] : [];
            engine.StopScriptRun = id => scripts.Remove(id);

            var result = await engine.KillSwitchAsync(Ct);

            Assert.Equal(2, result.TeamsPaused);
            Assert.Equal(4, result.RunsStopped); // Ada's run, Bea's terminal session, host run 41, script run 7
            Assert.Empty(result.Failed);
            Assert.Equal([41L], hostStopped);
            Assert.Empty(scripts);
            Assert.All(await engine.TeamsAsync(Ct), t => Assert.True(t.Paused));
        }
    }

    [Fact]
    public async Task ASecondCall_IsHarmless_AndNothingNewStartsAfterTheFirst()
    {
        var runner = Stuck();
        var (db, engine) = await Two(runner);
        using (db)
        await using (engine)
        {
            var alpha = await IdOf(engine, "Alpha");
            await engine.PersonTellAsync("Alpha", "Ada", "long job", ct: Ct);
            await Wait.UntilAsync(() => runner.Admitted.Count == 1, "Ada running");
            AddHostRun(db, 5, alpha);
            engine.StopHostRun = id => { Sql(db, $"UPDATE host_task_runs SET state = 'stopped' WHERE id = {id};"); return Task.CompletedTask; };

            var first = await engine.KillSwitchAsync(Ct);
            var second = await engine.KillSwitchAsync(Ct);

            Assert.Equal(2, first.RunsStopped);
            Assert.Equal((2, 0), (second.TeamsPaused, second.RunsStopped));
            Assert.Empty(second.Failed);

            await engine.PersonTellAsync("Alpha", "Ada", "and this", ct: Ct);
            await Task.Delay(300, Ct);
            Assert.Single(runner.Admitted); // the paused team starts nothing
        }
    }

    [Fact]
    public async Task APausedTeamStaysPaused_AndCountsInTeamsPaused()
    {
        var (db, engine) = await Two(new ScriptedRunner());
        using (db)
        await using (engine)
        {
            await engine.PauseTeamAsync("Beta", Ct);
            var result = await engine.KillSwitchAsync(Ct);
            Assert.Equal((2, 0), (result.TeamsPaused, result.RunsStopped));
            Assert.All(await engine.TeamsAsync(Ct), t => Assert.True(t.Paused));
        }
    }

    [Fact]
    public async Task AStopThatFails_IsListed_AndTheOthersStillStop()
    {
        var runner = Stuck();
        var (db, engine) = await Two(runner);
        using (db)
        await using (engine)
        {
            var alpha = await IdOf(engine, "Alpha");
            var beta = await IdOf(engine, "Beta");
            await engine.PersonTellAsync("Alpha", "Ada", "long job", ct: Ct);
            await Wait.UntilAsync(() => runner.Admitted.Count == 1, "Ada running");
            AddHostRun(db, 41, alpha);
            AddHostRun(db, 42, alpha);
            var hostStopped = new List<long>();
            engine.StopHostRun = id =>
            {
                if (id == 41) throw new IOException("the process would not die");
                hostStopped.Add(id);
                return Task.CompletedTask;
            };
            var scripts = new List<long> { 7, 8 };
            engine.ScriptRunIdsOf = t => t == beta ? [.. scripts] : [];
            engine.StopScriptRun = id => id == 7 ? throw new InvalidOperationException("stuck") : scripts.Remove(id);

            var result = await engine.KillSwitchAsync(Ct);

            Assert.Equal(2, result.TeamsPaused);
            Assert.Equal(3, result.RunsStopped); // Ada's run, host run 42, script run 8
            Assert.Equal([42L], hostStopped);
            Assert.Equal([7L], scripts);
            Assert.Equal(2, result.Failed.Count);
            var host = Assert.Single(result.Failed, f => f.Kind == "hostRun");
            Assert.Equal("Alpha", host.Team);
            Assert.Contains("41", host.Id);
            Assert.Equal("the process would not die", host.Reason);
            var script = Assert.Single(result.Failed, f => f.Kind == "scriptRun");
            Assert.Equal(("Beta", "7", "stuck"), (script.Team, script.Id, script.Reason));
        }
    }

    [Fact]
    public async Task TheAnswer_HasExactlyTheContractsFields()
    {
        var json = TeamRoutes.KillSwitchJson(new KillSwitchResult(3, 5,
            [new KillFailure("hostRun", "Alpha", "ALP-T41", "no"), new KillFailure("team", "Beta", "2", "locked")]));
        Assert.Equal(["teamsPaused", "runsStopped", "failed"], json.Select(kv => kv.Key));
        Assert.Equal(3, json["teamsPaused"]!.GetValue<int>());
        Assert.Equal(5, json["runsStopped"]!.GetValue<int>());
        var failed = json["failed"]!.AsArray();
        Assert.Equal(2, failed.Count);
        Assert.Equal(["kind", "team", "id", "reason"], failed[0]!.AsObject().Select(kv => kv.Key));
        Assert.Equal("ALP-T41", failed[0]!["id"]!.GetValue<string>());
        Assert.Equal("team", failed[1]!["kind"]!.GetValue<string>());
        await Task.CompletedTask;
    }

    [Fact]
    public async Task TheHold_IsSetByKillWithHold_RefusesEveryResume_AndSurvivesARestart()
    {
        var (db, engine) = await Two(new ScriptedRunner());
        try
        {
            Assert.False(await engine.KillHeldAsync(Ct));
            var result = await engine.KillSwitchAsync(Ct, hold: true);
            Assert.True(result.Held);
            Assert.Equal(2, result.TeamsPaused);
            Assert.True(await engine.KillHeldAsync(Ct));

            var refused = await Assert.ThrowsAsync<BusRefusal>(() => engine.ResumeTeamAsync("Alpha", Ct));
            Assert.Equal("kill_switch_held", refused.Code);
            Assert.Equal("The organization's Kill Switch is on. An Org Admin must switch it back to ON in Yawble Cloud.", refused.Message);
            Assert.All(await engine.TeamsAsync(Ct), t => Assert.True(t.Paused));

            // Pausing stays allowed.
            await engine.PauseTeamAsync("Alpha", Ct);
        }
        finally { await engine.DisposeAsync(); }

        // A restart: the same database, a new engine.
        var again = Engine(db, new ScriptedRunner());
        try
        {
            Assert.True(await again.KillHeldAsync(Ct));
            await Assert.ThrowsAsync<BusRefusal>(() => again.ResumeTeamAsync("Beta", Ct));
        }
        finally { await again.DisposeAsync(); }
    }

    [Fact]
    public async Task KillWithoutHold_IsAsToday_AndTeamsResumeByHand()
    {
        var (_, engine) = await Two(new ScriptedRunner());
        try
        {
            var result = await engine.KillSwitchAsync(Ct);
            Assert.False(result.Held);
            Assert.False(await engine.KillHeldAsync(Ct));
            await engine.ResumeTeamAsync("Alpha", Ct);
            Assert.False((await engine.TeamsAsync(Ct)).Single(t => t.Name == "Alpha").Paused);
        }
        finally { await engine.DisposeAsync(); }
    }

    [Fact]
    public async Task On_ClearsTheHold_ResumesNothing_AndIsIdempotent()
    {
        var (_, engine) = await Two(new ScriptedRunner());
        try
        {
            await engine.KillSwitchAsync(Ct, hold: true);
            await engine.KillSwitchOnAsync(Ct);
            Assert.False(await engine.KillHeldAsync(Ct));
            Assert.All(await engine.TeamsAsync(Ct), t => Assert.True(t.Paused));
            await engine.KillSwitchOnAsync(Ct);
            Assert.False(await engine.KillHeldAsync(Ct));

            await engine.ResumeTeamAsync("Alpha", Ct);
            Assert.False((await engine.TeamsAsync(Ct)).Single(t => t.Name == "Alpha").Paused);
        }
        finally { await engine.DisposeAsync(); }
    }

    [Fact]
    public async Task TheScreensAreTold_WhenTheHoldIsSet_AndWhenItIsCleared_ButNotOnASecondClear()
    {
        var (_, engine) = await Two(new ScriptedRunner());
        try
        {
            var told = 0;
            engine.ScreensChanged = () => Interlocked.Increment(ref told);

            await engine.KillSwitchAsync(Ct, hold: true);
            Assert.True(Volatile.Read(ref told) >= 1);

            var afterSet = Volatile.Read(ref told);
            await engine.KillSwitchOnAsync(Ct);
            Assert.Equal(afterSet + 1, Volatile.Read(ref told));

            await engine.KillSwitchOnAsync(Ct);
            Assert.Equal(afterSet + 1, Volatile.Read(ref told));
        }
        finally { await engine.DisposeAsync(); }
    }

    [Fact]
    public async Task TheLog_CountsTeamsAlreadyPausedApart()
    {
        var lines = new List<string>();
        using var db = new TempDb();
        var engine = new BusEngine(db.OpenStore(), new ScriptedRunner(), new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(100), IdleOffer = false, Log = l => { lock (lines) lines.Add(l); } });
        try
        {
            await engine.CreateTeamAsync("Alpha", ct: Ct);
            await engine.CreateTeamAsync("Beta", ct: Ct);
            await engine.StartAsync(Ct);
            await engine.PauseTeamAsync("Alpha", Ct);

            var result = await engine.KillSwitchAsync(Ct);

            Assert.Equal(2, result.TeamsPaused);
            lock (lines) Assert.Contains("Kill Switch: 2 team(s) paused (1 already paused), 0 run(s) stopped, 0 failed", lines);
        }
        finally { await engine.DisposeAsync(); }
    }
}