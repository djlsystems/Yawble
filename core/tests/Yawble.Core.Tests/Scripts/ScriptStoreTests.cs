using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Yawble.Core.Scripts;
using Yawble.Core.Tests.Bus;
using Xunit;

namespace Yawble.Core.Tests.Scripts;

/// <summary>The scripts' tables (migration 0065) through <see cref="ScriptStore"/>. A temporary database only.</summary>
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
    public void AddFindListDelete()
    {
        var s = _store.Add(_team, "build-check", "Build check", "Builds and tests.", _member);
        Assert.Equal(("ops", "build-check", "Build check", _member, 20), (s.Team, s.Key, s.Name, s.MemberId, s.MaxTells));
        Assert.Null(s.SavedCommit);
        Assert.Null(s.TimeoutMin);
        Assert.True(_store.IsScriptMember(_member));
        Assert.Equal("script", ScriptTestKit.Scalar(_db, $"SELECT kind FROM members WHERE id = {_member};"));
        Assert.Equal(s.Id, _store.Find(_team, "build-check")!.Id);
        Assert.Equal(s.Id, _store.OfMember(_member)!.Id);
        Assert.Single(_store.List());
        Assert.Single(_store.List(_team));

        _store.Saved(s.Id, "abc123");
        _store.Limits(s.Id, 30, 5);
        _store.Describe(s.Id, "Build and check", "More.");
        var changed = _store.Get(s.Id)!;
        Assert.Equal(("abc123", 30, 5, "Build and check", "More."), (changed.SavedCommit, changed.TimeoutMin, changed.MaxTells, changed.Name, changed.Description));

        Assert.Throws<SqliteException>(() => _store.Add(_team, "build-check", "Again", "", ScriptTestKit.Member(_db, _team, "Other")));
        _store.Delete(s.Id);
        Assert.Empty(_store.List());
    }

    [Fact]
    public void DeletingTheMemberDeletesTheScript_ItsRunsAndItsSavedValues()
    {
        var s = _store.Add(_team, "a", "A", "", _member);
        var run = _store.StartRun(s.Id, "person", null, null, test: false, working: true);
        _store.SavedSet(s.Id, "last", JsonValue.Create(1), test: false);
        _store.TellSent(run, 0, "f", 7, "ops", "Dev");
        ScriptTestKit.Execute(_db, $"DELETE FROM members WHERE id = {_member};");
        Assert.Empty(_store.List());
        Assert.Null(_store.Run(run));
        Assert.Equal("0", ScriptTestKit.Scalar(_db, "SELECT COUNT(*) FROM script_saved;"));
        Assert.Equal("0", ScriptTestKit.Scalar(_db, "SELECT COUNT(*) FROM script_tells;"));
    }

    [Fact]
    public void ARun_KeepsItsInputItsEndAndTheLastPartOfItsLog()
    {
        var s = _store.Add(_team, "a", "A", "", _member);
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
        var s = _store.Add(_team, "a", "A", "", _member);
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
        var s = _store.Add(_team, "a", "A", "", _member);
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
    public void SavedValues_AreKeptPerScript_ATestRunsApart_AndNullRemovesOne()
    {
        var s = _store.Add(_team, "a", "A", "", _member);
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
        var s = _store.Add(_team, "a", "A", "", _member);
        var run = _store.StartRun(s.Id, "trigger:1", null, "c", false, false);
        _store.TellSent(run, 1, "f2", 12, "ops", "Dev");
        _store.TellSent(run, 0, "f1", 11, "ops", "Dev");
        Assert.Equal([("f1", 11L), ("f2", 12L)], _store.TellsOf(run).Select(t => (t.Fingerprint, t.Deliverable)));
    }

    [Fact]
    public void SettingsAreTheMembers()
    {
        var s = _store.Add(_team, "a", "A", "", _member);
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
    public static long Team(TempDb db, string name) =>
        long.Parse(Scalar(db, $"INSERT INTO teams (name, created_at) VALUES ('{name}', '2026-11-28T00:00:00Z') RETURNING id;")!);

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
}
