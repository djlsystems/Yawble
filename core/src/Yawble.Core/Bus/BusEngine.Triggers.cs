using Yawble.Core.Triggers;

namespace Yawble.Core.Bus;

/// <summary>
/// The engine's side of triggers and wakes (<see cref="TriggerSweep"/>): the calls that take the gate for them (the
/// person's operations on triggers, a member's wake_me, a sweep as of a time given) and whether a member is busy,
/// which is read from the engine's runs and sessions.
/// </summary>
public sealed partial class BusEngine
{
    public static readonly TimeSpan TriggerSweepInterval = TimeSpan.FromSeconds(10);

    /// <summary>The longest a wake may be asked for: a week.</summary>
    public static readonly TimeSpan MaxWakeDelay = TimeSpan.FromDays(7);

    public const string TriggerSourcePrefix = "trigger:";
    public const string WakeSource = "wake";

    /// <summary>The trigger and wake sweep, called with the gate held.</summary>
    private readonly TriggerSweep _triggers;

    /// <summary>The time the pump's sweeps go by (tests set their own).</summary>
    internal Func<DateTimeOffset> TriggerClock
    {
        get => _triggers.TriggerClock;
        set => _triggers.TriggerClock = value;
    }

    /// <summary>Lists a watched folder: relative path to size (tests set a fake that waits).</summary>
    internal Func<string, string?, Dictionary<string, long>> ListFolder
    {
        get => _triggers.ListFolder;
        set => _triggers.ListFolder = value;
    }

    /// <summary>Fires every due trigger and wake as of <paramref name="now"/> (tests call it with their own clock).</summary>
    public async Task SweepTriggersAsync(DateTimeOffset now, CancellationToken ct = default)
    {
        var plans = await WithGate(() => _triggers.FolderPlans(now), ct);
        var looks = plans.Count == 0 ? [] : await Task.Run(() => _triggers.LookAtFolders(plans), ct);
        await WithGate(() =>
        {
            _triggers.SweepTriggers(now);
            _triggers.ApplyFolderLooks(looks);
        }, ct);
    }

    /// <summary>Running, in a terminal session, queued for a slot, or with undelivered work.</summary>
    private bool IsBusy(MemberRef m) =>
        _active.Values.Any(a => a.Context.Member.Id == m.Id) || _sessions.ContainsKey(m.Id)
        || _store.Queue().Any(q => q.MemberId == m.Id)
        || _store.Pending().Any(p => string.Equals(p.Subscriber, m.Qualified, StringComparison.OrdinalIgnoreCase));

    // ------------------------------------------------------------------ the person's operations (the Triggers dialog)

    public Task<IReadOnlyList<TriggerRow>> TriggersAsync(long teamId, CancellationToken ct = default) =>
        WithGate(() => _store.Triggers(teamId), ct);

    /// <summary>Creates or edits a trigger; any edit re-arms it from now. Throws ArgumentException with the reason.</summary>
    public Task<TriggerRow> SaveTriggerAsync(TriggerDraft draft, CancellationToken ct = default) =>
        WithGate(() =>
        {
            var member = _store.Member(draft.MemberId) ?? throw new ArgumentException("no such member");
            if (string.IsNullOrWhiteSpace(draft.Name)) throw new ArgumentException("a trigger needs a name");
            // a script's member runs its script with the fire's details as input: it is told nothing, so it needs no instruction
            var isScript = ScriptMembers?.IsScriptMember(member.Id) == true;
            if (isScript) draft = draft with { Instruction = draft.Instruction?.Trim() ?? "" };
            else if (string.IsNullOrWhiteSpace(draft.Instruction)) throw new ArgumentException("a trigger needs an instruction");
            if (draft.Id is { } id && _store.Trigger(id) is null) throw new ArgumentException("no such trigger");
            if (!WakeManagerPolicy.IsValid(draft.WakeManager))
                throw new ArgumentException($"wakeManager must be one of {string.Join(", ", WakeManagerPolicy.All)}");
            var now = DateTimeOffset.UtcNow;
            if (TriggerScheduling.Validate(draft.Schedule, draft.Schedule.Kind == TriggerKinds.Once ? now : null) is { } why) throw new ArgumentException(why);
            if (draft.Schedule.Kind == TriggerKinds.Folder)
            {
                // No "Fire on" given (an empty value): an edit keeps the trigger's own, a new trigger fires on added files.
                if (draft.Watch is { FireOn: null or "" } w)
                    draft = draft with { Watch = w with { FireOn = draft.Id is { } eid && _store.Trigger(eid)?.Watch is { } old ? old.FireOn : FolderWatch.Added } };
                draft = draft with { Watch = TriggerSweep.CheckWatch(draft.Watch) };
            }
            else draft = draft with { Watch = null };
            if (draft.Schedule.Kind == TriggerKinds.Event)
            {
                var ev = (draft.EventName ?? "").Trim();
                if (!System.Text.RegularExpressions.Regex.IsMatch(ev, @"^[A-Za-z0-9._*-]{1,100}$"))
                    throw new ArgumentException("an event trigger needs the event's name (letters, digits, . _ - and * for any), e.g. web.pr");
                draft = draft with { EventName = ev };
            }
            else draft = draft with { EventName = null };
            var next = draft.Enabled ? TriggerScheduling.NextOccurrence(draft.Schedule, now) : null;
            var saved = _store.SaveTrigger(draft with { Name = draft.Name.Trim(), Instruction = draft.Instruction.Trim() }, member.TeamId, next);
            return _store.Trigger(saved)!;
        }, ct);

    public Task<bool> DeleteTriggerAsync(long id, CancellationToken ct = default) => WithGate(() => _store.DeleteTrigger(id), ct);

    /// <summary>Fires a trigger once, now, through the same checks; its next scheduled fire does not move (Run now).</summary>
    public Task<TriggerFire> RunTriggerNowAsync(long id, CancellationToken ct = default) =>
        WithGate(() =>
        {
            var row = _store.Trigger(id) ?? throw new ArgumentException("no such trigger");
            var now = DateTimeOffset.UtcNow;
            var fire = _triggers.Fire(row, now);
            _store.RecordTriggerOutcome(row.Id, fire.Outcome == "fired" ? now : null, row.NextDueAt, fire.Outcome, fire.Reason, fire.Seq, row.MissedCount);
            return fire;
        }, ct);

    // ------------------------------------------------------------------ wake_me (a member's tool)

    internal Task<DateTimeOffset> WakeMeAsync(RunContext run, int minutes, string note, CancellationToken ct) =>
        WithGate(() =>
        {
            EnsureActive(run);
            if (string.IsNullOrWhiteSpace(note)) throw new BusRefusal("empty", "say what to look at when you are woken");
            if (minutes < 1 || TimeSpan.FromMinutes(minutes) > MaxWakeDelay)
                throw new BusRefusal("out_of_range", $"minutes must be between 1 and {(int)MaxWakeDelay.TotalMinutes}");
            var due = TriggerClock().AddMinutes(minutes); // the clock the trigger sweep fires wakes by
            _store.AddWake(run.Member.Id, run.Causation, due, note.Trim());
            return due;
        }, ct);
}
