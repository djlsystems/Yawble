using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Yawble.Core.Ipc;
using Yawble.Core.Provenance;
using Yawble.Core.Storage;
using Yawble.Core.Tasks;
using Yawble.Core.Teams;

namespace Yawble.Core.Bus;

/// <summary>
/// Linking what a team file described to what this computer has (<see cref="TeamLinkMatch"/>): the person's choices on an import
/// (<see cref="ImportLinking"/>) are linked after the team is committed, what is left for later or fails is a "Ready on this computer" item,
/// and <c>teams.readyLink</c> links such an item later. A link is the same team link, with the same checks and the same audit entry, as by
/// hand; it creates nothing, starts nothing and calls no address.
/// </summary>
public sealed partial class BusEngine
{
    /// <summary>What this computer has now, matched against the entries of a file. Read from the database only.</summary>
    private IReadOnlyList<LinkMatchResult> MatchLinksNow(IReadOnlyList<LinkEntryData> entries, bool old)
    {
        if (entries.Count == 0) return [];
        using var c = Db.OpenReadOnly(_store.ConnectionString);
        return TeamLinkMatch.Match(entries, TeamLinks.Candidates(c), old);
    }

    /// <summary>The one check of a choice's target (<see cref="TeamLinkMatch.MayLink"/>), against the database now.</summary>
    private bool MayLink(LinkMatchResult match, LinkChoice choice) => TeamLinkMatch.MayLink(match, choice, () =>
    {
        using var c = Db.OpenReadOnly(_store.ConnectionString);
        return TeamLinks.Candidates(c);
    });

    /// <summary>
    /// Refuses (<c>bad_link</c>) a choice for an entry the file does not have, a key chosen twice, and a target that <see cref="MayLink"/> does
    /// not allow at this moment (gone, its address changed, or never a candidate and not confirmed). An entry that is ready or comes through its integration
    /// has nothing to choose; a choice for it is ignored. Nothing is written.
    /// </summary>
    private void ValidateLinks(string file, ImportLinking? linking)
    {
        if (linking is null || linking.Choices.Count == 0) return;
        var (entries, old) = TeamPackageImport.LinksOfFile(file);
        var matches = MatchLinksNow(entries, old);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var choice in linking.Choices)
        {
            if (!seen.Add(choice.Key)) throw new BusRefusal("bad_link", "an entry of the file was chosen twice");
            var match = matches.FirstOrDefault(m => m.Entry.Key == choice.Key) ?? throw new BusRefusal("bad_link", "the file has no such entry to link");
            if (match.State is TeamLinkMatch.Ready or TeamLinkMatch.ViaIntegration) continue;
            if (!MayLink(match, choice))
                throw new BusRefusal("bad_link", $"what you chose for {match.Entry.Name} is gone or no longer fits it: choose again");
        }
    }

    /// <summary>
    /// A missing Connection does not refuse the import when its entry has a choice, which <see cref="ValidateLinks"/> allowed
    /// now; everything else missing still does.
    /// </summary>
    private DependencyResult WithoutLinkedConnections(DependencyResult result, string file, ImportLinking? linking)
    {
        if (linking is null || linking.Choices.Count == 0 || result.Missing.All(m => m.Kind != TeamDependencyCheck.Connection)) return result;
        var (entries, _) = TeamPackageImport.LinksOfFile(file);
        return new DependencyResult([.. result.Missing.Where(m => !(m.Kind == TeamDependencyCheck.Connection
            && TeamLinkMatch.LinkKeyFor(entries, m.Name) is { } key && linking.For(key) is not null))]);
    }

    /// <summary>What <see cref="LinkAfterImport"/> did: the items to list, the lines for the import's needs, and how each entry stands.</summary>
    /// <param name="Items">The items for the Ready box: an entry left for later, and a link that failed.</param>
    /// <param name="Notes">Rules that were asked for and could not be added.</param>
    /// <param name="States">Entry key to "open" (an item lists it), "linked" or "rules" (linked, with its rules asked for); an entry with none is ready or comes through its integration.</param>
    /// <param name="Replaced">The names of the Connection entries that were linked: their secret items may go once the list is written.</param>
    private sealed record LinkOutcome(List<ReadyItem> Items, List<string> Notes, Dictionary<string, string> States, List<string> Replaced);

    /// <summary>
    /// After the team is committed: links each choice, and answers an item for each entry left for later (not ready, with something to link it
    /// to) and for each link that failed, with its reason. A failed link undoes nothing and stops no other. Each item remembers whether the
    /// file was an older one and which targets were linked for the other entries, so those do not clear it.
    /// </summary>
    private LinkOutcome LinkAfterImport(ImportResult result, IReadOnlyList<LinkEntryData> entries, bool old, ImportLinking linking)
    {
        var items = new List<ReadyItem>();
        var notes = new List<string>();
        var states = new Dictionary<string, string>(StringComparer.Ordinal);
        var linkedTargets = new List<string>();
        var replaced = new List<string>();
        IReadOnlyList<LinkMatchResult> matches;
        try { matches = MatchLinksNow(entries, old); }
        catch (Exception e) when (e is SqliteException or IOException)
        {
            Log($"team {result.Name}: the links of the file were not matched: {e.Message}");
            return new LinkOutcome(items, notes, states, replaced);
        }
        foreach (var m in matches)
        {
            if (m.State is TeamLinkMatch.Ready or TeamLinkMatch.ViaIntegration) continue;
            var choice = linking.For(m.Entry.Key);
            if (choice is null)
            {
                // Every entry left for later has its item, also when nothing here fits it (missing): the checklist says so while it is missing (see TeamReadyChecklist.LinkItem).
                items.Add(LinkReadyItem(m.Entry, entries, null)); states[m.Entry.Key] = "open";
                continue;
            }
            var ruleNotes = new List<string>();
            var why = TryLink(m, choice, result.TeamId, ruleNotes);
            if (why is not null)
            {
                Log($"team {result.Name}: {m.Entry.Name} was not linked: {why}");
                items.Add(LinkReadyItem(m.Entry, entries, why));
                states[m.Entry.Key] = "open";
                continue;
            }
            states[m.Entry.Key] = choice.WithRules ? "rules" : "linked";
            notes.AddRange(ruleNotes);
            if (m.Entry.Type != TeamLinks.Connection) linkedTargets.Add(TeamReadyChecklist.TakenKey(m.Entry.Type, choice.TargetId));
            else replaced.Add(m.Entry.Name);
        }
        return new LinkOutcome([.. items.Select(i => i with { LinkEntry = TeamReadyChecklist.WithExtras(i.LinkEntry, old, linkedTargets) })], notes, states, replaced);
    }

    /// <summary>
    /// The lines for the import's needs about the allowed actions the file carried that were not added: those of an entry with no open item and
    /// no link made (an older file, an entry that is ready or comes through its integration, a pattern the file's entry does not hold because it
    /// was cut or had a part left out, or no entry at all). One that stays with an open item, or that the person linked without its rules, is not listed.
    /// </summary>
    private static List<string> RulesNotRestored(CarriedApprovals? approvals, IReadOnlyList<LinkEntryData> entries, IReadOnlyDictionary<string, string> states)
    {
        var lines = new List<string>();
        foreach (var a in approvals?.Actions ?? [])
        {
            string[] types = a.Kind switch { TeamCarry.Integration => [TeamLinks.Cli], TeamCarry.Mcp => [TeamLinks.Mcp], _ => [TeamLinks.Api, TeamLinks.Website] };
            var entry = entries.FirstOrDefault(e => types.Contains(e.Type) && string.Equals(e.Name, TeamLinks.EntryName(a.Name), StringComparison.OrdinalIgnoreCase)
                && e.Rules.Contains(a.Pattern, StringComparer.Ordinal));
            if (entry is not null && states.ContainsKey(entry.Key)) continue;
            var pattern = CleanText(a.Pattern);
            var name = CleanText(a.Name);
            lines.Add($"Allowed action '{pattern}' of {name} was not restored: link {name} to what this computer has with its rules, or add it yourself");
        }
        return [.. lines.Distinct(StringComparer.Ordinal)];
    }

    /// <summary>Text from a file for a line shown to the person or logged: what looks like a secret is replaced.</summary>
    private static string CleanText(string? text) => TeamLinkClean.Text(text, new HashSet<string>(StringComparer.Ordinal), "label");

    /// <summary>The checklist item about an entry: left for later (no reason) or not linked, with why.</summary>
    private static ReadyItem LinkReadyItem(LinkEntryData entry, IReadOnlyList<LinkEntryData> all, string? why)
    {
        var json = TeamReadyChecklist.StoredEntry(entry, all);
        var what = entry.Type == TeamLinks.Connection ? $"the Connection {entry.Name}" : entry.Name;
        return new ReadyItem(TeamReadyChecklist.NotLinked, entry.Key,
            why is null ? $"{what} is not linked: programs and members of this team cannot use it yet" : $"{what} could not be linked: {why}",
            entry.Type == TeamLinks.Connection ? $"choose which Connection stands for {entry.Name}" : $"choose what {entry.Name} is linked to",
            TeamReadyChecklist.LinkSubject, null, json);
    }

    /// <summary>
    /// Links one choice; null when it is linked, else why it is not. The target is checked against the candidates now. After the link, with
    /// <c>withRules</c>, the entry's "allow" patterns are added to the target for this team (<see cref="ApplyRules"/>); a rule that fails does not
    /// undo the link, its reason goes to <paramref name="ruleNotes"/> and the log.
    /// </summary>
    private string? TryLink(LinkMatchResult match, LinkChoice choice, long teamId, List<string>? ruleNotes = null)
    {
        var entry = match.Entry;
        var actor = Actor.Current ?? Actor.Window;
        (string Method, JsonObject Params)? call = null;
        try
        {
            if (!MayLink(match, choice)) return "what you chose is gone or no longer fits it";
            if (entry.Type == TeamLinks.Connection) return RebindPrograms(entry, choice.TargetId, teamId, actor);
            var service = Integrations ?? throw new ArgumentException("integrations are not available on this computer");
            // The call is known before the link is made, so a refusal has the audit entry a refused link by hand has.
            call = service.LinkCallOf(entry.Type, choice.TargetId, teamId);
            var done = service.LinkFromImport(entry.Type, choice.TargetId, teamId);
            Audit?.Record(actor, done.Method, done.Params, "done");
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or BusRefusal or RpcException or SqliteException or IOException)
        {
            if (call is { } d) Audit?.Record(actor, d.Method, d.Params, $"refused: {e.Message}");
            return e.Message;
        }
        if (choice.WithRules) ApplyRules(entry, choice.TargetId, teamId, actor, ruleNotes);
        return null;
    }

    /// <summary>
    /// Adds each "allow" pattern the file's entry holds to what it was linked to, for this team only, with the check and the audit entry of a rule
    /// added by hand. A pattern that fails its check is left out and named; the others are still added.
    /// </summary>
    private void ApplyRules(LinkEntryData entry, long targetId, long teamId, Actor actor, List<string>? notes)
    {
        if (entry.Rules.Count == 0 || Integrations is not { } service) return;
        foreach (var pattern in entry.Rules)
        {
            (string Method, JsonObject Params)? call = null;
            try
            {
                call = service.RuleCallOf(entry.Type, targetId, teamId, pattern);
                var done = service.RuleFromImport(entry.Type, targetId, teamId, pattern);
                Audit?.Record(actor, done.Method, done.Params, "done");
            }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException or BusRefusal or RpcException or SqliteException or IOException)
            {
                if (call is { } d) Audit?.Record(actor, d.Method, d.Params, $"refused: {e.Message}");
                Log($"the allowed action '{CleanText(pattern)}' of {CleanText(entry.Name)} was not added: {CleanText(e.Message)}");
                notes?.Add($"The allowed action '{CleanText(pattern)}' of {CleanText(entry.Name)} was not added: {CleanText(e.Message)}");
            }
        }
    }

    /// <summary>
    /// Binds each open binding of the team's programs that read the entry's Connection to the one chosen, as an edit of the program by hand.
    /// A binding that already has a Connection (linked a moment ago, or set by hand) is not touched. No program that reads such a Connection
    /// is a failed link, with its reason.
    /// </summary>
    private string? RebindPrograms(LinkEntryData entry, long targetId, long teamId, Actor actor)
    {
        var tasks = Integrations?.HostTasks?.Service ?? throw new ArgumentException("programs are not available on this computer");
        HostTaskService.RebindResult result;
        try { result = tasks.RebindConnection(teamId, name => string.Equals(TeamLinks.EntryName(name), entry.Name, StringComparison.OrdinalIgnoreCase), targetId); }
        catch (ArgumentException e)
        {
            Audit?.Record(actor, "tasks.save", new JsonObject { ["teamId"] = teamId }, $"refused: {e.Message}");
            return e.Message;
        }
        foreach (var name in result.Changed) Audit?.Record(actor, "tasks.save", new JsonObject { ["teamId"] = teamId, ["name"] = name }, "done");
        return result.AnyRead ? null : $"no program of this team reads a Connection called {entry.Name}";
    }

    /// <summary>
    /// <c>teams.readyLink</c>: links the entry the Ready box lists under <paramref name="key"/> to <paramref name="targetId"/>, matched again now.
    /// Refuses with the reason (<c>no_such_item</c>, <c>bad_link</c>, <c>link_failed</c>); the item goes once it is linked.
    /// Answers a line for each allowed action that was asked for and not added.
    /// </summary>
    /// <param name="confirmedService">The service line the person confirmed of a target that is no candidate (<see cref="LinkChoice.ConfirmedService"/>).</param>
    public Task<IReadOnlyList<string>> ReadyLinkAsync(long teamId, string key, long targetId, bool withRules, CancellationToken ct = default, string? confirmedService = null) =>
        Task.Run<IReadOnlyList<string>>(() =>
        {
            var ruleNotes = new List<string>();
            var item = ReadyChecklist.StoredLink(teamId, key) ?? throw new BusRefusal("no_such_item", "the Ready box has nothing to link for this entry");
            var entry = TeamReadyChecklist.EntryOf(item.LinkEntry) ?? throw new BusRefusal("no_such_item", "the Ready box has nothing to link for this entry");
            // An item from an older file is matched by name, as it was at the import.
            var match = MatchLinksNow([entry], TeamReadyChecklist.ExtrasOf(item.LinkEntry).Old).Single();
            if (match.State is not (TeamLinkMatch.Ready or TeamLinkMatch.ViaIntegration))
            {
                var choice = new LinkChoice(key, targetId, withRules, confirmedService);
                if (!MayLink(match, choice))
                    throw new BusRefusal("bad_link", $"what you chose for {entry.Name} is gone or no longer fits it: choose again");
                if (TryLink(match, choice, teamId, ruleNotes) is { } why) throw new BusRefusal("link_failed", why);
                // The other items of the team learn that this target was linked for this entry: it does not clear them.
                if (entry.Type != TeamLinks.Connection) ReadyChecklist.NoteLinked(teamId, key, entry.Type, targetId);
                else ReadyChecklist.ForgetReplacedConnection(teamId, entry.Name);
            }
            ReadyChecklist.RemoveLink(teamId, key);
            return ruleNotes;
        }, ct);
}
