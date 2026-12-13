using Yawble.Core.Triggers;
using Yawble.Core.Scripts;
using System.Globalization;
using System.Text.Json.Nodes;
using static Yawble.Core.Bus.BusEngine;
using static Yawble.Core.Bus.MessageFields;

namespace Yawble.Core.Bus;

/// <summary>What one trigger fire did. <paramref name="ScriptRunId"/>: the script run a script member's fire started, or recorded as skipped.</summary>
public sealed record TriggerFire(string Outcome, long? Seq, string? Reason, long? ScriptRunId = null);

/// <summary>
/// Triggers and wakes. The pump loop sweeps them at most every
/// <see cref="TriggerSweepInterval"/>, inside the gate, so a fire is ordered with every other state change.
/// A folder trigger's folder is listed outside the gate (a large or remote folder takes seconds): the gate is held
/// only to say which folders are due and, once they are listed, to record and fire what the listing shows.
///
/// - A due trigger tells its member its instruction as a NEW deliverable (source "trigger:&lt;id&gt;"), unless the member
///   is busy and the trigger is "only when idle" (skipped, the next fire armed).
/// - Fires that passed while the app was not running are recorded as missed, never caught up: the trigger is armed
///   at its next occurrence from now. A once that passed fires late, once.
/// - A script member's fire starts its script run instead (no deliverable); while its run is going or waiting, a folder
///   change is queued by the runner and runs when that run ends (recorded fired, the reason saying queued), any other fire is skipped.
/// - A wake (the wake_me tool) tells the same member its note inside the deliverable it asked from.
/// Event and folder triggers exist too (<c>Triggers/</c>, including <c>FolderWatch</c>).
///
/// The sweep owns when the next one is due and the folder listing in flight; nothing else changes them. Of the engine
/// it is given: publishing a message, waking the pump, whether a member is busy, and the script runner as it is set.
///
/// Called with the bus gate held, by the engine's pump pass and by the engine's calls that take the gate for it. Only
/// <see cref="LookAtFolders"/> runs without the gate (it reads the file system and nothing of the bus). It never takes
/// the gate. A debug build asserts that the gate is taken where the sweep reads or changes the bus.
/// </summary>
internal sealed class TriggerSweep
{
    private readonly BusStore _store;
    private readonly Func<NewMessage, Message> _publish;
    private readonly Action _signal;
    private readonly Func<MemberRef, bool> _isBusy;
    private readonly Action<string> _log;
    private readonly Teams.TeamRepos? _repos;
    private readonly Func<IScriptMemberHost?> _scriptMembers;
    private readonly Func<bool> _gateHeld;

    /// <param name="store">The bus store.</param>
    /// <param name="publish">Appends a message to the log and wakes the pump (the engine's Publish).</param>
    /// <param name="signal">Wakes the pump.</param>
    /// <param name="isBusy">Whether a member is running, in a terminal session, queued for a slot, or has undelivered work.</param>
    /// <param name="log">The bus log.</param>
    /// <param name="repos">The team repositories, for a watch inside a team's documents; null in a core without an app data folder.</param>
    /// <param name="scriptMembers">The script runner as it is set now; null: every member is an agent.</param>
    /// <param name="gateHeld">Whether the bus gate is taken now.</param>
    public TriggerSweep(BusStore store, Func<NewMessage, Message> publish, Action signal, Func<MemberRef, bool> isBusy, Action<string> log,
        Teams.TeamRepos? repos, Func<IScriptMemberHost?> scriptMembers, Func<bool> gateHeld)
    {
        _store = store;
        _publish = publish;
        _signal = signal;
        _isBusy = isBusy;
        _log = log;
        _repos = repos;
        _scriptMembers = scriptMembers;
        _gateHeld = gateHeld;
    }

    private Teams.TeamRepos? Repos => _repos;

    private IScriptMemberHost? ScriptMembers => _scriptMembers();

    private Message Publish(NewMessage message) => _publish(message);

    private void Signal() => _signal();

    private bool IsBusy(MemberRef m) => _isBusy(m);

    private void Log(string line) => _log(line);

    [System.Diagnostics.Conditional("DEBUG")]
    private void AssertGateHeld() => System.Diagnostics.Debug.Assert(_gateHeld(), "the trigger sweep is called with the bus gate held");

    private DateTimeOffset _nextTriggerSweep = DateTimeOffset.MinValue;

    /// <summary>The folder looks being listed outside the gate; null when none is. Under the gate.</summary>
    private Task<IReadOnlyList<FolderLook>>? _folderLooks;

    /// <summary>The time the pump's sweeps go by (tests set their own).</summary>
    internal Func<DateTimeOffset> TriggerClock { get; set; } = () => DateTimeOffset.UtcNow;

    /// <summary>Lists a watched folder: relative path to size (tests set a fake that waits).</summary>
    internal Func<string, string?, Dictionary<string, long>> ListFolder { get; set; } = FolderWatcher.Listing;

    /// <summary>Called by the pump pass (under the gate).</summary>
    internal void SweepTriggersIfDue()
    {
        AssertGateHeld();
        // Folders whose listing has finished are recorded at once: the listing signals the pump when it is done.
        if (_folderLooks is { IsCompleted: true } listed)
        {
            _folderLooks = null;
            ApplyFolderLooks(listed.Result);
        }
        var now = TriggerClock();
        if (now < _nextTriggerSweep) return;
        _nextTriggerSweep = now + TriggerSweepInterval;
        SweepTriggers(now);
        // One listing pass at a time: while a slow folder is being listed, the due folders wait for the next sweep.
        if (_folderLooks is not null) return;
        var plans = FolderPlans(now);
        if (plans.Count == 0) return;
        _folderLooks = Task.Run(() =>
        {
            var looks = LookAtFolders(plans);
            Signal();
            return looks;
        });
    }

    internal void SweepTriggers(DateTimeOffset now)
    {
        AssertGateHeld();
        try { ResumeRateLimited(now); }
        catch (Exception ex)
        {
            Logs.Diag.Warning("triggers", $"automatic resume sweep failed: {ex.GetType().Name}: {ex.Message}",
                ("check", "resuming rate-limited runs"), ("exception", ex.GetType().Name));
        }
        foreach (var row in _store.DueTriggers(now))
        {
            if (row.Schedule.Kind == TriggerKinds.Folder) continue; // looked at once its folder is listed (ApplyFolderLooks)
            try
            {
                FireDue(row, now);
            }
            catch (Exception ex)
            {
                WarnTriggerFailed(row, ex);
            }
        }
        foreach (var wake in _store.DueWakes(now))
        {
            try
            {
                var member = _store.Member(wake.MemberId)
                    ?? throw new InvalidOperationException("its member is gone");
                if (_store.Find(wake.CausationSeq) is null) throw new InvalidOperationException("the message it was asked from is gone");
                var text = $"Wake-up you asked for earlier (wake_me): {wake.Note}";
                var seq = _store.InTransaction(() =>
                {
                    var m = Publish(new NewMessage(MessageTypes.Instruction(member), BatchText.InstructionPayload(text), WakeSource, wake.CausationSeq));
                    _store.MarkWakeFired(wake.Id, m.Seq);
                    return m.Seq;
                });
                _wakeFailures.Remove(wake.Id);
                Log($"{member.Qualified}: woken (wake {wake.Id}) as message {seq}");
            }
            catch (Exception ex)
            {
                WakeFailed(wake, ex);
            }
        }
    }

    /// <summary>The wakes whose delivery failed once, by id: each is tried once more at the next sweep.</summary>
    private readonly Dictionary<long, int> _wakeFailures = [];

    /// <summary>A wake is tried this many times in all; then it is given up (cancelled), so it counts as no wake.</summary>
    internal const int WakeTries = 2;

    /// <summary>
    /// A wake whose delivery failed is tried once more at the next sweep; when that fails too it is given up (fired_seq 0,
    /// as a cancelled wake), so nothing waits on it: the deliverable is not kept from idleness or a stall by a wake that
    /// will never come.
    /// </summary>
    private void WakeFailed(WakeRow wake, Exception ex)
    {
        var member = MemberOrNull(wake.MemberId);
        var tries = _wakeFailures.GetValueOrDefault(wake.Id) + 1;
        var givenUp = tries >= WakeTries;
        Logs.Diag.Warning("triggers", $"wake {wake.Id} failed (try {tries} of {WakeTries}{(givenUp ? ", given up" : ", tried again")}): {ex.GetType().Name}: {ex.Message}",
            ("team", member?.Team), ("member", member?.Qualified), ("wake", wake.Id), ("schedule", "wake"),
            ("causation", wake.CausationSeq), ("exception", ex.GetType().Name), ("try", tries));
        if (!givenUp)
        {
            _wakeFailures[wake.Id] = tries;
            return;
        }
        _wakeFailures.Remove(wake.Id);
        try
        {
            _store.MarkWakeFired(wake.Id, 0);
            Log($"wake {wake.Id}{(member is null ? "" : $" of {member.Qualified}")}: given up after {WakeTries} failed deliveries ({ex.Message})");
        }
        catch (Exception markEx)
        {
            Logs.Diag.Warning("triggers", $"wake {wake.Id} could not be given up: {markEx.GetType().Name}: {markEx.Message}",
                ("wake", wake.Id), ("exception", markEx.GetType().Name));
        }
    }

    private void WarnTriggerFailed(TriggerRow row, Exception ex)
    {
        var member = MemberOrNull(row.MemberId);
        Logs.Diag.Warning("triggers", $"trigger {row.Id} ({row.Name}) failed: {ex.GetType().Name}: {ex.Message}",
            ("team", member?.Team ?? TeamNameOrNull(row.TeamId)), ("member", member?.Qualified), ("trigger", row.Id),
            ("schedule", row.Schedule.Kind), ("exception", ex.GetType().Name));
    }

    /// <summary>A member for a failure's log line; null when it is gone or cannot be read (the line is written anyway).</summary>
    private MemberRef? MemberOrNull(long memberId)
    {
        try { return _store.Member(memberId); }
        catch (Exception) { return null; }
    }

    private string? TeamNameOrNull(long teamId)
    {
        try { return _store.Team(teamId)?.Name; }
        catch (Exception) { return null; }
    }

    private void FireDue(TriggerRow row, DateTimeOffset now)
    {
        var due = row.NextDueAt!.Value;
        var next = TriggerScheduling.NextOccurrence(row.Schedule, due);
        // More than one occurrence passed (the app was not running): record them as missed, never catch up.
        if (row.Schedule.Kind != TriggerKinds.Once && next is { } n && n <= now)
        {
            var missed = 0;
            for (var t = due; t <= now && missed < 100_000; t = TriggerScheduling.NextOccurrence(row.Schedule, t) ?? DateTimeOffset.MaxValue) missed++;
            var future = TriggerScheduling.NextOccurrence(row.Schedule, now);
            _store.RecordTriggerOutcome(row.Id, null, future, "missed", $"{missed} fire(s) passed while the app was not running", null, row.MissedCount + missed);
            Log($"trigger {row.Id} ({row.Name}): {missed} missed fire(s); next {future:O}");
            return;
        }
        var fire = Fire(row, now);
        _store.RecordTriggerOutcome(row.Id, fire.Outcome == "fired" ? now : null, next, fire.Outcome, fire.Reason, fire.Seq, row.MissedCount);
    }

    /// <summary>A due folder trigger's look, as planned under the gate: what to list, and the time the look counts as.</summary>
    /// <param name="DocumentsRoot">The team's documents folder, for a watch inside it; null for a folder on this computer,
    /// or when the team's folders are not here.</param>
    internal sealed record FolderPlan(TriggerRow Trigger, DateTimeOffset At, bool HasMember, string? DocumentsRoot);

    /// <summary>A planned look after the file system was read: the folder (null: nothing to watch), its listing (null:
    /// no such folder), or what went wrong.</summary>
    internal sealed record FolderLook(FolderPlan Plan, string? Folder, Dictionary<string, long>? Listing, Exception? Error);

    /// <summary>Under the gate: the folder triggers due as of <paramref name="now"/>, with what their listing needs from the store.</summary>
    internal List<FolderPlan> FolderPlans(DateTimeOffset now)
    {
        AssertGateHeld();
        var plans = new List<FolderPlan>();
        foreach (var row in _store.DueTriggers(now))
        {
            if (row.Schedule.Kind != TriggerKinds.Folder) continue;
            try
            {
                var member = _store.Member(row.MemberId);
                var team = member is null || row.Watch is null || row.Watch.Root == FolderWatch.Host || Repos is null
                    ? null
                    : _store.Team(member.TeamId)?.Name;
                plans.Add(new FolderPlan(row, now, member is not null, team is null ? null : Path.Combine(Repos!.TeamRoot(team), Teams.TeamDocuments.Folder)));
            }
            catch (Exception ex)
            {
                WarnTriggerFailed(row, ex);
            }
        }
        return plans;
    }

    /// <summary>Outside the gate: reads each planned folder. Never throws; a failure is kept with its look.</summary>
    internal IReadOnlyList<FolderLook> LookAtFolders(IReadOnlyList<FolderPlan> plans)
    {
        var looks = new List<FolderLook>(plans.Count);
        foreach (var plan in plans)
        {
            try
            {
                var watch = plan.Trigger.Watch;
                var folder = watch is null || !plan.HasMember ? null : WatchedFolder(watch, plan.DocumentsRoot);
                looks.Add(new FolderLook(plan, folder, folder is not null && Directory.Exists(folder) ? ListFolder(folder, watch!.Glob) : null, null));
            }
            catch (Exception ex)
            {
                looks.Add(new FolderLook(plan, null, null, ex));
            }
        }
        return looks;
    }

    /// <summary>
    /// Under the gate: records and fires what the listings show. A trigger that was edited, re-armed, disabled or
    /// removed while its folder was being listed is left for its next look.
    /// </summary>
    internal void ApplyFolderLooks(IReadOnlyList<FolderLook> looks)
    {
        AssertGateHeld();
        foreach (var look in looks)
        {
            var planned = look.Plan.Trigger;
            try
            {
                var row = _store.Trigger(planned.Id);
                if (row is null || !row.Enabled || row.Schedule != planned.Schedule || row.Watch != planned.Watch
                    || row.NextDueAt is not { } due || due > look.Plan.At) continue;
                LookAtFolder(row, look);
            }
            catch (Exception ex)
            {
                WarnTriggerFailed(planned, ex);
            }
        }
    }

    /// <summary>
    /// One look at a folder trigger's folder, from its listing: remember it, wait for a change to settle, and tell the
    /// member what changed when one has (through the same checks as any fire: paused team, only when idle).
    /// </summary>
    private void LookAtFolder(TriggerRow row, FolderLook look)
    {
        if (look.Error is { } error) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error);
        var now = look.Plan.At;
        var next = TriggerScheduling.NextOccurrence(row.Schedule, now);
        var folder = look.Folder;
        if (folder is null || look.Listing is null)
        {
            _store.RecordTriggerOutcome(row.Id, null, next, "skipped", folder is null ? "nothing to watch" : $"the folder {folder} is not there", null, row.MissedCount);
            return;
        }
        var (change, state) = FolderWatcher.Look(look.Listing, _store.WatchState(row.Id), now, row.Watch!.QuietSec, row.Watch.FireOn);
        if (change is null)
        {
            _store.SetWatch(row.Id, state, next);
            return;
        }
        var fire = Fire(row, now, change.Describe(row.Watch.Root == FolderWatch.Documents ? $"the team's documents{(row.Watch.Path.Length > 0 ? "/" + row.Watch.Path : "")}" : folder),
            ScriptPayloads.FolderChange(folder, change.Added, change.Removed, change.Changed));
        // Only a change that was told is taken as the new baseline: a skipped one (busy, paused) fires at the next look,
        // with the same list (only the kinds the trigger fires on). A script member's change queued while its run goes on
        // (it runs when that run ends) counts as told; the trigger records it as fired, the reason saying it was queued.
        var told = fire.Outcome is "fired" or "queued";
        if (told) _store.SetWatchState(row.Id, state);
        _store.RecordTriggerOutcome(row.Id, told ? now : null, next, told ? "fired" : fire.Outcome, fire.Reason, fire.Seq, row.MissedCount);
    }

    /// <summary>The folder a watch means: inside the team's documents, or the absolute folder on this computer.</summary>
    private static string? WatchedFolder(FolderWatch w, string? documentsRoot)
    {
        if (w.Root == FolderWatch.Host) return Path.IsPathFullyQualified(w.Path) ? w.Path : null;
        if (documentsRoot is null) return null;
        Directory.CreateDirectory(documentsRoot);
        try { return Teams.TeamDocuments.Resolve(documentsRoot, w.Path, mustExist: false); }
        catch (Teams.DocumentsException) { return null; }
    }

    /// <param name="payload">What a script's member gets as its run's input (FolderChange, EventItem); null: TriggerFired.</param>
    internal TriggerFire Fire(TriggerRow row, DateTimeOffset now, string? what = null, System.Text.Json.Nodes.JsonObject? payload = null)
    {
        AssertGateHeld();
        var member = _store.Member(row.MemberId);
        if (member is null) return new TriggerFire("member-missing", null, "the member no longer exists");
        if (_store.Team(member.TeamId) is { } team && (team.Paused || team.Archived))
            return new TriggerFire("skipped", null, team.Archived ? "the team is archived" : "the team is paused");
        // A script member's fire starts its script run with the structured payload; no deliverable, no message.
        if (FireScriptMember(row, member, now, payload) is { } scripted) return scripted;
        if (row.OnlyWhenIdle && IsBusy(member)) return new TriggerFire("skipped", null, $"{member.Name} was busy (only when idle)");
        var text = what is null
            ? $"Scheduled work (trigger \"{row.Name}\", {now:yyyy-MM-dd HH:mm} UTC): {row.Instruction}"
            : row.Schedule.Kind == TriggerKinds.Event
                ? $"Event (trigger \"{row.Name}\", {now:yyyy-MM-dd HH:mm} UTC): {row.Instruction}\n\n{what}"
                : $"Folder change (trigger \"{row.Name}\", {now:yyyy-MM-dd HH:mm} UTC): {row.Instruction}\n\n{what}";
        var message = Publish(new NewMessage(MessageTypes.Instruction(member), WakeManagerPolicy.InstructionPayload(text, row.WakeManager),
            TriggerSourcePrefix + row.Id, null));
        Log($"trigger {row.Id} ({row.Name}) told {member.Qualified} as message {message.Seq}");
        return new TriggerFire("fired", message.Seq, null);
    }

    internal static FolderWatch CheckWatch(FolderWatch? w)
    {
        if (w is null) throw new ArgumentException("a folder trigger needs a folder to watch");
        var path = (w.Path ?? "").Trim();
        if (w.Root == FolderWatch.Host)
        {
            if (!Path.IsPathFullyQualified(path)) throw new ArgumentException("a folder on this computer needs its full path");
            if (!Directory.Exists(path)) throw new ArgumentException($"the folder {path} is not there");
        }
        else if (w.Root == FolderWatch.Documents)
        {
            path = path.Replace('\\', '/').Trim('/');
            if (path.Split('/').Any(p => p is ".." or ".") || path.Contains(':')) throw new ArgumentException("the folder must be inside the team's documents");
        }
        else
        {
            throw new ArgumentException("watch root is documents or host");
        }
        if (w.QuietSec is < 0 or > 3600) throw new ArgumentException("the quiet period is 0 to 3600 seconds");
        if (!FolderWatch.FireOnValues.Contains(w.FireOn)) throw new ArgumentException($"fire on is one of {string.Join(", ", FolderWatch.FireOnValues)}");
        return w with { Path = path };
    }

    /// <summary>
    /// Automatic resume after a usage limit: for each run the model's usage limit stopped whose time to come back has
    /// passed, the deliverable's Manager is told to pick it up, at most <see cref="MaxAutomaticResumes"/> times per deliverable.
    /// A transcript rate limit (the reason says "rate limited") is not one of those: it does not tell the Manager and
    /// does not count toward that cap. When its retryAfter has passed, this sweep wakes the scheduler so work waiting
    /// for that member can be admitted even if nothing else does.
    /// </summary>
    private void ResumeRateLimited(DateTimeOffset now)
    {
        var held = _store.HeldTeams();
        var release = false;
        foreach (var failed in _store.RecentOfType(MessageTypes.Failed, 400))
        {
            if (Payload(failed) is not { } p || p["failureClass"]?.GetValue<string>() != FailureClasses.Rate) continue;
            if (p["run"]?["retryAfter"] is not JsonValue rv || !rv.TryGetValue<string>(out var retryText)
                || !DateTimeOffset.TryParse(retryText, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var retryAt)
                || retryAt > now) continue;
            if (RateLimitedRun.Is(FailureClasses.Rate, p["reason"] is JsonValue reason && reason.TryGetValue<string>(out var said) ? said : null))
            {
                if (_store.Pending(failed.Source, started: false).Count > 0) release = true;
                continue;
            }
            var correlation = failed.CorrelationId;
            if (_store.DeliverableEnded(correlation)) continue;
            if (_store.MemberBySubscriber(failed.Source) is not { } member || held.Contains(member.TeamId)) continue;
            var manager = _store.TeamMembers(member.TeamId).SingleOrDefault(m => m.Role == MemberRole.Manager);
            if (manager is null) continue;
            var thread = _store.Deliverable(correlation);
            // The member worked again since (someone already picked it up), or this failure was already answered.
            if (thread.Any(m => m.Seq > failed.Seq && string.Equals(m.Source, failed.Source, StringComparison.OrdinalIgnoreCase))) continue;
            if (thread.Any(m => m.Payload.Contains($"\"resumeOf\":{failed.Seq}", StringComparison.Ordinal))) continue;
            var attempts = thread.Count(m => m.Payload.Contains($"\"{AutomaticResumeMarker}\":true", StringComparison.Ordinal));
            if (attempts >= MaxAutomaticResumes) continue;
            var text = $"The app resumed this deliverable by itself. {member.Name}'s last run stopped at the model's usage limit; the " +
                $"provider said to come back at {retryAt:yyyy-MM-dd HH:mm} UTC, and that time has passed. This is automatic resume " +
                $"{attempts + 1} of {MaxAutomaticResumes}; after that nothing restarts it until a person nudges it. Look at the thread " +
                "(deliverable_show), then continue the work, declare it complete with deliverable_complete, or say why it should stop.";
            Publish(new NewMessage(MessageTypes.Instruction(manager),
                BatchText.InstructionPayload(text, new JsonObject { [AutomaticResumeMarker] = true, ["resumeOf"] = failed.Seq, ["resumeAttempt"] = attempts + 1 }),
                MessageTypes.HostSource, failed.Seq));
            Log($"deliverable {correlation}: automatic resume {attempts + 1} after {member.Qualified}'s usage limit");
        }
        if (release) Signal();
    }

    /// <summary>
    /// A trigger's fire for a script's member: the structured payload (TriggerFired, FolderChange or EventItem) goes to its
    /// script run; nothing is published. Null when the member is an agent (its fire is told to it as a message).
    /// </summary>
    private TriggerFire? FireScriptMember(TriggerRow row, MemberRef member, DateTimeOffset now, JsonObject? payload)
    {
        if (ScriptMembers is not { } scripts || !scripts.IsScriptMember(member.Id)) return null;
        // A folder change is queued while the member's run goes on; every/cron/once (and Run now) are skipped.
        var queue = payload is not null && row.Schedule.Kind == Yawble.Core.Triggers.TriggerKinds.Folder;
        payload ??= new JsonObject
        {
            ["triggerId"] = row.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), // TriggerFired declares it a string
            ["kind"] = row.Schedule.Kind,
            ["firedAt"] = now.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ"),
        };
        var fire = scripts.FireScript(member, TriggerSourcePrefix + row.Id, payload, queue);
        // Routine, at debug, with the script run it started (or recorded as skipped).
        Logs.Diag.Debug("scripts", $"trigger {row.Id} ({row.Name}) {fire.Outcome} script member {member.Qualified}"
            + (fire.ScriptRunId is { } id ? $" (script run {id})" : "") + (fire.Reason is { } r ? ": " + r : ""),
            ("team", member.Team), ("member", member.Qualified), ("trigger", row.Id), ("schedule", row.Schedule.Kind),
            ("scriptRun", fire.ScriptRunId), ("status", fire.Outcome));
        return fire;
    }
}
