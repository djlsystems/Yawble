using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Yawble.Core.Scripts;
using Yawble.Core.Tests.Bus;
using Xunit;

namespace Yawble.Core.Tests.Scripts;

/// <summary>The scripts' tables (a script and the teams' uses of it, migration 0071) through <see cref="ScriptStore"/>. A temporary database only.</summary>
public sealed class ScriptStoreTests : IDisposable
{
    private readonly TempDb _db = new();
    private readonly ScriptStore _store;
    private readonly long _team, _member;

    public ScriptStoreTests()
    {
        _store = new ScriptStore(_db.ConnectionString);
        _team = ScriptTestKit.Team(_db, "ops");
        _member = ScriptTestKit.Member(_db, _team, "Build check");
    }

    public void Dispose() => _db.Dispose();

    [Fact]
    public void AScriptStandsAlone_AndATeamUsesItThroughItsMember()
    {
        var script = _store.Add("build-check", "Build check", "Builds and tests.");
        Assert.Equal(("build-check", "Build check", "Builds and tests.", null, null), (script.Key, script.Name, script.Description, script.SavedCommit, script.Folder));
        Assert.Equal(script.Id, _store.Find("build-check")!.Id);
        Assert.Empty(_store.UsesOf(script.Id)); // used by no team yet
        Assert.False(_store.IsScriptMember(_member));

        var s = _store.Enable(script.Id, _team, _member);
        Assert.NotEqual(script.Id, s.Id); // a use has its own id
        Assert.Equal((script.Id, "ops", "build-check", "Build check", _member, 20), (s.ScriptId, s.Team, s.Key, s.Name, s.MemberId, s.MaxTells));
        Assert.Null(s.SavedCommit);
        Assert.Null(s.TimeoutMin);
        Assert.True(_store.IsScriptMember(_member));
        Assert.Equal("script", ScriptTestKit.Scalar(_db, $"SELECT kind FROM members WHERE id = {_member};"));
        Assert.Equal(s.Id, _store.UseOf(script.Id, _team)!.Id);
        Assert.Equal(s.Id, _store.OfMember(_member)!.Id);
        Assert.Equal(s.Id, _store.OfQualifiedMember("OPS/build check")!.Id);
        Assert.Single(_store.List());
        Assert.Single(_store.UsesOfTeam(_team));
        Assert.Single(_store.AllUses());

        _store.Saved(script.Id, "abc123");
        _store.Limits(s.Id, 30, 5);
        _store.Describe(script.Id, "Build and check", "More.");
        var changed = _store.Use(s.Id)!;
        Assert.Equal(("abc123", 30, 5, "Build and check", "More."), (changed.SavedCommit, changed.TimeoutMin, changed.MaxTells, changed.Name, changed.Description));

        // A key is unique in the app, and a team uses a script once.
        Assert.Throws<SqliteException>(() => _store.Add("build-check", "Again", ""));
        Assert.Throws<SqliteException>(() => _store.Enable(script.Id, _team, ScriptTestKit.Member(_db, _team, "Other")));
        _store.Delete(script.Id);
        Assert.Empty(_store.List());
        Assert.Empty(_store.AllUses());
    }

    [Fact]
    public void TwoTeamsUseOneScript_EachWithItsOwnLimitsRunsSavedValuesAndFailureCount()
    {
        var script = _store.Add("a", "A", "");
        _store.Saved(script.Id, "c0ffee");
        var qa = ScriptTestKit.Team(_db, "qa");
        var ops = _store.Enable(script.Id, _team, _member);
        var other = _store.Enable(script.Id, qa, ScriptTestKit.Member(_db, qa, "A"));
        Assert.Equal(["ops", "qa"], _store.UsesOf(script.Id).Select(u => u.Team));
        Assert.Equal(("c0ffee", "c0ffee"), (ops.SavedCommit, other.SavedCommit)); // every team runs the same saved version

        _store.Limits(ops.Id, 5, 1);
        Assert.Equal((5, 1), (_store.Use(ops.Id)!.TimeoutMin, _store.Use(ops.Id)!.MaxTells));
        Assert.Equal((null, 20), (_store.Use(other.Id)!.TimeoutMin, _store.Use(other.Id)!.MaxTells));

        _store.SavedSet(ops.Id, "seen", JsonValue.Create(1), test: false);
        Assert.Single(_store.SavedAll(ops.Id, false));
        Assert.Empty(_store.SavedAll(other.Id, false));

        var first = _store.StartRun(ops.Id, "trigger:1", null, "c0ffee", false, false);
        var second = _store.StartRun(other.Id, "person", null, null, false, true);
        _store.EndRun(first, ScriptRunStatus.Failed, 1, "x");
        Assert.Equal((ops.Id, script.Id, _team, "ops"), (_store.Run(first)!.UseId, _store.Run(first)!.ScriptId, _store.Run(first)!.TeamId, _store.Run(first)!.Team));
        Assert.Equal([first], _store.Runs(ops.Id, 10).Select(r => r.Id));
        Assert.Equal([second], _store.Runs(other.Id, 10).Select(r => r.Id));
        Assert.Equal([second, first], _store.RunsOfScript(script.Id, 10).Select(r => r.Id));
        Assert.Equal((1, 0), (_store.FailuresInARow(ops.Id), _store.FailuresInARow(other.Id)));
        Assert.True(_store.HasLiveRun(ops.Id));
        _store.SetFailureDecision(ops.Id, 7);
        Assert.Equal((7L, null), (_store.FailureDecision(ops.Id), _store.FailureDecision(other.Id)));
    }

    [Fact]
    public void DeletingTheMemberRemovesTheTeamsUse_ItsRunsAndItsSavedValues_AndTheScriptStays()
    {
        var s = ScriptTestKit.Enabled(_store, _team, "a", "A", "", _member);
        var qa = ScriptTestKit.Team(_db, "qa");
        var other = _store.Enable(s.ScriptId, qa, ScriptTestKit.Member(_db, qa, "A"));
        var run = _store.StartRun(s.Id, "person", null, null, test: false, working: true);
        var kept = _store.StartRun(other.Id, "person", null, null, test: false, working: true);
        _store.SavedSet(s.Id, "last", JsonValue.Create(1), test: false);
        _store.SavedSet(other.Id, "last", JsonValue.Create(2), test: false);
        _store.TellSent(run, 0, "f", 7, "ops", "Dev");
        ScriptTestKit.Execute(_db, $"DELETE FROM members WHERE id = {_member};");
        Assert.Single(_store.List()); // the script stays
        Assert.Equal(["qa"], _store.UsesOf(s.ScriptId).Select(u => u.Team));
        Assert.Null(_store.Run(run));
        Assert.NotNull(_store.Run(kept));
        Assert.Equal("1", ScriptTestKit.Scalar(_db, "SELECT COUNT(*) FROM script_saved;"));
        Assert.Equal("0", ScriptTestKit.Scalar(_db, "SELECT COUNT(*) FROM script_tells;"));

        // A deleted team takes its use with it; the script is then used by no team.
        ScriptTestKit.Execute(_db, $"DELETE FROM teams WHERE id = {qa};");
        Assert.Single(_store.List());
        Assert.Empty(_store.AllUses());
        Assert.Null(_store.Run(kept));
    }

    [Fact]
    public void ARun_KeepsItsInputItsEndAndTheLastPartOfItsLog()
    {
        var s = ScriptTestKit.Enabled(_store, _team, "a", "A", "", _member);
        var run = _store.StartRun(s.Id, "trigger:4", new JsonObject { ["kind"] = "every" }, "c0ffee", test: false, working: false);
        Assert.Equal(ScriptRunStatus.Running, _store.Run(run)!.Status);
        Assert.Equal([run], _store.RunningRuns().Select(r => r.Id));

        _store.AppendLog(run, "start\n");
        _store.AppendLog(run, new string('x', ScriptStore.LogLimit));
        _store.AppendLog(run, "END");
        var log = _store.Run(run)!.Log;
        Assert.Equal(ScriptStore.LogLimit, log.Length);
        Assert.EndsWith("xEND", log);
        Assert.DoesNotContain("start", log);

        _store.SetResult(run, new JsonObject { ["ok"] = true });
        _store.EndRun(run, ScriptRunStatus.Failed, 3, "main.js:14 TypeError");
        var ended = _store.Run(run)!;
        Assert.Equal((ScriptRunStatus.Failed, 3, "main.js:14 TypeError", "c0ffee", "every"), (ended.Status, ended.ExitCode, ended.Reason, ended.Commit, ended.Input!["kind"]!.GetValue<string>()));
        Assert.True(ended.Result!["ok"]!.GetValue<bool>());
        Assert.NotNull(ended.EndedAt);
        Assert.Empty(_store.RunningRuns());
        Assert.Equal([run], _store.Runs(s.Id, 10).Select(r => r.Id));
    }

    [Fact]
    public void AResultOrSavedValueOver64KbIsRefused()
    {
        var s = ScriptTestKit.Enabled(_store, _team, "a", "A", "", _member);
        var run = _store.StartRun(s.Id, "person", null, null, false, true);
        var big = JsonValue.Create(new string('x', ScriptStore.ValueLimit));
        Assert.Throws<ArgumentException>(() => _store.SetResult(run, big));
        Assert.Throws<ArgumentException>(() => _store.SavedSet(s.Id, "v", big, false));
        Assert.Throws<ArgumentException>(() => _store.SavedSet(s.Id, " ", JsonValue.Create(1), false));
        Assert.Null(_store.Run(run)!.Result);
        Assert.Empty(_store.SavedAll(s.Id, false));
    }

    [Fact]
    public void FailuresInARow_CountBackToTheLastSuccess_AndLeaveOutTestSkippedAndStoppedRuns()
    {
        var s = ScriptTestKit.Enabled(_store, _team, "a", "A", "", _member);
        void Ended(string status, bool test = false, bool working = false) =>
            _store.EndRun(_store.StartRun(s.Id, test ? "test" : "trigger:1", null, working ? null : "c", test, working), status, null, null);
        Assert.Equal(0, _store.FailuresInARow(s.Id));
        Ended(ScriptRunStatus.Failed);
        Ended(ScriptRunStatus.Succeeded);
        Ended(ScriptRunStatus.Failed);
        Ended(ScriptRunStatus.Stopped);
        Ended(ScriptRunStatus.TimedOut);
        Ended(ScriptRunStatus.Failed, test: true);
        Ended(ScriptRunStatus.Failed, working: true);
        _store.StartRun(s.Id, "trigger:1", null, "c", false, false, status: ScriptRunStatus.Skipped, reason: "a run is going");
        Assert.Equal(2, _store.FailuresInARow(s.Id));
        Ended(ScriptRunStatus.Succeeded);
        Assert.Equal(0, _store.FailuresInARow(s.Id));

        Assert.Null(_store.FailureDecision(s.Id));
        _store.SetFailureDecision(s.Id, 91);
        Assert.Equal(91, _store.FailureDecision(s.Id));
        _store.SetFailureDecision(s.Id, null);
        Assert.Null(_store.FailureDecision(s.Id));
    }

    [Fact]
    public void SavedValues_AreKeptPerUse_ATestRunsApart_AndNullRemovesOne()
    {
        var s = ScriptTestKit.Enabled(_store, _team, "a", "A", "", _member);
        _store.SavedSet(s.Id, "seen", new JsonArray("a.jpg"), test: false);
        _store.SavedSet(s.Id, "seen", new JsonArray("a.jpg", "b.jpg"), test: false);
        _store.SavedSet(s.Id, "seen", new JsonArray("t.jpg"), test: true);
        Assert.Equal(2, _store.SavedAll(s.Id, false)["seen"]!.AsArray().Count);
        Assert.Single(_store.SavedAll(s.Id, true)["seen"]!.AsArray());
        _store.SavedClearTest(s.Id);
        Assert.Empty(_store.SavedAll(s.Id, true));
        _store.SavedSet(s.Id, "seen", null, test: false);
        Assert.Empty(_store.SavedAll(s.Id, false));
    }

    [Fact]
    public void ARunsWaitingTells_AreListedInOrder()
    {
        var s = ScriptTestKit.Enabled(_store, _team, "a", "A", "", _member);
        var run = _store.StartRun(s.Id, "trigger:1", null, "c", false, false);
        _store.TellSent(run, 1, "f2", 12, "ops", "Dev");
        _store.TellSent(run, 0, "f1", 11, "ops", "Dev");
        Assert.Equal([("f1", 11L), ("f2", 12L)], _store.TellsOf(run).Select(t => (t.Fingerprint, t.Deliverable)));
    }

    [Fact]
    public void SettingsAreTheMembers()
    {
        var s = ScriptTestKit.Enabled(_store, _team, "a", "A", "", _member);
        Assert.Empty(_store.Settings(s.MemberId));
        _store.SetSettings(s.MemberId, new JsonObject { ["threshold"] = 0.6 });
        Assert.Equal(0.6, _store.Settings(s.MemberId)["threshold"]!.GetValue<double>());
    }

    [Fact]
    public void TheMembersTableKeepsItsRowsKindsAndCounter()
    {
        // The template database is every migration applied: an agent member made before reads back as it was.
        var agent = ScriptTestKit.Member(_db, _team, "Dev");
        Assert.Equal("agent", ScriptTestKit.Scalar(_db, $"SELECT kind FROM members WHERE id = {agent};"));
        Assert.True(agent > _member);
        Assert.Equal("1", ScriptTestKit.Scalar(_db, "SELECT COUNT(*) FROM sqlite_master WHERE name = 'ux_members_manager';"));
    }
}

/// <summary>Rows the script tests need around a script: a team and a member.</summary>
internal static class ScriptTestKit
{
    public static long Team(TempDb db, string name)
    {
        OffsetUseIds(db);
        return long.Parse(Scalar(db, $"INSERT INTO teams (name, created_at) VALUES ('{name}', '2026-11-28T00:00:00Z') RETURNING id;")!);
    }

    public static long Member(TempDb db, long teamId, string name, string role = "member") =>
        long.Parse(Scalar(db, $"INSERT INTO members (team_id, name, role, created_at) VALUES ({teamId}, '{name}', '{role}', '2026-11-28T00:00:00Z') RETURNING id;")!);

    public static string? Scalar(TempDb db, string sql)
    {
        using var c = new SqliteConnection(db.ConnectionString);
        c.Open();
        using (var fk = c.CreateCommand()) { fk.CommandText = "PRAGMA foreign_keys = ON;"; fk.ExecuteNonQuery(); }
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar()?.ToString();
    }

    public static void Execute(TempDb db, string sql) => Scalar(db, sql);

    /// <summary>
    /// A script enabled on a team, with the member that stands for it: the team's use of it (its Id is the use's, its
    /// ScriptId the script's). A script of that key that exists is enabled on this team too. Use ids start far from the
    /// scripts' ids here, so a test that hands one where the other is meant fails.
    /// </summary>
    public static ScriptUse Enabled(ScriptStore store, long teamId, string key, string name, string description, long memberId)
    {
        var script = store.Find(key) ?? store.Add(key, name, description);
        return store.Enable(script.Id, teamId, memberId);
    }

    /// <summary>Makes the ids of uses start at 1001, so they never equal a script's id in a test.</summary>
    public static void OffsetUseIds(TempDb db) =>
        Execute(db, "INSERT INTO sqlite_sequence (name, seq) SELECT 'script_uses', 1000 WHERE NOT EXISTS (SELECT 1 FROM sqlite_sequence WHERE name = 'script_uses');");
}
