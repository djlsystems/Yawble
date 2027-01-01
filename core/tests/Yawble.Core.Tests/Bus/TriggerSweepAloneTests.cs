using System.Text.Json.Nodes;
using Xunit;
using Yawble.Core.Bus;
using Yawble.Core.Triggers;

namespace Yawble.Core.Tests.Bus;

/// <summary>
/// The trigger and wake sweep without an engine: a publish that only appends, a test that says who is busy, and a
/// script runner that records what it was handed. Fakes only: a temp SQLite file and times the test gives.
/// </summary>
public sealed class TriggerSweepAloneTests : IDisposable
{
    private static readonly DateTimeOffset Start = new(2026, 3, 1, 10, 0, 0, TimeSpan.Zero);

    private sealed class ScriptHost(long scriptMember) : IScriptMemberHost
    {
        public List<(string Source, JsonObject Payload, bool Queue)> Fires { get; } = [];
        public bool IsScriptMember(long memberId) => memberId == scriptMember;

        public TriggerFire FireScript(MemberRef member, string source, JsonObject payload, bool queueWhileBusy = false)
        {
            Fires.Add((source, payload, queueWhileBusy));
            return new TriggerFire("fired", null, null, ScriptRunId: 41);
        }
    }

    private readonly TempDb _db = new();
    private readonly DeliverableExpiryTests.ManualClock _clock = new(Start);
    private readonly BusStore _store;
    private readonly long _team;
    private readonly MemberRef _manager;
    private readonly MemberRef _dev;
    private readonly List<NewMessage> _published = [];
    private readonly HashSet<long> _busy = [];
    private IScriptMemberHost? _scripts;
    private int _signals;
    private readonly TriggerSweep _sweep;

    public TriggerSweepAloneTests()
    {
        _store = new BusStore(_db.ConnectionString, _clock);
        _team = _store.CreateTeam("Alpha");
        _manager = _store.AddMember(_team, "Manager", MemberRole.Manager);
        _dev = _store.AddMember(_team, "Dev", MemberRole.Member);
        _sweep = new TriggerSweep(_store, m => { _published.Add(m); return _store.Append(m); }, () => _signals++, m => _busy.Contains(m.Id), _ => { },
            repos: null, () => _scripts, () => true);
    }

    public void Dispose()
    {
        _store.Dispose();
        _db.Dispose();
    }

    private long Every(MemberRef member, int seconds, DateTimeOffset due, bool onlyWhenIdle = false) =>
        _store.SaveTrigger(new TriggerDraft(null, member.Id, "Nightly", new TriggerSchedule(TriggerKinds.Every, seconds, null, null, null), "Check the build", onlyWhenIdle, true),
            _team, due);

    [Fact]
    public void A_due_trigger_tells_its_member_as_a_new_deliverable_and_is_armed_for_its_next_time()
    {
        var id = Every(_dev, 3600, Start);

        _sweep.SweepTriggers(Start.AddMinutes(1));

        var told = Assert.Single(_published);
        Assert.Equal((MessageTypes.Instruction(_dev), BusEngine.TriggerSourcePrefix + id, (long?)null), (told.Type, told.Source, told.CausationSeq));
        Assert.Contains("Scheduled work (trigger \\u0022Nightly\\u0022): Check the build", told.Payload);
        Assert.DoesNotContain("UTC", told.Payload); // when it fired is the message's own time
        var row = _store.Trigger(id)!;
        Assert.Equal(("fired", (DateTimeOffset?)Start.AddHours(1), (DateTimeOffset?)Start.AddMinutes(1)), (row.LastOutcome, row.NextDueAt, row.LastFiredAt));

        _sweep.SweepTriggers(Start.AddMinutes(2)); // not due again
        Assert.Single(_published);
    }

    [Fact]
    public void A_trigger_for_a_busy_member_is_skipped_when_it_fires_only_when_idle()
    {
        var id = Every(_dev, 3600, Start, onlyWhenIdle: true);
        _busy.Add(_dev.Id);

        _sweep.SweepTriggers(Start.AddMinutes(1));

        Assert.Empty(_published);
        var row = _store.Trigger(id)!;
        Assert.Equal(("skipped", "Dev was busy (only when idle)", (DateTimeOffset?)Start.AddHours(1)), (row.LastOutcome, row.LastReason, row.NextDueAt));
    }

    [Fact]
    public void A_paused_teams_trigger_is_skipped()
    {
        var id = Every(_dev, 3600, Start);
        _store.SetPaused(_team, true);

        var fire = _sweep.Fire(_store.Trigger(id)!, Start);

        Assert.Equal(new TriggerFire("skipped", null, "the team is paused"), fire);
        Assert.Empty(_published);
    }

    [Fact]
    public void Fires_that_passed_are_recorded_as_missed_and_never_caught_up()
    {
        var id = Every(_dev, 3600, Start);

        _sweep.SweepTriggers(Start.AddHours(5).AddMinutes(1));

        Assert.Empty(_published);
        var row = _store.Trigger(id)!;
        // armed at its next occurrence from now, not from the fires that passed
        Assert.Equal(("missed", 6, (DateTimeOffset?)Start.AddHours(6).AddMinutes(1)), (row.LastOutcome, row.MissedCount, row.NextDueAt));
    }

    [Fact]
    public void A_due_wake_tells_the_member_its_note_in_the_deliverable_it_asked_from_once()
    {
        var root = _store.Append(new NewMessage(MessageTypes.Instruction(_dev), BatchText.InstructionPayload("Build"), MessageTypes.PersonSource));
        _store.AddWake(_dev.Id, root.Seq, Start.AddMinutes(10), "look at the deploy");

        _sweep.SweepTriggers(Start.AddMinutes(9));
        Assert.Empty(_published);

        _sweep.SweepTriggers(Start.AddMinutes(10));
        _sweep.SweepTriggers(Start.AddMinutes(11));

        var woken = Assert.Single(_published);
        Assert.Equal((MessageTypes.Instruction(_dev), BusEngine.WakeSource, (long?)root.Seq), (woken.Type, woken.Source, woken.CausationSeq));
        Assert.Contains("Wake-up you asked for earlier (wake_me): look at the deploy", woken.Payload);
    }

    [Fact]
    public void ClockSet_back_the_sweep_goes_on_and_a_wake_asked_for_then_fires_at_its_time()
    {
        _sweep.TriggerClock = () => _clock.Now;
        _sweep.SweepTriggersIfDue();
        _clock.Now = Start.AddHours(-5);
        var root = _store.Append(new NewMessage(MessageTypes.Instruction(_dev), BatchText.InstructionPayload("Build"), MessageTypes.PersonSource));
        _store.AddWake(_dev.Id, root.Seq, _clock.Now.AddMinutes(10), "look at the deploy");

        _clock.Advance(TimeSpan.FromMinutes(9));
        _sweep.SweepTriggersIfDue();
        Assert.Empty(_published);
        _clock.Advance(TimeSpan.FromMinutes(1));
        _sweep.SweepTriggersIfDue();
        Assert.Single(_published);
    }

    [Fact]
    public void ClockSet_forward_what_falls_due_by_it_fires_once_and_is_not_missed()
    {
        _sweep.TriggerClock = () => _clock.Now;
        var root = _store.Append(new NewMessage(MessageTypes.Instruction(_dev), BatchText.InstructionPayload("Build"), MessageTypes.PersonSource));
        _store.AddWake(_dev.Id, root.Seq, Start.AddHours(1), "look at the deploy");
        var daily = Every(_dev, 86_400, Start.AddHours(2));
        _sweep.SweepTriggersIfDue();
        Assert.Empty(_published);

        foreach (var hours in new[] { 5, -5, 5 }) // set forward, put right, and the hours then really pass
        {
            _clock.Now = _clock.Now.AddHours(hours);
            _sweep.SweepTriggersIfDue();
            Assert.Equal(2, _published.Count);
        }
        var row = _store.Trigger(daily)!;
        Assert.Equal(("fired", 0, (DateTimeOffset?)Start.AddHours(26)), (row.LastOutcome, row.MissedCount, row.NextDueAt));
    }

    [Fact]
    public void A_script_members_fire_goes_to_the_script_runner_and_publishes_nothing()
    {
        var host = new ScriptHost(_dev.Id);
        _scripts = host;
        var id = Every(_dev, 3600, Start);

        _sweep.SweepTriggers(Start.AddMinutes(1));

        Assert.Empty(_published);
        var (source, payload, queue) = Assert.Single(host.Fires);
        Assert.Equal((BusEngine.TriggerSourcePrefix + id, TriggerKinds.Every, false), (source, payload["kind"]!.GetValue<string>(), queue));
        Assert.Equal("fired", _store.Trigger(id)!.LastOutcome);
    }

    [Fact]
    public void A_folder_trigger_is_planned_under_the_gate_listed_beside_it_and_fires_when_the_change_has_settled()
    {
        var folder = Path.Combine(_db.Dir, "inbox");
        Directory.CreateDirectory(folder);
        var listing = new Dictionary<string, long>();
        _sweep.ListFolder = (_, _) => new Dictionary<string, long>(listing);
        var id = _store.SaveTrigger(new TriggerDraft(null, _dev.Id, "Inbox", new TriggerSchedule(TriggerKinds.Folder, 30, null, null, null), "File it", false, true,
            Watch: new FolderWatch(FolderWatch.Host, folder, null, 0, FolderWatch.Added)), _team, Start);

        void Look(DateTimeOffset at)
        {
            var plans = _sweep.FolderPlans(at);
            _sweep.ApplyFolderLooks(_sweep.LookAtFolders(plans));
        }

        Look(Start); // the first look is the baseline
        Assert.Empty(_published);

        listing["report.txt"] = 12;
        Look(Start.AddSeconds(30));
        Look(Start.AddSeconds(60));

        var told = Assert.Single(_published);
        Assert.Equal(BusEngine.TriggerSourcePrefix + id, told.Source);
        Assert.Contains("Folder change (trigger \\u0022Inbox\\u0022", told.Payload);
        Assert.Contains("report.txt", told.Payload);
        Assert.Equal("fired", _store.Trigger(id)!.LastOutcome);
    }

    [Fact]
    public void A_watch_is_checked_before_it_is_saved()
    {
        Assert.Equal("inbox/new", TriggerSweep.CheckWatch(new FolderWatch(FolderWatch.Documents, "\\inbox\\new/", null, 10, FolderWatch.Added)).Path);
        Assert.Throws<ArgumentException>(() => TriggerSweep.CheckWatch(null));
        Assert.Throws<ArgumentException>(() => TriggerSweep.CheckWatch(new FolderWatch(FolderWatch.Documents, "../outside", null, 10, FolderWatch.Added)));
        Assert.Throws<ArgumentException>(() => TriggerSweep.CheckWatch(new FolderWatch(FolderWatch.Host, "relative/path", null, 10, FolderWatch.Added)));
        Assert.Throws<ArgumentException>(() => TriggerSweep.CheckWatch(new FolderWatch(FolderWatch.Documents, "inbox", null, 7200, FolderWatch.Added)));
        Assert.Throws<ArgumentException>(() => TriggerSweep.CheckWatch(new FolderWatch("elsewhere", "inbox", null, 10, FolderWatch.Added)));
    }
}
