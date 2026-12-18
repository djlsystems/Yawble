using System.Text.Json;
using System.Text.Json.Nodes;
using Yawble.Core.Board;
using Yawble.Core.Bus;
using Yawble.Core.Tests.Bus;
using Xunit;

namespace Yawble.Core.Tests.Board;

/// <summary>
/// The board knows the team's Manager by role, not by the name "Manager": on a team whose Manager is "Boss" (role
/// manager), Boss's reports go only to its own card of their deliverable, its loud card ends with its deliverable, and
/// anything it sends clears the cards' awaiting-manager mark. A member called "Manager" on that team is an ordinary
/// member; the name "Manager" is the Manager only when the team's Manager is not known.
/// Fakes only: the projector fed hand-made messages shaped like BusEngine's, its ManagerOf set as BoardService sets it.
/// </summary>
public class RenamedManagerRoutingTests
{
    private const string Team = "payments";
    private long _seq = 700;
    private DateTimeOffset _now = new(2026, 12, 8, 9, 0, 0, TimeSpan.Zero);

    private Message M(string type, object payload, string source, long deliverable) =>
        Raw(type, JsonSerializer.Serialize(payload), source, deliverable);

    private Message Raw(string type, string payloadJson, string source, long deliverable)
    {
        _now = _now.AddMinutes(1);
        return new(++_seq, type, payloadJson, source, deliverable, null, 0, _now);
    }

    private Message PersonTo(string member, string text, long deliverable) =>
        Raw($"agent.instruction.{Team}/{member}", new JsonObject { ["text"] = text }.ToJsonString(), MessageTypes.PersonSource, deliverable);

    private Message Tell(string from, string member, string text, long deliverable) =>
        Raw($"agent.instruction.{Team}/{member}", new JsonObject { ["text"] = text }.ToJsonString(), $"{Team}/{from}", deliverable);

    private const string ManagerRunEnded = """{"runId":7,"items":1,"reason":null,"failureClass":null,"run":{"exitCode":-1},"handedBack":null,"wake":null,"blocked":[],"activity":null}""";

    private static MemberRow Row(long id, string team, string name, string role) =>
        new(id, 1, team, name, role, "claude", "", "", "");

    /// <summary>A board whose team "payments" has Boss as its Manager, as BoardService builds the lookup from the members.</summary>
    private static (TempDb Db, BoardStore Store, BoardProjector P) Board()
    {
        var db = new TempDb().WithTeams(Team, "search");
        var store = new BoardStore(db.ConnectionString);
        var managers = BoardService.ManagersByTeam([Row(1, Team, "Boss", "manager"), Row(2, Team, "DeveloperPriya", "member"), Row(3, Team, "Manager", "member")]);
        return (db, store, new BoardProjector(store) { ManagerOf = t => managers.TryGetValue(t, out var n) ? n : null });
    }

    private CardRow FailedBossCard(BoardStore store, BoardProjector p, long a)
    {
        p.Apply(PersonTo("Boss", "Plan the payments work", a));
        p.Apply(M(MessageTypes.Failed, new { reason = "the model crashed", failureClass = FailureClasses.Failed }, $"{Team}/Boss", a));
        var card = store.CardOf(Team, "Boss", a)!;
        Assert.Equal("failed", card.Status);
        Assert.Equal(Lanes.NeedsYou, card.Lane);
        return card;
    }

    [Fact]
    public void ManagersByTeam_TakesTheMemberWithRoleManager_AnyCase()
    {
        var map = BoardService.ManagersByTeam([
            Row(1, "payments", "Boss", "Manager"), Row(2, "payments", "Manager", "member"),
            Row(3, "search", "Manager", "manager"), Row(4, "ops", "Ops Dev", "member")]);
        Assert.Equal("Boss", map["PAYMENTS"]);
        Assert.Equal("Manager", map["search"]);
        Assert.False(map.ContainsKey("ops"));
    }

    [Fact]
    public void BossWorkingAnotherDeliverable_NeverTouchesItsOldFailedCard()
    {
        var (db, store, p) = Board();
        using var _ = db;
        var old = FailedBossCard(store, p, 10);
        var trail = store.Trail(old.Id).Count;

        p.Apply(Tell("Boss", "DeveloperPriya", "Fix the bug", 11));
        p.Apply(M(MessageTypes.Progress, new { status = "planning cards" }, $"{Team}/Boss", 11));
        p.Apply(Raw(MessageTypes.Completed, ManagerRunEnded, $"{Team}/Boss", 11));
        p.Apply(M(MessageTypes.Blocked, new { reason = "waiting" }, $"{Team}/Boss", 11));
        p.Apply(M(MessageTypes.Failed, new { reason = "the runner failed", failureClass = FailureClasses.Failed }, $"{Team}/Boss", 11));

        var after = store.Card(old.Id)!;
        Assert.Equal(old.Status, after.Status);
        Assert.Equal(old.Lane, after.Lane);
        Assert.Equal(old.UpdatedAt, after.UpdatedAt);
        Assert.Equal(trail, store.Trail(old.Id).Count);
        Assert.Null(store.CardOf(Team, "Boss", 11));
        Assert.Equal("queued", store.CardOf(Team, "DeveloperPriya", 11)!.Status);
    }

    [Theory]
    [InlineData(MessageTypes.Failed)]
    [InlineData(MessageTypes.Blocked)]
    public void CompletingTheDeliverable_SendsBossLoudCardToDone_AMembersBlockedCardGoesToo(string loud)
    {
        var (db, store, p) = Board();
        using var _ = db;
        p.Apply(PersonTo("Boss", "Plan the payments work", 30));
        p.Apply(M(loud, new { reason = "stuck", failureClass = FailureClasses.Failed }, $"{Team}/Boss", 30));
        var boss = store.CardOf(Team, "Boss", 30)!;
        Assert.Equal(Lanes.NeedsYou, boss.Lane);
        p.Apply(Tell("Boss", "DeveloperPriya", "Fix the bug", 30));
        p.Apply(M(MessageTypes.Blocked, new { reason = "needs a host" }, $"{Team}/DeveloperPriya", 30));

        p.Apply(M(MessageTypes.DeliverableCompleted, new { delivered = "done" }, $"{Team}/Boss", 30));

        var b = store.Card(boss.Id)!;
        Assert.Equal(Lanes.Done, b.Lane);
        Assert.Equal("done", b.Status);
        Assert.Contains(store.Trail(boss.Id), t => t.Kind == "deliverable done");
        var priya = store.CardOf(Team, "DeveloperPriya", 30)!;
        Assert.Equal(Lanes.Done, priya.Lane);
        Assert.Equal("done", priya.Status);
    }

    [Fact]
    public void AMessageFromBoss_ClearsAwaitingManager_AMembersDoesNot()
    {
        var (db, store, p) = Board();
        using var _ = db;
        p.Apply(Tell("Boss", "DeveloperPriya", "Fix the bug", 40));
        store.SetAwaitingManager(Team, true);

        p.Apply(M(MessageTypes.Progress, new { status = "on it" }, $"{Team}/DeveloperPriya", 40));
        Assert.True(store.CardOf(Team, "DeveloperPriya", 40)!.AwaitingManager);

        p.Apply(M(MessageTypes.Progress, new { status = "read your edit" }, $"{Team}/Boss", 40));
        Assert.False(store.CardOf(Team, "DeveloperPriya", 40)!.AwaitingManager);
    }

    [Fact]
    public void AMemberCalledManager_OnATeamWhoseManagerIsBoss_IsAnOrdinaryMember()
    {
        var (db, store, p) = Board();
        using var _ = db;
        p.Apply(Tell("Boss", "Manager", "Write the docs", 50));
        var card = store.CardOf(Team, "Manager", 50)!;
        store.SetAwaitingManager(Team, true);

        // Its message does not clear the awaiting mark.
        p.Apply(M(MessageTypes.Progress, new { status = "writing" }, $"{Team}/Manager", 50));
        Assert.True(store.Card(card.Id)!.AwaitingManager);

        // With no card in deliverable 51 its run writes no line on its open card, as for any member.
        p.Apply(M(MessageTypes.Progress, new { status = "still writing" }, $"{Team}/Manager", 51));
        Assert.DoesNotContain(store.Trail(card.Id), t => t.Text == "still writing");

        // Its blocked card ends with the deliverable, as any member's does.
        p.Apply(M(MessageTypes.Blocked, new { reason = "needs a decision" }, $"{Team}/Manager", 50));
        p.Apply(M(MessageTypes.DeliverableCompleted, new { delivered = "done" }, $"{Team}/Boss", 50));
        Assert.Equal(Lanes.Done, store.Card(card.Id)!.Lane);
    }

    [Fact]
    public void AMembersRunForANewCardInAnotherDeliverable_LeavesItsOldUnfinishedCardTrailUntouched()
    {
        var (db, store, p) = Board();
        using var _ = db;
        p.Apply(Tell("Boss", "DeveloperPriya", "Old work", 70));
        p.Apply(M(MessageTypes.Progress, new { status = "old step" }, $"{Team}/DeveloperPriya", 70));
        var old = store.CardOf(Team, "DeveloperPriya", 70)!;
        var trail = store.Trail(old.Id).Count;

        // A run in deliverable 71 where Priya has no card yet: no line on the old card.
        p.Apply(M(MessageTypes.Progress, new { status = "no card here" }, $"{Team}/DeveloperPriya", 71));
        p.Apply(Raw(MessageTypes.Completed, ManagerRunEnded, $"{Team}/DeveloperPriya", 71));
        p.Apply(M(MessageTypes.Failed, new { reason = "crashed", failureClass = FailureClasses.Failed }, $"{Team}/DeveloperPriya", 71));
        Assert.Equal(trail, store.Trail(old.Id).Count);
        Assert.Equal(old.Status, store.Card(old.Id)!.Status);

        // Once told, the new card gets the lines and the old one still nothing.
        p.Apply(Tell("Boss", "DeveloperPriya", "New work", 71));
        p.Apply(M(MessageTypes.Progress, new { status = "new step" }, $"{Team}/DeveloperPriya", 71));
        var fresh = store.CardOf(Team, "DeveloperPriya", 71)!;
        Assert.Contains(store.Trail(fresh.Id), t => t.Kind == "progress" && t.Text == "new step");
        Assert.Equal(trail, store.Trail(old.Id).Count);
    }

    [Fact]
    public void ATeamWithNoKnownManager_StillTreatsTheNameManagerAsTheManager()
    {
        var (db, store, p) = Board();
        using var _ = db;
        const string other = "search";
        p.Apply(Raw($"agent.instruction.{other}/Dev", new JsonObject { ["text"] = "Index it" }.ToJsonString(), $"{other}/Manager", 60));
        store.SetAwaitingManager(other, true);
        p.Apply(M(MessageTypes.Progress, new { status = "planning" }, $"{other}/Manager", 60));
        Assert.False(store.CardOf(other, "Dev", 60)!.AwaitingManager);
        // Boss is only payments' Manager: on another team the name is nobody's Manager.
        store.SetAwaitingManager(other, true);
        p.Apply(M(MessageTypes.Progress, new { status = "hi" }, $"{other}/Boss", 60));
        Assert.True(store.CardOf(other, "Dev", 60)!.AwaitingManager);
    }
}
