using Microsoft.Data.Sqlite;
using Yawble.Core.Bus;
using Xunit;

namespace Yawble.Core.Tests.Bus;

/// <summary>
/// run_items (0096): every item a run carries, by position in the batch (position 0 is the run's causation), written
/// when the run is admitted and gone with the run however the run is deleted.
/// </summary>
public class RunItemsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ABatchedRunRecordsEveryItemInOrder_ASingleItemRunRecordsOne_AndRemovingTheMemberTakesThem()
    {
        using var db = new TempDb();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runner = new ScriptedRunner().On("Alpha/Blocker", async (run, ct) => { await gate.Task.WaitAsync(ct); return RunResult.Ok; });
        await using var engine = new BusEngine(db.OpenStore(), runner, new BusOptions { MaxConcurrentAgents = () => 1, Retros = false });
        await engine.CreateTeamAsync("Alpha", ct: Ct);
        await engine.AddMemberAsync("Alpha", "Blocker", ct: Ct);
        await engine.AddMemberAsync("Alpha", "Ada", ct: Ct);
        await engine.StartAsync(Ct);

        await engine.PersonTellAsync("Alpha", "Blocker", "hold the only slot", ct: Ct);
        await Wait.UntilAsync(() => runner.AdmittedNames().Count == 1, "blocker running");
        var one = await engine.PersonTellAsync("Alpha", "Ada", "one", ct: Ct);
        var other = await engine.PersonTellAsync("Alpha", "Ada", "another deliverable", ct: Ct);
        var two = await engine.PersonTellAsync("Alpha", "Ada", "two", causation: one.Seq, ct: Ct);
        var three = await engine.PersonTellAsync("Alpha", "Ada", "three", causation: one.Seq, ct: Ct);
        await Wait.UntilAsync(async () => (await engine.TeamStatusAsync("Alpha", Ct)).Single(s => s.Name == "Ada").QueuedInstructions == 4, "Ada holding 4");

        gate.SetResult();
        await Wait.UntilAsync(() => engine.IsQuiescentAsync(Ct), "quiet");
        var adaRuns = runner.Admitted.Where(r => r.Member.Name == "Ada").ToList();
        Assert.Equal(2, adaRuns.Count);

        using var reader = db.OpenStore();
        var batched = adaRuns[0].RunId;
        Assert.Equal([one.Seq, two.Seq, three.Seq], reader.RunItems(batched));
        Assert.Equal([.. adaRuns[0].Items.Select(i => i.Seq)], reader.RunItems(batched)); // the prompt's item order
        var row = reader.RunsById([batched]).Single();
        Assert.Equal((one.Seq, 3), (row.CausationSeq, row.Items)); // position 0 is the run's causation; the count matches
        Assert.Equal([other.Seq], reader.RunItems(adaRuns[1].RunId));
        Assert.All(reader.Runs(), r => Assert.Equal(r.Items, reader.RunItems(r.Id).Count)); // every run, the Blocker's too

        var blockerRun = runner.Admitted.Single(r => r.Member.Name == "Blocker").RunId;
        var ada = reader.MemberRows().Single(m => m.Name == "Ada");
        await engine.RemoveMemberAsync(ada.Id, Ct);
        Assert.Empty(reader.RunItems(batched));
        Assert.Empty(reader.RunItems(adaRuns[1].RunId));
        Assert.Single(reader.RunItems(blockerRun)); // another member's run keeps its item
    }

    [Fact]
    public void Migration0096_IsApplied_RefusesADuplicatePositionOrANegativeOne_AndFollowsItsRun()
    {
        using var db = new TempDb();
        long run;
        using (var s = db.OpenStore())
        {
            var ada = s.AddMember(s.CreateTeam("Alpha"), "Ada", MemberRole.Member);
            var seq = s.Append(new NewMessage(MessageTypes.Instruction(ada), BatchText.InstructionPayload("go"), MessageTypes.PersonSource)).Seq;
            run = s.InsertRun(ada.Id, 1, seq, seq, 2, "2026-12-10T00:00:00Z");
            s.InsertRunItems(run, [seq, seq + 100]);
            Assert.Equal([seq, seq + 100], s.RunItems(run));
        }
        using var c = new SqliteConnection(db.ConnectionString);
        c.Open();
        Exec(c, "PRAGMA foreign_keys=ON;");
        Assert.Equal(1L, Scalar(c, "SELECT count(*) FROM schema_migrations WHERE name = '0096_run_items';"));
        Assert.Throws<SqliteException>(() => Exec(c, $"INSERT INTO run_items (run_id, position, seq) VALUES ({run}, 0, 1);"));
        Assert.Throws<SqliteException>(() => Exec(c, $"INSERT INTO run_items (run_id, position, seq) VALUES ({run}, -1, 1);"));
        Assert.Throws<SqliteException>(() => Exec(c, "INSERT INTO run_items (run_id, position, seq) VALUES (999999, 0, 1);")); // no such run

        Exec(c, $"DELETE FROM runs WHERE id = {run};");
        Assert.Equal(0L, Scalar(c, "SELECT count(*) FROM run_items;"));
    }

    private static long Scalar(SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return (long)cmd.ExecuteScalar()!;
    }

    private static void Exec(SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }
}
