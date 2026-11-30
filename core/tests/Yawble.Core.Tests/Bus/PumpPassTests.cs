using Yawble.Core.Bus;
using Xunit;

namespace Yawble.Core.Tests.Bus;

/// <summary>
/// What one pass of the pump reads. The pass runs after every publish and on the safety poll, so its cost must not
/// follow the number of members or of waiting deliveries: an idle pass is four statements, a pass that delivers costs
/// the same for a small team and a large one, and the store's set reads give what the row-by-row reads give.
/// The engine is not started here, so the only passes are the ones the test runs.
/// </summary>
public class PumpPassTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Rig : IAsyncDisposable
    {
        public readonly TempDb Db = new();
        public readonly ScriptedRunner Runner = new();
        public BusStore Store = null!;
        public BusEngine Engine = null!;

        /// <summary>Team Alpha with its Manager and <paramref name="members"/> members named M1, M2, ...</summary>
        public static async Task<Rig> CreateAsync(int members)
        {
            var rig = new Rig();
            rig.Store = rig.Db.OpenStore();
            rig.Engine = new BusEngine(rig.Store, rig.Runner, new BusOptions { IdleOffer = false, Retros = false });
            await rig.Engine.CreateTeamAsync("Alpha", ct: Ct);
            for (var i = 1; i <= members; i++) await rig.Engine.AddMemberAsync("Alpha", "M" + i, ct: Ct);
            return rig;
        }

        /// <summary>A first pass runs the sweeps that are due at start; after it the trigger sweep's clock stands still.</summary>
        public async Task SettleAsync()
        {
            await Engine.PumpPassAsync(Ct);
            var now = DateTimeOffset.UtcNow;
            Engine.TriggerClock = () => now;
        }

        /// <summary>The statements one pass runs.</summary>
        public async Task<long> PassAsync()
        {
            var before = Store.Queries;
            await Engine.PumpPassAsync(Ct);
            return Store.Queries - before;
        }

        public async ValueTask DisposeAsync()
        {
            await Engine.DisposeAsync();
            Db.Dispose();
        }
    }

    [Theory]
    [InlineData(2)]
    [InlineData(40)]
    public async Task AnIdlePass_IsFourStatements_WhateverTheNumberOfMembers(int members)
    {
        await using var rig = await Rig.CreateAsync(members);
        await rig.SettleAsync();

        // The fewest of three: a pass in which the once-a-minute expiry sweep falls due reads more.
        var statements = new[] { await rig.PassAsync(), await rig.PassAsync(), await rig.PassAsync() }.Min();

        // The end of the log, the cursors behind it, the undelivered rows, the queue.
        Assert.Equal(4, statements);
    }

    [Fact]
    public async Task APassThatDeliversOneMessage_CostsTheSame_ForASmallTeamAndALargeOne()
    {
        async Task<long> DeliverOneAsync(int members)
        {
            await using var rig = await Rig.CreateAsync(members);
            await rig.Engine.PauseTeamAsync("Alpha", Ct); // the delivery waits where it is: no run starts under the count
            await rig.SettleAsync();
            var told = await rig.Engine.PersonTellAsync("Alpha", "M1", "do the thing", ct: Ct);
            var statements = await rig.PassAsync();

            var row = Assert.Single(rig.Store.Pending());
            Assert.Equal(("Alpha/M1", told.Seq, false), (row.Subscriber, row.Seq, row.Started));
            Assert.Empty(rig.Store.Behind(rig.Store.MaxSeq()));
            Assert.All(rig.Store.Subscriptions().Keys, s => Assert.Equal(told.Seq, rig.Store.Cursor(s)));
            return statements;
        }

        var small = await DeliverOneAsync(2);
        var large = await DeliverOneAsync(40);

        Assert.Equal(small, large);
        Assert.InRange(small, 1, 10);
    }

    [Fact]
    public async Task APassOverWaitingWork_CostsTheSame_ForFewWaitingRowsAndMany()
    {
        async Task<long> WaitingAsync(int members, int each)
        {
            await using var rig = await Rig.CreateAsync(members);
            await rig.Engine.PauseTeamAsync("Alpha", Ct);
            await rig.SettleAsync();
            for (var m = 1; m <= members; m++)
                for (var i = 0; i < each; i++)
                    await rig.Engine.PersonTellAsync("Alpha", "M" + m, $"item {i}", ct: Ct);
            await rig.Engine.PumpPassAsync(Ct); // delivers
            Assert.Equal(members * each, rig.Store.Pending(started: false).Count);
            return await rig.PassAsync();
        }

        var few = await WaitingAsync(members: 1, each: 1);
        var many = await WaitingAsync(members: 12, each: 5);

        Assert.Equal(few, many);
        Assert.InRange(few, 1, 8);
    }

    [Fact]
    public async Task APass_DeliversToEachSubscriberFromItsOwnCursor()
    {
        await using var rig = await Rig.CreateAsync(2);
        await rig.Engine.PauseTeamAsync("Alpha", Ct);
        await rig.SettleAsync();

        var first = await rig.Engine.PersonTellAsync("Alpha", "M1", "one", ct: Ct);
        await rig.Engine.AddMemberAsync("Alpha", "Late", ct: Ct); // its cursor starts after the first message
        var toLate = await rig.Engine.PersonTellAsync("Alpha", "Late", "two", ct: Ct);
        var third = await rig.Engine.PersonTellAsync("Alpha", "M1", "three", ct: Ct);
        Assert.Equal(2, rig.Store.Behind(rig.Store.MaxSeq()).Select(b => b.Position).Distinct().Count());

        await rig.Engine.PumpPassAsync(Ct);

        Assert.Equal(
            [("Alpha/M1", first.Seq), ("Alpha/Late", toLate.Seq), ("Alpha/M1", third.Seq)],
            rig.Store.Pending().Select(p => (p.Subscriber, p.Seq)));
        Assert.Empty(rig.Store.Behind(rig.Store.MaxSeq()));

        // A second pass writes nothing twice.
        await rig.Engine.PumpPassAsync(Ct);
        Assert.Equal(3, rig.Store.Pending().Count);
    }

    [Fact]
    public void Behind_GivesTheSubscribersTheCursorReadsGive_AndAdvanceCursorsMovesOnlyThose()
    {
        using var db = new TempDb();
        using var store = db.OpenStore();
        var team = store.CreateTeam("Alpha");
        var other = store.CreateTeam("Beta");
        string[] subscribers = ["Alpha/Manager", "Alpha/Ada", "Beta/Manager", "Beta/NoCursor"];
        store.AddMember(team, "Manager", MemberRole.Manager);
        store.AddMember(team, "Ada", MemberRole.Member);
        store.AddMember(other, "Manager", MemberRole.Manager);
        foreach (var s in subscribers) store.Subscribe(s, "agent.instruction." + s);
        store.Subscribe("Alpha/Manager", MessageTypes.Handback);
        store.Subscribe("Beta/Manager", MessageTypes.Handback);
        for (var i = 0; i < 9; i++) store.Append(new NewMessage(MessageTypes.Progress, "{}", "Alpha/Ada"));
        store.AdvanceCursor("Alpha/Manager", 9); // at the end
        store.AdvanceCursor("Alpha/Ada", 4);
        store.AdvanceCursor("Beta/Manager", 6);
        // Beta/NoCursor has no cursor row: it reads from the start.

        foreach (var end in new long[] { 0, 5, 9 })
        {
            var expected = store.Subscriptions()
                .Where(kv => store.Cursor(kv.Key) < end)
                .Select(kv => (kv.Key, store.Cursor(kv.Key), string.Join(",", kv.Value)))
                .ToArray();
            var behind = store.Behind(end).Select(b => (b.Subscriber, b.Position, string.Join(",", b.Types))).ToArray();
            Assert.Equal(expected, behind);
        }
        Assert.Equal(["Alpha/Ada", "Beta/Manager", "Beta/NoCursor"], store.Behind(9).Select(b => b.Subscriber));

        var before = store.Queries;
        store.AdvanceCursors(5);
        Assert.Equal(1, store.Queries - before);
        Assert.Equal([9L, 5, 6, 5], subscribers.Select(store.Cursor)); // a cursor past 5 stays where it is

        store.AdvanceCursors(9);
        Assert.All(subscribers, s => Assert.Equal(9, store.Cursor(s)));
        Assert.Empty(store.Behind(9));
    }

    [Fact]
    public void PendingRows_CarryWhatTheirMessagesSay()
    {
        using var db = new TempDb();
        using var store = db.OpenStore();
        var team = store.CreateTeam("Alpha");
        store.AddMember(team, "Manager", MemberRole.Manager);
        store.AddMember(team, "Ada", MemberRole.Member);
        const string toManager = "agent.instruction.Alpha/Manager";
        var root = store.Append(new NewMessage("agent.instruction.Alpha/Ada", """{"text":"build it"}""", MessageTypes.PersonSource));
        Message[] messages =
        [
            root,
            store.Append(new NewMessage(MessageTypes.Handback, """{"delivered":"done","runId":7}""", "Alpha/Ada", root.Seq)),
            store.Append(new NewMessage(MessageTypes.Handback, """{"delivered":"done"}""", "Alpha/Ada", root.Seq)),
            store.Append(new NewMessage(MessageTypes.Handback, """{"delivered":"done","runId":"7"}""", "Alpha/Ada", root.Seq)),
            store.Append(new NewMessage(MessageTypes.Handback, "not json", "Alpha/Ada", root.Seq)),
            store.Append(new NewMessage(toManager, """{"text":"look back","retroOf":1}""", MessageTypes.HostSource)),
            store.Append(new NewMessage(toManager, """{"text":"the word \"retroOf\" in a text"}""", MessageTypes.PersonSource)),
            store.Append(new NewMessage(MessageTypes.Progress, """{"status":"x","retroOf":1}""", "Alpha/Ada", root.Seq)),
        ];
        foreach (var m in messages) store.AddPending("Alpha/Manager", m.Seq);

        var rows = store.Pending("Alpha/Manager", started: false);

        Assert.Equal(messages.Length, rows.Count);
        foreach (var (row, m) in rows.Zip(messages))
        {
            Assert.Equal((m.Seq, m.Type, m.Source, m.CausationSeq, m.CorrelationId), (row.Seq, row.Type, row.Source, row.Causation, row.Correlation));
            Assert.Equal(BusStore.RetroOf(m) is not null, row.Retro);
        }
        Assert.Equal([null, 7L, null, null, null, null, null, null], rows.Select(r => r.HandbackRun));
        Assert.Equal([false, false, false, false, false, true, false, false], rows.Select(r => r.Retro));
        Assert.Equal(rows, store.Pending().Where(p => !p.Started)); // every read of the rows carries the same
    }
}
