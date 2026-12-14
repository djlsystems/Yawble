using Microsoft.Data.Sqlite;
using Xunit;
using Yawble.Core.Logs;
using Yawble.Core.Storage;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Transcripts;

namespace Yawble.Core.Tests.Logs;

public sealed class AbandonedTranscriptTests : IDisposable
{
    private readonly TempDb _db = new();
    private static readonly DateTimeOffset Now = new(2026, 11, 13, 12, 0, 0, TimeSpan.Zero);
    private sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }
    private TranscriptStore Store => new(_db.Dir, _db.ConnectionString, new Clock());
    private LogService Logs => new(_db.Dir, _db.ConnectionString, new Clock());
    private static string Ago(int days) => Now.AddDays(-days).ToString("O");

    private void Exec(string sql, params (string, object?)[] args)
    {
        using var c = Db.OpenLog(_db.ConnectionString);
        c.Exec(sql, args);
    }

    private string Abandoned(long id, int age = 90, bool missing = false)
    {
        var path = Path.Combine(_db.Dir, $"output-{id}.log");
        if (!missing)
        {
            File.WriteAllText(path, "output");
            File.SetLastWriteTimeUtc(path, Now.AddDays(-age).UtcDateTime);
        }
        Exec("INSERT INTO transcripts(run_id, member, path, started_at, bytes) VALUES ($r, 'web/Ada', $p, $s, 6);",
            ("$r", id), ("$p", path), ("$s", Ago(120)));
        return path;
    }

    private void Record(long id, string? end, string? endClass)
    {
        Exec("""
            INSERT INTO run_records(id, run_key, team, member, cli, kind, backend, started_at, ended_at, end_class)
            VALUES ($r, $key, 'web', 'Ada', 'fake', 'headless', 'fake', $s, $e, $class);
            """, ("$r", id), ("$key", $"run-{id}"), ("$s", Ago(120)), ("$e", end), ("$class", endClass));
    }

    [Fact]
    public void Sweep_prunes_dead_missing_and_failed_runs_but_keeps_recent_end_and_write_times()
    {
        var gone = Abandoned(1);
        var ended = Abandoned(2);
        Record(2, Ago(60), "completed");
        var failed = Abandoned(3);
        Record(3, Ago(60), "failed");
        var interrupted = Abandoned(4);
        Record(4, null, null);
        Abandoned(5, missing: true);
        var recentEnd = Abandoned(6);
        Record(6, Ago(1), "failed");
        var recentWrite = Abandoned(7, age: 1);

        Logs.Sweep();

        foreach (var id in new long[] { 1, 2, 3, 4, 5 }) Assert.Null(Store.Find(id));
        foreach (var path in new[] { gone, ended, failed, interrupted }) Assert.False(File.Exists(path));
        Assert.Equal(Now.AddDays(-1), Store.Find(6)!.EndedAt);
        Assert.Equal(Now.AddDays(-1), Store.Find(7)!.EndedAt);
        Assert.True(File.Exists(recentEnd));
        Assert.True(File.Exists(recentWrite));
    }

    [Fact]
    public async Task Writer_is_authoritative_before_registry_add_and_after_registry_remove_even_with_a_failed_record()
    {
        await using var writer = Store.Open(10, "web", "Ada");
        Record(10, Ago(90), "failed");
        Exec("UPDATE transcripts SET started_at = $s WHERE run_id = 10;", ("$s", Ago(120)));

        await Task.Run(() => Logs.Sweep());

        Assert.Null(Store.Find(10)!.EndedAt);
        await writer.WriteAsync("still live", TestContext.Current.CancellationToken);
        Assert.True(File.Exists(Store.Find(10)!.Path));
    }

    [Fact]
    public async Task Sweep_crossing_open_keeps_a_live_writer_with_no_run_record()
    {
        var opening = Task.Run(() => Store.Open(12, "web", "Ada"));
        await Task.WhenAll(opening, Task.Run(() => Logs.Sweep()));
        await using var writer = await opening;
        Assert.Null(Store.Find(12)!.EndedAt);
        await writer.WriteAsync("still live", TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Sweep_crossing_writer_disposal_keeps_the_new_end_and_file()
    {
        var writer = Store.Open(11, "web", "Ada");
        await writer.WriteAsync("output", TestContext.Current.CancellationToken);
        Exec("UPDATE transcripts SET started_at = $s WHERE run_id = 11;", ("$s", Ago(120)));
        await Task.WhenAll(Task.Run(() => Logs.Sweep()), Task.Run(async () => await writer.DisposeAsync(), TestContext.Current.CancellationToken));
        Assert.Equal(Now, Store.Find(11)!.EndedAt);
        Assert.True(File.Exists(Store.Find(11)!.Path));
    }

    public void Dispose() => _db.Dispose();
}
