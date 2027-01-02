using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Yawble.Core.Agents.Profiles;
using Yawble.Core.Storage;
using Yawble.Core.Tasks;

namespace Yawble.Core.Teams;

/// <summary>One open item of a team's "Ready on this computer" checklist.</summary>
/// <param name="Kind">One of <see cref="TeamReadyChecklist.Kinds"/>.</param>
/// <param name="Name">The team variable or Connection, the CLI, the folder binding or the program entry it is about.</param>
/// <param name="Fails">What does not work until it is done.</param>
/// <param name="Fix">What the person does.</param>
/// <param name="Subject">For a secret: <see cref="TeamReadyChecklist.EnvSubject"/> (a team variable), <see cref="TeamReadyChecklist.ConnectionSubject"/> or <see cref="TeamReadyChecklist.TokenSubject"/> (an oauth Connection); empty otherwise.</param>
/// <param name="Fields">For a Connection: the secret fields the import named; none named: any one secret stored is enough.</param>
/// <param name="LinkEntry">For a notLinked item of subject <see cref="TeamReadyChecklist.LinkSubject"/>: the entry of the team file it is about, as the file wrote it (JSON).</param>
/// <param name="Link">The same entry matched against this computer now (the contract's ImportLink), set when the checklist is read; never stored.</param>
/// <param name="Detail">For an item a move that creates wrote: what the row says now (its id, fields, address or command), set when the checklist is read; never stored.</param>
public sealed record ReadyItem(string Kind, string Name, string Fails, string Fix, string Subject = "", IReadOnlyList<string>? Fields = null, string LinkEntry = "", JsonObject? Link = null, JsonObject? Detail = null)
{
    /// <summary>The named fields, never null.</summary>
    public IReadOnlyList<string> NamedFields => Fields ?? [];

    /// <summary>One item of <c>teams.readyChecklist</c>: <c>{kind, name, fails, fix}</c>, and <c>link</c> for an item about a file's entry.</summary>
    public JsonObject ToJson()
    {
        var o = new JsonObject { ["kind"] = Kind, ["name"] = Name, ["fails"] = Fails, ["fix"] = Fix };
        if (Link is not null) o["link"] = Link.DeepClone();
        // What a move that creates adds to its items (the row's id, the address or command read from the row now); it never replaces a field above.
        if (Detail is not null) foreach (var (key, value) in Detail) o.TryAdd(key, value?.DeepClone());
        return o;
    }
}

/// <summary>
/// A team's "Ready on this computer" checklist (team_ready_items): written after the team is imported or moved here, and
/// checked again each time it is read, so an item the person has done is no longer shown. An empty checklist shows
/// nothing. The team can be resumed with open items.
/// </summary>
public sealed partial class TeamReadyChecklist(string connectionString, TimeProvider? clock = null)
{
    private string Cs => connectionString;

    public const string Secret = "secret", SignIn = "signIn", PathToMap = "path", ProgramWaitingKind = "programWaiting", CliMissing = "cliMissing", NotLinked = "notLinked", NotTested = "notTested";

    /// <summary>Every kind an item can have.</summary>
    public static IReadOnlyList<string> Kinds { get; } = [Secret, SignIn, PathToMap, ProgramWaitingKind, CliMissing, NotLinked, NotTested];

    /// <summary>
    /// The subject of a notLinked item about an entry of the team file (a Connection or integration the person left for later, or whose link
    /// failed). Its name column holds the entry's key, so there is one item for each key; the entry itself is in the item's link entry.
    /// </summary>
    public const string LinkSubject = "link";

    /// <summary>A notLinked item's subject (the sort of integration); its one field is the integration's id.</summary>
    public const string CliSort = "cli", McpSort = "mcp", ApiSort = "api", WebsiteSort = "website", EmailSort = "email";

    /// <summary>A secret's subject: a team variable, a Connection, or the sign-in of an oauth Connection (integrationToken).</summary>
    public const string EnvSubject = "env", ConnectionSubject = "connection", TokenSubject = "integrationToken", McpEnvSubject = "mcpEnv";

    /// <summary>
    /// The subject of a secret a move left to the person because its Connection is not confirmed at this computer's window, whether or not a value is
    /// already here: the same Connection or sign-in as <see cref="ConnectionSubject"/> and <see cref="TokenSubject"/>, with the reason in its fix. Each
    /// Connection has one item, this one or the plain one, never both.
    /// </summary>
    public const string ConfirmConnectionSubject = "connectionConfirm", ConfirmTokenSubject = "integrationTokenConfirm";

    /// <summary>Whether the subject is one of a Connection's secret items, plain or left by a move.</summary>
    internal static bool IsConnectionSubject(string subject) => subject is ConnectionSubject or TokenSubject or ConfirmConnectionSubject or ConfirmTokenSubject;

    /// <summary>Whether the subject is one of a secret a move left because its Connection is not confirmed.</summary>
    public static bool IsConfirmSubject(string subject) => subject is ConfirmConnectionSubject or ConfirmTokenSubject;

    // The Connection's named fields ride in the subject column after this mark ("connection|key,key"), so no schema changes.
    private const char FieldsMark = '|';

    // What the checklist said before it told a team variable from a Connection: a Connection's secret was written as a variable.
    private const string LegacyVariablesText = "in Team settings > Variables";

    private static string StoredSubject(ReadyItem i) =>
        i.NamedFields.Count == 0 ? i.Subject : i.Subject + FieldsMark + string.Join(',', i.NamedFields);

    /// <summary>
    /// The kind in the item's row. The table takes a fixed list of kinds, and a row outside it would undo the whole write, so a mailbox that is not
    /// tested is stored as a notLinked row told apart by its subject, and read back as <see cref="NotTested"/>. A core that does not know that subject shows nothing for it.
    /// </summary>
    private static string StoredKind(ReadyItem i) => i.Kind == NotTested ? NotLinked : i.Kind;

    /// <summary>The stored subject of a notLinked item about the integration of this sort with this id.</summary>
    internal static string NotLinkedSubject(string sort, long id) => sort + FieldsMark + id.ToString(CultureInfo.InvariantCulture);

    private static ReadyItem WithStoredSubject(ReadyItem i, string stored)
    {
        var at = stored.IndexOf(FieldsMark);
        var item = at < 0 ? i with { Subject = stored } : i with { Subject = stored[..at], Fields = [.. stored[(at + 1)..].Split(',', StringSplitOptions.RemoveEmptyEntries)] };
        return item.Subject == MadeMailbox ? item with { Kind = NotTested } : item;
    }

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <summary>What is on this computer: sign-ins, CLIs, Connections and folder bindings are asked of it on each read.</summary>
    public IDependencyProbe Probe { get; set; } = new DependencyProbe();

    /// <summary>
    /// What a team's program (by its entry's name) still waits for here, from the host programs (<see cref="HostTaskService.WaitingFor"/>):
    /// "waiting: ..." or null when it waits for nothing or is gone. Unset: a program item stays as it was written.
    /// </summary>
    public Func<long, string, string?>? WaitingOf { get; set; }

    /// <summary>Replaces the team's checklist with <paramref name="items"/> (none: the team shows no checklist).</summary>
    public void Write(long teamId, IEnumerable<ReadyItem> items)
    {
        var now = _clock.GetUtcNow().UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
        using var c = Db.Open(connectionString);
        c.InTransaction(tx =>
        {
            c.Exec(tx, "DELETE FROM team_ready_items WHERE team_id = $t;", ("$t", teamId));
            foreach (var i in items)
                c.Exec(tx, """
                    INSERT INTO team_ready_items (team_id, kind, name, subject, fails, fix, created_at, link_entry) VALUES ($t, $k, $n, $s, $f, $x, $at, $e)
                    ON CONFLICT (team_id, kind, name, subject) DO UPDATE SET fails = excluded.fails, fix = excluded.fix, link_entry = excluded.link_entry;
                    """, ("$t", teamId), ("$k", StoredKind(i)), ("$n", i.Name), ("$s", StoredSubject(i)), ("$f", i.Fails), ("$x", i.Fix), ("$at", now), ("$e", i.LinkEntry));
        });
    }

    /// <summary>The items as written, none checked again.</summary>
    public IReadOnlyList<ReadyItem> Stored(long teamId)
    {
        using var c = Db.Open(connectionString);
        return c.Query("SELECT kind, name, fails, fix, subject, link_entry FROM team_ready_items WHERE team_id = $t ORDER BY created_at, kind, name, subject;",
            r => WithStoredSubject(new ReadyItem(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), LinkEntry: r.GetString(5)), r.GetString(4)), ("$t", teamId));
    }

    /// <summary>
    /// Takes the item about the file's entry <paramref name="key"/> off the stored list (it was linked by <c>teams.readyLink</c>); false when there is none.
    /// </summary>
    public bool RemoveLink(long teamId, string key)
    {
        using var c = Db.Open(connectionString);
        return c.Exec("DELETE FROM team_ready_items WHERE team_id = $t AND kind = $k AND subject = $s AND name = $n;",
            ("$t", teamId), ("$k", NotLinked), ("$s", LinkSubject), ("$n", key)) > 0;
    }

    /// <summary>Whether a Connection of this name is the one an entry of the file calls <paramref name="entryName"/>.</summary>
    private static bool SameEntry(string name, string entryName) => string.Equals(TeamLinks.EntryName(name), entryName, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Takes the plain secret items of the Connection an entry calls <paramref name="entryName"/> off the stored list, after another Connection
    /// was linked in its place, when nothing of the team uses that name: no program still reads it unlinked, no recorded user of a deleted
    /// Connection is left and, when a Connection of that name is here, nothing of the team uses it. Nothing else would clear them.
    /// It never fails, since the link is already made: an item that cannot be checked stays.
    /// </summary>
    public void ForgetReplacedConnection(long teamId, string entryName)
    {
        try
        {
            using var c = Db.Open(connectionString);
            if (ProgramsReadingUnlinked(c, teamId, entryName).Count > 0) return;
            foreach (var item in Stored(teamId).Where(i => i.Kind == Secret && i.Subject is ConnectionSubject or TokenSubject && SameEntry(i.Name, entryName)))
            {
                // An item that records no user has an empty record.
                if (item.LinkEntry.Length > 0 && AnyRecordedUserLeft(teamId, item)) continue;
                if (c.Query("SELECT id, name FROM connections;", r => (Id: r.GetInt64(0), Name: r.GetString(1)))
                    .Any(x => string.Equals(x.Name, item.Name, StringComparison.OrdinalIgnoreCase) && UsersOf(c, null, x.Id, teamId).Count > 0)) continue;
                c.Exec("DELETE FROM team_ready_items WHERE team_id = $t AND kind = $k AND name = $n AND subject = $s;",
                    ("$t", teamId), ("$k", Secret), ("$n", item.Name), ("$s", StoredSubject(item)));
            }
        }
        catch (Exception e) when (e is SqliteException or System.Text.Json.JsonException or InvalidOperationException) { }
    }

    /// <summary>Whether the item records an API, website, MCP server or mailbox that still has no Connection; false when the record cannot be read.</summary>
    private bool LeavesCallsFailing(long teamId, ReadyItem item)
    {
        try { return item.LinkEntry.Length > 0 && AnyRecordedUserLeft(teamId, item, callsOnly: true); }
        catch (Exception e) when (e is SqliteException or System.Text.Json.JsonException or InvalidOperationException) { return false; }
    }

    /// <summary>The stored item of a secret a move left unwritten for the Connection <paramref name="name"/>, or null.</summary>
    public ReadyItem? StoredConfirm(long teamId, string name) =>
        Stored(teamId).FirstOrDefault(i => i.Kind == Secret && IsConfirmSubject(i.Subject) && string.Equals(i.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>Takes that item off the stored list; false when there is none. It does not confirm the Connection.</summary>
    public bool RemoveConfirm(long teamId, string name)
    {
        var item = StoredConfirm(teamId, name);
        if (item is null) return false;
        using var c = Db.Open(connectionString);
        return c.Exec("DELETE FROM team_ready_items WHERE team_id = $t AND kind = $k AND name = $n AND subject = $s;",
            ("$t", teamId), ("$k", Secret), ("$n", item.Name), ("$s", StoredSubject(item))) > 0;
    }

    /// <summary>The stored item about the file's entry <paramref name="key"/>, or null.</summary>
    public ReadyItem? StoredLink(long teamId, string key) =>
        Stored(teamId).FirstOrDefault(i => i.Kind == NotLinked && i.Subject == LinkSubject && string.Equals(i.Name, key, StringComparison.Ordinal));
    /// <summary>
    /// The items that are still open, each checked again now. <paramref name="envSet"/> says whether a team variable has a
    /// value here; without it a variable's item stays open. <paramref name="envKnown"/> says whether the name is one of the
    /// team's variables: a row written before a Connection's secret had its own subject (stored as a variable, with the old
    /// "Team settings > Variables" fix) whose name is no variable of the team but a Connection here is read as that Connection's item.
    /// </summary>
    public IReadOnlyList<ReadyItem> Read(long teamId, Func<string, bool>? envSet = null, Func<string, bool>? envKnown = null)
    {
        var open = new List<ReadyItem>();
        foreach (var item in Stored(teamId))
            if (StillOpen(teamId, item, envSet, envKnown) is { } still) open.Add(still);
        // A Connection the move left unwritten has its one item: no plain "enter the secret" beside it.
        open.RemoveAll(i => i.Kind == Secret && i.Subject is ConnectionSubject or TokenSubject
            && open.Any(o => o.Kind == Secret && IsConfirmSubject(o.Subject) && string.Equals(o.Name, i.Name, StringComparison.OrdinalIgnoreCase)));
        // A Connection is listed once. One that is not on this computer at all keeps its link item, which can set it up, in place of the
        // plain secret item; one that is here and lacks a value keeps the secret item, and its link item waits until that one clears.
        var links = open.Where(i => i.Link is not null && i.Kind == NotLinked && i.Subject == LinkSubject && i.Link["type"]?.GetValue<string>() == TeamLinks.Connection).ToList();
        bool StandsFor(ReadyItem link, ReadyItem i) => i.Kind == Secret && i.Subject is ConnectionSubject or TokenSubject && SameEntry(i.Name, link.Name) && !ConnectionIsHere(teamId, i.Name);
        // The row that stands for a secret item it hides also says what that item would, when more than a program is left without the Connection.
        var callsFail = links.Where(l => open.Any(i => StandsFor(l, i) && LeavesCallsFailing(teamId, i))).ToList();
        open.RemoveAll(i => links.Any(l => StandsFor(l, i)));
        open.RemoveAll(i => links.Contains(i) && open.Any(o => o.Kind == Secret && IsConnectionSubject(o.Subject) && SameEntry(o.Name, i.Name)));
        foreach (var link in callsFail)
            if (open.IndexOf(link) is var at and >= 0) open[at] = link with { Fails = $"{link.Fails}. Calls through the Connection {link.Name} fail" };
        // A mailbox that still lacks a value cannot be tested yet: its Connection's own item asks for the value first.
        open.RemoveAll(i => i.Subject == MadeMailbox && open.Any(o => LacksValueOf(o, i)));
        return open;
    }

    /// <summary>
    /// The item as it stands now, or null when it is done. An item whose row, file or credential store cannot be read is <see cref="NotChecked"/>:
    /// one failing item never ends the read of the others, nor the writing of a move's items.
    /// </summary>
    private ReadyItem? StillOpen(long teamId, ReadyItem item, Func<string, bool>? envSet, Func<string, bool>? envKnown)
    {
        try { return StillOpenNow(teamId, item, envSet, envKnown); }
        catch (Exception e) when (e is SqliteException or System.Text.Json.JsonException or InvalidOperationException || StoreFailed(e)) { return NotChecked(item); }
    }

    private ReadyItem? StillOpenNow(long teamId, ReadyItem item, Func<string, bool>? envSet, Func<string, bool>? envKnown)
    {
        if (IsMoveSubject(item.Subject)) return MoveStillOpen(teamId, item);
        switch (item.Kind)
        {
            case Secret when item.Subject == EnvSubject:
                if (envKnown is not null && !envKnown(item.Name) && item.Fix.Contains(LegacyVariablesText, StringComparison.Ordinal)
                    && ConnectionIsHere(teamId, item.Name))
                    return ConnectionItem(teamId, item with { Subject = ConnectionSubject });
                return envSet?.Invoke(item.Name) == true ? null : item;
            case Secret when item.Subject is ConnectionSubject or TokenSubject:
                return ConnectionItem(teamId, item);
            case Secret when IsConfirmSubject(item.Subject):
                return ConfirmItem(teamId, item);
            // An agent that is not offered, or a custom one based on it: open while a member of the team uses it, whatever kind and words were stored for it.
            case SignIn or CliMissing when !Probe.Agents.RunsOfferedCli(item.Name):
                return MembersOn(teamId, item.Name) is { Count: > 0 } users ? NotOfferedItem(Probe.Agents, item.Name, users) : null;
            // Written while the agent was not offered; its base has changed since, or it is gone.
            case CliMissing when Policy.AgentClis.NotOfferedAgents.Any(a => item.Fails.Contains(a.Notice, StringComparison.Ordinal)):
                return null;
            case SignIn:
                return Probe.CliSignedIn(Probe.Agents.CliIdOf(item.Name)) ? null : ForUsers(teamId, item) is { } signIn ? SignInNow(OfBaseCli(signIn)) : null;
            case CliMissing:
                return Probe.CliInstalled(Probe.Agents.CliIdOf(item.Name)) ? null : ForUsers(teamId, item) is { } missing ? OfBaseCli(missing) : null;
            case PathToMap:
                return Probe.FolderMappable(teamId, item.Name) ? null : item;
            case ProgramWaitingKind:
                if (WaitingOf is null) return item;
                return WaitingOf(teamId, item.Name) is { } waiting ? item with { Fails = Capital(waiting) } : null;
            case NotLinked:
                return NotLinkedItem(teamId, item);
            default:
                return item;
        }
    }

    /// <summary>The item for an agent that is not offered: who uses it and the notice, as a missing CLI (no new kind).</summary>
    private static ReadyItem? NotOfferedItem(IAgentResolver? agents, string name, IReadOnlyCollection<string> members) =>
        agents.NotOfferedUse(name, members) is { } hidden ? new(CliMissing, hidden.Name, hidden.Text, Policy.AgentClis.NotOfferedWords(agents.CliIdOf(name)).Fix) : null;

    private static string NotSignedIn(string cli) => $"the {cli} CLI is not signed in";

    private static string NotUsable(string cli) => $"the {cli} CLI's sign-in cannot be used here";

    private static string SignInTo(string cli) => $"sign in to the {cli} CLI";

    /// <summary>A sign-in item with the words that are true now: to sign in, or why that would not help (it may have changed since it was written).</summary>
    private ReadyItem SignInNow(ReadyItem item)
    {
        var (signIn, unusable) = (NotSignedIn(item.Name), NotUsable(item.Name));
        if (Probe.CliSignInUnusable(item.Name) is { } why) return item with { Fails = item.Fails.Replace(signIn, unusable, StringComparison.Ordinal), Fix = why };
        return item.Fails.Contains(unusable, StringComparison.Ordinal)
            ? item with { Fails = item.Fails.Replace(unusable, signIn, StringComparison.Ordinal), Fix = SignInTo(item.Name) }
            : item;
    }

    /// <summary>An item stored with a custom agent's name, told of the CLI that agent runs: there is no CLI of the agent's own name to install.</summary>
    private ReadyItem OfBaseCli(ReadyItem item)
    {
        var cli = Probe.Agents.CliIdOf(item.Name);
        if (cli == item.Name.Trim()) return item;
        string Told(string text) => text.Replace($"the {item.Name} CLI", $"the {cli} CLI", StringComparison.Ordinal);
        return item with { Name = cli, Fails = Told(item.Fails), Fix = Told(item.Fix) };
    }

    private const string CannotRun = " cannot run: ";

    /// <summary>
    /// An agent CLI's item with the members who use that CLI now, or null when none does: they were switched to another agent,
    /// so its CLI is not needed. The stored row stays, and the item is back if a member is switched to that agent again.
    /// </summary>
    private ReadyItem? ForUsers(long teamId, ReadyItem item)
    {
        var cli = Probe.Agents.CliIdOf(item.Name);
        using var c = Db.Open(connectionString);
        string[] users = [.. c.Query("SELECT name, cli FROM members WHERE team_id = $t ORDER BY id;", r => (Name: r.GetString(0), Cli: r.GetString(1)), ("$t", teamId))
            .Where(m => string.Equals(Probe.Agents.CliIdOf(m.Cli), cli, StringComparison.OrdinalIgnoreCase)).Select(m => m.Name)];
        if (users.Length == 0) return null;
        var at = item.Fails.IndexOf(CannotRun, StringComparison.Ordinal);
        return at < 0 ? item : item with { Fails = string.Join(", ", users) + item.Fails[at..] };
    }

    /// <summary>The names of the team's members (its Manager too) whose agent is <paramref name="cli"/>.</summary>
    private List<string> MembersOn(long teamId, string cli)
    {
        using var c = Db.Open(connectionString);
        return [.. c.Query("SELECT name FROM members WHERE team_id = $t AND lower(trim(cli)) = lower(trim($c)) ORDER BY id;", r => r.GetString(0), ("$t", teamId), ("$c", cli))];
    }

    private static string? NotLinkedTable(string sort) => sort switch
    {
        CliSort => "integrations", McpSort => "mcp_servers", ApiSort or WebsiteSort => "apis", EmailSort => "email_integrations", _ => null,
    };

    private static string? NotLinkedLinks(string sort) => sort switch
    {
        CliSort => "integration_teams WHERE integration_id", McpSort => "mcp_server_teams WHERE server_id",
        ApiSort or WebsiteSort => "api_teams WHERE api_id", EmailSort => "email_integration_teams WHERE email_id", _ => null,
    };

    /// <summary>The text of an integration the team is not linked to; <paramref name="team"/> empty: without the team's name.</summary>
    public static ReadyItem NotLinkedText(ReadyItem item, string name, string team)
    {
        var where = item.Subject switch
        {
            CliSort => "Settings > Integrations > CLIs",
            McpSort => "Settings > Integrations > MCP servers",
            ApiSort or WebsiteSort => "Settings > Integrations > APIs",
            _ => "Settings > Integrations > Connections",
        };
        var who = team.Length > 0 ? $"{team}'s members and scripts" : "members and scripts of this team";
        return item with
        {
            Name = name,
            Fails = $"{who} cannot use {name}: it is not offered to this team",
            Fix = item.Subject == EmailSort ? $"turn the mailbox {name} on for this team in {where}" : $"offer {name} to this team in {where}",
        };
    }

    /// <summary>The item as it stands now: null once the integration is linked to the team, offered to every team or gone.</summary>
    private ReadyItem? NotLinkedItem(long teamId, ReadyItem item)
    {
        if (item.Subject == LinkSubject) return LinkItem(teamId, item);
        if (NotLinkedTable(item.Subject) is not { } table || NotLinkedLinks(item.Subject) is not { } links
            || item.NamedFields.Count != 1 || !long.TryParse(item.NamedFields[0], NumberStyles.None, CultureInfo.InvariantCulture, out var id))
            return null;
        using var c = Db.Open(connectionString);
        var row = c.Query($"SELECT name, enabled_all FROM {table} WHERE id = $i;", r => (Name: r.GetString(0), All: r.GetInt64(1) != 0), ("$i", id));
        if (row.Count == 0 || row[0].All) return null;
        if (c.ScalarLong($"SELECT count(*) FROM {links} = $i AND team_id = $t;", ("$i", id), ("$t", teamId)) > 0) return null;
        var team = c.Query("SELECT name FROM teams WHERE id = $t;", r => r.GetString(0), ("$t", teamId)).FirstOrDefault() ?? "";
        var text = NotLinkedText(item, row[0].Name, team);
        return item.LinkEntry == MoveMark ? OffIntegration(c, text, id, team) : text;
    }

    /// <summary>The entry a link item holds, or null when it cannot be read.</summary>
    public static LinkEntryData? EntryOf(string json)
    {
        try
        {
            if (JsonNode.Parse(json) is not JsonObject o) return null;
            // The Connection it uses, kept beside it since the import; an item stored before that has none.
            var uses = o[UsesField] as JsonObject;
            o.Remove(UsesField);
            var used = uses is null ? null : TeamLinkMatch.Parse(new JsonArray(uses), out _).FirstOrDefault(e => e.Type == TeamLinks.Connection);
            return TeamLinkMatch.Parse(new JsonArray(o), out _).FirstOrDefault() is { } entry ? entry with { Uses = used } : null;
        }
        catch (System.Text.Json.JsonException) { return null; }
    }

    private const string UsesField = "uses";

    /// <summary>What a link item stores of its entry: the entry as the file wrote it, with the name of the Connection it uses (not its key) and that Connection's own entry.</summary>
    public static string StoredEntry(LinkEntryData entry, IReadOnlyList<LinkEntryData> all)
    {
        var used = entry.Connection is { } k ? all.FirstOrDefault(x => x.Key == k && x.Type == TeamLinks.Connection) : null;
        var stored = TeamLinks.ToFileJson([entry with { Connection = used?.Name }])[0]!.AsObject();
        if (used is not null) stored[UsesField] = TeamLinks.ToFileJson([used])[0]!.DeepClone();
        return stored.ToJsonString();
    }

    /// <summary>
    /// The item about a file's entry as it stands now: matched again against this computer, with the choices it has. Null once the entry is
    /// on for every team here, is linked to the team (by hand, or from here), or is gone from this computer's reach (nothing it could be linked to is asked of it).
    /// </summary>
    private ReadyItem? LinkItem(long teamId, ReadyItem item)
    {
        if (EntryOf(item.LinkEntry) is not { } entry) return null;
        var (old, taken) = ExtrasOf(item.LinkEntry);
        using var c = Db.OpenReadOnly(connectionString);
        var result = TeamLinkMatch.Match([entry], TeamLinks.Candidates(c), old).Single();
        if (result.State is TeamLinkMatch.Ready or TeamLinkMatch.ViaIntegration) return null;
        IReadOnlyList<string> programs = entry.Type == TeamLinks.Connection ? ProgramsReadingUnlinked(c, teamId, entry.Name) : [];
        if (entry.Type == TeamLinks.Connection)
        {
            if (programs.Count == 0) return null;
        }
        // Linked to the team: a candidate that fits THIS entry. With two entries of one service (two accounts), the account of the other
        // entry (otherAccount) being linked does not answer this one, and neither does a target that was linked for another entry (taken).
        else if (result.Candidates.Any(cand => cand.Match != TeamLinkMatch.OtherAccount && !taken.Contains(TakenKey(entry.Type, cand.Id)) && LinkedToTeam(c, entry.Type, cand.Id, teamId))) return null;
        var link = TeamLinkMatch.ToJson(result, [entry]);
        link["connection"] = entry.Connection;
        var shown = item with { Name = entry.Name, Link = link };
        // Nothing here fits it yet: there is nothing to choose, so the text says what to set up first. It changes again once a candidate exists.
        shown = result.State == TeamLinkMatch.Missing && result.Candidates.Count == 0 ? MissingText(shown, entry) : shown;
        if (programs.Count == 0) return shown;
        return shown with { Fails = $"{shown.Fails}. Without it the {(programs.Count == 1 ? "program" : "programs")} {string.Join(", ", programs)} cannot run" };
    }

    /// <summary>The item of an entry that is not on this computer: it says so and what to do first.</summary>
    public static ReadyItem MissingText(ReadyItem item, LinkEntryData entry)
    {
        var what = entry.Type == TeamLinks.Connection ? $"the Connection {entry.Name}" : entry.Name;
        return item with
        {
            Fails = $"{what} is not on this computer: programs and members of this team cannot use it yet",
            Fix = $"set up {entry.Name} in Settings > Integrations, then link it here",
        };
    }

    private const string TakenField = "linkedFor", OldField = "olderFile";

    /// <summary>The marker of a target in an item's linked-for list: the entry's type and the target's id.</summary>
    public static string TakenKey(string type, long id) => type + ":" + id.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// What a stored link item remembers besides its entry: whether the file was an older one (matched by name, as it was at the import) and
    /// the targets that were linked for other entries (<see cref="TakenKey"/>), which never answer this one.
    /// </summary>
    public static (bool Old, HashSet<string> Taken) ExtrasOf(string json)
    {
        var taken = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            if (JsonNode.Parse(json) is not JsonObject o) return (false, taken);
            foreach (var t in o[TakenField] as JsonArray ?? []) if (t is JsonValue v && v.TryGetValue<string>(out var s)) taken.Add(s);
            return (o[OldField] is JsonValue ov && ov.TryGetValue<bool>(out var old) && old, taken);
        }
        catch (System.Text.Json.JsonException) { return (false, taken); }
    }

    /// <summary>The entry's JSON with the extras of <see cref="ExtrasOf"/> added.</summary>
    public static string WithExtras(string json, bool old, IEnumerable<string> taken)
    {
        var o = JsonNode.Parse(json) as JsonObject ?? new JsonObject();
        if (old) o[OldField] = true;
        var list = taken.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        if (list.Count > 0) o[TakenField] = new JsonArray([.. list.Select(t => (JsonNode?)t)]);
        return o.ToJsonString();
    }

    /// <summary>
    /// Records on the team's other link items that the target <paramref name="id"/> was linked to the team for the entry <paramref name="exceptKey"/>:
    /// it does not clear them. A link by hand records nothing, so it still clears an item.
    /// </summary>
    public void NoteLinked(long teamId, string exceptKey, string type, long id)
    {
        using var c = Db.Open(connectionString);
        foreach (var (name, entry) in c.Query("SELECT name, link_entry FROM team_ready_items WHERE team_id = $t AND kind = $k AND subject = $s AND name <> $n;",
                     r => (r.GetString(0), r.GetString(1)), ("$t", teamId), ("$k", NotLinked), ("$s", LinkSubject), ("$n", exceptKey)))
        {
            if (EntryOf(entry) is not { } other || other.Type != type) continue;
            var (old, taken) = ExtrasOf(entry);
            if (!taken.Add(TakenKey(type, id))) continue;
            c.Exec("UPDATE team_ready_items SET link_entry = $e WHERE team_id = $t AND kind = $k AND subject = $s AND name = $n;",
                ("$e", WithExtras(entry, old, taken)), ("$t", teamId), ("$k", NotLinked), ("$s", LinkSubject), ("$n", name));
        }
    }

    private static bool LinkedToTeam(Microsoft.Data.Sqlite.SqliteConnection c, string type, long id, long teamId)
    {
        if (NotLinkedLinks(type) is not { } links) return false;
        return c.ScalarLong($"SELECT count(*) FROM {links} = $i AND team_id = $t;", ("$i", id), ("$t", teamId)) > 0;
    }

    /// <summary>
    /// The team's programs with a binding that reads a Connection called <paramref name="name"/> (as an entry of a file names it) and is still
    /// open (no Connection chosen), or points at nothing of that name here.
    /// </summary>
    private static List<string> ProgramsReadingUnlinked(Microsoft.Data.Sqlite.SqliteConnection c, long teamId, string name)
    {
        var connections = c.Query("SELECT id, name FROM connections;", r => (Id: r.GetInt64(0).ToString(CultureInfo.InvariantCulture), Name: r.GetString(1)));
        return [.. c.Query("SELECT name, env_from_connections FROM host_tasks WHERE team_id = $t ORDER BY name;", r => (Program: r.GetString(0), Env: r.GetString(1)), ("$t", teamId))
            .Where(t => ParseBindings(t.Env).Any(b => SameEntry(b.Name, name)
                && (b.Id.Length == 0 || !connections.Any(x => x.Id == b.Id && string.Equals(x.Name, b.Name, StringComparison.OrdinalIgnoreCase)))))
            .Select(t => t.Program)];
    }

    private static IEnumerable<(string Id, string Name)> ParseBindings(string json)
    {
        JsonArray? array;
        try { array = JsonNode.Parse(json) as JsonArray; }
        catch (System.Text.Json.JsonException) { yield break; }
        foreach (var o in (array ?? []).OfType<JsonObject>())
            yield return (o["connectionId"]?.ToString() ?? "", o["connectionName"]?.ToString() ?? "");
    }

    /// <summary>
    /// The integrations the original team is linked to on this computer and the copy is not: one item per integration (not
    /// offered to every team, not linked to the copy). Empty when the original is not here.
    /// </summary>
    public static IReadOnlyList<ReadyItem> NotLinkedItems(string connectionString, Guid originalUid, long copyTeamId)
    {
        using var c = Db.Open(connectionString);
        var original = c.Query("SELECT id FROM teams WHERE uid = $u;", r => r.GetInt64(0), ("$u", TeamKeys.UidBytes(originalUid)));
        if (original.Count == 0 || original[0] == copyTeamId) return [];
        var team = c.Query("SELECT name FROM teams WHERE id = $t;", r => r.GetString(0), ("$t", copyTeamId)).FirstOrDefault() ?? "";
        var items = new List<ReadyItem>();
        void Sort(string sort, string table, string links, string where = "")
        {
            var rows = c.Query($"""
                SELECT t.id, t.name FROM {table} t
                WHERE t.enabled_all = 0 {where}
                  AND EXISTS (SELECT 1 FROM {links} = t.id AND team_id = $o)
                  AND NOT EXISTS (SELECT 1 FROM {links} = t.id AND team_id = $c)
                ORDER BY t.name;
                """, r => (Id: r.GetInt64(0), Name: r.GetString(1)), ("$o", original[0]), ("$c", copyTeamId));
            foreach (var (id, name) in rows)
                items.Add(NotLinkedText(new ReadyItem(NotLinked, name, "", "", sort, [id.ToString(CultureInfo.InvariantCulture)]), name, team));
        }
        Sort(CliSort, "integrations", "integration_teams WHERE integration_id");
        Sort(McpSort, "mcp_servers", "mcp_server_teams WHERE server_id");
        Sort(ApiSort, "apis", "api_teams WHERE api_id", "AND t.kind = 'http'");
        Sort(WebsiteSort, "apis", "api_teams WHERE api_id", "AND t.kind = 'website'");
        Sort(EmailSort, "email_integrations", "email_integration_teams WHERE email_id");
        return items;
    }

    /// <summary>The credential store could not be asked (its file cannot be read, for example): nothing is known about the item, and the others are still listed.</summary>
    internal static bool StoreFailed(Exception e) => e is IOException or UnauthorizedAccessException or Credentials.CredentialStoreException;

    private const string NotCheckedText = "This could not be checked now", NotCheckedFix = "open this page again later: it is checked each time the list is read";

    /// <summary>
    /// An item that could not be checked on this read says so, marked <c>unchecked</c>, whether it was stored with words or without: the words
    /// it was stored with would claim a failure nobody checked. An item a move left unwritten keeps its reason as its fix; the others say to open the
    /// page again later. An item tied to a row carries its id (and the sort of an integration) but not what it is, so it offers no Allow. The name
    /// of a link item is the file's entry, never the key it is stored under. For the reader only: it is never stored, so the next read that can check it gives the usual words.
    /// </summary>
    private static ReadyItem NotChecked(ReadyItem item)
    {
        var detail = new JsonObject { ["unchecked"] = true };
        var tied = item.NamedFields.Count == 1 && long.TryParse(item.NamedFields[0], NumberStyles.None, CultureInfo.InvariantCulture, out var id)
            && (IsMoveSubject(item.Subject) || (item.Kind == NotLinked && NotLinkedTable(item.Subject) is not null)) ? id : (long?)null;
        if (tied is { } row)
        {
            detail["id"] = row;
            if (item.Kind == NotLinked && NotLinkedTable(item.Subject) is not null) detail["sort"] = item.Subject;
        }
        var name = item.Kind == NotLinked && item.Subject == LinkSubject && EntryOf(item.LinkEntry) is { Name.Length: > 0 } entry ? entry.Name : item.Name;
        return item with
        {
            Name = name,
            Fails = NotCheckedText,
            Fix = IsConfirmSubject(item.Subject) && item.Fix.Length > 0 ? ReasonOf(item.Fix) : NotCheckedFix,
            Detail = detail,
        };
    }

    /// <summary>Whether a Connection of this name is here: it needs its existence only, so a locked credential store does not change the answer.</summary>
    private bool ConnectionIsHere(long teamId, string name) => Probe.ConnectionExists(teamId, name);

    /// <summary>
    /// A Connection's (or oauth sign-in's) item as it stands now: null when it works here, else with the text for where it is. When the credential
    /// store cannot be asked it is <see cref="NotChecked"/>.
    /// </summary>
    private ReadyItem? ConnectionItem(long teamId, ReadyItem item)
    {
        ConnectionState state;
        try { state = Probe.ConnectionStateOf(teamId, item.Name, item.NamedFields); }
        catch (Exception e) when (StoreFailed(e)) { return NotChecked(item); }
        if (state == ConnectionState.Ready) return null;
        // A Connection that was deleted while something of the team used it: the entry goes once none of those users is left.
        if (state == ConnectionState.Missing && !AnyRecordedUserLeft(teamId, item)) return null;
        return ConnectionText(item, state);
    }

    /// <summary>
    /// A secret a move left unwritten, as it stands now. Confirmed at the window since: done when the Connection has its value, else the plain item.
    /// Not confirmed: it stays, saying the truth about the value that is here (the team works with it, which may be the old one), with the reason.
    /// </summary>
    private ReadyItem? ConfirmItem(long teamId, ReadyItem item)
    {
        var token = item.Subject == ConfirmTokenSubject;
        var plain = item with { Subject = token ? TokenSubject : ConnectionSubject };
        ConnectionState state;
        bool confirmed;
        try { (state, confirmed) = (Probe.ConnectionStateOf(teamId, item.Name, item.NamedFields), Probe.ConnectionConfirmed(teamId, item.Name)); }
        catch (Exception e) when (StoreFailed(e)) { return NotChecked(item); }
        if (confirmed) return state == ConnectionState.Ready ? null : ConnectionText(plain, state);
        return ConfirmText(item, state, ReasonOf(item.Fix));
    }

    /// <summary>The words of a left-unwritten secret: what fails, and the reason with what to do.</summary>
    private static ReadyItem ConfirmText(ReadyItem item, ConnectionState state, string reason)
    {
        var plain = ConnectionText(item, state);
        if (state != ConnectionState.Ready) return plain with { Fix = reason };
        var what = item.Subject == ConfirmTokenSubject ? "the sign-in of the integration" : "the secret of the Connection";
        return item with
        {
            Fails = $"the move did not write {what} {item.Name}: the team works with the value that is here, which may be the old one",
            Fix = reason + KeepWords,
            // A value is here: the box may offer to keep it (teams.readyKeepValue).
            Detail = new JsonObject { ["keepable"] = true },
        };
    }

    /// <summary>What the fix of a left-unwritten item says apart from the offer to keep the value.</summary>
    private static string ReasonOf(string fix) => fix.EndsWith(KeepWords, StringComparison.Ordinal) ? fix[..^KeepWords.Length] : fix;

    private const string KeepWords = " Or, if the value that is here is right, choose Keep this value.";

    private static ReadyItem ConnectionText(ReadyItem item, ConnectionState state)
    {
        var name = item.Name;
        const string where = "in Settings > Integrations > Connections";
        // The text follows the Connection that is here: a sign-in for one signed out, a secret for one that has none stored.
        var signIn = state == ConnectionState.SignedOut || (state == ConnectionState.Missing && item.Subject is TokenSubject or ConfirmTokenSubject);
        if (signIn)
            return item with
            {
                Fails = $"calls through the integration {name} fail: it is not signed in",
                Fix = state == ConnectionState.Missing ? $"sign in to {name} {where}" : $"sign in to {name} again {where}",
            };
        return item with
        {
            Fails = $"calls through the Connection {name} fail",
            Fix = state == ConnectionState.Missing ? $"add the Connection {name} {where}" : $"enter the secret of the Connection {name} {where}",
        };
    }

    /// <summary>
    /// The checklist for a team that just arrived here with <paramref name="needs"/>: the team variables still to set, the
    /// Connections and sign-ins that are not working here, the CLIs to install or sign in to, the folders to map and the
    /// programs that wait for a dependency. Empty when the team is ready.
    /// </summary>
    /// <param name="envToSet">The team variables that came without a value (their secret was not carried).</param>
    public static IReadOnlyList<ReadyItem> Items(TeamNeeds needs, IDependencyProbe probe, long teamId, IEnumerable<string>? envToSet = null) =>
        Items(needs, probe, teamId, (envToSet ?? []).Select(n => new SecretToSet(SecretItem.TeamEnvKind, n, "")));

    /// <summary>
    /// The same, from what the import reports to set again (<see cref="ImportedSecrets.SetAgainItems"/>), by kind: never one it
    /// restored or kept. One item per Connection, also when <paramref name="needs"/> names it too and several of its fields are
    /// missing; it is listed only while it does not work here (<see cref="IDependencyProbe.ConnectionStateOf"/>), or while the credential
    /// store cannot say: then without words, and every other item is still listed.
    /// </summary>
    public static IReadOnlyList<ReadyItem> Items(TeamNeeds needs, IDependencyProbe probe, long teamId, IEnumerable<SecretToSet> toSet)
    {
        var items = new List<ReadyItem>();
        var secrets = toSet.Where(s => !string.IsNullOrWhiteSpace(s.Name)).ToList();
        foreach (var name in secrets.Where(s => s.Kind == SecretItem.TeamEnvKind).Select(s => s.Name).Distinct(StringComparer.Ordinal))
            items.Add(new ReadyItem(Secret, name, $"programs and members that use {name} get no value for it",
                $"set {name} in Team settings > Environment", EnvSubject));
        // A Connection is told by its name, as the person sees it, whatever the kind of its secrets.
        var connections = new Dictionary<string, (string Name, bool Token, List<string> Fields)>(StringComparer.OrdinalIgnoreCase);
        void Connection(string name, bool token, string field)
        {
            if (!connections.TryGetValue(name, out var c)) connections[name] = c = (name, false, []);
            if (token) c.Token = true;
            if (field.Length > 0 && !c.Fields.Contains(field)) c.Fields.Add(field);
            connections[name] = c;
        }
        // A variable of an MCP server is told by the server, never as a Connection: a Connection of that name may not exist.
        foreach (var server in secrets.Where(s => s.Kind == SecretItem.McpEnvKind).GroupBy(s => s.Name, StringComparer.OrdinalIgnoreCase))
            items.Add(new ReadyItem(Secret, server.Key, $"the MCP server {server.Key} starts without a value for {string.Join(", ", server.Select(s => s.Ref))}",
                $"set the variables of the MCP server {server.Key} on the Integrations page", McpEnvSubject, [.. server.Select(s => s.Ref)]));
        var whyOf = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in secrets.Where(s => s.Kind is not (SecretItem.TeamEnvKind or SecretItem.McpEnvKind)))
        {
            Connection(s.Name, s.Kind == SecretItem.IntegrationTokenKind, s.Ref);
            if (s.Why.Length > 0) whyOf[s.Name] = s.Why;
        }
        foreach (var c in needs.Connections.Where(c => !c.CarriedSealed))
        {
            var name = c.Name.Length > 0 ? c.Name : c.Id;
            if (!connections.ContainsKey(name)) Connection(name, false, "");
        }
        foreach (var (name, token, fields) in connections.Values)
        {
            // Null: the credential store cannot be asked. The item is then written without saying what fails, for a later read to say.
            ConnectionState? state;
            try { state = probe.ConnectionStateOf(teamId, name, fields); }
            catch (Exception e) when (StoreFailed(e)) { state = null; }
            // A Connection a move left unwritten because it is not confirmed here is listed with the reason, also when a value is already
            // here, and stays listed until it is confirmed or the person keeps the value; its words are told again on each read.
            if (whyOf.TryGetValue(name, out var why))
            {
                var left = new ReadyItem(Secret, name, "", why, token ? ConfirmTokenSubject : ConfirmConnectionSubject, fields);
                items.Add(state is { } there ? ConfirmText(left, there, why) : left);
                continue;
            }
            if (state == ConnectionState.Ready) continue;
            var plain = new ReadyItem(Secret, name, "", "", token ? TokenSubject : ConnectionSubject, fields);
            items.Add(state is { } known ? ConnectionText(plain, known) : plain);
        }
        foreach (var cli in TeamDependencyCheck.AgentsToCheck(needs, probe))
        {
            string[] names = [.. cli.Select(a => a.Member).Where(m => m.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)];
            var members = names.Length > 0 ? string.Join(", ", names) : "the members who use it";
            if (NotOfferedItem(probe.Agents, cli.Key, names) is { } hidden)
            {
                items.Add(hidden);
                continue;
            }
            if (!probe.CliInstalled(cli.Key))
                items.Add(new ReadyItem(CliMissing, cli.Key, $"{members} cannot run: the {cli.Key} CLI is not installed", $"install the {cli.Key} CLI"));
            else if (!probe.CliSignedIn(cli.Key))
                items.Add(probe.CliSignInUnusable(cli.Key) is { } why
                    ? new ReadyItem(SignIn, cli.Key, $"{members} cannot run: {NotUsable(cli.Key)}", why)
                    : new ReadyItem(SignIn, cli.Key, $"{members} cannot run: {NotSignedIn(cli.Key)}", SignInTo(cli.Key)));
        }
        foreach (var f in needs.Folders.Where(f => !string.IsNullOrWhiteSpace(f.Binding)))
            if (!probe.FolderMappable(teamId, f.Binding))
                items.Add(new ReadyItem(PathToMap, f.Binding, $"what uses the folder {f.Binding} cannot reach it",
                    f.SourcePath.Length > 0 ? $"map the folder {f.Binding} (it was {f.SourcePath}) to a folder on this computer" : $"map the folder {f.Binding} to a folder on this computer"));
        foreach (var p in needs.Programs)
        {
            var name = p.Name.Length > 0 ? p.Name : p.Program;
            if (ProgramWaiting.Text(ProgramWaiting.Missing(p, probe)) is { } waiting)
                items.Add(new ReadyItem(ProgramWaitingKind, name, Capital(waiting),
                    "install what it waits for; it keeps its approval and runs once that is on this computer"));
        }
        return items;
    }

    /// <summary>The checklist as <c>teams.readyChecklist</c> answers it: <c>{items: [{kind, name, fails, fix}]}</c>.</summary>
    public static JsonObject ToJson(IReadOnlyList<ReadyItem> items) => new() { ["items"] = new JsonArray([.. items.Select(i => (JsonNode)i.ToJson())]) };

    private static string Capital(string text) => text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];
}
