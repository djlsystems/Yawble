using System.Globalization;
using Yawble.Core.Bus;

namespace Yawble.Core.Ui.Routes;

/// <summary>
/// The bell's one entry for a deliverable that has a list of what it needs from the person: its waiting asks fold into
/// it. With nothing waiting and something expected it is a quiet entry that counts as nothing; a deliverable with
/// neither has no entry, and one without a list keeps an entry per ask.
/// </summary>
internal sealed partial class OverviewRoutes
{
    /// <summary>The alert kind of a deliverable's folded entry.</summary>
    internal const string ApprovalListKind = "approval-list";

    /// <summary>The fingerprint of a quiet entry starts with this, so a waiting one never counts as dismissed with it.</summary>
    private const string ExpectedMark = "expected:";

    /// <summary>What the folded entry carries beside an alert's own fields. Asks: the rows it took the place of.</summary>
    private sealed record ApprovalList(long Deliverable, int Waiting, int Expected, IReadOnlyList<NeedsYouItem> Asks);

    /// <summary>
    /// Folds the asks of each listed deliverable in <paramref name="newest"/> into its one entry, added there when something
    /// waits. Returns by how much needsYou changes, the quiet entries, and the deliverables whose blocked report is folded too.
    /// </summary>
    private async Task<(int Change, List<NeedsYouItem> Quiet, HashSet<long> Blocked)> FoldListsAsync(List<NeedsYouItem> newest, IReadOnlyList<BlockedOnPerson> blocked, CancellationToken ct)
    {
        var change = 0;
        var quiet = new List<NeedsYouItem>();
        var folded = new HashSet<long>();
        foreach (var team in await bus.ListedPersonNeedsAsync(ct))
            foreach (var d in team.Deliverables)
            {
                var waiting = d.Lines.Where(l => l.State == PersonNeedRules.Waiting && l.Ask is not null).ToList();
                var expected = d.Lines.Where(l => l.State == PersonNeedRules.Expected).ToList();
                var entryId = $"{team.TeamId}/{d.Deliverable}";
                if (waiting.Count == 0)
                {
                    if (expected.Count == 0) continue;
                    var listedAt = DateTimeOffset.TryParse(d.UpdatedAt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at : default;
                    quiet.Add(new(listedAt, ApprovalListKind, $"May need you later: {d.Title}", team.Team, entryId,
                        ExpectedMark + string.Join(",", expected.Select(l => l.Key!).Order(StringComparer.Ordinal)),
                        List: new(d.Deliverable, 0, expected.Count, [])));
                    continue;
                }

                var asks = new List<NeedsYouItem>();
                foreach (var ask in waiting.Select(l => l.Ask!))
                {
                    var id = ask.AskId.ToString(CultureInfo.InvariantCulture);
                    bool Same(NeedsYouItem n) => n.Id == id && ask.AskKind switch
                    {
                        "question" => n.Kind == "question" && n.Team == team.Team,
                        "approval" => n.Kind is "approval" or "program",
                        "network" => n.Kind == "host",
                        "tool" or "folder" => n.Kind == ask.AskKind,
                        _ => false,
                    };
                    asks.AddRange(newest.Where(Same));
                    change -= newest.RemoveAll(Same);
                }
                foreach (var b in blocked.Where(b => b.TeamId == team.TeamId && b.Deliverable == d.Deliverable))
                {
                    folded.Add(b.Deliverable);
                    change--;
                    asks.Add(new(b.At, NeedsYouRules.BlockedKind, b.Sentence is { Length: > 0 } s ? s : b.Ask.Split('\n', 2)[0].TrimEnd('\r'), b.Team, Limit: Bus.BusEngine.BlockedSentenceMaxChars));
                }

                // What is new in it changes it; a line only reworded, or an ask answered, does not.
                var fingerprint = string.Join(",", waiting.Select(l => l.Ask!.AskKind == "blocked"
                    ? $"blocked:{l.Ask.AskId}:{l.Since?.UtcTicks}" : $"{l.Ask.AskKind}:{l.Ask.AskId}").Distinct().Order(StringComparer.Ordinal));
                var count = waiting.Count == 1 ? "1 answer needed" : $"{waiting.Count} answers needed";
                newest.Add(new(waiting.Max(l => l.Since) ?? default, ApprovalListKind, $"{count}: {d.Title}", team.Team, entryId, fingerprint,
                    List: new(d.Deliverable, waiting.Count, expected.Count, asks)));
                change++;
            }
        return (change, quiet, folded);
    }

    /// <summary>A folded entry stays dismissed while everything in it was in it when it was dismissed.</summary>
    private static bool ListDismissed(IReadOnlyList<AlertDismissal> dismissed, NeedsYouItem entry)
    {
        var quiet = entry.Fingerprint.StartsWith(ExpectedMark, StringComparison.Ordinal);
        string[] Parts(string fingerprint) => (quiet ? fingerprint[ExpectedMark.Length..] : fingerprint).Split(',');
        return dismissed.Any(d => d.Kind == entry.Kind && d.Id == entry.Id
            && d.Fingerprint.StartsWith(ExpectedMark, StringComparison.Ordinal) == quiet
            && !Parts(entry.Fingerprint).Except(Parts(d.Fingerprint), StringComparer.Ordinal).Any());
    }
}
