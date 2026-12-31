using System.Text.Json;

namespace Yawble.Core.Bus;

/// <summary>
/// blocked's <c>sentence</c> and <c>closes</c>: the one plain line the person reads (what they must do) and the deliverables
/// they are asked to close. The tool path checks both here; the in-process overloads without them stay as they were.
/// </summary>
public sealed partial class BusEngine
{
    /// <summary>The most characters a blocked report's sentence may have.</summary>
    public const int BlockedSentenceMaxChars = 160;

    /// <summary>The most deliverables one blocked report may ask the person to close.</summary>
    public const int BlockedClosesMax = 10;

    /// <summary>
    /// blocked as the tool makes it: like <see cref="BlockedAsync(RunContext, string, int?, long?, CancellationToken, IReadOnlyList{string}?)"/>,
    /// with the sentence (required of a Manager, optional for a member) and the deliverables the person is asked to close (Manager only).
    /// </summary>
    internal Task<Message> BlockedAsync(RunContext run, string reason, int? item, long? card, IReadOnlyList<string>? requests,
        string? sentence, IReadOnlyList<long>? closes, CancellationToken ct) =>
        WithGate(() =>
        {
            EnsureActive(run);
            var one = CheckSentence(run.Member.Role == MemberRole.Manager, sentence);
            var list = CheckCloses(run, closes);
            return BlockedUnderGate(run, reason, item, card, requests, one, list);
        }, ct);

    /// <summary>The trimmed sentence, null when none was given by a member; refused when a Manager gave none or any is not one short line.</summary>
    private static string? CheckSentence(bool manager, string? sentence)
    {
        var s = sentence?.Trim();
        if (string.IsNullOrEmpty(s))
        {
            if (!manager) return null;
            throw new BusRefusal("sentence_required",
                "a Manager's blocked needs sentence: one plain line of at most " + BlockedSentenceMaxChars + " characters saying what the person must do, " +
                "for example \"Tell me whether the parser plan is finished.\". Call blocked again with sentence; the detail stays in reason.");
        }
        if (s.Contains('\n') || s.Contains('\r') || s.Contains('\u2028') || s.Contains('\u2029'))
            throw new BusRefusal("sentence_not_one_line",
                "sentence must be one line, without a line break. Write what the person must do in one plain sentence and put the detail in reason.");
        if (s.Length > BlockedSentenceMaxChars)
            throw new BusRefusal("sentence_too_long",
                $"sentence is {s.Length} characters; the limit is {BlockedSentenceMaxChars}. Shorten it to one plain line saying what the person must do " +
                "(the detail stays in reason), and call blocked again.");
        return s;
    }

    /// <summary>Under the gate: the deliverables the person is asked to close, without repeats; null when none. Manager only; each must be an open deliverable of the team.</summary>
    private List<long>? CheckCloses(RunContext run, IReadOnlyList<long>? closes)
    {
        if (closes is not { Count: > 0 }) return null;
        if (run.Member.Role != MemberRole.Manager)
            throw new BusRefusal("not_manager", "only the team's Manager may ask the person to close deliverables (closes); say it in reason and your Manager decides");
        var list = closes.Distinct().ToList();
        if (list.Count > BlockedClosesMax)
            throw new BusRefusal("too_many_closes", $"closes names {list.Count} deliverables; the limit is {BlockedClosesMax}. Name the ones the person must close, at most {BlockedClosesMax}.");
        foreach (var d in list)
        {
            if (TeamOf(d) != run.Member.TeamId || _store.Find(d) is not { } root || root.CorrelationId != d)
                throw new BusRefusal("no_such_deliverable", $"closes names deliverable {d}, which is not this team's");
            if (_store.DeliverableEnded(d))
                throw new BusRefusal("not_open", $"closes names deliverable {d}, which has already ended: only open deliverables can be closed. Leave it out of closes.");
        }
        return list;
    }
}
