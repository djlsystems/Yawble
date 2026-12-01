using System.Text.Json.Nodes;
using Xunit;
using Yawble.Core.Bus;

namespace Yawble.Core.Tests.Bus;

/// <summary>
/// Two classes the engine owns, each without an engine: the limits on a run's bus tool calls, and the expiry sweep
/// with a publish that only appends. Fakes only: a temp SQLite file, a clock the test moves, runs that are records.
/// </summary>
public sealed class EngineOwnedPartsTests : IDisposable
{
    private static readonly DateTimeOffset Start = new(2026, 3, 1, 10, 0, 0, TimeSpan.Zero);

    private readonly TempDb _db = new();
    private readonly DeliverableExpiryTests.ManualClock _clock = new(Start);
    private readonly BusStore _store;
    private readonly long _team;
    private readonly MemberRef _manager;
    private readonly Message _root;

    public EngineOwnedPartsTests()
    {
        _store = new BusStore(_db.ConnectionString, _clock);
        _team = _store.CreateTeam("Alpha");
        _manager = _store.AddMember(_team, "Manager", MemberRole.Manager);
        _root = _store.Append(new NewMessage(MessageTypes.Instruction(_manager), BatchText.InstructionPayload("Build the thing"), MessageTypes.PersonSource));
    }

    public void Dispose()
    {
        _store.Dispose();
        _db.Dispose();
    }

    private RunContext Run(long runId) => new(null!, runId, _manager, [_root]);

    // ------------------------------------------------------------------ the limits on a run's calls

    [Fact]
    public void A_members_writes_over_the_rate_are_refused_and_a_read_never_counts()
    {
        var limits = new AgentCallLimits(_clock, null, () => null, () => null);
        var run = Run(5);
        for (var i = 0; i < BusLimits.WritesPerShortWindow; i++) limits.CheckAgentCall(run, "progress", new JsonObject { ["status"] = $"step {i}" });

        Assert.Equal("too_fast", Assert.Throws<BusRefusal>(() => limits.CheckAgentCall(run, "progress", new JsonObject { ["status"] = "one more" })).Code);
        limits.CheckAgentCall(run, "status", []); // a read is taken whatever the rate
        limits.CheckAgentCall(run, "lease", new JsonObject { ["action"] = "status" });

        _clock.Advance(BusLimits.ShortWindow);
        limits.CheckAgentCall(run, "progress", new JsonObject { ["status"] = "a minute later" });
    }

    [Fact]
    public void A_text_over_its_limit_is_refused_before_it_counts_as_a_write()
    {
        var limits = new AgentCallLimits(_clock, null, () => null, () => null);
        var run = Run(5);

        for (var i = 0; i < BusLimits.WritesPerShortWindow + 5; i++)
            Assert.Equal("too_long", Assert.Throws<BusRefusal>(
                () => limits.CheckAgentCall(run, "progress", new JsonObject { ["status"] = new string('x', BusLimits.StatusChars + 1) })).Code);

        limits.CheckAgentCall(run, "progress", new JsonObject { ["status"] = "short" });
    }

    // ------------------------------------------------------------------ the expiry sweep

    private sealed class Sweep
    {
        public List<NewMessage> Published { get; } = [];
        public List<DeliverableExpiryWarning> Warned { get; } = [];
        public List<RunContext> Runs { get; } = [];
        public DeliverableExpirySweep It { get; }

        public Sweep(BusStore store)
        {
            It = new DeliverableExpirySweep(store, m => { Published.Add(m); return store.Append(m); }, () => Runs, _ => { }, () => true)
            {
                ExpiryWarned = Warned.Add,
            };
        }
    }

    [Fact]
    public void A_deliverable_nothing_works_is_expired_after_its_days_and_not_before()
    {
        var sweep = new Sweep(_store);

        _clock.Advance(TimeSpan.FromDays(2));
        Assert.Equal(0, sweep.It.SweepExpiry(_clock.Now));
        Assert.Empty(sweep.Published);

        _clock.Advance(TimeSpan.FromDays(1));
        Assert.Equal(1, sweep.It.SweepExpiry(_clock.Now));

        var expired = Assert.Single(sweep.Published);
        Assert.Equal((MessageTypes.DeliverableExpired, MessageTypes.HostSource, (long?)_root.Seq), (expired.Type, expired.Source, expired.CausationSeq));
        Assert.True(_store.DeliverableEnded(_root.CorrelationId));
        Assert.Equal(0, sweep.It.SweepExpiry(_clock.Now)); // an ended deliverable is left alone
        Assert.Single(sweep.Published);
    }

    [Fact]
    public void A_deliverable_with_an_active_run_is_never_expired()
    {
        var sweep = new Sweep(_store);
        sweep.Runs.Add(Run(5));

        _clock.Advance(TimeSpan.FromDays(30));

        Assert.Equal(0, sweep.It.SweepExpiry(_clock.Now));
        Assert.Empty(sweep.Published);
    }

    [Fact]
    public void A_deliverable_that_waits_on_an_answer_is_warned_once_then_expires_a_day_after_the_warning()
    {
        var sweep = new Sweep(_store);
        var question = _store.Append(new NewMessage(MessageTypes.NeedsDecision, "{\"question\":\"Which?\"}", _manager.Qualified, _root.Seq));

        _clock.Advance(TimeSpan.FromDays(2));
        Assert.Equal(0, sweep.It.SweepExpiry(_clock.Now));

        var warning = Assert.Single(sweep.Warned);
        Assert.Equal((_team, "Alpha", _root.CorrelationId, question.Seq), (warning.TeamId, warning.Team, warning.Deliverable, warning.Question));
        Assert.Equal(DeliverableIdleness.WarningText(_root.CorrelationId, question.Seq), warning.Text);
        Assert.Equal(BusEngine.DeliverableExpiring, Assert.Single(sweep.Published).Type);

        _clock.Advance(TimeSpan.FromHours(12));
        Assert.Equal(0, sweep.It.SweepExpiry(_clock.Now)); // warned already, and a day has not passed
        Assert.Single(sweep.Warned);

        _clock.Advance(TimeSpan.FromHours(12));
        Assert.Equal(1, sweep.It.SweepExpiry(_clock.Now));
        Assert.Equal(MessageTypes.DeliverableExpired, sweep.Published[^1].Type);
    }

    [Fact]
    public void A_failing_warning_listener_does_not_stop_the_sweep()
    {
        var sweep = new Sweep(_store);
        sweep.It.ExpiryWarned = _ => throw new InvalidOperationException("the listener failed");
        _store.Append(new NewMessage(MessageTypes.NeedsDecision, "{\"question\":\"Which?\"}", _manager.Qualified, _root.Seq));

        _clock.Advance(TimeSpan.FromDays(2));

        Assert.Equal(0, sweep.It.SweepExpiry(_clock.Now));
        Assert.Equal(BusEngine.DeliverableExpiring, Assert.Single(sweep.Published).Type);
    }
}
