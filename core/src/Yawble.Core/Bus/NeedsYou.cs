using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using static Yawble.Core.Bus.MessageFields;

namespace Yawble.Core.Bus;

/// <summary>
/// An open deliverable a Manager or member is blocked on the person for (a blocked report with no word from the person
/// after it, and no question open: a question is its own Needs you entry). One Needs you entry: the ask, what to review,
/// and a reply that tells the Manager.
/// </summary>
/// <param name="Team">The team's name, once (a screen puts it in front itself).</param>
/// <param name="DeliverableTitle">The deliverable's title (its root's first line).</param>
/// <param name="Member">The one blocked, as "Team/Name"'s name part.</param>
/// <param name="Ask">The blocked report's reason, whole: what the person is asked for.</param>
/// <param name="Links">The files (full paths) and web links named in the ask, in order, for the person to open or review.</param>
/// <param name="At">When it was reported blocked.</param>
/// <param name="RequestIds">The requests the block names that are still pending (none: the block names none).</param>
/// <param name="Hint">What the person can do about it, in one sentence.</param>
/// <param name="Sentence">The one plain sentence the report gave for the person (what they must do); null for a report without one.</param>
/// <param name="Closes">The deliverables the person is asked to close that are still open; empty when the report names none.</param>
public sealed record BlockedOnPerson(long TeamId, string Team, long Deliverable, string DeliverableTitle, string Member, string Ask,
    IReadOnlyList<string> Links, DateTimeOffset At, long Seq, IReadOnlyList<string>? RequestIds = null, string Hint = "",
    string? Sentence = null, IReadOnlyList<ClosableDeliverable>? Closes = null);

/// <summary>A deliverable a blocked report asks the person to close.</summary>
public sealed record ClosableDeliverable(long Deliverable, string Title);

/// <summary>What the Needs you entries for stalled and blocked deliverables are made of.</summary>
internal static partial class NeedsYouRules
{
    /// <summary>The actions a stalled entry offers, in the order shown: nudge (optional note), extend, close (reason), open.</summary>
    public static readonly IReadOnlyList<string> StalledActions = ["nudge", "extend", "close", "open"];

    /// <summary>The actions a blocked-on-person entry offers: reply (tells the Manager), open.</summary>
    public static readonly IReadOnlyList<string> BlockedActions = ["reply", "open"];

    /// <summary>The entry kinds, as the entries' <c>kind</c> says.</summary>
    public const string StalledKind = "stalled", BlockedKind = "blocked";

    /// <summary>How long a member's block may wait for its Manager, and a Manager's own block while its deliverable is in motion, before it reaches the person.</summary>
    public static readonly TimeSpan ManagerAnswerGrace = TimeSpan.FromMinutes(15);

    /// <summary>The payload marker of the person's reply to a blocked entry (an instruction to the Manager).</summary>
    public const string ReplyMarker = "blockedReply";

    [GeneratedRegex(@"https?://[^\s<>""'`)\]]+|[A-Za-z]:[\\/][^\s<>""'`|*?]+", RegexOptions.CultureInvariant)]
    private static partial Regex LinkPattern();

    /// <summary>The web links and absolute Windows file paths in a text, in order, without repeats and without trailing punctuation.</summary>
    public static IReadOnlyList<string> LinksIn(string text)
    {
        var found = new List<string>();
        foreach (Match m in LinkPattern().Matches(text))
        {
            var link = m.Value.TrimEnd('.', ',', ';', ':', '!', '?', ')', ']');
            if (link.Length > 3 && !found.Contains(link, StringComparer.OrdinalIgnoreCase)) found.Add(link);
        }
        return found;
    }

    /// <summary>The first file (not a web link) among an entry's links: the entry's <c>path</c>; null when it names none.</summary>
    public static string? FirstFile(IReadOnlyList<string> links) =>
        links.FirstOrDefault(l => !l.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !l.StartsWith("https://", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The blocked report the person has not yet answered, as an entry; null when the thread has none, a question is open
    /// (its own entry), or the person has said something after the report.
    /// </summary>
    public static BlockedOnPerson? BlockedEntry(long teamId, string team, long deliverable, IReadOnlyList<Message> thread,
        string? managerName = null, DateTimeOffset? now = null, Func<string, bool>? requestPending = null, Func<bool>? deliverableActive = null,
        long? shownSeq = null, Func<long, bool>? cardDone = null, Func<long, ClosableState>? closeState = null)
    {
        if (thread.Count == 0 || DeliverableIdleness.OpenQuestion(thread) is not null) return null;
        if (thread.LastOrDefault(m => m.Type == MessageTypes.Blocked) is not { } blocked) return null;
        if (thread.Any(m => m.Seq > blocked.Seq && m.Source == MessageTypes.PersonSource)) return null;
        // The blocked agent moved on: a later progress, hand-back or completion from the same source ends the wait. A run
        // ending (agent.completed, agent.failed) does not.
        if (thread.Any(m => m.Seq > blocked.Seq && string.Equals(m.Source, blocked.Source, StringComparison.OrdinalIgnoreCase)
            && (m.Type == MessageTypes.Progress || m.Type == MessageTypes.Handback || m.Type == MessageTypes.DeliverableCompleted))) return null;
        // The report asks the person to close deliverables, and every one of them has ended: the ask is settled, also when it was listed.
        var closing = ClosesOf(blocked).Select(d => (Deliverable: d, State: closeState?.Invoke(d) ?? new ClosableState(false, ""))).ToList();
        if (closing.Count > 0 && closing.All(c => c.State.Ended)) return null;
        var ask = Text(blocked, "reason") ?? "blocked";
        var member = blocked.Source.Contains('/') ? blocked.Source[(blocked.Source.IndexOf('/') + 1)..] : blocked.Source;
        // A block that names requests stands only while one of them is still pending; an id the app does not know is gone.
        var named = RequestIdsOf(blocked);
        var stillPending = named.Where(id => requestPending?.Invoke(id) == true).ToList();
        if (named.Count > 0 && stillPending.Count == 0) return null;
        // The card the report was made on is Done: the ask is settled, whoever else is working.
        if (named.Count == 0 && cardDone is not null && CardOf(blocked) is { } card && cardDone(card)) return null;
        // A member's block is a question for its Manager: it reaches the person only once the Manager has let it stand for the
        // grace period. The Manager's own block (and a caller that names no Manager) rings at once.
        if (managerName is not null && !string.Equals(member, managerName, StringComparison.OrdinalIgnoreCase))
        {
            // Acting is telling someone (a tell or an assignment is an instruction message) or answering with its own question;
            // a run ending, a progress line or a handback is not.
            var managerActed = thread.Any(m => m.Seq > blocked.Seq
                && (m.Type.StartsWith(MessageTypes.InstructionPrefix, StringComparison.Ordinal) || m.Type == MessageTypes.NeedsDecision)
                && m.Source.EndsWith("/" + managerName, StringComparison.OrdinalIgnoreCase));
            if (managerActed || now is not { } at || at < blocked.OccurredAt + ManagerAnswerGrace) return null;
            ask = $"{member} asked their Manager and it has not answered: {ask}";
        }
        else if (managerName is not null && named.Count == 0 && deliverableActive is not null)
        {
            // The Manager's own block, naming no request: while a member runs, is queued or holds an open card the Manager
            // is likely to pick it up itself, so it rings only once it has stood for the grace period with none of that.
            // Once shown (shownSeq is this report) it stays until answered, moved again or settled: nothing here hides it.
            if (shownSeq != blocked.Seq && (now is not { } at || at < blocked.OccurredAt + ManagerAnswerGrace || deliverableActive())) return null;
        }
        var hint = stillPending.Count > 0
            ? $"Approve or decline {string.Join(", ", stillPending)} in Needs you; this entry clears when they are answered."
            : "Reply to tell the Manager, or open what it names.";
        return new BlockedOnPerson(teamId, team, deliverable, TitleOf(thread[0]), member, ask, LinksIn(ask), blocked.OccurredAt, blocked.Seq,
            stillPending, hint, SentenceOf(blocked), [.. closing.Where(c => !c.State.Ended).Select(c => new ClosableDeliverable(c.Deliverable, c.State.Title))]);
    }

    /// <summary>Whether a deliverable a report asks the person to close has ended, and its title.</summary>
    public readonly record struct ClosableState(bool Ended, string Title);

    /// <summary>The one plain sentence a blocked report gave (payload <c>sentence</c>); null when it gave none.</summary>
    public static string? SentenceOf(Message blocked) => Text(blocked, "sentence") is { Length: > 0 } s && !string.IsNullOrWhiteSpace(s) ? s : null;

    /// <summary>The deliverables a blocked report asks the person to close (payload <c>closes</c>), without repeats; none for an older report.</summary>
    public static IReadOnlyList<long> ClosesOf(Message blocked)
    {
        if (!blocked.Payload.Contains("\"closes\"", StringComparison.Ordinal)) return [];
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(blocked.Payload);
            if (!doc.RootElement.TryGetProperty("closes", out var arr) || arr.ValueKind != System.Text.Json.JsonValueKind.Array) return [];
            return [.. arr.EnumerateArray().Where(e => e.ValueKind == System.Text.Json.JsonValueKind.Number && e.TryGetInt64(out _)).Select(e => e.GetInt64()).Distinct()];
        }
        catch (System.Text.Json.JsonException)
        {
            return [];
        }
    }

    /// <summary>The card a blocked report was made on (payload <c>card</c>), null when it names none.</summary>
    public static long? CardOf(Message blocked)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(blocked.Payload);
            return doc.RootElement.TryGetProperty("card", out var c) && c.ValueKind == System.Text.Json.JsonValueKind.Number && c.TryGetInt64(out var id) ? id : null;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    /// <summary>The request ids a blocked report names (payload <c>requests</c>, e.g. "host:97", "tool:3", "folder:2", "ask:12"), trimmed, without repeats.</summary>
    public static IReadOnlyList<string> RequestIdsOf(Message blocked)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(blocked.Payload);
            if (!doc.RootElement.TryGetProperty("requests", out var arr) || arr.ValueKind != System.Text.Json.JsonValueKind.Array) return [];
            return [.. arr.EnumerateArray().Where(e => e.ValueKind == System.Text.Json.JsonValueKind.String)
                .Select(e => e.GetString()!.Trim()).Where(s => s.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)];
        }
        catch (System.Text.Json.JsonException)
        {
            return [];
        }
    }

    /// <summary>
    /// The stall's reason in one sentence for the person: why nothing moves and what was done about it. It names no time:
    /// the entry's nudgedAt and stalledSince carry the instants, which a screen shows in the viewer's own zone.
    /// </summary>
    public static string StalledWhy(IReadOnlyList<Message> thread, string? cannotReceive = null)
    {
        if (cannotReceive is not null) return cannotReceive + ".";
        var sentence = "Nobody is working it: every member finished, nothing is queued and no wake is set";
        if (thread.Any(DeliverableStallRules.IsNudge)) sentence += "; the Manager was nudged and did not act";
        return sentence + ".";
    }

    /// <summary>The entry's actions as a JSON array of names.</summary>
    public static JsonArray ActionsJson(IReadOnlyList<string> actions) => new([.. actions.Select(a => (JsonNode)JsonValue.Create(a)!)]);
}
