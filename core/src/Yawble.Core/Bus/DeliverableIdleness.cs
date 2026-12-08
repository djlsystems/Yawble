using System.Globalization;
using System.Text.Json.Nodes;
using static Yawble.Core.Bus.BusEngine;
using static Yawble.Core.Bus.MessageFields;

namespace Yawble.Core.Bus;

/// <summary>
/// An open deliverable nothing works or is due to work, and when it expires. <paramref name="Question"/>: the question it
/// waits on the person's answer to (warned first); <paramref name="Warned"/>: that warning was given for this idle stretch.
/// </summary>
internal sealed record IdleDeliverable(DateTimeOffset LastActivity, DateTimeOffset IdleSince, int Days, DateTimeOffset ExpiresAt,
    Message? Question, DateTimeOffset? WarnAt, bool Warned);

/// <summary>
/// The arithmetic of deliverable expiry: whether an open deliverable is idle, since when, when it expires and when it is
/// warned, from its thread and the reads given. Nothing here keeps or changes state.
/// </summary>
internal static class DeliverableIdleness
{
    /// <summary>The team's deliverableExpiryDays, within 1-365.</summary>
    internal static int ExpiryDaysOf(BusStore store, long teamId) =>
        Math.Clamp(store.DeliverableExpiryDays(teamId) ?? DefaultDeliverableExpiryDays, MinDeliverableExpiryDays, MaxDeliverableExpiryDays);

    /// <summary>
    /// The deliverable's idle state as of <paramref name="now"/>, from the store and the active runs given, or null when it
    /// is not idle: a run of it is active, a delivery in it is pending (queued or running), a wake is set in it, or an
    /// automatic resume is due in it.
    /// </summary>
    internal static IdleDeliverable? IdleOf(BusStore store, IEnumerable<RunContext> runs, long teamId, long correlation, IReadOnlyList<Message> thread,
        IReadOnlyList<BusStore.PendingRow> pending, DateTimeOffset now) =>
        IdleOf(correlation, thread, pending, now, runs, () => store.OpenWakes(correlation), () => store.DeliverableExpiry(correlation), () => ExpiryDaysOf(store, teamId));

    /// <summary>The same, with the active runs and its reads given (the Deliverables page reads them for every deliverable at once).</summary>
    internal static IdleDeliverable? IdleOf(long correlation, IReadOnlyList<Message> thread, IReadOnlyList<BusStore.PendingRow> pending, DateTimeOffset now,
        IEnumerable<RunContext> runs, Func<int> openWakes, Func<DeliverableExpiryRow?> expiry, Func<int> expiryDays)
    {
        if (thread.Count == 0) return null;
        if (runs.Any(r => r.Correlation == correlation)) return null;
        if (pending.Any(p => p.Correlation == correlation)) return null;
        if (openWakes() != 0) return null;
        if (ResumeDue(thread)) return null;
        // The app's own notes (the expiry warning, a stall raised to the person) are not activity.
        var activity = thread.Where(m => m.Type is not (MessageTypes.DeliverableExpired or DeliverableExpiring or DeliverableStallRules.StalledType)).ToList();
        if (activity.Count == 0) return null;
        var last = activity.Max(m => m.OccurredAt);
        var row = expiry();
        var since = row?.ExtendedAt is { } ext && ext > last ? ext : last;
        var days = expiryDays();
        var expires = since + TimeSpan.FromDays(days);
        var question = OpenQuestion(thread);
        if (question is null) return new IdleDeliverable(last, since, days, expires, null, null, false);
        var warnAt = expires - ExpiryNotice;
        var warned = row is { WarnedFor: { } wf, WarnedAt: not null } && wf == since;
        // Never closed without a day's notice: an app that was not running at warning time warns first, then waits.
        expires = warned ? Max(expires, row!.WarnedAt!.Value + ExpiryNotice) : Max(expires, Max(now, warnAt) + ExpiryNotice);
        return new IdleDeliverable(last, since, days, expires, question, warnAt, warned);
    }

    /// <summary>The newest question in the thread that waits on the person's answer (as BusStore.OpenDecisions reads it).</summary>
    internal static Message? OpenQuestion(IReadOnlyList<Message> thread) =>
        thread.LastOrDefault(q => q.Type == MessageTypes.NeedsDecision
            && !thread.Any(a => a.Source == MessageTypes.PersonSource
                && (a.CausationSeq == q.Seq || (a.Seq > q.Seq && a.Type == MessageTypes.InstructionPrefix + q.Source))));

    /// <summary>An automatic resume after a usage limit is still to come in this deliverable (BusEngine.Resume).</summary>
    internal static bool ResumeDue(IReadOnlyList<Message> thread)
    {
        var attempts = thread.Count(m => m.Payload.Contains($"\"{AutomaticResumeMarker}\":true", StringComparison.Ordinal));
        if (attempts >= MaxAutomaticResumes) return false;
        foreach (var failed in thread.Where(m => m.Type == MessageTypes.Failed))
        {
            if (Payload(failed) is not { } p || p["failureClass"]?.GetValue<string>() != FailureClasses.Rate) continue;
            if (p["run"]?["retryAfter"] is not JsonValue rv || !rv.TryGetValue<string>(out var retryText)
                || !DateTimeOffset.TryParse(retryText, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out _)) continue;
            if (thread.Any(m => m.Seq > failed.Seq && string.Equals(m.Source, failed.Source, StringComparison.OrdinalIgnoreCase))) continue;
            if (thread.Any(m => m.Payload.Contains($"\"resumeOf\":{failed.Seq}", StringComparison.Ordinal))) continue;
            return true;
        }
        return false;
    }

    public static string WarningText(long deliverable, long question) =>
        $"#{deliverable} will expire tomorrow; it waits on your answer to question {question}";

    internal static DateTimeOffset Max(DateTimeOffset a, DateTimeOffset b) => a > b ? a : b;
}
