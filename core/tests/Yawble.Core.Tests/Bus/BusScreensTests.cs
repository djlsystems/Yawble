using Xunit;
using Yawble.Core.Bus;

namespace Yawble.Core.Tests.Bus;

/// <summary>
/// The screens' reads without an engine: a fake source gives the view and the store's reader, and counts what the
/// reads take from it. Fakes only: a temp SQLite file, and runs that are records with no agent behind them.
/// </summary>
public sealed class BusScreensTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Source(BusStore store) : IBusScreenSource
    {
        public EngineView View { get; set; } = EngineView.Empty;
        public int Views { get; private set; }
        public bool? TidyAsked { get; private set; }
        public List<string> GateReads { get; } = [];
        public bool NoReader { get; set; }

        /// <summary>When set, a read waits here (inside its turn at the reader) until it is released.</summary>
        public ManualResetEventSlim? HoldReader { get; set; }
        public ManualResetEventSlim ReaderAsked { get; } = new();

        public Task<EngineView> ViewAsync(bool tidyLease, CancellationToken ct)
        {
            Views++;
            TidyAsked = tidyLease;
            return Task.FromResult(View);
        }

        public BusStore? Reader()
        {
            ReaderAsked.Set();
            HoldReader?.Wait();
            return NoReader ? null : store.Reader();
        }

        public Task<T> UnderGateAsync<T>(Func<BusStore, T> read, CancellationToken ct, string caller)
        {
            GateReads.Add(caller);
            return Task.FromResult(read(store));
        }
    }

    private sealed class Rig : IDisposable
    {
        public TempDb Db { get; } = new();
        public BusStore Store { get; }
        public Source Source { get; }
        public BusScreens Screens { get; }
        public long TeamId { get; }
        public MemberRef Manager { get; }
        public MemberRef Dev { get; }
        public Message Root { get; }

        public Rig(int runLimit = 3, Func<long, string?>? statusLine = null)
        {
            Store = Db.OpenStore();
            TeamId = Store.CreateTeam("Alpha");
            Manager = Store.AddMember(TeamId, "Manager", MemberRole.Manager);
            Dev = Store.AddMember(TeamId, "Dev", MemberRole.Member);
            Root = Store.Append(new NewMessage(MessageTypes.Instruction(Manager), BatchText.InstructionPayload("Build the thing"), MessageTypes.PersonSource));
            Source = new Source(Store);
            var options = new BusOptions { MaxConcurrentAgents = () => runLimit };
            Screens = new BusScreens(Source, new BusReadModel(options, () => null, statusLine ?? (_ => null)), new DeliverablesPageReader(options, () => null));
        }

        public RunContext Run(long runId, MemberRef member) => new(null!, runId, member, [Root]);

        public void Dispose()
        {
            Store.Dispose();
            Db.Dispose();
        }
    }

    [Fact]
    public async Task A_read_of_rows_uses_the_reader_and_takes_neither_the_view_nor_the_gate()
    {
        using var rig = new Rig();

        var rows = await rig.Screens.AllMemberRowsForScreenAsync(Ct);

        Assert.Equal(["Dev", "Manager"], rows.Select(r => r.Name).Order());
        Assert.Equal(0, rig.Source.Views);
        Assert.Empty(rig.Source.GateReads);
    }

    [Fact]
    public async Task Without_a_reader_a_read_goes_through_the_gate_under_its_own_name()
    {
        using var rig = new Rig();
        rig.Source.NoReader = true;

        var rows = await rig.Screens.AllMemberRowsForScreenAsync(Ct);

        Assert.Equal(2, rows.Count);
        Assert.Equal(["AllMemberRowsForScreenAsync"], rig.Source.GateReads);
    }

    [Fact]
    public async Task The_member_cards_show_the_runs_of_the_view_given()
    {
        using var rig = new Rig(statusLine: id => id == 2 ? "compiling" : null);
        rig.Source.View = EngineView.Empty with { Runs = [rig.Run(7, rig.Dev)] };

        var cards = await rig.Screens.AgentCardsForScreenAsync(rig.TeamId, Ct);

        var dev = cards.Single(c => c.Member.Name == "Dev");
        Assert.Equal("running", dev.State);
        Assert.Equal(7, dev.RunId);
        Assert.Equal([rig.Root.CorrelationId], dev.RunDeliverables);
        Assert.Equal(rig.Dev.Id == 2 ? "compiling" : null, dev.StatusLine);
        Assert.Equal("idle", cards.Single(c => c.Member.Name == "Manager").State);
        Assert.True(rig.Source.TidyAsked); // the cards show the lease, so its time limit is asked for
        Assert.Empty(rig.Source.GateReads);
    }

    [Fact]
    public async Task The_run_slots_count_the_views_runs_and_sessions_against_the_limit()
    {
        using var rig = new Rig(runLimit: 5);
        rig.Source.View = EngineView.Empty with { Runs = [rig.Run(7, rig.Dev)], Sessions = new HashSet<long> { rig.Manager.Id } };

        var slots = await rig.Screens.RunSlotsForScreenAsync(Ct);

        Assert.Equal(new RunSlots(2, 5, 0, 0), slots);
        Assert.False(rig.Source.TidyAsked);
    }

    [Fact]
    public async Task The_team_list_counts_a_teams_running_members_from_the_view()
    {
        using var rig = new Rig();
        rig.Source.View = EngineView.Empty with { Runs = [rig.Run(7, rig.Dev)] };

        var overview = await rig.Screens.TeamsOverviewAsync(Ct);

        var team = Assert.Single(overview.Teams);
        Assert.Equal(("Alpha", 2, 1, 0), (team.Name, team.Members, team.Running, team.Queued));
        Assert.Empty(overview.OpenDecisions);
    }

    [Fact]
    public async Task The_lease_snapshot_is_the_views_lease_and_reads_no_row()
    {
        using var rig = new Rig();
        var since = new DateTimeOffset(2026, 3, 1, 10, 0, 0, TimeSpan.Zero);
        LeaseHold Hold(long runId, MemberRef member, string what) =>
            new(rig.Run(runId, member), what, since, 0, new LeaseUse(runId, rig.Root.CorrelationId, member.Name, what, since));
        rig.Source.View = EngineView.Empty with { LeaseHolders = [Hold(7, rig.Dev, "build")], LeaseQueue = [Hold(8, rig.Manager, "tests")], HeavyAtOnce = 2 };

        var lease = await rig.Screens.LeaseSnapshotAsync(Ct);

        Assert.Equal(2, lease.Limit);
        Assert.Equal(("Alpha", "Dev", "build", (int?)null), (lease.Holders[0].Team, lease.Holders[0].Member, lease.Holders[0].What, lease.Holders[0].Position));
        Assert.Equal(("Manager", "tests", (int?)1), (lease.Queue[0].Member, lease.Queue[0].What, lease.Queue[0].Position));
        Assert.True(rig.Source.TidyAsked);
        Assert.False(rig.Source.ReaderAsked.IsSet);
    }

    [Fact]
    public async Task The_deliverables_page_lists_the_teams_deliverable_and_a_bad_filter_is_refused_before_any_read()
    {
        using var rig = new Rig();

        var page = await rig.Screens.DeliverablesPageAsync(null, null, "open", ct: Ct);

        var row = Assert.Single(page.Rows);
        Assert.Equal((rig.Root.CorrelationId, "Build the thing", "Alpha", DeliverableStatuses.Idle), (row.Summary.Id, row.Summary.Title, row.Team, row.Status));
        Assert.Equal(1, page.Counts["open"]);

        var views = rig.Source.Views;
        Assert.Throws<BusRefusal>(() => { _ = rig.Screens.DeliverablesPageAsync(null, null, "no-such-state", ct: Ct); });
        Assert.Equal(views, rig.Source.Views);
    }

    [Fact]
    public async Task A_deliverable_with_a_run_of_the_view_is_running_on_the_page_and_in_the_teams_list()
    {
        using var rig = new Rig();
        rig.Source.View = EngineView.Empty with { Runs = [rig.Run(7, rig.Manager)] };

        var row = await rig.Screens.DeliverableRowAsync(rig.Root.CorrelationId, Ct);
        var list = await rig.Screens.DeliverablesForScreenAsync("Alpha", ct: Ct);

        Assert.NotNull(row);
        Assert.Equal(DeliverableStatuses.Running, row.Status);
        Assert.Equal(["Manager"], row.Members.Select(m => m.Name));
        Assert.Equal(["Manager is running"], Assert.Single(list).Busy);
        Assert.False(list[0].Undeclared);
    }

    [Fact]
    public async Task What_waits_for_no_read_in_flight_runs_after_the_read_ends()
    {
        using var rig = new Rig();
        rig.Source.HoldReader = new ManualResetEventSlim();
        var read = Task.Run(() => rig.Screens.AllMemberRowsForScreenAsync(Ct), Ct);
        Assert.True(rig.Source.ReaderAsked.Wait(Wait.DefaultTimeout, Ct));

        var closed = false;
        var close = rig.Screens.WhenNoReadRunsAsync(() => closed = true);
        await Task.Delay(50, Ct);
        Assert.False(closed); // the read holds its turn at the reader

        rig.Source.HoldReader.Set();
        await read.WaitAsync(Wait.DefaultTimeout, Ct);
        await close.WaitAsync(Wait.DefaultTimeout, Ct);
        Assert.True(closed);
    }
}
