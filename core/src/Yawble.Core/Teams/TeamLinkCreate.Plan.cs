using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Yawble.Core.Integrations;
using Yawble.Core.Storage;

namespace Yawble.Core.Teams;

/// <summary>One entry as the dialog's page lists it before the new computer has answered (wire: <c>linkEntries</c>). It decides nothing.</summary>
/// <param name="Connection">The name of the Connection the entry uses, or null.</param>
/// <param name="Auth"><c>password</c>, <c>signin</c> or <c>none</c>, as it would be when the entry is made.</param>
/// <param name="Allowed">How many allowed actions come along (null: none, or a Connection).</param>
public sealed record LinkEntryView(string Name, string Kind, string? Connection, string Auth, string Where, bool WhereCut, int? Allowed)
{
    /// <summary>The item as the wire has it; <c>allowed</c> is left out when null.</summary>
    public JsonObject ToJson()
    {
        var o = new JsonObject { ["name"] = Name, ["kind"] = Kind, ["connection"] = Connection, ["auth"] = Auth, ["where"] = Where, ["whereCut"] = WhereCut };
        if (Allowed is { } n) o["allowed"] = n;
        return o;
    }
}

/// <summary>What the source's half of the preview answers: the entries for the page, and the plan for the new computer (null when it is over its limits, then it is left out).</summary>
public sealed record LinkSourceHalf(IReadOnlyList<LinkEntryView> Entries, JsonArray? Plan)
{
    public JsonArray EntriesJson() => new(Entries.Select(e => (JsonNode?)e.ToJson()).ToArray());
}

public sealed partial class TeamLinkCreate
{
    /// <summary>The most items a plan holds, and the most bytes its JSON text may be (UTF-8): over either, there is no plan.</summary>
    public const int MaxPlanItems = 500, MaxPlanBytes = 524288;

    /// <summary>The longest list of the wire's <c>links</c>, and the longest <c>name</c> and <c>why</c> in it (<see cref="MaxWhere"/> is the longest <c>where</c>).</summary>
    public const int MaxWireEntries = 200, MaxWireName = 100, MaxWireWhy = 300;

    /// <summary>
    /// What matching, naming and the lists need of one entry, and nothing else: no value of a variable or a field, no rule, no note, no "needed by".
    /// <see cref="NotCreated"/> is final; <see cref="CreateWhy"/> counts only when the entry is not reused (the checks of a save by hand).
    /// </summary>
    private sealed record PlanItem(string Key, string Type, string Name, string? NotCreated, string? CreateWhy, string? CliName, string? ConnectionKey, string ConnectionKind,
        LinkEntryData? Match, string Auth, string Where, bool WhereCut);

    // ------------------------------------------------------------------ the source's half

    /// <summary>
    /// The source's half of the preview, pure: from what <c>setup.json</c> holds and the manifest's <c>links</c> to the page's <c>linkEntries</c> and the
    /// <c>linkPlan</c>. It runs the checks that need only the entry (<see cref="HiddenWhy"/>, <see cref="CheckEntry"/>, what is not created, the sign-in and
    /// the <c>where</c>). Reads no row, no secret and no credential store.
    /// </summary>
    public static LinkSourceHalf SourceHalf(SetupData setup, IReadOnlyList<LinkEntryData> links)
    {
        var items = PlanItems(setup, links);
        var byKey = KeyedEntries(setup);
        var used = new HashSet<string>(setup.Entries.Where(e => e.Type != TeamLinks.Connection && e.Connection is not null).Select(e => e.Connection!), StringComparer.Ordinal);
        var views = new List<LinkEntryView>();
        foreach (var e in setup.Entries)
        {
            if (e.Type == TeamLinks.Connection && used.Contains(e.Key)) continue;
            var item = items.First(i => i.Key == e.Key);
            var connectionEntry = ConnectionEntryOf(e, byKey);
            var named = e.Connection is { } ck && byKey.TryGetValue(ck, out var named0) && named0.Type == TeamLinks.Connection ? named0 : null;
            var failed = item.NotCreated is not null || item.CreateWhy is not null;
            var (_, auth) = failed ? (false, "none") : Needs(e, true, connectionEntry);
            var (where, cut) = failed ? ("", false) : Where(e, connectionEntry);
            var allowedCount = e.Type == TeamLinks.Connection ? 0 : e.Rules.Count(r => r.Decision == Decisions.Allow);
            int? allowed = allowedCount > 0 ? allowedCount : null;
            views.Add(new LinkEntryView(item.Name, e.Type, named is null ? null : CleanText(named.Name, MaxWireName), auth, where, cut, allowed));
            if (views.Count >= MaxWireEntries) break;
        }
        // The entries the package left out come last, in the same 200: nothing is made of them, so no sign-in and no address.
        foreach (var s in setup.Skipped)
        {
            if (views.Count >= MaxWireEntries) break;
            views.Add(new LinkEntryView(CleanText(s.Name, MaxWireName), s.Type, null, "none", "", false, null));
        }
        var plan = PlanJson(items);
        var bytes = plan.Count > MaxPlanItems ? long.MaxValue : Encoding.UTF8.GetByteCount(plan.ToJsonString());
        return new LinkSourceHalf(views, plan.Count > MaxPlanItems || bytes > MaxPlanBytes ? null : plan);
    }

    private static Dictionary<string, SetupEntry> KeyedEntries(SetupData setup)
    {
        var byKey = new Dictionary<string, SetupEntry>(StringComparer.Ordinal);
        foreach (var e in setup.Entries) byKey.TryAdd(e.Key, e);
        return byKey;
    }

    /// <summary>The Connection entry of this package that an entry would be given, when this move makes it: the one it names, of a kind the entry accepts.</summary>
    private static SetupEntry? ConnectionEntryOf(SetupEntry e, Dictionary<string, SetupEntry> byKey) =>
        e.Connection is { } ck && byKey.TryGetValue(ck, out var own) && own.Type == TeamLinks.Connection && own.NotCreated is null && ConnectionFits(e.Type, own.ConnectionKind ?? "secret") ? own : null;

    internal static string CleanText(string? text, int max) => TeamLinkClean.Cut(TeamLinkClean.Text(text, new HashSet<string>(StringComparer.Ordinal), "label"), max);

    private static List<PlanItem> PlanItems(SetupData setup, IReadOnlyList<LinkEntryData> links)
    {
        var items = new List<PlanItem>();
        foreach (var s in setup.Skipped)
            items.Add(new PlanItem("", s.Type, CleanText(s.Name, MaxWireName), s.Why, null, null, null, "secret", null, "none", "", false));
        var byKey = KeyedEntries(setup);
        var linkOf = new Dictionary<string, LinkEntryData>(StringComparer.Ordinal);
        foreach (var l in links) linkOf.TryAdd(l.Key, l);
        foreach (var e in setup.Entries)
        {
            var name = CleanText(e.Name, MaxWireName);
            var why = e.NotCreated ?? HiddenWhy(e);
            if (why is not null) { items.Add(new PlanItem(e.Key, e.Type, name, why, null, null, e.Connection, e.ConnectionKind ?? "secret", null, "none", "", false)); continue; }
            string? createWhy = null, cli = null;
            try
            {
                CheckEntry(e);
                if (e.Type == TeamLinks.Cli) cli = CheckCliName(e);
            }
            catch (CreateFailure ex) { createWhy = ex.Message; }
            var (_, auth) = Needs(e, true, null);
            var (where, cut) = Where(e, ConnectionEntryOf(e, byKey));
            // a key is the same text for a Connection of the manifest and an API of the setup: only an entry of its own type is matched
            var match = linkOf.TryGetValue(e.Key, out var link) && link.Type == e.Type ? link : null;
            items.Add(new PlanItem(e.Key, e.Type, name, null, createWhy, cli, e.Connection, e.ConnectionKind ?? "secret", match, auth, where, cut));
        }
        return items;
    }

    private static JsonArray PlanJson(IReadOnlyList<PlanItem> items)
    {
        var array = new JsonArray();
        foreach (var i in items)
        {
            var o = new JsonObject { ["key"] = i.Key, ["type"] = i.Type, ["name"] = i.Name };
            if (i.NotCreated is not null) { o["notCreated"] = i.NotCreated; array.Add(o); continue; }
            if (i.CreateWhy is not null) o["createWhy"] = i.CreateWhy;
            if (i.CliName is not null) o["cli"] = i.CliName;
            if (i.ConnectionKey is not null) o["connection"] = i.ConnectionKey;
            if (i.Type == TeamLinks.Connection) o["connectionKind"] = i.ConnectionKind;
            o["auth"] = i.Auth;
            o["where"] = i.Where;
            if (i.WhereCut) o["whereCut"] = true;
            if (i.Match is { } m)
            {
                var service = new JsonObject();
                if (m.Service.Address is not null) service["address"] = m.Service.Address;
                if (m.Service.Command is not null) service["command"] = m.Service.Command;
                if (m.Service.Args is not null) service["args"] = new JsonArray(m.Service.Args.Select(a => (JsonNode?)a).ToArray());
                if (m.Service.Imap is not null) service["imap"] = m.Service.Imap;
                if (m.Service.Smtp is not null) service["smtp"] = m.Service.Smtp;
                if (m.Service.Provider is not null) service["provider"] = m.Service.Provider;
                var match = new JsonObject
                {
                    ["service"] = service,
                    ["fields"] = new JsonArray(m.Fields.Select(f => (JsonNode?)new JsonObject { ["key"] = f.Key, ["label"] = f.Label, ["secret"] = f.Secret }).ToArray()),
                    ["hidden"] = new JsonArray(m.Hidden.Select(h => (JsonNode?)h).ToArray()),
                };
                if (m.Account is not null) match["account"] = m.Account;
                if (m.Connection is not null) match["connection"] = m.Connection;
                o["match"] = match;
            }
            array.Add(o);
        }
        return array;
    }

    // ------------------------------------------------------------------ the target's half

    /// <summary>
    /// The target's half of the preview: from the source's <c>linkPlan</c> text to what this computer would do, on its own rows. The text came through the
    /// cloud, so it is read as defensively as <see cref="TeamLinkMatch.Parse"/> reads a manifest and every text is cleaned again; a bad item is left out,
    /// a repeated key counts once (the first), a key of another kind reads as missing, and nothing here throws on the text. Null when the text is no
    /// array at all, or over <see cref="MaxPlanBytes"/>. Writes nothing and reads no secret.
    /// </summary>
    public LinkPreview? PreviewFromPlan(string? planJson)
    {
        var items = ReadPlan(planJson);
        return items is null ? null : Decide(items);
    }

    private static List<PlanItem>? ReadPlan(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || Encoding.UTF8.GetByteCount(text) > MaxPlanBytes) return null;
        JsonDocument doc;
        try { doc = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 16, CommentHandling = JsonCommentHandling.Skip }); }
        catch (JsonException) { return null; }
        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return null;
            var items = new List<PlanItem>();
            var keys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                if (items.Count >= MaxPlanItems) break;
                if (el.ValueKind != JsonValueKind.Object) continue;
                PlanItem? item;
                // A text with a lone surrogate escape parses, but reading it throws: the item is left out, the others stay.
                try { item = ReadItem(el); }
                catch (InvalidOperationException) { continue; }
                if (item is null || (item.Key.Length > 0 && !keys.Add(item.Key))) continue;
                items.Add(item);
            }
            return items;
        }
    }

    private static PlanItem? ReadItem(JsonElement el)
    {
        var key = Str(el, "key").Trim();
        var type = Str(el, "type");
        var name = CleanText(Str(el, "name"), MaxWireName);
        if (key.Length > 100 || !TeamLinks.Types.Contains(type) || name.Trim().Length == 0) return null;
        var notCreated = Why(Str(el, "notCreated"));
        // an item with no key is an entry the file left out: it has its reason, or it is nothing
        if (key.Length == 0 && notCreated is null) return null;
        if (notCreated is not null) return new PlanItem(key, type, name, notCreated, null, null, null, "secret", null, "none", "", false);

        var connectionKey = Str(el, "connection").Trim() is { Length: > 0 and <= 100 } ck ? ck : null;
        var kind = Str(el, "connectionKind");
        var auth = Str(el, "auth") is "password" or "signin" ? Str(el, "auth") : "none";
        var hiddenWhere = new HashSet<string>(StringComparer.Ordinal);
        var rawWhere = Str(el, "where");
        var where = TeamLinkClean.Cut(rawWhere.Contains("://", StringComparison.Ordinal) ? TeamLinkClean.Url(rawWhere, hiddenWhere, "address") : TeamLinkClean.Text(rawWhere, hiddenWhere, "address"), MaxWhere);
        var cut = Bool(el, "whereCut") || rawWhere.Length > MaxWhere;
        var cli = Str(el, "cli") is { Length: > 0 } c ? CleanText(c, MaxWireName) : null;

        LinkEntryData? match = null;
        if (First(el, "match") is { ValueKind: JsonValueKind.Object } m)
        {
            var link = new JsonObject { ["key"] = key, ["type"] = type, ["name"] = name };
            if (First(m, "service") is { ValueKind: JsonValueKind.Object } s)
            {
                var service = new JsonObject();
                foreach (var f in new[] { "address", "command", "imap", "smtp", "provider" }) if (Str(s, f) is { Length: > 0 } v) service[f] = v;
                if (First(s, "args") is { ValueKind: JsonValueKind.Array } a) service["args"] = Strings(a, TeamLinks.MaxArgs);
                link["service"] = service;
            }
            if (Str(m, "account") is { Length: > 0 } account) link["account"] = account;
            if (Str(m, "connection") is { Length: > 0 } mc) link["connection"] = mc;
            if (First(m, "hidden") is { ValueKind: JsonValueKind.Array } h) link["hidden"] = Strings(h, 10);
            var fields = new JsonArray();
            if (First(m, "fields") is { ValueKind: JsonValueKind.Array } fa)
                foreach (var f in fa.EnumerateArray().Where(f => f.ValueKind == JsonValueKind.Object).Take(TeamLinks.MaxFields))
                    fields.Add(new JsonObject { ["key"] = Str(f, "key"), ["label"] = Str(f, "label"), ["secret"] = Bool(f, "secret") });
            link["fields"] = fields;
            match = TeamLinkMatch.Parse(new JsonArray(link), out _).FirstOrDefault();
        }
        return new PlanItem(key, type, name, null, Why(Str(el, "createWhy")), cli, connectionKey, kind.Length is > 0 and <= 20 ? kind : "secret", match, auth, where, cut);
    }

    private static string? Why(string text) => text.Trim().Length == 0 ? null : CleanText(text, TeamLinkSetup.MaxText);

    private static JsonElement? First(JsonElement o, string name)
    {
        if (o.ValueKind != JsonValueKind.Object) return null;
        foreach (var p in o.EnumerateObject()) if (p.NameEquals(name)) return p.Value;
        return null;
    }

    private static string Str(JsonElement o, string name) => First(o, name) is { ValueKind: JsonValueKind.String } v ? v.GetString() ?? "" : "";

    private static bool Bool(JsonElement o, string name) => First(o, name) is { ValueKind: JsonValueKind.True };

    private static JsonArray Strings(JsonElement array, int max) =>
        new(array.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Take(max).Select(x => (JsonNode?)(x.GetString() ?? "")).ToArray());

    private LinkPreview Decide(IReadOnlyList<PlanItem> items)
    {
        var entries = new List<LinkPreviewEntry>();
        var reserved = new List<(string Type, string Name)>();
        IReadOnlyList<LinkMatchResult> matches;
        using var c = Db.Open(connectionString);
        matches = TeamLinkMatch.Match([.. items.Where(i => i.Match is not null).Select(i => i.Match!)], TeamLinks.Candidates(c));
        var matchOf = new Dictionary<string, LinkMatchResult>(StringComparer.Ordinal);
        foreach (var m in matches) matchOf.TryAdd(m.Entry.Key, m);
        var made = new Dictionary<string, PlanItem>(StringComparer.Ordinal);   // the Connections this move would make, by key
        var onForAll = new HashSet<string>(StringComparer.Ordinal);   // the reused MCP servers and CLIs that are on for all teams here: nothing waits for an Allow

        var skipped = items.Where(i => i.Key.Length == 0).Select(i => new LinkPreviewEntry("", i.Type, i.Name, LinkPreviewState.NotCreated, null, i.NotCreated, false, false, "none", "", false)).ToList();
        var real = items.Where(i => i.Key.Length > 0).ToList();
        foreach (var e in real.Where(e => e.Type == TeamLinks.Connection).Concat(real.Where(e => e.Type != TeamLinks.Connection)))
        {
            if (e.NotCreated is not null) { entries.Add(Not(e, e.NotCreated)); continue; }

            if (matchOf.TryGetValue(e.Key, out var match) && match.Entry.Type == e.Type && SameOf(match, e.Name) is { } same)
            {
                var renamedHere = e.Type != TeamLinks.Connection && TeamMoveCreated.AliasKind(e.Type) is not null && !string.Equals(same.Name, e.Name, StringComparison.OrdinalIgnoreCase);
                entries.Add(Of(e, LinkPreviewState.Reuse, renamedHere ? same.Name : null));
                if (IsOnForAll(c, e.Type, same.Id)) onForAll.Add(e.Key);
                continue;
            }

            try
            {
                if (e.CreateWhy is { } why) throw new CreateFailure(why);
                string name;
                var reusedCli = false;
                if (e.Type == TeamLinks.Cli)
                {
                    name = e.CliName ?? e.Name;
                    // A CLI is found by its command name: a row of that name is the same program, never a second one under another name.
                    if (c.Query("SELECT id, name FROM integrations WHERE name = $n;", r => (Id: r.GetInt64(0), Name: r.GetString(1)), ("$n", name)).FirstOrDefault() is { Name: not null } have)
                    {
                        name = have.Name;
                        reusedCli = true;
                        if (IsOnForAll(c, e.Type, have.Id)) onForAll.Add(e.Key);
                    }
                }
                else name = e.Name;
                if (!reusedCli) name = FreeName(c, e.Type, name, SuffixOf(e.Type), reserved);
                if (reusedCli) { entries.Add(Of(e, LinkPreviewState.Reuse, null)); continue; }
                reserved.Add((e.Type, name));
                if (e.Type == TeamLinks.Connection) made[e.Key] = e;
                entries.Add(Of(e, LinkPreviewState.Create, string.Equals(name, e.Name, StringComparison.OrdinalIgnoreCase) ? null : name));
            }
            catch (CreateFailure ex) { entries.Add(Not(e, ex.Message)); }
        }

        // what a created entry needs (only an entry this move makes is ever given a secret), and which Connections an integration of the package uses
        var byKey = new Dictionary<string, PlanItem>(StringComparer.Ordinal);
        foreach (var i in real) byKey.TryAdd(i.Key, i);
        var used = new HashSet<string>(real.Where(e => e.Type != TeamLinks.Connection && e.ConnectionKey is not null).Select(e => e.ConnectionKey!), StringComparer.Ordinal);
        var done = new List<LinkPreviewEntry>();
        foreach (var p in entries)
        {
            var e = byKey.GetValueOrDefault(p.Key);
            if (e is null || p.State == LinkPreviewState.NotCreated) { done.Add(p); continue; }
            // A Connection that is reused or not created gives its integration no sign-in to type: only one this move makes counts.
            var connection = e.ConnectionKey is { } ck && made.TryGetValue(ck, out var own) && ConnectionFits(e.Type, own.ConnectionKind) ? own : null;
            var created = p.State == LinkPreviewState.Create;
            // A Connection that needs nothing leaves what the entry needs itself: an MCP server's own variables.
            var auth = !created ? "none" : connection is { Auth: not "none" } ? connection.Auth : e.Auth;
            var needs = auth != "none";
            done.Add(p with
            {
                Off = e.Type is TeamLinks.Mcp or TeamLinks.Cli && !onForAll.Contains(e.Key), NeedsSecret = needs, Auth = auth,
                Where = needs ? e.Where : "", WhereCut = needs && e.WhereCut,
            });
        }
        done.InsertRange(0, skipped);

        bool Listed(LinkPreviewEntry p) => p.Type != TeamLinks.Connection || !used.Contains(p.Key);
        var listed = done.Where(Listed).ToList();
        LinkPreviewItem Item(LinkPreviewEntry p) => new(p.Name, p.Type);
        return new LinkPreview(done,
            [.. listed.Where(p => p.State == LinkPreviewState.Create).Select(Item)],
            [.. listed.Where(p => p.State == LinkPreviewState.Reuse).Select(Item)],
            [.. listed.Where(p => p.NeedsSecret).Select(p => new LinkPreviewItem(p.Name, p.Type, p.Where, p.WhereCut))],
            [.. listed.Where(p => p.Off).Select(Item)],
            [.. listed.Where(p => p.State == LinkPreviewState.NotCreated).Select(p => new LinkPreviewItem(p.Name, p.Type, Why: p.Why))],
            [.. listed.Where(p => p.As is not null).Select(p => new LinkPreviewItem(p.Name, p.Type, As: p.As))]);
    }

    private static LinkPreviewEntry Not(PlanItem e, string why) => new(e.Key, e.Type, e.Name, LinkPreviewState.NotCreated, null, why, false, false, "none", "", false);

    private static LinkPreviewEntry Of(PlanItem e, string state, string? asName) => new(e.Key, e.Type, e.Name, state, asName, null, false, false, "none", "", false);
}

/// <summary>The six lists of the preview as the wire's <c>links</c> object.</summary>
public static class LinkPreviewWire
{
    /// <summary>
    /// <c>create</c>, <c>reuse</c>, <c>needSecret</c>, <c>off</c>, <c>notCreated</c> and <c>renamed</c>, each at most <see cref="TeamLinkCreate.MaxWireEntries"/> items, <c>name</c> at
    /// most 100 characters, <c>where</c> 300 and <c>why</c> 300. A text that was cut ends in an ellipsis, and a cut <c>where</c> sets <c>whereCut</c>.
    /// </summary>
    public static JsonObject ToJson(LinkPreview preview)
    {
        static string Cut(string? text, int max) => TeamLinkClean.Cut(text ?? "", max);
        JsonObject Base(LinkPreviewItem i) => new() { ["name"] = Cut(i.Name, TeamLinkCreate.MaxWireName), ["kind"] = i.Kind };
        JsonArray List(IEnumerable<LinkPreviewItem> items, Action<JsonObject, LinkPreviewItem>? more = null) =>
            new(items.Take(TeamLinkCreate.MaxWireEntries).Select(i => { var o = Base(i); more?.Invoke(o, i); return (JsonNode?)o; }).ToArray());
        return new JsonObject
        {
            ["create"] = List(preview.Create),
            ["reuse"] = List(preview.Reuse),
            ["needSecret"] = List(preview.NeedSecret, (o, i) =>
            {
                var where = i.Where ?? "";
                o["where"] = Cut(where, TeamLinkCreate.MaxWhere);
                o["whereCut"] = i.WhereCut || where.Length > TeamLinkCreate.MaxWhere;
            }),
            ["off"] = List(preview.Off),
            ["notCreated"] = List(preview.NotCreated, (o, i) => o["why"] = Cut(i.Why, TeamLinkCreate.MaxWireWhy)),
            ["renamed"] = List(preview.Renamed, (o, i) => o["as"] = Cut(i.As, TeamLinkCreate.MaxWireName)),
        };
    }
}
