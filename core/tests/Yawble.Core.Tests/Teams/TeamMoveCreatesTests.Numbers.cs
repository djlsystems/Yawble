using Microsoft.Data.Sqlite;
using Xunit;
using Yawble.Core.Board;
using Yawble.Core.Storage;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// A moved team keeps the numbers people quote: each card its number (board_cards.number) and each deliverable its number
/// (deliverable_heads.number), per team, whatever the new computer already holds. A move is a whole one here (the source's export, the target's
/// import), with a team already on the target whose own rows and numbers are not touched, and the next card made in the moved team takes a number
/// no card of that team has.
/// </summary>
public partial class TeamMoveCreatesTests
{
    private static readonly string[] Instructions = ["Ship the invoices", "Reply to the auditors", "Close the quarter"];
    private static readonly string[] CardTitles = ["Invoice template", "Auditor letter", "Quarter checklist"];

    private static List<(string Key, long Number)> Numbered(Pc pc, string sql, params (string, object?)[] args)
    {
        using var c = Db.Open(pc.Db.ConnectionString);
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (n, v) in args) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
        using var r = cmd.ExecuteReader();
        var rows = new List<(string, long)>();
        while (r.Read()) rows.Add((r.GetString(0), r.GetInt64(1)));
        return rows;
    }

    /// <summary>The next number of a kind is set as the app's own counter holds it; the rows after it are made by the app's own calls.</summary>
    private static void NextNumberIs(Pc pc, long team, string kind, long next) =>
        pc.Sql("INSERT INTO team_counters (team_id, kind, next_number, legacy_below) VALUES ($t, $k, $n, 1) ON CONFLICT(team_id, kind) DO UPDATE SET next_number = excluded.next_number",
            ("$t", team), ("$k", kind), ("$n", next));

    private static async Task GiveCardsAndDeliverables(Pc pc, string team, string member, long[] cardNext, long[] deliverableNext, string[] instructions, string[] titles)
    {
        var id = pc.Count("SELECT id FROM teams WHERE name = $n", ("$n", team));
        var board = new BoardStore(pc.Db.ConnectionString);
        for (var i = 0; i < titles.Length; i++)
        {
            // A gap: the counter is moved on between rows, so the numbers are not 1, 2, 3.
            if (cardNext[i] > 0) NextNumberIs(pc, id, "card", cardNext[i]);
            board.AddCard(team, member, null, titles[i], "body of " + titles[i], "queued", Lanes.Todo, null);
        }
        for (var i = 0; i < instructions.Length; i++)
        {
            if (deliverableNext[i] > 0) NextNumberIs(pc, id, "deliverable", deliverableNext[i]);
            await pc.Engine.PersonTellAsync(team, member, instructions[i], ct: Ct);
        }
    }

    private static List<(string Key, long Number)> CardNumbers(Pc pc, long team) =>
        Numbered(pc, "SELECT title, number FROM board_cards WHERE team_id = $t ORDER BY title", ("$t", team));

    /// <summary>Each deliverable by what its first instruction says, with the number it has.</summary>
    private static List<(string Key, long Number)> DeliverableNumbers(Pc pc, long team, string[] instructions) =>
    [
        .. instructions.Select(text => Numbered(pc,
            "SELECT $k, h.number FROM deliverable_heads h WHERE h.team_id = $t AND EXISTS (SELECT 1 FROM messages m WHERE m.correlation_id = h.id AND m.payload LIKE $like)",
            ("$k", text), ("$t", team), ("$like", "%" + text + "%")).Single()),
    ];

    private async Task NumbersAreKeptByAMove(string? importName, string targetName, string movedName)
    {
        var target = await NewPc("target");
        await target.Engine.CreateTeamAsync("Other", ct: Ct);
        await target.Engine.AddMemberAsync("Other", "Bea", ct: Ct);
        // The target's own team holds numbers the moved team uses, and rows whose ids the moved rows would take.
        string[] otherTitles = ["Other one", "Other two", "Other three"], otherWork = ["Other work one", "Other work two"];
        await GiveCardsAndDeliverables(target, "Other", "Bea", [7, 0, 0], [5, 0], otherWork, otherTitles);
        var other = target.Count("SELECT id FROM teams WHERE name = 'Other'");
        var otherCards = CardNumbers(target, other);
        var otherDeliverables = DeliverableNumbers(target, other, otherWork);
        Assert.Equal([7, 8, 9], otherCards.Select(c => c.Number).Order());
        Assert.Equal([5, 6], otherDeliverables.Select(c => c.Number).Order());

        var m = await NewMoveOn(target, MoveId, targetName, "source", "", importName);
        await GiveCardsAndDeliverables(m.Source, "Alpha", "Ada", [7, 12, 0], [5, 9, 0], Instructions, CardTitles);
        var cardsBefore = CardNumbers(m.Source, m.TeamId);
        var deliverablesBefore = DeliverableNumbers(m.Source, m.TeamId, Instructions);
        Assert.Equal([7, 12, 13], cardsBefore.Select(c => c.Number).Order());
        Assert.Equal([5, 9, 10], deliverablesBefore.Select(c => c.Number).Order());

        await Send(m, secrets: false, links: false);
        var ready = await Receive(m, links: false);
        Assert.True(ready!.Ok, string.Join(", ", ready.Failed) + "\n" + m.Target.AllLog);
        m.Target.Engine.MovesIn = m.In;
        m.In.Activate(MoveId);

        var moved = m.Target.Count("SELECT id FROM teams WHERE name = $n", ("$n", movedName));
        Assert.Equal(2, m.Target.Count("SELECT count(*) FROM teams"));
        Assert.NotEqual(other, moved);
        // Every card and every deliverable, by what it is, has the number it had on the source.
        Assert.Equal(cardsBefore, CardNumbers(m.Target, moved));
        Assert.Equal(deliverablesBefore, DeliverableNumbers(m.Target, moved, Instructions));
        // The rows are new rows here: their ids are not the numbers, and none of the target's own ids is taken.
        Assert.NotEqual(cardsBefore.Select(c => c.Number).Order(), Numbered(m.Target, "SELECT title, id FROM board_cards WHERE team_id = $t ORDER BY title", ("$t", moved)).Select(c => c.Number).Order());
        // The target's own team is as it was.
        Assert.Equal(otherCards, CardNumbers(m.Target, other));
        Assert.Equal(otherDeliverables, DeliverableNumbers(m.Target, other, otherWork));
        // The source keeps its own.
        Assert.Equal(cardsBefore, CardNumbers(m.Source, m.TeamId));
        Assert.Equal(deliverablesBefore, DeliverableNumbers(m.Source, m.TeamId, Instructions));

        // The next card made in the moved team takes a number none of the team's cards has, and one made in the other team goes on from its own.
        var board = new BoardStore(m.Target.Db.ConnectionString);
        board.AddCard(movedName, "Ada", null, "After the move", "", "queued", Lanes.Todo, null);
        var next = CardNumbers(m.Target, moved).Single(c => c.Key == "After the move").Number;
        Assert.DoesNotContain(next, cardsBefore.Select(c => c.Number));
        Assert.True(next > cardsBefore.Max(c => c.Number), $"the new card is number {next}");
        board.AddCard("Other", "Bea", null, "After the move too", "", "queued", Lanes.Todo, null);
        Assert.Equal(10, CardNumbers(m.Target, other).Single(c => c.Key == "After the move too").Number);
        Assert.Equal(otherCards, CardNumbers(m.Target, other).Where(c => c.Key != "After the move too").ToList());
    }

    [Fact]
    public Task AMovedTeam_KeepingItsName_KeepsEachCardsAndEachDeliverablesNumber_AndTheTargetsOwnTeamIsUntouched() =>
        NumbersAreKeptByAMove(importName: null, targetName: "Alpha", movedName: "Alpha");

    [Fact]
    public Task AMovedTeam_UnderANewName_KeepsEachCardsAndEachDeliverablesNumber_AndTheTargetsOwnTeamIsUntouched() =>
        NumbersAreKeptByAMove(importName: "Birch", targetName: "Birch", movedName: "Birch");
}
