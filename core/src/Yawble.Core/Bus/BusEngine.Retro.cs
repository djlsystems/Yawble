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
/// retrospective is taken care of at most once, ever; a closed or expired one gets none (only deliverable_complete starts it); a
/// retro's own deliverable gets none. A retro item is the lowest priority there is: it waits while any other run is queued,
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
        var input = await DigestInputAsync(run.Member.TeamId, correlation, ct)
            ?? throw new BusRefusal("no_such_deliverable", $"deliverable {correlation} is not your team's");
        var text = DeliverableDigest.Build(input).Text;
        if (run.RetroDue == correlation) await WithGate(() => { run.RetroDigestRead = true; }, ct); // the retrospective due in this run is under way
        return text;
    }

    /// <summary>Everything the digest reads, or null when the deliverable is not the team's. The bus under the gate; asks and transcripts outside it.</summary>
    private async Task<DigestInput?> DigestInputAsync(long teamId, long correlation, CancellationToken ct)
    {
        var bus = await WithGate(() =>
        {
            if (TeamOf(correlation) != teamId) return null;
            var thread = _store.Deliverable(correlation);
            var rows = _store.MemberRows(teamId);
            var byId = rows.ToDictionary(m => m.Id);
            var endings = thread.Where(m => m.Type is MessageTypes.Completed or MessageTypes.Failed)
                .Select(m => (Run: Long(m, "runId"), Exit: ExitCodeOf(m))).Where(x => x.Run is not null)
                .GroupBy(x => x.Run!.Value).ToDictionary(g => g.Key, g => g.Last().Exit);
            var runs = _store.RunsOf(correlation).Select(r =>
            {
                var member = byId.GetValueOrDefault(r.MemberId);
                var name = member?.Name ?? "(a removed member)";
                return new DigestRun(r.Id, name, member?.Cli ?? "unknown", DeliverableDigest.CardOfRun(thread, name, r.CausationSeq),
                    Time(r.StartedAt), r.EndedAt is null ? null : Time(r.EndedAt), r.State, r.FailureClass, endings.GetValueOrDefault(r.Id), r.Reason, null);
            }).ToList();
            var ends = thread.LastOrDefault(m => MessageTypes.DeliverableEnds.Contains(m.Type));
            var state = !_store.DeliverableEnded(correlation) || ends is null ? "open"
                : ends.Type switch { MessageTypes.DeliverableCompleted => "completed", MessageTypes.DeliverableClosed => "closed", _ => "expired" };
            var team = rows.FirstOrDefault()?.Team ?? "";
            var manager = rows.FirstOrDefault(m => m.Role == "manager")?.Name ?? "Manager";
            var testers = rows.Where(Yawble.Core.Board.TesterRule.IsTester).Select(m => m.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var now = _store.Clock.GetUtcNow();
            var time = TimeSplitOf(correlation, thread, now);
            return new DigestInput(correlation, team, state, thread, runs, [], _lease.LeaseUsesOf(correlation), testers, now, manager,
                time?.MostWaitedOn, DeliverableCards(correlation, thread)) { HostRunWait = time?.HostRunWait };
        }, ct);
        if (bus is null) return null;

        var asks = new List<DigestAsk>();
        try
        {
            foreach (var a in NetworkAsks?.Asks(pendingOnly: false, teamId: teamId) ?? [])
                if (a.Deliverable == correlation) asks.Add(new DigestAsk("host", a.MemberName, a.Host, a.Reason, a.State, a.Count));
            foreach (var a in ToolAsks?.Asks(openOnly: false, teamId: teamId) ?? [])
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
        if (root is not null && (BusStore.RetroOf(root) is not null || BusStore.LessonsReviewOf(root) is not null)) return false;
        var input = await DigestInputAsync(declarer.TeamId, correlation, ct);
        if (input is null) return false;
        if (DeliverableDigest.Build(input).Counts.Eventful) return true;
        Log($"deliverable {correlation}: no retrospective, it was small and uneventful");
        return false;
    }

    /// <summary>Under the gate: the deliverable still stands completed (not reopened, closed or expired since) and its retrospective was never taken care of.</summary>
    private bool RetroStillWanted(long correlation)
    {
        if (!_store.DeliverableEnded(correlation)) return false; // reopened since: its next completion decides
        var end = _store.Deliverable(correlation).LastOrDefault(m => MessageTypes.DeliverableEnds.Contains(m.Type));
        return end?.Type == MessageTypes.DeliverableCompleted && !_store.RetroHandled(correlation);
    }

    /// <summary>Under the gate: publishes the retro item when <see cref="RetroStillWanted"/>. The check and the publish are one step, so never two.</summary>
    private void PublishRetroItem(long teamId, long correlation)
    {
        if (!RetroStillWanted(correlation)) return;
        if (_store.TeamMembers(teamId).SingleOrDefault(m => m.Role == MemberRole.Manager) is not { } manager) return;
        Publish(new NewMessage(MessageTypes.Instruction(manager),
            BatchText.InstructionPayload(RetroText(correlation), new JsonObject { [RetroMarker] = correlation }), MessageTypes.HostSource));
        Log($"deliverable {correlation}: retrospective queued for {manager.Qualified}");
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
