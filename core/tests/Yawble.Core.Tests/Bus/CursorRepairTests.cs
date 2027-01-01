using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Xunit;
using Yawble.Core.Bus;

namespace Yawble.Core.Tests.Bus;

/// <summary>
/// The repair at start of read positions that stand past the end of the message log (left so by a team import): the
/// position goes back to the end, and of the passed-over messages only what arrived here after the import, in a
/// deliverable still open, is delivered. The stale position and the import's number range are written with SQL.
/// </summary>
public class CursorRepairTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string ManagerName = "Alpha/Manager";
    private const string DevName = "Alpha/Dev";

    private sealed class Rig : IDisposable
    {
        public readonly TempDb Db = new();
        public readonly ConcurrentQueue<string> Log = new();

        /// <summary>An engine over the database. Not started: what it is told is appended and nothing is pumped.</summary>
        public BusEngine Engine(ScriptedRunner? runner = null) =>
            new(Db.OpenStore(), runner ?? new ScriptedRunner(),
                new BusOptions { IdleOffer = false, Retros = false, SafetyPoll = TimeSpan.FromMilliseconds(100), Log = Log.Enqueue });

        /// <summary>Team Alpha with its Manager and Dev.</summary>
        public async Task<BusEngine> SetupAsync()
        {
            var engine = Engine();
            await engine.CreateTeamAsync("Alpha", ct: Ct);
            await engine.AddMemberAsync("Alpha", "Dev", ct: Ct);
            return engine;
        }

        public void Sql(string sql)
        {
            using var c = new SqliteConnection(Db.ConnectionString);
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = sql;
            cmd.ExecuteNonQuery();
        }

        public long Number(string sql)
        {
            using var c = new SqliteConnection(Db.ConnectionString);
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = sql;
            return Convert.ToInt64(cmd.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
        }

        public long End => Number("SELECT max(seq) FROM messages;");

        /// <summary>Everything in the log so far came in with an import.</summary>
        public void Imported() => Sql(
            "INSERT INTO app_meta (key, value) VALUES ('board.importedMessages', json_array(json_array(1, (SELECT max(seq) FROM messages))));");

        /// <summary>The subscribers' positions as an import of a longer log left them.</summary>
        public void Stale(params string[] subscribers)
        {
            foreach (var s in subscribers) Sql($"UPDATE cursors SET position = 100000 WHERE subscriber = '{s}';");
        }

        public long Position(string subscriber)
        {
            using var store = Db.OpenStore();
            return store.Cursor(subscriber);
        }

        public IReadOnlyList<(string, long)> Pending()
        {
            using var store = Db.OpenStore();
            return [.. store.Pending().Select(p => (p.Subscriber, p.Seq))];
        }

        /// <summary>The numbers of the messages the member's runs carried.</summary>
        public IReadOnlyList<long> Carried(ScriptedRunner runner, string member)
        {
            using var store = Db.OpenStore();
            return [.. runner.Admitted.Where(r => r.Member.Qualified == member).OrderBy(r => r.RunId).SelectMany(r => store.RunItems(r.RunId))];
        }

        public void Dispose() => Db.Dispose();
    }

    private static Task Quiet(BusEngine engine) => Wait.UntilAsync(() => engine.IsQuiescentAsync(Ct), "quiet");

    private static Message Append(Rig rig, string type, string source, long? cause, JsonObject? payload = null)
    {
        using var store = rig.Db.OpenStore();
        return store.Append(new NewMessage(type, (payload ?? new JsonObject { ["text"] = "x" }).ToJsonString(), source, cause));
    }

    private static Message Nudge(Rig rig, long deliverable) => Append(rig, "agent.instruction." + ManagerName, MessageTypes.HostSource, deliverable,
        new JsonObject { ["text"] = "nothing in motion", [DeliverableStallRules.NudgeMarker] = true });

    [Fact]
    public async Task AnInstructionPassedOverInAnOpenDeliverable_ReachesTheMemberOnce_AndASecondStartChangesNothing()
    {
        using var rig = new Rig();
        Message told;
        await using (var before = await rig.SetupAsync())
        {
            await before.PersonTellAsync("Alpha", "Manager", "history", ct: Ct);
            rig.Imported();
            rig.Stale(ManagerName, DevName);
            told = await before.PersonTellAsync("Alpha", "Manager", "do this now", ct: Ct);
        }

        var runner = new ScriptedRunner();
        await using (var engine = rig.Engine(runner))
        {
            await engine.StartAsync(Ct);
            await Quiet(engine);
        }

        Assert.Equal([ManagerName], runner.AdmittedNames());
        Assert.Equal([told.Seq], rig.Carried(runner, ManagerName));
        Assert.Equal(2, rig.Log.Count(l => l.StartsWith("read position of ", StringComparison.Ordinal)));
        Assert.Contains($"read position of {ManagerName} was past the end of the message log: moved from 100000 to {told.Seq}, 1 passed-over message(s) delivered", rig.Log);
        Assert.Contains($"read position of {DevName} was past the end of the message log: moved from 100000 to {told.Seq}, 0 passed-over message(s) delivered", rig.Log);

        rig.Log.Clear();
        var positions = (rig.Position(ManagerName), rig.Position(DevName));
        var again = new ScriptedRunner();
        await using (var engine = rig.Engine(again))
        {
            await engine.StartAsync(Ct);
            await Quiet(engine);
        }

        Assert.Empty(again.Admitted);
        Assert.Equal(positions, (rig.Position(ManagerName), rig.Position(DevName)));
        Assert.DoesNotContain(rig.Log, l => l.StartsWith("read position of ", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(MessageTypes.DeliverableCompleted)]
    [InlineData(MessageTypes.DeliverableClosed)]
    [InlineData(MessageTypes.DeliverableExpired)]
    public async Task AnEndedDeliverable_WakesNobody_AndALaterInstructionDoes(string end)
    {
        using var rig = new Rig();
        await using (var before = await rig.SetupAsync())
        {
            await before.PersonTellAsync("Alpha", "Manager", "history", ct: Ct);
            rig.Imported();
            rig.Stale(ManagerName, DevName);
            var told = await before.PersonTellAsync("Alpha", "Manager", "passed over", ct: Ct);
            Append(rig, end, MessageTypes.HostSource, told.Seq);
        }

        var runner = new ScriptedRunner();
        await using var engine = rig.Engine(runner);
        await engine.StartAsync(Ct);
        await Quiet(engine);
        Assert.Empty(runner.Admitted);
        Assert.Equal(rig.End, rig.Position(ManagerName));

        var later = await engine.PersonTellAsync("Alpha", "Manager", "new work", ct: Ct);
        await Quiet(engine);
        Assert.Equal([later.Seq], rig.Carried(runner, ManagerName));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ImportedHistory_AndAnythingWhenNoImportIsOnRecord_StartsNoRun(bool onRecord)
    {
        using var rig = new Rig();
        await using (var before = await rig.SetupAsync())
        {
            await before.PersonTellAsync("Alpha", "Manager", "history in an open deliverable", ct: Ct);
            await before.PersonTellAsync("Alpha", "Dev", "history in an open deliverable", ct: Ct);
            if (onRecord) rig.Imported();
            rig.Stale(ManagerName, DevName);
        }

        var runner = new ScriptedRunner();
        await using var engine = rig.Engine(runner);
        await engine.StartAsync(Ct);
        await Quiet(engine);

        Assert.Empty(runner.Admitted);
        Assert.Empty(rig.Pending());
        Assert.Equal((rig.End, rig.End), (rig.Position(ManagerName), rig.Position(DevName)));
        Assert.Equal(!onRecord, rig.Log.Any(l => l.Contains("no import of its team is on record", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task SeveralMessagesAndMembers_EachGetsTheirOwn_NudgesOnlyWhereNoInstructionIs_AndNothingCarriedComesAgain()
    {
        using var rig = new Rig();
        List<(string, long)> expected;
        await using (var before = await rig.SetupAsync())
        {
            var nudgedOnly = await before.PersonTellAsync("Alpha", "Manager", "history", ct: Ct);
            rig.Imported();
            rig.Stale(ManagerName, DevName);
            await before.PauseTeamAsync("Alpha", Ct); // what is delivered waits, so the rows can be read

            var one = await before.PersonTellAsync("Alpha", "Manager", "one", ct: Ct);
            Nudge(rig, one.Seq);
            var two = await before.PersonTellAsync("Alpha", "Manager", "two, in the same deliverable", one.Seq, Ct);
            var toDev = await before.PersonTellAsync("Alpha", "Dev", "three", ct: Ct);
            var handback = Append(rig, MessageTypes.Handback, DevName, one.Seq);
            Nudge(rig, nudgedOnly.Seq);
            var newest = Nudge(rig, nudgedOnly.Seq);

            // Already pending, and already carried by a run: neither is delivered again.
            var waiting = await before.PersonTellAsync("Alpha", "Dev", "already pending", ct: Ct);
            var carried = await before.PersonTellAsync("Alpha", "Dev", "already carried", ct: Ct);
            using var store = rig.Db.OpenStore();
            store.AddPending(DevName, waiting.Seq);
            var run = store.InsertRun(store.Member("Alpha", "Dev")!.Id, 1, carried.Seq, carried.CorrelationId, 1, store.Now());
            store.InsertRunItems(run, [carried.Seq]);
            store.EndRun(run, "completed", null);

            expected = [(ManagerName, one.Seq), (ManagerName, two.Seq), (DevName, toDev.Seq), (ManagerName, handback.Seq), (ManagerName, newest.Seq), (DevName, waiting.Seq)];
        }

        await using var engine = rig.Engine();
        await engine.StartAsync(Ct);

        Assert.Equal(expected.OrderBy(e => e.Item2), rig.Pending().OrderBy(e => e.Item2));
        Assert.Contains(rig.Log, l => l.StartsWith($"read position of {ManagerName} ", StringComparison.Ordinal) && l.EndsWith("4 passed-over message(s) delivered", StringComparison.Ordinal));
        Assert.Contains(rig.Log, l => l.StartsWith($"read position of {DevName} ", StringComparison.Ordinal) && l.EndsWith("1 passed-over message(s) delivered", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheStallCheck_RaisesAMemberThatCannotReceive_WithoutANudge_AndNudgesAHealthyTeamAsBefore()
    {
        using var rig = new Rig();
        await using var engine = await rig.SetupAsync();
        await engine.CreateTeamAsync("Beta", ct: Ct);
        await engine.StartAsync(Ct);
        rig.Stale(ManagerName); // after the start, so the repair has not seen it
        var passedOver = await engine.PersonTellAsync("Alpha", "Manager", "never arrives", ct: Ct);
        var healthy = await engine.PersonTellAsync("Beta", "Manager", "plan the work", ct: Ct);
        await Quiet(engine);

        var first = DateTimeOffset.UtcNow;
        Assert.Equal(0, await engine.CheckStallsAsync(first, Ct));
        var due = first + DeliverableStallRules.DefaultGrace;
        Assert.Equal(2, await engine.CheckStallsAsync(due, Ct));
        await Quiet(engine);

        const string words = "Manager cannot receive messages because its read position is past the end of the message log, and restarting Yawble corrects it";
        using (var store = rig.Db.OpenStore())
        {
            Assert.Single(store.Deliverable(passedOver.Seq), DeliverableStallRules.IsRaise);
            Assert.DoesNotContain(store.Deliverable(passedOver.Seq), DeliverableStallRules.IsNudge);
            Assert.Single(store.Deliverable(healthy.Seq), DeliverableStallRules.IsNudge);
        }
        var raise = Assert.Single(engine.StallRaises(), r => r.Team == "Alpha");
        Assert.Equal(words + ".", raise.Why);
        Assert.Contains(rig.Log, l => l.StartsWith($"deliverable {passedOver.Seq} of Alpha: stalled, raised to the person", StringComparison.Ordinal)
            && l.EndsWith("noFreeSlot=no; " + words, StringComparison.Ordinal));
        Assert.DoesNotContain(rig.Log, l => l.Contains("of Beta", StringComparison.Ordinal) && l.Contains("cannot receive", StringComparison.Ordinal));

        await engine.CheckStallsAsync(due + DeliverableStallRules.DefaultGrace, Ct);
        using var after = rig.Db.OpenStore();
        Assert.Single(after.Deliverable(passedOver.Seq), DeliverableStallRules.IsRaise); // once
    }

    [Fact]
    public void TheWordsForTwoMembersThatCannotReceive_NameBoth() =>
        Assert.StartsWith("Manager and Dev cannot receive messages because their read positions are past",
            DeliverableStallRules.CannotReceiveWords(["Manager", "Dev"]), StringComparison.Ordinal);

    [Fact]
    public async Task WithTheNewestRowsDeleted_AHealthyPositionStays_AStaleOneIsCorrected_AndTheNextInstructionWakes()
    {
        using var rig = new Rig();
        long given;
        await using (var before = await rig.SetupAsync())
        {
            await before.PersonTellAsync("Alpha", "Manager", "history", ct: Ct);
            rig.Imported();
            await before.PersonTellAsync("Alpha", "Dev", "deleted later", ct: Ct);
            given = rig.End;
            var kept = rig.Number("SELECT min(seq) FROM messages;");
            rig.Sql($"DELETE FROM messages WHERE seq > {kept};");
            rig.Sql($"UPDATE cursors SET position = {given} WHERE subscriber = '{DevName}';"); // it read what is gone now
            rig.Stale(ManagerName);
        }

        var runner = new ScriptedRunner();
        await using var engine = rig.Engine(runner);
        await engine.StartAsync(Ct);
        await Quiet(engine);

        Assert.Equal((given, given), (rig.Position(DevName), rig.Position(ManagerName)));
        Assert.DoesNotContain(rig.Log, l => l.StartsWith($"read position of {DevName} ", StringComparison.Ordinal));
        Assert.Empty(runner.Admitted);

        var next = await engine.PersonTellAsync("Alpha", "Manager", "new work", ct: Ct);
        await Quiet(engine);
        Assert.Equal([next.Seq], rig.Carried(runner, ManagerName));
    }
}
