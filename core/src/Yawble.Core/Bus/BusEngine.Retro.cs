using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Yawble.Core.Teams;
using static Yawble.Core.Bus.MessageFields;

namespace Yawble.Core.Bus;

/// <summary>
/// The Manager's look back at a finished deliverable. deliverable_digest gives the Manager the facts of one of its team's
/// deliverables (Teams/DeliverableDigest.cs builds the text; this gathers what it is built from). When a deliverable_complete is
/// accepted and the deliverable was not small and uneventful (<see cref="DigestCounts.Eventful"/>), its retrospective is wanted.
/// The team's Manager declaring does it in the same run: the answer says so, and it counts as done when the run reads the
/// deliverable's digest after the declaration and ends well (recorded as retroDone on the run's agent.completed). Otherwise the
/// retro item is the fallback: one instruction for the Manager in its own deliverable, rooted by the app, so the completed one
/// stays completed; queued at once when a member declares (scheduled work), and at the run's end when the Manager's declaring
/// run fails, is stopped, ends without reading the digest, or is cut off by a stop (at the next start). A deliverable's
/// retrospective is taken care of at most once, ever; a closed or expired eventful one gets one too (uneventful ones none); a
/// retro's own deliverable gets none. An eventful deliverable open for a long time gets checkpoint retro items (at most one per
/// checkpoint window, never when nothing eventful happened since the last): each digest covers only its own stretch, and the
/// final retro only what came after the last checkpoint. A retro item is the lowest priority there is: it waits while any other run is queued,
/// and a Manager with other work does that first.
/// </summary>
public sealed partial class BusEngine
{
    /// <summary>The retro item's payload marker: the deliverable it is for.</summary>
    public const string RetroMarker = "retroOf";

    public static string RetroText(long deliverable) => $"Deliverable {deliverable} is complete: do its retrospective (skills_get retrospective).";

    /// <summary>A run's transcript bytes by run id (Transcripts.TranscriptStore.Read); null in tests and cores without one.</summary>
    public Func<long, byte[]?>? TranscriptOf { get; set; }

    /// <summary>
    /// deliverable_digest: the Manager's only, for its own team's deliverables. Without a deliverable, the one this run works in, or,
    /// in a retro item's run, the deliverable the retro is for.
    /// </summary>
    internal async Task<string> DeliverableDigestAsync(RunContext run, long? deliverable, CancellationToken ct)
    {
        if (run.Member.Role != MemberRole.Manager)
            throw new BusRefusal("not_allowed", "deliverable_digest is the Manager's tool; ask the Manager if you need to know how a deliverable went");
        var correlation = deliverable ?? run.Items.Select(BusStore.RetroOf).FirstOrDefault(r => r is not null) ?? run.Correlation;
        var item = run.Items.FirstOrDefault(m => BusStore.RetroOf(m) == correlation);
        var checkpoint = item is not null && BusStore.CheckpointWindowOf(item) is not null ? item : null;
        var final = checkpoint is null && (item is not null || run.RetroDue == correlation);
        var input = await DigestInputAsync(run.Member.TeamId, correlation, ct, checkpoint, final)
            ?? throw new BusRefusal("no_such_deliverable", $"deliverable {correlation} is not your team's");
        var text = DeliverableDigest.Build(input).Text;
        if (run.RetroDue == correlation) await WithGate(() => { run.RetroDigestRead = true; }, ct); // the retrospective due in this run is under way
        return text;
    }

    /// <summary>
    /// The part of a deliverable a digest covers, by the seqs of its thread: after <paramref name="Since"/> up to and including
    /// <paramref name="Until"/> (long.MaxValue: to the end).
    /// </summary>
    private sealed record DigestWindow(long Since, long Until, string Label);

    /// <summary>
    /// Under the gate: the window of a checkpoint item, of a final retro (what came after the last checkpoint), or null for the
    /// whole deliverable.
    /// </summary>
    private DigestWindow? WindowOf(long correlation, Message? checkpointItem, bool final)
    {
        if (checkpointItem is not null && BusStore.CheckpointWindowOf(checkpointItem) is { } w)
            return new DigestWindow(w.Since, w.Until, w.Since > 0
                ? $"checkpoint retro, between the previous checkpoint and this one ({Iso(checkpointItem.OccurredAt)}); the rest of the deliverable is not in it"
                : $"checkpoint retro, from the start of the deliverable to this checkpoint ({Iso(checkpointItem.OccurredAt)}); the rest of the deliverable is not in it");
        if (final && _store.LastRetroCheckpoint(correlation) is { } last)
            return new DigestWindow(last.Until, long.MaxValue, $"since the last checkpoint ({Iso(last.At)}) to the end; what came before was looked back on at the checkpoints");
        return null;
    }

    private static string Iso(DateTimeOffset at) => at.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm'Z'", CultureInfo.InvariantCulture);

    /// <summary>Everything the digest reads, or null when the deliverable is not the team's. The bus under the gate; asks and transcripts outside it.</summary>
    private async Task<DigestInput?> DigestInputAsync(long teamId, long correlation, CancellationToken ct, Message? checkpointItem = null, bool final = false)
    {
        var bus = await WithGate(() => DigestInputUnderGate(teamId, correlation, checkpointItem, final, null), ct);
        if (bus is null) return null;
        var windowed = checkpointItem is not null;

        var asks = new List<DigestAsk>();
        try
        {
            // A checkpoint leaves the asks to the final retro, so each is looked back on once.
            foreach (var a in (windowed ? null : NetworkAsks?.Asks(pendingOnly: false, teamId: teamId)) ?? [])
                if (a.Deliverable == correlation) asks.Add(new DigestAsk("host", a.MemberName, a.Host, a.Reason, a.State, a.Count));
            foreach (var a in (windowed ? null : ToolAsks?.Asks(openOnly: false, teamId: teamId)) ?? [])
                if (a.Deliverable == correlation) asks.Add(new DigestAsk("tool", a.MemberName, a.Tool, a.Reason, a.State, a.Count));
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Log($"deliverable {correlation}: the digest could not read the host and tool asks: {e.Message}");
        }
        var runs = bus.Runs.Select(r =>
        {
            if (TranscriptOf is not { } read || !(DeliverableDigest.FullTranscript(r.Cli) || DeliverableDigest.PartTranscript(r.Cli))) return r;
            try { return r with { Transcript = read(r.RunId) }; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return r; }
        }).ToList();
        return bus with { Asks = asks, Runs = runs };
    }

    /// <summary>
    /// The bus part of the digest input, under the gate (null when the deliverable is not the team's). <paramref name="window"/>
    /// overrides the window <see cref="WindowOf"/> picks (the checkpoint sweep names its own).
    /// </summary>
    private DigestInput? DigestInputUnderGate(long teamId, long correlation, Message? checkpointItem, bool final, DigestWindow? window)
    {
        {
            if (TeamOf(correlation) != teamId) return null;
            var fullThread = _store.Deliverable(correlation);
            window ??= WindowOf(correlation, checkpointItem, final);
            var thread = window is null ? fullThread : [.. fullThread.Where(m => m.Seq > window.Since && m.Seq <= window.Until)];
            DateTimeOffset? sinceAt = window is null ? null : fullThread.FirstOrDefault(m => m.Seq == window.Since)?.OccurredAt;
            DateTimeOffset? untilAt = window is null || window.Until == long.MaxValue ? null : fullThread.FirstOrDefault(m => m.Seq == window.Until)?.OccurredAt;
            var rows = _store.MemberRows(teamId);
            var byId = rows.ToDictionary(m => m.Id);
            var endings = fullThread.Where(m => m.Type is MessageTypes.Completed or MessageTypes.Failed)
                .Select(m => (Run: Long(m, "runId"), Exit: ExitCodeOf(m))).Where(x => x.Run is not null)
                .GroupBy(x => x.Run!.Value).ToDictionary(g => g.Key, g => g.Last().Exit);
            var runs = _store.RunsOf(correlation).Where(r => window is null || (r.CausationSeq > window.Since && r.CausationSeq <= window.Until)).Select(r =>
            {
                var member = byId.GetValueOrDefault(r.MemberId);
                var name = member?.Name ?? "(a removed member)";
                return new DigestRun(r.Id, name, member?.Cli ?? "unknown", DeliverableDigest.CardOfRun(fullThread, name, r.CausationSeq),
                    Time(r.StartedAt), r.EndedAt is null ? null : Time(r.EndedAt), r.State, r.FailureClass, endings.GetValueOrDefault(r.Id), r.Reason, null);
            }).ToList();
            var ends = fullThread.LastOrDefault(m => MessageTypes.DeliverableEnds.Contains(m.Type));
            var state = !_store.DeliverableEnded(correlation) || ends is null ? "open"
                : ends.Type switch { MessageTypes.DeliverableCompleted => "completed", MessageTypes.DeliverableClosed => "closed", _ => "expired" };
            var team = rows.FirstOrDefault()?.Team ?? "";
            var manager = rows.FirstOrDefault(m => m.Role == "manager")?.Name ?? "Manager";
            var testers = rows.Where(Yawble.Core.Board.TesterRule.IsTester).Select(m => m.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var now = _store.Clock.GetUtcNow();
            var time = window is null ? TimeSplitOf(correlation, thread, now) : null;
            var leases = _lease.LeaseUsesOf(correlation).Where(l => window is null || ((sinceAt is null || l.AskedAt > sinceAt) && (untilAt is null || l.AskedAt <= untilAt))).ToList();
            return new DigestInput(correlation, team, state, thread, runs, [], leases, testers, now, manager,
                time?.MostWaitedOn, DeliverableCards(correlation, fullThread))
            { HostRunWait = time?.HostRunWait, WaitedForYou = time?.WaitedForYou, Window = window?.Label ?? "whole deliverable" };
        }
    }

    /// <summary>
    /// The deliverable's time split on the board: who it waited on most and the host run it waited on longest (null without a
    /// board, or when the time cannot be read: the digest still answers). Under the gate.
    /// </summary>
    private Board.TimeSummary? TimeSplitOf(long correlation, IReadOnlyList<Message> thread, DateTimeOffset now)
    {
        if (Board is not { } board || thread.Count == 0) return null;
        try
        {
            return board.Timeline.OfDeliverable(correlation, thread, BusFacts.LiveActivity(now, _store, [.. LiveRuns], r => _lease.ActivityOf(r, now)), now)?.Time;
        }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or InvalidOperationException or FormatException or ArgumentException)
        {
            Log($"deliverable {correlation}: the digest could not read its time: {ex.Message}");
            return null;
        }
    }

    /// <summary>The words added to the Manager's deliverable_complete answer when the retrospective is due in that run.</summary>
    public static string RetroInRunText(long deliverable) =>
        $" Deliverable {deliverable} was eventful: before you end your turn, do its retrospective in this run (skills_get retrospective); " +
        "do not call deliverable_complete again for it.";

    /// <summary>
    /// After a deliverable_complete is accepted. The team's Manager declaring: when a retrospective is wanted, it is due in this run
    /// (<see cref="RunContext.RetroDue"/>) and no item is queued; the run's end decides (<see cref="RetroAtRunEnd"/>). Any other
    /// declarer (a member's scheduled work): one retro item at once, as before.
    /// </summary>
    private async Task RetroAfterDeclarationAsync(RunContext run, Message completed, CancellationToken ct)
    {
        await QueueTestHealthReviewAsync(run.Member.TeamId, ct);
        if (run.Member.Role != MemberRole.Manager)
        {
            await QueueRetroAsync(run.Member, completed.CorrelationId, ct);
            return;
        }
        var correlation = completed.CorrelationId;
        try
        {
            if (!await RetroWantedAsync(run.Member, correlation, ct)) return;
            await WithGate(() =>
            {
                if (!RetroStillWanted(correlation)) return;
                // A run holds one retrospective in itself; a second deliverable it completes gets the retro item.
                if (run.RetroDue is { } first && first != correlation) { PublishRetroItem(run.Member.TeamId, correlation); return; }
                run.RetroDue = correlation;
                run.RetroDigestRead = false;
                Log($"deliverable {Shown(run.Member.TeamId, Teams.IdentKind.Deliverable, correlation)}: retrospective due in {run.Member.Qualified}'s declaring run {Shown(run.Member.TeamId, Teams.IdentKind.BusRun, run.RunId)}");
            }, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Log($"deliverable {correlation}: could not decide its retrospective: {e.Message}");
        }
    }

    /// <summary>
    /// One retro item for the team's Manager, when the deliverable was eventful, it still stands completed, and its retrospective
    /// was never taken care of. Never fails the caller: a problem is logged.
    /// </summary>
    private async Task QueueRetroAsync(MemberRef declarer, long correlation, CancellationToken ct)
    {
        try
        {
            if (!await RetroWantedAsync(declarer, correlation, ct)) return;
            await WithGate(() => PublishRetroItem(declarer.TeamId, correlation), ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Log($"deliverable {correlation}: could not queue its retrospective: {e.Message}");
        }
    }

    /// <summary>The checks outside the gate: retros on, not a retro's or lessons review's own deliverable, and an eventful digest.</summary>
    private async Task<bool> RetroWantedAsync(MemberRef declarer, long correlation, CancellationToken ct)
    {
        if (!_options.Retros) return false;
        var root = await WithGate(() => _store.Find(correlation), ct);
        if (root is not null && (BusStore.RetroOf(root) is not null || BusStore.LessonsReviewOf(root) is not null || BusStore.TestHealthReviewOf(root) is not null)) return false;
        var input = await DigestInputAsync(declarer.TeamId, correlation, ct, null, final: true); // only what came after the last checkpoint
        if (input is null) return false;
        if (DeliverableDigest.Build(input).Counts.Eventful) return true;
        Log($"deliverable {correlation}: no retrospective, it was small and uneventful");
        return false;
    }

    /// <summary>Under the gate: the deliverable stands ended (not reopened since) and its final retrospective was never taken care of.</summary>
    private bool RetroStillWanted(long correlation)
    {
        if (!_store.DeliverableEnded(correlation)) return false; // reopened since: its next completion decides
        var end = _store.Deliverable(correlation).LastOrDefault(m => MessageTypes.DeliverableEnds.Contains(m.Type));
        return end is not null && !_store.RetroHandled(correlation);
    }

    /// <summary>The retro item's text: a completed deliverable's keeps its wording; a closed or expired one says so.</summary>
    public static string RetroEndedText(long deliverable, string endType) => endType switch
    {
        MessageTypes.DeliverableClosed => $"Deliverable {deliverable} was closed: do its retrospective (skills_get retrospective).",
        MessageTypes.DeliverableExpired => $"Deliverable {deliverable} expired: do its retrospective (skills_get retrospective).",
        _ => RetroText(deliverable),
    };

    /// <summary>Under the gate: publishes the retro item when <see cref="RetroStillWanted"/>. The check and the publish are one step, so never two.</summary>
    private void PublishRetroItem(long teamId, long correlation)
    {
        if (!RetroStillWanted(correlation)) return;
        if (_store.TeamMembers(teamId).SingleOrDefault(m => m.Role == MemberRole.Manager) is not { } manager) return;
        var endType = _store.Deliverable(correlation).Last(m => MessageTypes.DeliverableEnds.Contains(m.Type)).Type;
        Publish(new NewMessage(MessageTypes.Instruction(manager),
            BatchText.InstructionPayload(RetroEndedText(correlation, endType), new JsonObject { [RetroMarker] = correlation }), MessageTypes.HostSource));
        Log($"deliverable {correlation}: retrospective queued for {manager.Qualified}");
    }

    // ------------------------------------------------------------------ closed and expired deliverables, and checkpoints of open ones

    /// <summary>How long a deliverable stays open before its first checkpoint retro, and between two (when it was eventful).</summary>
    public static readonly TimeSpan DefaultCheckpointEvery = TimeSpan.FromHours(4);

    private DateTimeOffset _nextCheckpointSweep = DateTimeOffset.MinValue;
    private static readonly TimeSpan CheckpointSweepInterval = TimeSpan.FromMinutes(5);

    /// <summary>Under the gate: whether the deliverable is a retro's or a lessons review's own (those get none) or retros are off.</summary>
    private bool RetroExcluded(long correlation) =>
        !_options.Retros || (_store.Find(correlation) is { } root && (BusStore.RetroOf(root) is not null || BusStore.LessonsReviewOf(root) is not null || BusStore.TestHealthReviewOf(root) is not null));

    /// <summary>
    /// Under the gate, right after a deliverable was closed or expired: its retro item when it was eventful (what came after the last
    /// checkpoint; the asks are not read here). Never fails the caller: a problem is logged.
    /// </summary>
    private void RetroAfterEndUnderGate(long teamId, long correlation)
    {
        try
        {
            if (RetroExcluded(correlation)) return;
            var input = DigestInputUnderGate(teamId, correlation, null, true, null);
            if (input is null || !DeliverableDigest.Build(input).Counts.Eventful) return;
            PublishRetroItem(teamId, correlation);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Log($"deliverable {correlation}: could not decide its retrospective: {e.Message}");
        }
    }

    /// <summary>Called by the pump pass (under the gate), at most every few minutes.</summary>
    private void SweepRetroCheckpointsIfDue()
    {
        var wall = DateTimeOffset.UtcNow;
        if (wall < _nextCheckpointSweep) return;
        _nextCheckpointSweep = wall + CheckpointSweepInterval;
        try { SweepRetroCheckpoints(_store.Clock.GetUtcNow()); }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Log($"retro checkpoint sweep failed: {e.GetType().Name}: {e.Message}");
        }
    }

    /// <summary>Tests call it with their own clock: the number of checkpoint retro items queued as of <paramref name="now"/>.</summary>
    public Task<int> SweepRetroCheckpointsAsync(DateTimeOffset now, CancellationToken ct = default) => WithGate(() => SweepRetroCheckpoints(now), ct);

    /// <summary>
    /// Under the gate: an open deliverable that has been open for the checkpoint time since its first message or its last checkpoint,
    /// and had something eventful happen since the last checkpoint, gets a checkpoint retro item for the Manager: the usual low-priority
    /// item, its digest covering only that stretch. Nothing eventful since: nothing queued and no checkpoint recorded, so the stretch
    /// goes on until something happens.
    /// </summary>
    private int SweepRetroCheckpoints(DateTimeOffset now)
    {
        if (!_options.Retros) return 0;
        var queued = 0;
        foreach (var team in _store.Teams())
        {
            if (_store.TeamMembers(team.Id).SingleOrDefault(m => m.Role == MemberRole.Manager) is not { } manager) continue;
            foreach (var w in _store.DeliverablesOf(team.Name, -1))
            {
                if (now - w.First < _options.RetroCheckpointEvery) continue;
                if (_store.DeliverableEnded(w.Id) || RetroExcluded(w.Id)) continue;
                var last = _store.LastRetroCheckpoint(w.Id);
                if (now - (last?.At ?? w.First) < _options.RetroCheckpointEvery) continue;
                var thread = _store.Deliverable(w.Id);
                if (thread.Count == 0 || thread[^1].Seq <= (last?.Until ?? 0)) continue;
                var since = last?.Until ?? 0;
                var until = thread[^1].Seq;
                var window = new DigestWindow(since, until, "checkpoint");
                var input = DigestInputUnderGate(team.Id, w.Id, null, false, window);
                if (input is null || !DeliverableDigest.Build(input).Counts.Eventful) continue;
                Publish(new NewMessage(MessageTypes.Instruction(manager),
                    BatchText.InstructionPayload(
                        $"Deliverable {w.Id} is still open and has had trouble: do a checkpoint retrospective of what happened since the last one (skills_get retrospective).",
                        new JsonObject { [RetroMarker] = w.Id, [BusStore.RetroSinceField] = since, [BusStore.RetroUntilField] = until }),
                    MessageTypes.HostSource));
                Log($"deliverable {w.Id}: checkpoint retrospective queued for {manager.Qualified}");
                queued++;
            }
        }
        return queued;
    }

    /// <summary>
    /// At the end of a run with a retrospective due in it (under the gate, in the run end's transaction): done when the run read the
    /// digest after the declaration and ended well, and then the deliverable it returns is recorded on the run's agent.completed
    /// (retroDone). Otherwise (the run failed, was stopped, or never read the digest) the retro item takes over, at most once.
    /// </summary>
    private long? RetroAtRunEnd(RunContext run, bool succeeded)
    {
        if (run.RetroDue is not { } correlation) return null;
        if (succeeded && run.RetroDigestRead)
        {
            Log($"deliverable {Shown(run.Member.TeamId, Teams.IdentKind.Deliverable, correlation)}: retrospective done in {run.Member.Qualified}'s run {Shown(run.Member.TeamId, Teams.IdentKind.BusRun, run.RunId)}");
            return correlation;
        }
        PublishRetroItem(run.Member.TeamId, correlation);
        return null;
    }

    /// <summary>
    /// After a restart: a Manager's run that the stop cut off after declaring its deliverable did not finish the retrospective due
    /// in it, so the retro item takes over (the same checks as at the declaration).
    /// </summary>
    private async Task QueueRetrosOfCutOffRunsAsync(IReadOnlyList<(MemberRef Manager, long Deliverable)> cutOff, CancellationToken ct)
    {
        foreach (var (manager, deliverable) in cutOff) await QueueRetroAsync(manager, deliverable, ct);
    }

    /// <summary>A delivery that is a retro item (the lowest priority: <see cref="EnqueueEligible"/>, <see cref="Admit"/>).</summary>
    private static bool IsRetro(BusStore.PendingRow row) => row.Retro;

    private static DateTimeOffset Time(string iso) => DateTimeOffset.Parse(iso, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    private static long? Long(Message m, string field)
    {
        try
        {
            using var doc = JsonDocument.Parse(m.Payload);
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty(field, out var v) && v.TryGetInt64(out var n) ? n : null;
        }
        catch (JsonException) { return null; }
    }

    /// <summary>The agent CLI's exit code from a run's ending row (payload run.exitCode).</summary>
    private static int? ExitCodeOf(Message m)
    {
        try
        {
            using var doc = JsonDocument.Parse(m.Payload);
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("run", out var run) && run.ValueKind == JsonValueKind.Object
                && run.TryGetProperty("exitCode", out var x) && x.TryGetInt32(out var code) ? code : null;
        }
        catch (JsonException) { return null; }
    }
}
