using System.Text.Json;
using System.Text.Json.Nodes;
using Yawble.Core.Board;
using Yawble.Core.Bus;
using Yawble.Core.Tests.Bus;
using Xunit;

namespace Yawble.Core.Tests.Board;

/// <summary>
/// Tester checks of the board knowing the Manager by role: a member named "Manager" (any case) on a team whose Manager
/// is "Boss" is ordinary at all three uses; a projector with no lookup, or a lookup naming nobody for the team, keeps
/// the name "Manager" at all three uses; the Manager's name and the team match in any case; and BoardService, over a
/// real bus whose team was created with Manager "Boss", sets the lookup from the member with role manager.
/// </summary>
public class ManagerByRoleTesterChecks
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private const string Team = "payments";
    private long _seq = 900;
    private DateTimeOffset _now = new(2026, 12, 9, 9, 0, 0, TimeSpan.Zero);

    private Message M(string type, object payload, string source, long deliverable) =>
        Raw(type, JsonSerializer.Serialize(payload), source, deliverable);

    private Message Raw(string type, string payloadJson, string source, long deliverable)
    {
        _now = _now.AddMinutes(1);
        return new(++_seq, type, payloadJson, source, deliverable, null, 0, _now);
    }

    private Message PersonTo(string team, string member, string text, long deliverable) =>
        Raw($"agent.instruction.{team}/{member}", new JsonObject { ["text"] = text }.ToJsonString(), MessageTypes.PersonSource, deliverable);

    private Message Tell(string team, string from, string member, string text, long deliverable) =>
        Raw($"agent.instruction.{team}/{member}", new JsonObject { ["text"] = text }.ToJsonString(), $"{team}/{from}", deliverable);

    private static object Failure => new { reason = "the model crashed", failureClass = FailureClasses.Failed };

    /// <summary>
    /// The three uses for <paramref name="who"/> on <paramref name="team"/>: whether its message clears awaiting_manager,
    /// whether its report in another deliverable lands on its open card (it no longer does, for anyone), and whether its failed
    /// card goes to Done when its deliverable completes.
    /// </summary>
    private (bool Clears, bool FallsBack, bool FailedCardToDone) ThreeUses(BoardStore store, BoardProjector p, string team, string who, string completer, long d)
    {
        p.Apply(Tell(team, completer, "Dev", "Build it", d));
        store.SetAwaitingManager(team, true);
        p.Apply(M(MessageTypes.Progress, new { status = "looking" }, $"{team}/{who}", d));
        var clears = !store.CardOf(team, "Dev", d)!.AwaitingManager;

        p.Apply(PersonTo(team, who, "Plan it", d + 1));
        var own = store.CardOf(team, who, d + 1)!;
        p.Apply(M(MessageTypes.Failed, Failure, $"{team}/{who}", d + 1));
        Assert.Equal(Lanes.NeedsYou, store.Card(own.Id)!.Lane);
        p.Apply(M(MessageTypes.DeliverableCompleted, new { delivered = "done" }, $"{team}/{completer}", d + 1));
        var toDone = store.Card(own.Id)!.Lane == Lanes.Done;

        // A second failed card, never completed, is open for the fallback whatever the completion did.
        p.Apply(PersonTo(team, who, "Plan more", d + 3));
        p.Apply(M(MessageTypes.Failed, Failure, $"{team}/{who}", d + 3));
        p.Apply(M(MessageTypes.Progress, new { status = "elsewhere now" }, $"{team}/{who}", d + 2));
        var fallsBack = store.Cards(team).Where(c => string.Equals(c.Member, who, StringComparison.OrdinalIgnoreCase))
            .Any(c => store.Trail(c.Id).Any(t => t.Kind == "progress" && t.Text == "elsewhere now"));
        return (clears, fallsBack, toDone);
    }

    private static MemberRow Row(long id, string team, string name, string role) => new(id, 1, team, name, role, "claude", "", "", "");

    private static BoardProjector WithBoss(BoardStore store) =>
        new(store) { ManagerOf = BossLookup(BoardService.ManagersByTeam([Row(1, Team, "Boss", "manager"), Row(2, Team, "Manager", "member"), Row(3, Team, "Dev", "member")])) };

    private static Func<string, string?> BossLookup(Dictionary<string, string> map) => t => map.TryGetValue(t, out var n) ? n : null;

    [Theory]
    [InlineData("Manager")]
    [InlineData("manager")]
    [InlineData("MANAGER")]
    public void AMemberNamedManager_AnyCase_OnBossTeam_IsOrdinaryAtAllThreeUses(string name)
    {
        using var db = new TempDb().WithTeams("payments", "search");
        var store = new BoardStore(db.ConnectionString);
        var p = WithBoss(store);
        Assert.Equal((false, false, true), ThreeUses(store, p, Team, name, "Boss", 100));
    }

    [Theory]
    [InlineData("Boss")]
    [InlineData("boss")]
    [InlineData("BOSS")]
    public void TheRoleManager_MatchedInAnyCase_IsTheManagerAtAllThreeUses(string name)
    {
        using var db = new TempDb().WithTeams("payments", "search");
        var store = new BoardStore(db.ConnectionString);
        var p = WithBoss(store);
        Assert.Equal((true, false, true), ThreeUses(store, p, Team, name, "Boss", 200));
    }

    [Fact]
    public void TheTeamName_MatchesTheLookupInAnyCase()
    {
        using var db = new TempDb().WithTeams("payments", "search");
        var store = new BoardStore(db.ConnectionString);
        var p = WithBoss(store);
        Assert.Equal((true, false, true), ThreeUses(store, p, "PAYMENTS", "Boss", "Boss", 300));
    }

    [Theory]
    [InlineData("Manager")]
    [InlineData("manager")]
    public void AProjectorWithNoLookup_KeepsTheNameManager_AtAllThreeUses(string name)
    {
        using var db = new TempDb().WithTeams("payments", "search");
        var store = new BoardStore(db.ConnectionString);
        var p = new BoardProjector(store);
        Assert.Equal((true, false, true), ThreeUses(store, p, Team, name, "Manager", 400));
    }

    [Fact]
    public void AProjectorWithNoLookup_AMemberNamedBoss_IsOrdinary()
    {
        using var db = new TempDb().WithTeams("payments", "search");
        var store = new BoardStore(db.ConnectionString);
        var p = new BoardProjector(store);
        Assert.Equal((false, false, true), ThreeUses(store, p, Team, "Boss", "Manager", 500));
    }

    [Fact]
    public void ATeamTheLookupDoesNotName_KeepsTheNameManager_AtAllThreeUses()
    {
        using var db = new TempDb().WithTeams("payments", "search");
        var store = new BoardStore(db.ConnectionString);
        var p = WithBoss(store);
        Assert.Equal((true, false, true), ThreeUses(store, p, "search", "Manager", "Manager", 600));
        Assert.Equal((false, false, true), ThreeUses(store, p, "search", "Boss", "Manager", 700));
    }

    /// <summary>A real bus: "payments" created with Manager "Boss" plus members "Manager" and "Dev"; "search" with the default Manager.</summary>
    private sealed class Rig : IAsyncDisposable
    {
        public TempDb Db { get; } = new();
        public BusStore Bus { get; private set; } = null!;
        public BusEngine Engine { get; private set; } = null!;
        public BoardStore Store { get; private set; } = null!;
        public BoardService Board { get; private set; } = null!;

        public static async Task<Rig> CreateAsync()
        {
            var rig = new Rig();
            rig.Bus = new BusStore(rig.Db.ConnectionString);
            rig.Engine = new BusEngine(rig.Bus, new ScriptedRunner(), new BusOptions { IdleOffer = false });
            await rig.Engine.CreateTeamAsync(Team, "Boss", Ct);
            await rig.Engine.AddMemberAsync(Team, "Manager", ct: Ct);
            await rig.Engine.AddMemberAsync(Team, "Dev", ct: Ct);
            await rig.Engine.CreateTeamAsync("search", ct: Ct);
            await rig.Engine.AddMemberAsync("search", "Dev", ct: Ct);
            rig.Store = new BoardStore(rig.Db.ConnectionString);
            rig.Board = new BoardService(rig.Store, rig.Engine);
            return rig;
        }

        public long Append(string type, string payload, string source, long? deliverable) =>
            Bus.Append(new NewMessage(type, payload, source, deliverable)).Seq;

        public long Instruct(string team, string member, string from) =>
            Append(MessageTypes.InstructionPrefix + $"{team}/{member}", """{"text":"Do the work"}""", from, null);

        public async ValueTask DisposeAsync()
        {
            await Engine.DisposeAsync();
            Db.Dispose();
        }
    }

    [Fact]
    public async Task BoardService_SetsTheManagerFromTheRoleManagerMember_OverARealBus()
    {
        await using var rig = await Rig.CreateAsync();
        var members = await rig.Engine.AllMemberRowsAsync(Ct);
        var map = BoardService.ManagersByTeam(members);
        Assert.Equal("Boss", map[Team]);
        Assert.Equal("Manager", map["search"]);

        // Boss's message clears awaiting_manager; the member named Manager's does not.
        var d = rig.Instruct(Team, "Dev", $"{Team}/Boss");
        await rig.Board.ProjectAsync(Ct);
        rig.Store.SetAwaitingManager(Team, true);
        rig.Append(MessageTypes.Progress, """{"status":"writing"}""", $"{Team}/Manager", d);
        await rig.Board.ProjectAsync(Ct);
        Assert.True(rig.Store.CardOf(Team, "Dev", d)!.AwaitingManager);
        rig.Append(MessageTypes.Progress, """{"status":"read it"}""", $"{Team}/Boss", d);
        await rig.Board.ProjectAsync(Ct);
        Assert.False(rig.Store.CardOf(Team, "Dev", d)!.AwaitingManager);

        // A deliverable's completion sends a failed card of either to Done (the board's sweep).
        var a = rig.Instruct(Team, "Boss", MessageTypes.PersonSource);
        var b = rig.Instruct(Team, "Manager", MessageTypes.PersonSource);
        var failed = JsonSerializer.Serialize(Failure);
        rig.Append(MessageTypes.Failed, failed, $"{Team}/Boss", a);
        rig.Append(MessageTypes.Failed, failed, $"{Team}/Manager", b);
        await rig.Board.ProjectAsync(Ct);
        var boss = rig.Store.CardOf(Team, "Boss", a)!;
        var named = rig.Store.CardOf(Team, "Manager", b)!;

        rig.Append(MessageTypes.DeliverableCompleted, """{"delivered":"done"}""", $"{Team}/Boss", a);
        rig.Append(MessageTypes.DeliverableCompleted, """{"delivered":"done"}""", $"{Team}/Boss", b);
        await rig.Board.ProjectAsync(Ct);
        Assert.Equal(Lanes.Done, rig.Store.Card(boss.Id)!.Lane);
        Assert.Equal(Lanes.Done, rig.Store.Card(named.Id)!.Lane);

        // The member named Manager has another open card.
        var open = rig.Instruct(Team, "Manager", MessageTypes.PersonSource);
        await rig.Board.ProjectAsync(Ct);
        named = rig.Store.CardOf(Team, "Manager", open)!;

        // A report in another deliverable falls back to no open card, for Boss or the member named Manager.
        var c = rig.Instruct(Team, "Boss", MessageTypes.PersonSource);
        rig.Append(MessageTypes.Failed, failed, $"{Team}/Boss", c);
        await rig.Board.ProjectAsync(Ct);
        var bossOpen = rig.Store.CardOf(Team, "Boss", c)!;
        Assert.Equal(Lanes.NeedsYou, bossOpen.Lane);
        rig.Append(MessageTypes.Progress, """{"status":"boss elsewhere"}""", $"{Team}/Boss", d);
        rig.Append(MessageTypes.Progress, """{"status":"named elsewhere"}""", $"{Team}/Manager", d);
        await rig.Board.ProjectAsync(Ct);
        Assert.DoesNotContain(rig.Store.Trail(bossOpen.Id), t => t.Text == "boss elsewhere");
        Assert.DoesNotContain(rig.Store.Trail(named.Id), t => t.Text == "named elsewhere");

        // On "search", created with the default name, Manager is still the Manager.
        var s = rig.Instruct("search", "Dev", "search/Manager");
        await rig.Board.ProjectAsync(Ct);
        rig.Store.SetAwaitingManager("search", true);
        rig.Append(MessageTypes.Progress, """{"status":"planning"}""", "search/Manager", s);
        await rig.Board.ProjectAsync(Ct);
        Assert.False(rig.Store.CardOf("search", "Dev", s)!.AwaitingManager);
    }
}
