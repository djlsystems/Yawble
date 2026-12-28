using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Yawble.Core.Integrations;
using Yawble.Core.Storage;

namespace Yawble.Core.Teams;

/// <summary>One rule of an integration as the setup carries it: the pattern, what happens (allow, ask or deny) and the layer it was in (the team's own row or a row for all teams).</summary>
public sealed record SetupRule(string Pattern, string Decision, bool AllTeams = false);

/// <summary>One field of a Connection or one variable of an MCP server. <see cref="Open"/>: a non-secret value was left out because it looked like a secret (the field needs a value on the new computer).</summary>
public sealed record SetupField(string Key, string Label, bool Secret, string? Value, bool Open);

/// <summary>One action of an API (a row of its action list), as discovery stored it.</summary>
public sealed record SetupAction(string Path, string? Summary, string Method, string Route, string? Tag, JsonObject Params, string Class, string Scopes);

/// <summary>A mailbox's send policy for the team: what <c>SetSendPolicy</c> takes.</summary>
public sealed record SetupSendPolicy(string Mode, IReadOnlyList<string> Recipients, int DailyCap, int RunCap, long MaxAttachmentBytes);

/// <summary>
/// One entry of <c>setup.json</c>. <see cref="NotCreated"/> is set when the entry must not be made on the new computer (a secret in its address,
/// hidden characters, over a limit, an unknown kind): then only its name and the reason are meaningful. Never holds a secret value.
/// </summary>
public sealed record SetupEntry(string Key, string Type, string Name, string? NotCreated)
{
    public string Note { get; init; } = "";
    /// <summary>The parts that had something taken out because it looked like a secret ("address", "args", "label", "note").</summary>
    public IReadOnlyList<string> Hidden { get; init; } = [];
    /// <summary>The key of the Connection entry this one uses.</summary>
    public string? Connection { get; init; }
    // Connection
    public string? ConnectionKind { get; init; }
    public IReadOnlyList<SetupField> Fields { get; init; } = [];
    // API and website
    public string? BaseUrl { get; init; }
    public string? DocsUrl { get; init; }
    public string? SpecUrl { get; init; }
    public string? Title { get; init; }
    public JsonObject? Auth { get; init; }
    public IReadOnlyList<SetupAction> Actions { get; init; } = [];
    // MCP server
    public string? Transport { get; init; }
    public string? Command { get; init; }
    public IReadOnlyList<string> Args { get; init; } = [];
    public string? Url { get; init; }
    public string? AuthType { get; init; }
    public string? AuthHeader { get; init; }
    public IReadOnlyList<SetupField> Env { get; init; } = [];
    // API, website and mailbox
    private readonly IReadOnlyList<string>? _calls;
    /// <summary>
    /// The names that lead the team's scripts to this entry on the old computer; empty when another entry has every name it could be called by. An
    /// entry that says nothing (an older package) is called by its name.
    /// </summary>
    public IReadOnlyList<string> Calls { get => _calls ?? [Name]; init => _calls = value; }
    /// <summary>The names that lead to this entry only when the script writes the kind with them ("email:Twilio"); without it they mean another entry. None is in <see cref="Calls"/>.</summary>
    public IReadOnlyList<string> KindCalls { get; init; } = [];
    // Mailbox
    public SetupSendPolicy? SendPolicy { get; init; }
    // API, website, MCP server, CLI: the team's effective rules
    public IReadOnlyList<SetupRule> Rules { get; init; } = [];
    /// <summary>How many rules were left out (a pattern that held a secret or could not be saved as written).</summary>
    public int RulesLeftOut { get; init; }
    /// <summary>True when an <c>ask</c> or <c>deny</c> row (or a row of an unknown decision) was left out: what it asked about or refused is no longer decided by it.</summary>
    public bool StrictRulesLeftOut { get; init; }
    /// <summary>The names of the non-secret fields whose value was left out, in order.</summary>
    public IReadOnlyList<string> OpenFields => [.. Fields.Where(f => f.Open).Select(f => f.Key), .. Env.Where(f => f.Open).Select(f => f.Key)];
}

/// <summary>An entry that did not fit (beyond the entry limit, or the file's size), by name, reason and kind (<c>connection</c> when the file names none or an unknown one).</summary>
public sealed record SetupSkipped(string Name, string Why, string Type = TeamLinks.Connection);

/// <summary>A name the team's scripts are refused by on the old computer, because the entry it stood for is gone; <paramref name="Kind"/> is <c>api</c> or <c>email</c>. <paramref name="KindOnly"/>: only the name written with its kind is refused.</summary>
public sealed record SetupRefusedName(string Kind, string Name, bool KindOnly = false);

/// <summary>What <c>setup.json</c> holds, read back.</summary>
public sealed record SetupData(IReadOnlyList<SetupEntry> Entries, IReadOnlyList<SetupSkipped> Skipped)
{
    /// <summary>The names that lead to no entry and must not fall to another one of that name.</summary>
    public IReadOnlyList<SetupRefusedName> Refused { get; init; } = [];

    public static readonly SetupData Empty = new([], []);
}

/// <summary>
/// A non-secret value the cleaning dropped, by name only (the value is read again when it is to be sealed). <paramref name="Kind"/> is
/// <see cref="SecretItem.ConnectionKind"/> (<paramref name="Name"/> is a Connection, <paramref name="Field"/> its field) or
/// <see cref="SecretItem.McpEnvKind"/> (an MCP server and its variable): the two may share a name.
/// </summary>
public sealed record SetupDropped(string Kind, string Name, string Field);

/// <summary>What <see cref="TeamLinkSetup.Collect"/> made: the exact bytes of <c>setup.json</c>, how many entries it lists, and the dropped values by name.</summary>
public sealed record SetupFile(byte[] Bytes, int Entries, IReadOnlyList<SetupDropped> Dropped)
{
    /// <summary>The names of the entries whose settings are in the file (an entry that could not be put in is listed there without them).</summary>
    public IReadOnlyList<string> Names { get; init; } = [];
}

/// <summary>A <c>setup.json</c> that cannot be used at all (not JSON, not the expected shape, over the file limit).</summary>
public sealed class SetupRefusal(string message) : Exception(message);

/// <summary>
/// <c>setup.json</c>: what a move that creates needs to make the team's Connections and integrations on the new computer (the manifest's
/// <c>links</c> only describes them, to show and to match). It is read from the database only: no credential store is opened, nothing is
/// started and no address is called. Every text passes <see cref="TeamLinkClean"/>; a secret never reaches the file, and a value that
/// looked like one is dropped and its field named. The reader checks everything again, since the file is not trusted.
/// </summary>
public static class TeamLinkSetup
{
    public const string EntryName = "setup.json";
    public const int Version = 1;

    public const int MaxEntries = 200, MaxActions = 2000, MaxEntryBytes = 1024 * 1024, MaxFileBytes = 8 * 1024 * 1024;
    public const int MaxFields = 50, MaxArgs = 500, MaxRules = 2000, MaxName = 100, MaxPattern = 200, MaxNote = 500, MaxText = 2000, MaxSkipped = 200, MaxCalls = 50, MaxRefused = 200;
    public const int MaxRecipients = IntegrationService.MaxAllowedRecipients;

    public const string HiddenCharactersWhy = "its text holds hidden characters; add it by hand";
    public const string SecretInAddressWhy = "part of its address was a secret; add it by hand";
    public const string SecretInCommandWhy = "part of its command was a secret; add it by hand";

    private static readonly string[] Types = [TeamLinks.Connection, TeamLinks.Cli, TeamLinks.Mcp, TeamLinks.Api, TeamLinks.Website, TeamLinks.Email];
    private static readonly string[] ConnectionKinds = ["secret", "oauth", "website", "email"];
    private static readonly string[] AuthTypes = ["none", "bearer", "header", "oauth"];

    // ------------------------------------------------------------------ hidden characters

    private static readonly HashSet<int> InvisibleLetters = [0x3164, 0x115F, 0x1160, 0x2800, 0x034F, 0x17B4, 0x17B5, 0xFFA0];

    /// <summary>
    /// True when the text holds a control character (Cc, Zl, Zp) or a format character such as a bidirectional override or a zero-width one (Cf).
    /// </summary>
    public static bool HasHiddenCharacters(string? text)
    {
        if (text is null) return false;
        foreach (var r in text.EnumerateRunes())
            if (Rune.GetUnicodeCategory(r) is UnicodeCategory.Control or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator or UnicodeCategory.Format) return true;
        return false;
    }

    /// <summary>True when no character of the text can be seen: only white space and characters such as U+3164, U+2800 or variation selectors.</summary>
    public static bool ShowsNothing(string? text)
    {
        foreach (var r in (text ?? "").EnumerateRunes())
        {
            if (Rune.IsWhiteSpace(r) || InvisibleLetters.Contains(r.Value) || r.Value is >= 0xFE00 and <= 0xFE0F or >= 0xE0100 and <= 0xE01EF) continue;
            if (Rune.GetUnicodeCategory(r) is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.SpaceSeparator or UnicodeCategory.NonSpacingMark) continue;
            return false;
        }
        return true;
    }

    /// <summary>Why a name, address or command is not created because of its characters, or null.</summary>
    private static string? NotShown(params string?[] texts) =>
        texts.Any(t => HasHiddenCharacters(t)) ? HiddenCharactersWhy : null;

    // ------------------------------------------------------------------ writing

    /// <summary>The team's entries as <c>setup.json</c>: exact bytes, entry count, and the dropped values by field name.</summary>
    public static SetupFile Collect(SqliteConnection c, long teamId)
    {
        var dropped = new List<SetupDropped>();
        var skipped = new List<SetupSkipped>();
        var entries = new List<JsonObject>();
        var total = 0;
        var aliases = AliasRows(c, teamId);
        var packed = new HashSet<(string Kind, long Id)>();
        foreach (var link in TeamLinks.Collect(c, teamId))
        {
            var id = TeamLinks.IdOf(link.Key);
            if (entries.Count >= MaxEntries) { Skip(skipped, link.Name, "more than " + MaxEntries + " entries", link.Type); continue; }
            var entry = Build(c, teamId, link.Type, id, link.Key, dropped);
            if (entry is null) entry = Stub(link.Key, link.Type, link.Name, "it is no longer here", new JsonObject { ["calls"] = new JsonArray() });
            else if (TeamMoveCreated.AliasKind(link.Type) is { } kind)
            {
                WithCalls(c, aliases, kind, link.Type, id, entry, skipped);
                packed.Add((kind, id));
            }
            var size = Encoding.UTF8.GetByteCount(entry.ToJsonString());
            if (size > MaxEntryBytes) entry = Stub(link.Key, link.Type, entry["name"]?.GetValue<string>() ?? link.Name, "it is larger than 1 MiB", entry);
            else if (total + size > MaxFileBytes - 64 * 1024) entry = Stub(link.Key, link.Type, entry["name"]?.GetValue<string>() ?? link.Name, "the file would be larger than 8 MiB", entry);
            total += Encoding.UTF8.GetByteCount(entry.ToJsonString());
            entries.Add(entry);
        }
        var root = new JsonObject
        {
            ["version"] = Version,
            ["entries"] = new JsonArray(entries.Select(e => (JsonNode?)e).ToArray()),
            ["skipped"] = new JsonArray(skipped.Select(s => (JsonNode?)new JsonObject { ["name"] = s.Name, ["why"] = s.Why, ["type"] = s.Type }).ToArray()),
        };
        // A name whose entry was removed, or is not one the team can use, is refused here: the new computer must refuse it too.
        var refused = aliases.Where(a => (a.Removed || a.Target is not { } t || !packed.Contains((a.Kind, t))) && CanCarry(a.Alias)).Take(MaxRefused).ToList();
        if (refused.Count > 0) root["refused"] = new JsonArray(refused.Select(a =>
        {
            var o = new JsonObject { ["kind"] = a.Kind, ["name"] = a.Alias };
            if (a.KindOnly) o["kindOnly"] = true;
            return (JsonNode?)o;
        }).ToArray());
        return new SetupFile(Encoding.UTF8.GetBytes(root.ToJsonString()), entries.Count, dropped)
        {
            Names = [.. entries.Where(e => e["notCreated"] is null).Select(e => e["name"]?.GetValue<string>() ?? "")],
        };
    }

    /// <summary>
    /// The values of the fields <see cref="SetupFile.Dropped"/> names, read from the database again, as items to seal with the secrets: a Connection's
    /// field as kind <see cref="SecretItem.ConnectionKind"/>, an MCP server's variable as <see cref="SecretItem.McpEnvKind"/> (the server's name, the
    /// variable's name). A value that is empty or no longer there is left out. Only for a move that creates; the values are never written to a file.
    /// </summary>
    public static IReadOnlyList<SecretItem> DroppedItems(SqliteConnection c, IReadOnlyList<SetupDropped> dropped)
    {
        var items = new List<SecretItem>();
        foreach (var d in dropped)
        {
            var sql = d.Kind == SecretItem.McpEnvKind ? "SELECT env FROM mcp_servers WHERE name = $n;" : "SELECT fields FROM connections WHERE name = $n;";
            var json = c.Query(sql, r => r.GetString(0), ("$n", d.Name)).FirstOrDefault();
            if (json is null) continue;
            var keyName = d.Kind == SecretItem.McpEnvKind ? "name" : "key";
            var value = ParseArray(json).OfType<JsonObject>().FirstOrDefault(f => Str(f, keyName) == d.Field) is { } field ? Str(field, "value") : "";
            if (value.Length > 0) items.Add(new SecretItem(d.Kind, d.Name, d.Field, value));
        }
        return items;
    }

    private sealed record AliasOf(string Alias, string Kind, long? Target, bool Removed, bool KindOnly);

    private static List<AliasOf> AliasRows(SqliteConnection c, long teamId) => !Has(c, "integration_aliases") ? []
        : [.. c.Query("SELECT alias, kind, target_id, removed, kind_only FROM integration_aliases WHERE team_id = $t ORDER BY id;",
            r => new AliasOf(r.GetString(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetInt64(2), r.GetInt64(3) == 1, r.GetInt64(4) == 1), ("$t", teamId))];

    /// <summary>
    /// Writes under which name an API, website or mailbox is created, and in <c>calls</c> every name that leads this team's scripts to it: its aliases,
    /// and its own name unless an alias has that name for something else (an alias wins). When only an API's alias has a mailbox's own name, a script
    /// that writes it without a kind gets the API, and "email:" still leads to the mailbox: the name goes into <c>kindCalls</c>, as an alias that is
    /// kind_only does. <c>kindCalls</c> is left out when it is empty.
    /// It is created under its first alias, the name it had before a move changed it. An alias that is only its own name with a number is a name another
    /// computer gave it: then its own name stays.
    /// </summary>
    private static void WithCalls(SqliteConnection c, List<AliasOf> rows, string kind, string type, long id, JsonObject entry, List<SetupSkipped> skipped)
    {
        var own = c.Query($"SELECT name FROM {(kind == "email" ? "email_integrations" : "apis")} WHERE id = $i;", r => r.GetString(0), ("$i", id)).FirstOrDefault() ?? "";
        var mine = rows.Where(r => r.Kind == kind && !r.Removed && r.Target == id).ToList();
        var aliases = mine.Select(r => r.Alias).ToList();
        var sameName = rows.Where(r => NameKey(r.Alias) == NameKey(own)).ToList();
        var another = sameName.Any(r => r.Kind == kind && (r.Removed || r.Target != id));   // the name with its kind leads elsewhere, or is refused
        var anApis = kind == "email" && sameName.Any(r => r.Kind == "api" && !r.KindOnly);
        var covered = another || anApis;

        if (aliases.FirstOrDefault(a => covered || !TeamLinkCreate.IsNumbered(type, own, a)) is { } name)
        {
            var hidden = new HashSet<string>(StringComparer.Ordinal);
            if (HasHiddenCharacters(name) || ShowsNothing(name)) entry["notCreated"] ??= HiddenCharactersWhy;
            entry["name"] = CleanName(name, hidden);
            if (hidden.Count > 0)
            {
                var all = (entry["hidden"] as JsonArray ?? []).Select(n => n?.GetValue<string>() ?? "").Concat(hidden).Where(h => h.Length > 0).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);
                entry["hidden"] = new JsonArray(all.Select(h => (JsonNode?)h).ToArray());
            }
        }

        // A name in both lists is a plain one; the limit is for the two together.
        IEnumerable<(string Name, bool KindOnly)> names = [.. mine.Where(r => !r.KindOnly).Select(r => (r.Alias, false)), .. covered ? [] : new[] { (own, false) },
            .. mine.Where(r => r.KindOnly).Select(r => (r.Alias, true)), .. anApis && !another ? new[] { (own, true) } : []];
        var calls = names.DistinctBy(n => NameKey(n.Name)).Where(n => CanCarry(n.Name)).Take(MaxCalls).ToList();
        entry["calls"] = new JsonArray(calls.Where(n => !n.KindOnly).Select(n => (JsonNode?)n.Name).ToArray());
        if (calls.Any(n => n.KindOnly)) entry["kindCalls"] = new JsonArray(calls.Where(n => n.KindOnly).Select(n => (JsonNode?)n.Name).ToArray());
        if (entry["notCreated"] is not null) return;
        foreach (var lost in aliases.Where(a => !calls.Any(n => NameKey(n.Name) == NameKey(a)) && NameKey(CleanName(a, new HashSet<string>())) != NameKey(entry["name"]!.GetValue<string>())))
            Skip(skipped, lost, "scripts cannot call \"" + entry["name"] + "\" by this name there", type);
    }

    /// <summary>A name as the alias table compares it: upper and lower case are the same for the letters A to Z only.</summary>
    internal static string NameKey(string name) => string.Create(name.Length, name, static (to, from) =>
    {
        for (var i = 0; i < to.Length; i++) to[i] = char.IsAsciiLetterUpper(from[i]) ? (char)(from[i] | 0x20) : from[i];
    });

    /// <summary>Whether a name of the scripts can go into the file as it is: it can be seen, it is not too long, and the cleaning leaves it as it was.</summary>
    private static bool CanCarry(string name) => name.Length <= MaxName && name.Trim() == name && !ShowsNothing(name) && PlainText(name);

    private static void Skip(List<SetupSkipped> list, string name, string why, string type = TeamLinks.Connection)
    {
        if (list.Count < MaxSkipped) list.Add(new SetupSkipped(TeamLinkClean.Cut(TeamLinkClean.Text(name, new HashSet<string>(), "label"), MaxName), why, Types.Contains(type) ? type : TeamLinks.Connection));
    }

    /// <summary>
    /// An entry that is not created. It keeps the <c>calls</c> and <c>kindCalls</c> of <paramref name="entry"/>: without them it would count as called by
    /// its name, which may be another entry's.
    /// </summary>
    private static JsonObject Stub(string key, string type, string name, string why, JsonObject entry)
    {
        var o = new JsonObject { ["key"] = key, ["type"] = type, ["name"] = name, ["notCreated"] = why };
        if (TeamMoveCreated.AliasKind(type) is null) return o;
        foreach (var list in new[] { "calls", "kindCalls" })
            if (entry[list] is { } names) o[list] = names.DeepClone();
        return o;
    }

    private static JsonObject? Build(SqliteConnection c, long teamId, string type, long id, string key, List<SetupDropped> dropped) => type switch
    {
        TeamLinks.Connection => BuildConnection(c, id, key, dropped),
        TeamLinks.Cli => BuildCli(c, teamId, id, key),
        TeamLinks.Mcp => BuildMcp(c, teamId, id, key, dropped),
        TeamLinks.Api or TeamLinks.Website => BuildApi(c, teamId, id, key, type),
        TeamLinks.Email => BuildEmail(c, teamId, id, key),
        _ => null,
    };

    private static bool Has(SqliteConnection c, string table) =>
        c.ScalarLong("SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name = $n;", ("$n", table)) > 0;

    private static string CleanName(string name, ISet<string> hidden) => TeamLinkClean.Cut(TeamLinkClean.Text(name, hidden, "label"), MaxName);

    private static string CleanNote(string? note, ISet<string> hidden) => TeamLinkClean.Cut(TeamLinkClean.Text(note ?? "", hidden, "note"), MaxNote);

    private static JsonObject Header(string key, string type, string name, string? notCreated, ISet<string> hidden, string? note)
    {
        var o = new JsonObject { ["key"] = key, ["type"] = type, ["name"] = name };
        if (notCreated is not null) o["notCreated"] = notCreated;
        if (note is { Length: > 0 }) o["note"] = note;
        if (hidden.Count > 0) o["hidden"] = new JsonArray(hidden.Order(StringComparer.Ordinal).Select(h => (JsonNode?)h).ToArray());
        return o;
    }

    /// <summary>A value of a field that is not a secret: kept when the cleaning leaves it as it was, else dropped (and the field is open).</summary>
    private static (string? Value, bool Open) KeepValue(string key, string value)
    {
        if (value.Length == 0) return (value, false);
        var one = new HashSet<string>(StringComparer.Ordinal);
        var clean = TeamLinkClean.Text(value, one, "label");
        if (one.Count > 0 || clean != value || TeamLinkClean.TokenLike(value) || TeamLinkClean.SecretName(key) || HasHiddenCharacters(value) || value.Length > MaxText) return (null, true);
        return (value, false);
    }

    private static JsonArray FieldsJson(IEnumerable<SetupField> fields) => new(fields.Select(f =>
    {
        var o = new JsonObject { ["key"] = f.Key, ["label"] = f.Label, ["secret"] = f.Secret };
        if (f.Value is not null) o["value"] = f.Value;
        if (f.Open) o["open"] = true;
        return (JsonNode?)o;
    }).ToArray());

    private static JsonObject? BuildConnection(SqliteConnection c, long id, string key, List<SetupDropped> dropped)
    {
        var row = c.Query("SELECT name, kind, fields, setup_note FROM connections WHERE id = $i;", r => (Name: r.GetString(0), Kind: r.GetString(1), Fields: r.GetString(2), Note: r.GetString(3)), ("$i", id)).FirstOrDefault();
        if (row.Name is null) return null;
        var hidden = new HashSet<string>(StringComparer.Ordinal);
        var name = CleanName(row.Name, hidden);
        var why = NotShown(row.Name) ?? (ShowsNothing(row.Name) ? HiddenCharactersWhy : null) ?? (ConnectionKinds.Contains(row.Kind) ? null : "its kind is not known here");
        var fields = new List<SetupField>();
        foreach (var f in ParseArray(row.Fields).OfType<JsonObject>().Take(MaxFields))
        {
            var fkey = Str(f, "key");
            var secret = f["secret"] is JsonValue sv && sv.TryGetValue<bool>(out var b) && b;
            var label = TeamLinkClean.Cut(TeamLinkClean.Text(Str(f, "label"), hidden, "label"), 80);
            if (fkey.Length == 0 || HasHiddenCharacters(fkey)) continue;
            if (secret) { fields.Add(new SetupField(fkey, label, true, null, false)); continue; }
            var (value, open) = KeepValue(fkey, Str(f, "value"));
            if (open) dropped.Add(new SetupDropped(SecretItem.ConnectionKind, row.Name, fkey));
            fields.Add(new SetupField(fkey, label, false, value, open));
        }
        var o = Header(key, TeamLinks.Connection, name, why, hidden, CleanNote(row.Note, hidden));
        if (why is not null) return o;
        o["kind"] = row.Kind;
        o["fields"] = FieldsJson(fields);
        return o;
    }

    private static JsonObject? BuildCli(SqliteConnection c, long teamId, long id, string key)
    {
        var name = c.Query("SELECT name FROM integrations WHERE id = $i;", r => r.GetString(0), ("$i", id)).FirstOrDefault();
        if (name is null) return null;
        var hidden = new HashSet<string>(StringComparer.Ordinal);
        var why = NotShown(name) ?? (ShowsNothing(name) ? HiddenCharactersWhy : null);
        var o = Header(key, TeamLinks.Cli, CleanName(name, hidden), why, hidden, null);
        if (why is not null) return o;
        AddRules(o, c, TeamLinks.Cli, "integration_rules", "integration_id", id, teamId);
        return o;
    }

    private static JsonObject? BuildMcp(SqliteConnection c, long teamId, long id, string key, List<SetupDropped> dropped)
    {
        var row = c.Query("SELECT name, command, args, transport, url, auth, env, connection_id, setup_note FROM mcp_servers WHERE id = $i;",
            r => (Name: r.GetString(0), Command: r.GetString(1), Args: r.GetString(2), Transport: r.GetString(3), Url: r.IsDBNull(4) ? null : r.GetString(4), Auth: r.IsDBNull(5) ? null : r.GetString(5),
                Env: r.GetString(6), Conn: r.IsDBNull(7) ? (long?)null : r.GetInt64(7), Note: r.GetString(8)), ("$i", id)).FirstOrDefault();
        if (row.Name is null) return null;
        var hidden = new HashSet<string>(StringComparer.Ordinal);
        var args = ParseArray(row.Args).Select(n => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : n?.ToJsonString() ?? "").ToList();
        var remote = row.Transport == "http";
        string? why = NotShown([row.Name, row.Command, row.Url, .. args]) ?? (ShowsNothing(row.Name) ? HiddenCharactersWhy : null);
        var o = Header(key, TeamLinks.Mcp, CleanName(row.Name, hidden), why, hidden, null);
        if (why is not null) return o;
        o["transport"] = remote ? "http" : "stdio";
        var parts = new HashSet<string>(StringComparer.Ordinal);
        if (remote)
        {
            var url = TeamLinkClean.Url(row.Url ?? "", parts, "address");
            if (parts.Count > 0) return WithWhy(o, SecretInAddressWhy);
            if (!IsHttpUrl(url, userInfoAllowed: false)) return WithWhy(o, "its address is not a web address");
            o["url"] = url;
        }
        else
        {
            var command = TeamLinkClean.Text(row.Command, parts, "args");
            var cleanArgs = TeamLinkClean.Args(args, parts);
            if (parts.Count > 0 || command != row.Command) return WithWhy(o, SecretInCommandWhy);
            if (command.Length == 0) return WithWhy(o, "it has no command");
            o["command"] = command;
            o["args"] = new JsonArray(cleanArgs.Take(MaxArgs).Select(a => (JsonNode?)a).ToArray());
        }
        var auth = ParseObject(row.Auth);
        var authType = Str(auth, "type");
        o["authType"] = AuthTypes.Contains(authType) ? authType : "none";
        if (Str(auth, "header") is { Length: > 0 } header && !HasHiddenCharacters(header) && TeamLinkClean.Text(header, new HashSet<string>(), "label") == header) o["authHeader"] = header;
        var env = new List<SetupField>();
        foreach (var e in ParseArray(row.Env).OfType<JsonObject>().Take(MaxFields))
        {
            var name = Str(e, "name");
            if (name.Length == 0 || HasHiddenCharacters(name)) continue;
            // Only a variable the row flags as secret is one (its value is a field of the server's Connection); a plain one whose name looks secret
            // goes through KeepValue: open, non-secret, its value carried as mcpEnv.
            var secret = e["secret"] is JsonValue sv && sv.TryGetValue<bool>(out var b) && b;
            if (secret) { env.Add(new SetupField(name, name, true, null, false)); continue; }
            var (value, open) = KeepValue(name, Str(e, "value"));
            if (open) dropped.Add(new SetupDropped(SecretItem.McpEnvKind, row.Name, name));
            env.Add(new SetupField(name, name, false, value, open));
        }
        o["env"] = FieldsJson(env);
        if (row.Conn is { } cid) o["connection"] = "connection:" + cid.ToString(CultureInfo.InvariantCulture);
        AddRules(o, c, TeamLinks.Mcp, "mcp_rules", "server_id", id, teamId);
        return o;
    }

    private static JsonObject WithWhy(JsonObject o, string why)
    {
        o["notCreated"] = why;
        return o;
    }

    private static JsonObject? BuildApi(SqliteConnection c, long teamId, long id, string key, string type)
    {
        var row = c.Query("SELECT name, base_url, docs_url, spec_url, title, connection_id, auth, setup_note FROM apis WHERE id = $i;",
            r => (Name: r.GetString(0), Base: r.GetString(1), Docs: r.IsDBNull(2) ? null : r.GetString(2), Spec: r.IsDBNull(3) ? null : r.GetString(3), Title: r.IsDBNull(4) ? null : r.GetString(4),
                Conn: r.IsDBNull(5) ? (long?)null : r.GetInt64(5), Auth: r.IsDBNull(6) ? null : r.GetString(6), Note: r.GetString(7)), ("$i", id)).FirstOrDefault();
        if (row.Name is null) return null;
        var hidden = new HashSet<string>(StringComparer.Ordinal);
        var why = NotShown(row.Name, row.Base) ?? (ShowsNothing(row.Name) ? HiddenCharactersWhy : null);
        var o = Header(key, type, CleanName(row.Name, hidden), why, hidden, CleanNote(row.Note, hidden));
        if (why is not null) return o;
        var parts = new HashSet<string>(StringComparer.Ordinal);
        var baseUrl = TeamLinkClean.Url(row.Base, parts, "address");
        if (parts.Count > 0) return WithWhy(o, SecretInAddressWhy);
        if (!IsHttpUrl(baseUrl, userInfoAllowed: false)) return WithWhy(o, "its address is not a web address");
        o["baseUrl"] = baseUrl;
        foreach (var (field, text) in new[] { ("docsUrl", row.Docs), ("specUrl", row.Spec) })
        {
            var p = new HashSet<string>(StringComparer.Ordinal);
            var clean = TeamLinkClean.Url(text ?? "", p, "address");
            if (text is { Length: > 0 } && p.Count == 0 && IsHttpUrl(clean, false) && !HasHiddenCharacters(text)) o[field] = clean;
            else if (p.Count > 0) hidden.Add("address");
        }
        if (row.Title is { Length: > 0 } title && !HasHiddenCharacters(title)) o["title"] = TeamLinkClean.Cut(TeamLinkClean.Text(title, hidden, "label"), MaxName);
        if (ParseObject(row.Auth) is { } auth) o["auth"] = CleanAuth(auth, hidden);
        if (row.Conn is { } cid) o["connection"] = "connection:" + cid.ToString(CultureInfo.InvariantCulture);

        var count = c.ScalarLong("SELECT count(*) FROM api_commands WHERE api_id = $a AND gone = 0;", ("$a", id));
        if (count > MaxActions) return WithWhy(o, "it has more than " + MaxActions.ToString(CultureInfo.InvariantCulture) + " actions");
        var actions = new JsonArray();
        var schemas = new TeamLinkSchema();
        long written = 0;
        foreach (var a in c.Query("SELECT path, summary, method, route, tag, params, class, scopes FROM api_commands WHERE api_id = $a AND gone = 0 ORDER BY path;",
            r => (Path: r.GetString(0), Summary: r.IsDBNull(1) ? null : r.GetString(1), Method: r.GetString(2), Route: r.GetString(3), Tag: r.IsDBNull(4) ? null : r.GetString(4),
                Params: r.GetString(5), Class: r.GetString(6), Scopes: r.IsDBNull(7) ? "" : r.GetString(7)), ("$a", id)))
        {
            if (HasHiddenCharacters(a.Path) || HasHiddenCharacters(a.Route) || HasHiddenCharacters(a.Method)) { hidden.Add("label"); continue; }
            // An id, route or parameter name cannot be cleaned: a changed one would call something else. With a secret in it the action is left out.
            var schema = schemas.Params(ParseObject(a.Params) ?? new JsonObject { ["type"] = "object" }, out var changed);
            if (schema is null || new[] { a.Path, a.Method, a.Route, a.Scopes }.Any(schemas.NameHoldsSecret)) { hidden.Add("label"); continue; }
            if (changed) hidden.Add("label");
            var one = new JsonObject { ["path"] = a.Path, ["method"] = a.Method, ["route"] = a.Route, ["class"] = a.Class };
            if (a.Summary is { Length: > 0 }) one["summary"] = TeamLinkClean.Cut(TeamLinkClean.Text(a.Summary, hidden, "label"), MaxText);
            if (a.Tag is { Length: > 0 }) one["tag"] = TeamLinkClean.Cut(TeamLinkClean.Text(a.Tag, hidden, "label"), MaxName);
            one["params"] = schema;
            if (a.Scopes.Length > 0 && !HasHiddenCharacters(a.Scopes)) one["scopes"] = a.Scopes;
            actions.Add(one);
            // Over the limit already, so the entry is not created: the other actions need no reading.
            written += Encoding.UTF8.GetByteCount(one.ToJsonString());
            if (written > MaxEntryBytes) break;
        }
        o["actions"] = actions;
        // hidden may have grown while the actions were read
        if (hidden.Count > 0) o["hidden"] = new JsonArray(hidden.Order(StringComparer.Ordinal).Select(h => (JsonNode?)h).ToArray());
        AddRules(o, c, type, "api_rules", "api_id", id, teamId);
        return o;
    }

    private static JsonObject CleanAuth(JsonObject auth, ISet<string> hidden)
    {
        var o = new JsonObject();
        foreach (var (k, v) in auth)
        {
            if (k == IntegrationService.PathParamsKey)
            {
                if (v is JsonObject pp) { if (CleanPathParams(pp, hidden) is { } kept) o[k] = kept; }
                else if (v is not null) hidden.Add("label");
            }
            else if (v is JsonValue value && value.TryGetValue<string>(out var s))
            {
                var one = new HashSet<string>(StringComparer.Ordinal);
                var clean = s.Contains("://") ? TeamLinkClean.Url(s, one, "address") : TeamLinkClean.Text(s, one, "label");
                // The sign-in addresses of an OAuth 2 description ("tokenUrl" is an address, not a token) are named like a secret but hold only a cleaned address.
                var address = k is "authorizeUrl" or "tokenUrl" or "openIdConnectUrl" && s.Contains("://");
                if (one.Count > 0 || clean != s || HasHiddenCharacters(s) || (!address && TeamLinkClean.SecretName(k))) { hidden.Add("label"); continue; }
                o[k] = s;
            }
            else if (v is JsonArray list && list.All(n => n is JsonValue x && x.TryGetValue<string>(out _)))
            {
                var keep = list.Select(n => n!.GetValue<string>()).Where(s => !HasHiddenCharacters(s) && TeamLinkClean.Text(s, new HashSet<string>(), "label") == s).ToList();
                if (keep.Count != list.Count) hidden.Add("label");
                o[k] = new JsonArray(keep.Select(s => (JsonNode?)s).ToArray());
            }
            else if (k == "scopes" && v is JsonObject scopes)
            {
                // an OAuth 2 sign-in's scopes: scope name to its description, both plain text
                var keptScopes = new JsonObject();
                foreach (var (name, d) in scopes)
                {
                    if (d is JsonValue dv && dv.TryGetValue<string>(out var text) && PlainText(name) && PlainText(text)) keptScopes[name] = text;
                    else hidden.Add("label");
                }
                o[k] = keptScopes;
            }
            else if (v is JsonValue other && !other.TryGetValue<string>(out _)) o[k] = v.DeepClone();
        }
        return o;
    }

    private static bool PlainText(string s) => !HasHiddenCharacters(s) && TeamLinkClean.Text(s, new HashSet<string>(StringComparer.Ordinal), "label") == s;

    /// <summary>
    /// The path parameters an API fills from its Connection, by the rule of the sign-in dialog (one place: <c>IntegrationService.PathParamEntry</c>) and no hidden
    /// characters or text the cleaning would change. The parameter's name is a name, not a value: it is not tested as a secret name. A bad entry is left out
    /// (<paramref name="hidden"/> gets "label" when given); null when none is left.
    /// </summary>
    private static JsonObject? CleanPathParams(JsonObject map, ISet<string>? hidden)
    {
        var clean = new JsonObject();
        foreach (var (param, value) in map)
        {
            if (IntegrationService.PathParamEntry(param, value, out var name, out var field) && PlainText(name) && PlainText(field)) clean[name] = field;
            else hidden?.Add("label");
        }
        return clean.Count == 0 ? null : clean;
    }

    /// <summary>The auth of a package entry as it comes, except that its path parameters go through the same rule as when written.</summary>
    private static JsonObject? ReadAuth(JsonObject? auth)
    {
        if (auth is null) return null;
        var o = new JsonObject();
        foreach (var (k, v) in auth)
        {
            if (k != IntegrationService.PathParamsKey) o[k] = v?.DeepClone();
            else if (v is JsonObject map && CleanPathParams(map, null) is { } kept) o[k] = kept;
        }
        return o;
    }

    private static JsonObject? BuildEmail(SqliteConnection c, long teamId, long id, string key)
    {
        var row = c.Query("SELECT name, connection_id, setup_note FROM email_integrations WHERE id = $i;",
            r => (Name: r.GetString(0), Conn: r.IsDBNull(1) ? (long?)null : r.GetInt64(1), Note: r.GetString(2)), ("$i", id)).FirstOrDefault();
        if (row.Name is null) return null;
        var hidden = new HashSet<string>(StringComparer.Ordinal);
        var why = NotShown(row.Name) ?? (ShowsNothing(row.Name) ? HiddenCharactersWhy : null);
        var o = Header(key, TeamLinks.Email, CleanName(row.Name, hidden), why, hidden, CleanNote(row.Note, hidden));
        if (why is not null) return o;
        if (row.Conn is { } cid) o["connection"] = "connection:" + cid.ToString(CultureInfo.InvariantCulture);
        if (Has(c, "email_send_policies"))
        {
            var policy = c.Query("SELECT mode, recipients, daily_cap, run_cap, max_attachment_bytes FROM email_send_policies WHERE email_id = $e AND team_id = $t;",
                r => (Mode: r.GetString(0), Recipients: r.GetString(1), Daily: r.GetInt64(2), Run: r.GetInt64(3), Bytes: r.GetInt64(4)), ("$e", id), ("$t", teamId)).FirstOrDefault();
            if (policy.Mode is not null)
            {
                var recipients = ParseArray(policy.Recipients).Select(n => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null).OfType<string>().ToList();
                var json = new JsonObject
                {
                    ["mode"] = policy.Mode,
                    ["recipients"] = new JsonArray(recipients.Select(r => (JsonNode?)r).ToArray()),
                    ["dailyCap"] = policy.Daily, ["runCap"] = policy.Run, ["maxAttachmentBytes"] = policy.Bytes,
                };
                if (ReadPolicy(json) is not null) o["sendPolicy"] = json;
                else hidden.Add("note");
            }
        }
        return o;
    }

    private static void AddRules(JsonObject o, SqliteConnection c, string type, string table, string link, long id, long teamId)
    {
        if (!Has(c, table)) { o["rules"] = new JsonArray(); return; }
        // Every row of the team, then every all-teams row of the entry, as they stand: the join is done on the new computer.
        var rows = c.Query($"SELECT team_id, pattern, decision FROM {table} WHERE {link} = $i AND (team_id = $t OR team_id IS NULL) ORDER BY team_id IS NULL, id;",
            r => new SetupRule(r.GetString(1), r.GetString(2), r.IsDBNull(0)), ("$i", id), ("$t", teamId));
        var kept = FitRules(rows, out var left, out var strict);
        o["rules"] = new JsonArray(kept.Select(r => (JsonNode?)new JsonObject { ["pattern"] = r.Pattern, ["decision"] = r.Decision, ["allTeams"] = r.AllTeams }).ToArray());
        if (left > 0) o["rulesLeftOut"] = left;
        if (strict) o["strictRulesLeftOut"] = true;
    }

    /// <summary>
    /// The rows that can be carried. An exact duplicate is dropped without being counted. A row that does not fit (<see cref="RuleFits"/>) is counted
    /// as left out. Over <see cref="MaxRules"/>, <c>allow</c> rows are left out first (the last ones first); an <c>ask</c> or <c>deny</c> row is
    /// left out only when the strict rows alone are still too many. <paramref name="strict"/> is true when an <c>ask</c>, a <c>deny</c> or a row
    /// of an unknown decision was left out for any reason.
    /// </summary>
    private static List<SetupRule> FitRules(IEnumerable<SetupRule> rows, out int left, out bool strict)
    {
        left = 0;
        strict = false;
        var seen = new HashSet<SetupRule>();
        var fit = new List<SetupRule>();
        var names = new TeamLinkSchema();
        foreach (var r in rows)
        {
            if (!seen.Add(r)) continue;
            if (RuleFits(r, names)) { fit.Add(r); continue; }
            left++;
            if (r.Decision != Decisions.Allow) strict = true;
        }
        for (var i = fit.Count - 1; i >= 0 && fit.Count > MaxRules; i--)
            if (fit[i].Decision == Decisions.Allow) { fit.RemoveAt(i); left++; }
        for (var i = fit.Count - 1; i >= 0 && fit.Count > MaxRules; i--)
        {
            fit.RemoveAt(i);
            left++;
            strict = true;
        }
        return fit;
    }

    /// <summary>
    /// A pattern that cleaning would change, that holds a secret, hidden characters or a line break, that is longer than a rule can be, or whose
    /// decision is not allow, ask or deny is left out whole: a cut or reworded pattern can allow more than the original did. A pattern of one word is
    /// the name of an action or a tool, read as those are (<see cref="TeamLinkSchema.NameHoldsSecret"/>): a long name made of words is no secret.
    /// </summary>
    private static bool RuleFits(SetupRule r, TeamLinkSchema names)
    {
        if (!Decisions.All.Contains(r.Decision)) return false;
        if (CliRules.Problem(r.Pattern, r.Decision) is not null || HasHiddenCharacters(r.Pattern)) return false;
        if (r.Pattern.Length > 0 && !r.Pattern.Any(char.IsWhiteSpace)) return !names.NameHoldsSecret(r.Pattern.TrimEnd('*'));
        var one = new HashSet<string>(StringComparer.Ordinal);
        return TeamLinkClean.Text(r.Pattern, one, "label") == r.Pattern && one.Count == 0;
    }

    private static bool IsHttpUrl(string text, bool userInfoAllowed)
    {
        if (!Uri.TryCreate(text, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https") || u.Host.Length == 0) return false;
        return userInfoAllowed || u.UserInfo.Length == 0;
    }

    // ------------------------------------------------------------------ reading

    /// <summary>
    /// Reads <c>setup.json</c> as it came in the package (untrusted). A file over 8 MiB, that is not JSON or is not the expected shape, is refused
    /// with <see cref="SetupRefusal"/>. An entry over a limit, with an unknown kind or with hidden characters is read as "not created" with its
    /// reason, never dropped silently. A name of the scripts that two entries of a kind claim is the first one's. Nothing is created here.
    /// </summary>
    public static SetupData Read(byte[] bytes)
    {
        if (bytes.Length > MaxFileBytes) throw new SetupRefusal("The settings in this file are larger than 8 MiB.");
        JsonObject root;
        try { root = JsonNode.Parse(bytes) as JsonObject ?? throw new SetupRefusal("The settings in this file cannot be read."); }
        catch (JsonException) { throw new SetupRefusal("The settings in this file cannot be read."); }
        if (root["version"] is not JsonValue v || !v.TryGetValue<int>(out var version) || version != Version) throw new SetupRefusal("The settings in this file are from a newer or unknown version.");
        if (root["entries"] is not JsonArray list) throw new SetupRefusal("The settings in this file cannot be read.");

        var entries = new List<SetupEntry>();
        var skipped = new List<SetupSkipped>();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        var claimed = new HashSet<(string Kind, string Name)>();   // the names of the scripts that already lead to an entry
        foreach (var node in list)
        {
            var name = node is JsonObject n0 ? Str(n0, "name") : "";
            if (node is not JsonObject o) { Skip(skipped, "(not an entry)", "it is not an entry"); continue; }
            if (entries.Count >= MaxEntries) { Skip(skipped, name, "more than " + MaxEntries + " entries", Str(o, "type")); continue; }
            var key = Str(o, "key");
            var type = Str(o, "type");
            if (!keys.Add(key) || key.Length == 0) { Skip(skipped, name, "its key is missing or used twice"); continue; }
            if (Encoding.UTF8.GetByteCount(o.ToJsonString()) > MaxEntryBytes) { entries.Add(new SetupEntry(key, type, CleanedForShow(name), "it is larger than 1 MiB")); continue; }
            var entry = ReadEntry(o, key, type, name, keys);
            if (TeamMoveCreated.AliasKind(type) is { } kind)
            {
                var calls = ReadCalls(o, entry.Name, kind, claimed);
                entry = entry with { Calls = [.. calls.Where(n => !n.KindOnly).Select(n => n.Name)], KindCalls = [.. calls.Where(n => n.KindOnly).Select(n => n.Name)] };
            }
            entries.Add(entry);
        }
        if (root["skipped"] is JsonArray more)
            foreach (var s in more.OfType<JsonObject>().Take(MaxSkipped)) Skip(skipped, Str(s, "name"), Str(s, "why"), Str(s, "type"));
        // A Connection a later entry points at must be in the file.
        var present = entries.Where(e => e.Type == TeamLinks.Connection).Select(e => e.Key).ToHashSet(StringComparer.Ordinal);
        entries = [.. entries.Select(e => e.Connection is not null && !present.Contains(e.Connection) ? e with { Connection = null } : e)];
        var refused = (root["refused"] as JsonArray ?? []).OfType<JsonObject>()
            .Select(r => new SetupRefusedName(Str(r, "kind"), Str(r, "name"), r["kindOnly"] is JsonValue kv && kv.TryGetValue<bool>(out var only) && only))
            .Where(r => r.Kind is "api" or "email" && CanCarry(r.Name) && claimed.Add((r.Kind, NameKey(r.Name)))).Take(MaxRefused).ToList();
        return new SetupData(entries, skipped) { Refused = refused };
    }

    /// <summary>
    /// The names that lead the scripts to an entry, each one no entry before it has, and whether only with their kind (<c>kindCalls</c>). A package
    /// without <c>calls</c> is an older one: the entry's name. What is no list, or no clean name, is left out: the entry is then called by fewer names,
    /// never by another entry's. The limit is for both lists together, and a name in both is one of <c>calls</c>.
    /// </summary>
    private static List<(string Name, bool KindOnly)> ReadCalls(JsonObject o, string name, string kind, HashSet<(string Kind, string Name)> claimed)
    {
        IEnumerable<string> List(string field) => (o[field] as JsonArray ?? []).Select(n => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : "").Where(CanCarry);
        var names = (o.ContainsKey("calls") ? List("calls") : [name]).Select(n => (Name: n, KindOnly: false)).Concat(List("kindCalls").Select(n => (Name: n, KindOnly: true)));
        return [.. names.Take(MaxCalls).Where(n => claimed.Add((kind, NameKey(n.Name))))];
    }

    private static string CleanedForShow(string name) => TeamLinkClean.Cut(TeamLinkClean.Text(name, new HashSet<string>(), "label"), MaxName);

    private static SetupEntry ReadEntry(JsonObject o, string key, string type, string rawName, HashSet<string> keys)
    {
        var name = CleanedForShow(rawName);
        if (!Types.Contains(type)) return new SetupEntry(key, type, name, "its kind is not known here");
        if (o["notCreated"] is JsonValue nc && nc.TryGetValue<string>(out var reason) && reason.Length > 0) return new SetupEntry(key, type, name, TeamLinkClean.Cut(reason, MaxText));
        // The target checks the characters again before any row is made.
        if (HasHiddenCharacters(rawName) || ShowsNothing(rawName)) return new SetupEntry(key, type, name, HiddenCharactersWhy);
        var hidden = (o["hidden"] as JsonArray ?? []).OfType<JsonValue>().Select(h => h.TryGetValue<string>(out var s) ? s : "").Where(s => s.Length > 0).Take(8).ToList();
        var entry = new SetupEntry(key, type, rawName.Trim(), null)
        {
            Note = Str(o, "note"), Hidden = hidden, Connection = Str(o, "connection") is { Length: > 0 } conn ? conn : null,
        };
        try
        {
            return type switch
            {
                TeamLinks.Connection => ReadConnection(o, entry),
                TeamLinks.Cli => entry with { Rules = ReadRules(o, out var left, out var strict), RulesLeftOut = left, StrictRulesLeftOut = strict },
                TeamLinks.Mcp => ReadMcp(o, entry),
                TeamLinks.Api or TeamLinks.Website => ReadApi(o, entry),
                _ => entry with { SendPolicy = o["sendPolicy"] is JsonObject p ? ReadPolicy(p) : null },
            };
        }
        catch (SetupRefusal e) { return new SetupEntry(key, type, name, e.Message); }
    }

    private static SetupEntry ReadConnection(JsonObject o, SetupEntry entry)
    {
        var kind = Str(o, "kind");
        if (!ConnectionKinds.Contains(kind)) throw new SetupRefusal("its kind is not known here");
        return entry with { ConnectionKind = kind, Fields = ReadFields(o["fields"]) };
    }

    private static IReadOnlyList<SetupField> ReadFields(JsonNode? node)
    {
        var fields = new List<SetupField>();
        foreach (var f in (node as JsonArray ?? []).OfType<JsonObject>().Take(MaxFields))
        {
            var key = Str(f, "key");
            if (key.Length == 0 || HasHiddenCharacters(key) || fields.Any(x => x.Key == key)) continue;
            var secret = f["secret"] is JsonValue sv && sv.TryGetValue<bool>(out var b) && b;
            var open = f["open"] is JsonValue ov && ov.TryGetValue<bool>(out var ob) && ob;
            string? value = null;
            if (!secret && f["value"] is JsonValue vv && vv.TryGetValue<string>(out var text))
            {
                // A value that is hidden or too long is not used: the field is open.
                if (HasHiddenCharacters(text) || text.Length > MaxText) open = true;
                else value = text;
            }
            fields.Add(new SetupField(key, TeamLinkClean.Cut(Str(f, "label"), 80), secret, secret ? null : value, open && !secret));
        }
        return fields;
    }

    private static IReadOnlyList<SetupRule> ReadRules(JsonObject o, out int left, out bool strict)
    {
        var carried = o["rulesLeftOut"] is JsonValue lv && lv.TryGetValue<int>(out var l) && l > 0 ? l : 0;
        var rows = (o["rules"] as JsonArray ?? []).OfType<JsonObject>()
            .Select(r => new SetupRule(Str(r, "pattern"), Str(r, "decision"), r["allTeams"] is JsonValue av && av.TryGetValue<bool>(out var all) && all));
        var rules = FitRules(rows, out left, out strict);
        left += carried;
        strict |= o["strictRulesLeftOut"] is JsonValue sv && sv.TryGetValue<bool>(out var s) && s;
        return rules;
    }

    private static SetupEntry ReadMcp(JsonObject o, SetupEntry entry)
    {
        var transport = Str(o, "transport");
        if (transport is not ("http" or "stdio")) throw new SetupRefusal("its kind of server is not known here");
        var e = entry with { Transport = transport, Rules = ReadRules(o, out var left, out var strict), RulesLeftOut = left, StrictRulesLeftOut = strict, Env = ReadFields(o["env"]) };
        var authType = Str(o, "authType");
        e = e with { AuthType = AuthTypes.Contains(authType) ? authType : "none", AuthHeader = Str(o, "authHeader") is { Length: > 0 } h && !HasHiddenCharacters(h) ? h : null };
        if (transport == "http")
        {
            var url = Str(o, "url");
            if (HasHiddenCharacters(url)) throw new SetupRefusal(HiddenCharactersWhy);
            if (!IsHttpUrl(url, userInfoAllowed: false)) throw new SetupRefusal("its address is not a web address");
            return e with { Url = url };
        }
        var command = Str(o, "command");
        var args = (o["args"] as JsonArray ?? []).Select(n => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : "").ToList();
        if (HasHiddenCharacters(command) || args.Any(a => HasHiddenCharacters(a))) throw new SetupRefusal(HiddenCharactersWhy);
        if (command.Trim().Length == 0) throw new SetupRefusal("it has no command");
        return e with { Command = command, Args = args };
    }

    private static SetupEntry ReadApi(JsonObject o, SetupEntry entry)
    {
        var baseUrl = Str(o, "baseUrl");
        if (HasHiddenCharacters(baseUrl)) throw new SetupRefusal(HiddenCharactersWhy);
        if (!IsHttpUrl(baseUrl, userInfoAllowed: false)) throw new SetupRefusal("its address is not a web address");
        string? Url(string field) => Str(o, field) is { Length: > 0 } u && !HasHiddenCharacters(u) && IsHttpUrl(u, false) ? u : null;
        var actionNodes = o["actions"] as JsonArray ?? [];
        if (actionNodes.Count > MaxActions) throw new SetupRefusal("it has more than " + MaxActions.ToString(CultureInfo.InvariantCulture) + " actions");
        var actions = new List<SetupAction>();
        foreach (var a in actionNodes.OfType<JsonObject>())
        {
            string path = Str(a, "path"), method = Str(a, "method"), route = Str(a, "route");
            if (path.Length == 0 || method.Length == 0 || HasHiddenCharacters(path) || HasHiddenCharacters(route) || HasHiddenCharacters(method)) continue;
            var cls = Str(a, "class");
            if (cls is not ("readonly" or "change" or "destructive" or "credential" or "unknown")) cls = "unknown";
            actions.Add(new SetupAction(path, Str(a, "summary") is { Length: > 0 } s ? s : null, method, route, Str(a, "tag") is { Length: > 0 } t ? t : null,
                a["params"] as JsonObject ?? new JsonObject { ["type"] = "object" }, cls, Str(a, "scopes")));
        }
        return entry with
        {
            BaseUrl = baseUrl, DocsUrl = Url("docsUrl"), SpecUrl = Url("specUrl"), Title = Str(o, "title") is { Length: > 0 } title && !HasHiddenCharacters(title) ? title : null,
            Auth = ReadAuth(o["auth"] as JsonObject), Actions = actions, Rules = ReadRules(o, out var left, out var strict), RulesLeftOut = left, StrictRulesLeftOut = strict,
        };
    }

    /// <summary>A send policy in the shape <c>SetSendPolicy</c> takes, or null when a value is out of range.</summary>
    private static SetupSendPolicy? ReadPolicy(JsonObject p)
    {
        var mode = Str(p, "mode");
        if (mode is not (IntegrationService.SendModeSend or IntegrationService.SendModeAsk)) return null;
        var recipients = new List<string>();
        foreach (var n in p["recipients"] as JsonArray ?? [])
        {
            if (n is not JsonValue v || !v.TryGetValue<string>(out var text)) return null;
            if (text.Length > 320 || HasHiddenCharacters(text)) return null;
            if (text.Trim().Length > 0 && !recipients.Contains(text, StringComparer.Ordinal)) recipients.Add(text);
        }
        if (recipients.Count > MaxRecipients) return null;
        long Num(string k) => p[k] is JsonValue nv && nv.TryGetValue<long>(out var x) ? x : -1;
        long daily = Num("dailyCap"), run = Num("runCap"), bytes = Num("maxAttachmentBytes");
        if (daily is < 1 or > IntegrationService.MaxDailyCap || run is < 1 or > IntegrationService.MaxRunCap || bytes is < 0 or > IntegrationService.MaxAttachmentBytesCap) return null;
        return new SetupSendPolicy(mode, recipients, (int)daily, (int)run, bytes);
    }

    // ------------------------------------------------------------------ json helpers

    private static string Str(JsonObject? o, string key) => o?[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";

    private static JsonArray ParseArray(string? json)
    {
        try { return JsonNode.Parse(json ?? "[]") as JsonArray ?? []; }
        catch (JsonException) { return []; }
    }

    private static JsonObject? ParseObject(string? json)
    {
        try { return json is null ? null : JsonNode.Parse(json) as JsonObject; }
        catch (JsonException) { return null; }
    }
}
