using System.Text.Json.Nodes;
using Yawble.Core.Logs;
using Yawble.Core.Scripts;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Scripts;
using Xunit;

namespace Yawble.Core.Tests.Logs;

/// <summary>
/// The Script runs log over a real migrated database, its rows written by the script store as a run writes them: one
/// row per run with its team, script, what started it, what ran, the outcome and the reason; the filters; and its
/// pruning: an ended run older than the retention goes, each script's newest 20 ended runs and a run still going stay.
/// Every script and run is made up here.
/// </summary>
public sealed class ScriptRunsLogTests : IDisposable
{
    private static readonly DateTimeOffset Start = new(2026, 11, 13, 12, 0, 0, TimeSpan.Zero);
    private readonly TempDb _db = new();
    private readonly Clock _clock = new(Start);
    private readonly LogService _logs;
    private readonly ScriptStore _store;
    private readonly ScriptUse _sorter, _mail, _report;

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }

    public ScriptRunsLogTests()
    {
        _logs = new LogService(_db.Dir, _db.ConnectionString, _clock);
        _store = new ScriptStore(_db.ConnectionString, _clock);
        var photos = ScriptTestKit.Team(_db, "Photos");
        var ops = ScriptTestKit.Team(_db, "Ops");
        _sorter = ScriptTestKit.Enabled(_store, photos, "photo-sorter", "Photo sorter", "", ScriptTestKit.Member(_db, photos, "Photo sorter"));
        _mail = ScriptTestKit.Enabled(_store, photos, "mail-filer", "Mail filer", "", ScriptTestKit.Member(_db, photos, "Mail filer"));
        _report = ScriptTestKit.Enabled(_store, ops, "weekly-report", "Weekly report", "", ScriptTestKit.Member(_db, ops, "Weekly report"));
    }

    public void Dispose() => _db.Dispose();

    /// <summary>One run as the runner records it: started, <paramref name="seconds"/> later ended (null: still going).</summary>
    private long Run(ScriptUse script, string startedBy, string? status, int? exit = null, string? reason = null, bool test = false, bool working = false,
        string? commit = "0123456789abcdef0123", double seconds = 2)
    {
        _clock.Advance(TimeSpan.FromMinutes(1));
        var id = _store.StartRun(script.Id, startedBy, new JsonObject { ["kind"] = "person" }, working ? null : commit, test, working);
        _store.AppendLog(id, "output that stays on the script's page\n");
        if (status is null) return id;
        _clock.Advance(TimeSpan.FromSeconds(seconds));
        _store.EndRun(id, status, exit, reason);
        return id;
    }

    private List<JsonObject> Rows(LogQuery q)
    {
        _clock.Advance(TimeSpan.FromSeconds(1)); // read a moment after the last run was written
        return _logs.Query(q)["rows"]!.AsArray().Select(r => r!.AsObject()).ToList();
    }

    private static string? S(JsonObject row, string key) => row[key]?.GetValue<string>();

    [Fact]
    public void TheSource_IsListedUnderWorkHistory_WithItsColumns_AndIsKeptThirtyDays()
    {
        var source = _logs.Sources().Select(s => s!.AsObject()).Single(s => S(s, "id") == LogSources.ScriptRuns);
        Assert.Equal(("Script runs", "Work history"), (S(source, "title"), S(source, "group")));
        Assert.Equal(["at", "team", "script", "startedBy", "ran", "status", "reason", "exit", "duration", "ended", "run"],
            source["columns"]!.AsArray().Select(c => c!["key"]!.GetValue<string>()));
        Assert.Equal(["team", "script", "ran", "status"],
            source["columns"]!.AsArray().Where(c => c!["filter"]!.GetValue<bool>()).Select(c => c!["key"]!.GetValue<string>()));
        Assert.Equal((true, true, false, false), (source["team"]!.GetValue<bool>(), source["member"]!.GetValue<bool>(), source["app"]!.GetValue<bool>(), source["levels"]!.GetValue<bool>()));
        Assert.True(source["prunable"]!.GetValue<bool>());
        Assert.Equal(30, source["retentionDays"]!.GetValue<int>());
        Assert.Contains("newest 20 ended runs in a team and a run still going are never pruned", S(source, "loss"));
        Assert.Contains("why it failed", S(source, "about"));
    }

    [Fact]
    public void EachRun_IsOneRow_WithTeamScriptStartOutcomeAndTheReasonOfAFailure()
    {
        var ok = Run(_sorter, "trigger:4", ScriptRunStatus.Succeeded, exit: 0, seconds: 3.5);
        var failed = Run(_sorter, "tell", ScriptRunStatus.Failed, exit: 1, reason: "main.js:14 TypeError: files is not iterable");
        var skipped = _store.StartRun(_sorter.Id, "trigger:4", null, _sorter.SavedCommit, false, false, status: ScriptRunStatus.Skipped, reason: ScriptRunner.AlreadyRunning);
        var test = Run(_mail, "test", ScriptRunStatus.TimedOut, reason: "it passed its timeout of 5 min", test: true, working: true);
        var working = Run(_mail, "person", ScriptRunStatus.Stopped, reason: "stopped", working: true);
        var going = Run(_report, "agent:Dev", null);

        var rows = Rows(new LogQuery(LogSources.ScriptRuns));
        // Newest first.
        Assert.Equal([going, working, test, skipped, failed, ok], rows.Select(r => r["run"]!.GetValue<long>()));

        var row = rows.Single(r => r["run"]!.GetValue<long>() == failed);
        Assert.Equal(("Photos", "Photo sorter", "tell", "version 01234567", "failed", "main.js:14 TypeError: files is not iterable", 1L, 2.0),
            (S(row, "team"), S(row, "script"), S(row, "startedBy"), S(row, "ran"), S(row, "status"), S(row, "reason"), row["exit"]!.GetValue<long>(), row["duration"]!.GetValue<double>()));
        Assert.Equal(failed.ToString(), S(row, "_id"));
        Assert.NotNull(S(row, "at"));
        Assert.NotNull(S(row, "ended"));
        // The run's output is not a column: it is on the script's page.
        Assert.DoesNotContain(row, kv => kv.Value is JsonValue v && v.TryGetValue<string>(out var s) && s.Contains("output that stays"));

        row = rows.Single(r => r["run"]!.GetValue<long>() == ok);
        Assert.Equal(("trigger:4", "succeeded", null, 0L, 3.5), (S(row, "startedBy"), S(row, "status"), S(row, "reason"), row["exit"]!.GetValue<long>(), row["duration"]!.GetValue<double>()));

        row = rows.Single(r => r["run"]!.GetValue<long>() == skipped);
        Assert.Equal(("skipped", ScriptRunner.AlreadyRunning), (S(row, "status"), S(row, "reason")));

        row = rows.Single(r => r["run"]!.GetValue<long>() == test);
        Assert.Equal(("Mail filer", "test", "test run", "timed_out", "it passed its timeout of 5 min"), (S(row, "script"), S(row, "startedBy"), S(row, "ran"), S(row, "status"), S(row, "reason")));
        Assert.Equal("working files", S(rows.Single(r => r["run"]!.GetValue<long>() == working), "ran"));

        // A run still going: no end, no seconds yet.
        row = rows.Single(r => r["run"]!.GetValue<long>() == going);
        Assert.Equal(("Ops", "Weekly report", "agent:Dev", "running"), (S(row, "team"), S(row, "script"), S(row, "startedBy"), S(row, "status")));
        Assert.Null(row["ended"]);
        Assert.Null(row["duration"]);
        Assert.Null(row["exit"]);
    }

    [Fact]
    public void ItFilters_ByTeam_ByAScriptsMember_ByOutcome_AndByText_AndOffersTheValues()
    {
        Run(_sorter, "trigger:4", ScriptRunStatus.Succeeded, exit: 0);
        Run(_sorter, "tell", ScriptRunStatus.Failed, exit: 1, reason: "the mailbox refused the sign-in");
        Run(_mail, "person", ScriptRunStatus.Failed, exit: 1, reason: "main.js:3 ReferenceError: x is not defined", working: true);
        Run(_report, "trigger:9", ScriptRunStatus.Succeeded, exit: 0);

        Assert.Equal(["Photos", "Photos", "Photos"], Rows(new LogQuery(LogSources.ScriptRuns, Team: "Photos")).Select(r => S(r, "team")));
        Assert.Equal(["Weekly report"], Rows(new LogQuery(LogSources.ScriptRuns, Team: "Ops")).Select(r => S(r, "script")));
        // The Member filter takes a script's member: that script's runs only.
        Assert.Equal(["Photo sorter", "Photo sorter"], Rows(new LogQuery(LogSources.ScriptRuns, Member: "Photos/Photo sorter")).Select(r => S(r, "script")));
        Assert.Empty(Rows(new LogQuery(LogSources.ScriptRuns, Member: "Photos/Nobody")));

        var failed = Rows(new LogQuery(LogSources.ScriptRuns, Filters: new Dictionary<string, string> { ["status"] = "failed" }));
        Assert.Equal(["Mail filer", "Photo sorter"], failed.Select(r => S(r, "script")));
        Assert.Equal(["Mail filer"], Rows(new LogQuery(LogSources.ScriptRuns, Filters: new Dictionary<string, string> { ["ran"] = "working files" })).Select(r => S(r, "script")));
        Assert.Equal(["Photo sorter"], Rows(new LogQuery(LogSources.ScriptRuns, Text: "REFUSED the sign-in")).Select(r => S(r, "script")));
        Assert.Equal(["Weekly report"], Rows(new LogQuery(LogSources.ScriptRuns, Filters: new Dictionary<string, string> { ["script"] = "Weekly report" })).Select(r => S(r, "script")));

        Assert.Equal(["failed", "succeeded"], _logs.Values(LogSources.ScriptRuns, "status").Select(v => v!.GetValue<string>()).Order());
        Assert.Equal(["Mail filer", "Photo sorter", "Weekly report"], _logs.Values(LogSources.ScriptRuns, "script").Select(v => v!.GetValue<string>()).Order());
        Assert.Equal(["Ops", "Photos"], _logs.Values(LogSources.ScriptRuns, "team").Select(v => v!.GetValue<string>()).Order());

        // Slowest first, by the Seconds column.
        var bySeconds = Rows(new LogQuery(LogSources.ScriptRuns, Sort: "duration", Descending: true));
        Assert.Equal(4, bySeconds.Count);
    }

    private long RunCount(ScriptUse script) => _store.Runs(script.Id, 500).Count;

    [Fact]
    public void TheDailySweep_DeletesEndedRunsOlderThanThirtyDays_ButNeverAScriptsNewestTwenty_NorARunStillGoing()
    {
        // Photo sorter: 25 old ended runs (one skipped, one with a waiting tell) and one old run still going.
        var first = Run(_sorter, "trigger:4", ScriptRunStatus.Failed, exit: 1, reason: "old failure");
        _store.TellSent(first, 1, "fingerprint", 7, "Photos", "Dev");
        var skipped = _store.StartRun(_sorter.Id, "trigger:4", null, _sorter.SavedCommit, false, false, status: ScriptRunStatus.Skipped, reason: ScriptRunner.AlreadyRunning);
        for (var i = 0; i < 23; i++) Run(_sorter, "trigger:4", ScriptRunStatus.Succeeded, exit: 0);
        // Mail filer: three old ended runs, fewer than twenty.
        for (var i = 0; i < 3; i++) Run(_mail, "person", ScriptRunStatus.Succeeded, exit: 0, working: true);
        var going = Run(_report, "agent:Dev", null);
        _clock.Advance(TimeSpan.FromDays(40));
        // Weekly report: 25 runs that ended today, beside its old run still going.
        for (var i = 0; i < 25; i++) Run(_report, "trigger:9", ScriptRunStatus.Succeeded, exit: 0);
        // Photo sorter again: two runs today, so 27 ended runs, of which the oldest 7 are past the newest 20.
        Run(_sorter, "tell", ScriptRunStatus.Succeeded, exit: 0);
        var latest = Run(_sorter, "tell", ScriptRunStatus.Succeeded, exit: 0);

        var preview = _logs.PrunePreview(LogSources.ScriptRuns, _logs.CutoffFor(_logs.RetentionDays(LogSources.ScriptRuns)));
        Assert.Equal(7, preview.Count);

        var swept = _logs.Sweep();

        Assert.Equal(7, swept[LogSources.ScriptRuns]);
        Assert.Equal(20, RunCount(_sorter));
        Assert.Null(_store.Run(first));
        Assert.Null(_store.Run(skipped));
        Assert.Empty(_store.TellsOf(first)); // a run's waiting tells go with it
        Assert.NotNull(_store.Run(latest));
        Assert.Equal(3, RunCount(_mail));          // old, and all among its newest twenty
        Assert.Equal(26, RunCount(_report));        // none older than thirty days, and the one still going
        Assert.Equal(ScriptRunStatus.Running, _store.Run(going)!.Status);
        Assert.DoesNotContain(first, Rows(new LogQuery(LogSources.ScriptRuns)).Select(r => r["run"]!.GetValue<long>()));
        // The same sweep again finds nothing.
        Assert.DoesNotContain(LogSources.ScriptRuns, _logs.Sweep().Keys);

        // A run that is gone is said to be gone; an id no run ever had is only unknown.
        Assert.True(_store.RunIsGone(first));
        Assert.Contains($"there is no script run {first} any more", _store.NoRunText(first));
        Assert.Contains("30 days", _store.NoRunText(first));
        Assert.False(_store.RunIsGone(latest));
        Assert.False(_store.RunIsGone(latest + 1000));
        Assert.Equal($"there is no script run {latest + 1000}", _store.NoRunText(latest + 1000));
    }

    [Fact]
    public void ARunStillGoingForMonths_Stays_AndOnceItEndsItIsNewAgain()
    {
        var going = Run(_sorter, "trigger:4", null);
        _clock.Advance(TimeSpan.FromDays(45));
        for (var i = 0; i < 25; i++) _store.StartRun(_sorter.Id, "trigger:4", null, _sorter.SavedCommit, false, false, status: ScriptRunStatus.Skipped, reason: ScriptRunner.AlreadyRunning);
        _store.EndRun(going, ScriptRunStatus.Succeeded, 0, null);
        _clock.Advance(TimeSpan.FromDays(1));

        // It started 46 days ago and 25 runs came after it, but it ended yesterday: a run goes by when it ended.
        Assert.DoesNotContain(LogSources.ScriptRuns, _logs.Sweep().Keys);
        Assert.NotNull(_store.Run(going));
    }

    [Fact]
    public void TheRetention_IsTheLogsOwnSetting_ForeverKeepsEveryRun_AndTheRunsStillGoWithTheScript()
    {
        for (var i = 0; i < 22; i++) Run(_sorter, "trigger:4", ScriptRunStatus.Succeeded, exit: 0);
        Run(_mail, "person", ScriptRunStatus.Succeeded, exit: 0);
        _clock.Advance(TimeSpan.FromDays(10));
        for (var i = 0; i < 3; i++) Run(_sorter, "trigger:4", ScriptRunStatus.Succeeded, exit: 0);

        _logs.SetRetention(LogSources.ScriptRuns, 0); // forever
        _clock.Advance(TimeSpan.FromDays(800));
        Assert.DoesNotContain(LogSources.ScriptRuns, _logs.Sweep().Keys);
        Assert.Equal(25, RunCount(_sorter));

        _logs.SetRetention(LogSources.ScriptRuns, 7);
        Assert.Equal(5, _logs.Sweep()[LogSources.ScriptRuns]);
        Assert.Equal(20, RunCount(_sorter));

        // Prune with "all of it" still keeps each script's newest twenty.
        Assert.Equal(0, _logs.Prune(LogSources.ScriptRuns, "9999-12-31"));

        _store.Delete(_sorter.ScriptId);
        Assert.Equal(["Mail filer"], Rows(new LogQuery(LogSources.ScriptRuns)).Select(r => S(r, "script")));
    }
}
