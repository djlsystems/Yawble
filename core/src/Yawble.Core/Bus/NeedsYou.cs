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
public sealed record BlockedOnPerson(long TeamId, string Team, long Deliverable, string DeliverableTitle, string Member, string Ask,
    IReadOnlyList<string> Links, DateTimeOffset At, long Seq);

/// <summary>What the Needs you entries for stalled and blocked deliverables are made of.</summary>
internal static partial class NeedsYouRules
{
    /// <summary>The actions a stalled entry offers, in the order shown: nudge (optional note), extend, close (reason), open.</summary>
    public static readonly IReadOnlyList<string> StalledActions = ["nudge", "extend", "close", "open"];

    /// <summary>The actions a blocked-on-person entry offers: reply (tells the Manager), open.</summary>
    public static readonly IReadOnlyList<string> BlockedActions = ["reply", "open"];

    /// <summary>The entry kinds, as the entries' <c>kind</c> says.</summary>
    public const string StalledKind = "stalled", BlockedKind = "blocked";

    /// <summary>How long a member's block may wait for its Manager before it reaches the person.</summary>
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
        string? managerName = null, DateTimeOffset? now = null)
    {
        if (thread.Count == 0 || DeliverableIdleness.OpenQuestion(thread) is not null) return null;
        if (thread.LastOrDefault(m => m.Type == MessageTypes.Blocked) is not { } blocked) return null;
        if (thread.Any(m => m.Seq > blocked.Seq && m.Source == MessageTypes.PersonSource)) return null;
        var ask = Text(blocked, "reason") ?? "blocked";
        var member = blocked.Source.Contains('/') ? blocked.Source[(blocked.Source.IndexOf('/') + 1)..] : blocked.Source;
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
        return new BlockedOnPerson(teamId, team, deliverable, TitleOf(thread[0]), member, ask, LinksIn(ask), blocked.OccurredAt, blocked.Seq);
    }

    /// <summary>The stall's reason in one sentence for the person: why nothing moves and what was done about it.</summary>
    public static string StalledWhy(IReadOnlyList<Message> thread, DateTimeOffset? stalledSince)
    {
        var sentence = "Nobody is working it: every member finished, nothing is queued and no wake is set";
        if (thread.LastOrDefault(DeliverableStallRules.IsNudge) is { } nudge)
        {
            var at = nudge.OccurredAt.UtcDateTime.ToString("HH:mm", CultureInfo.InvariantCulture);
            sentence += $"; the Manager was nudged at {at} UTC and did not act";
        }
        else if (stalledSince is { } since)
            sentence += $" since {since.UtcDateTime.ToString("HH:mm", CultureInfo.InvariantCulture)} UTC";
        return sentence + ".";
    }

    /// <summary>The entry's actions as a JSON array of names.</summary>
    public static JsonArray ActionsJson(IReadOnlyList<string> actions) => new([.. actions.Select(a => (JsonNode)JsonValue.Create(a)!)]);
}
