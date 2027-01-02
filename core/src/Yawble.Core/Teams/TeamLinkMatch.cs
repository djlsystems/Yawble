using System.Globalization;
using System.Text.Json.Nodes;

namespace Yawble.Core.Teams;

/// <summary>One candidate on this computer for an entry, with how it matches.</summary>
/// <param name="Match">same, otherAccount, unconfirmed or nameOnly.</param>
public sealed record LinkCandidateMatch(long Id, string Name, string Service, string? Account, string Match, bool Works);

/// <summary>An entry of the file with its state here.</summary>
/// <param name="State">suggested, choose, missing, checkByName, ready or viaIntegration.</param>
/// <param name="SuggestedId">The candidate preselected (state suggested), else null.</param>
/// <param name="Differs">Both addresses when a candidate of the same type and name has another address, else null.</param>
public sealed record LinkMatchResult(LinkEntryData Entry, string State, IReadOnlyList<LinkCandidateMatch> Candidates, long? SuggestedId, string? Differs);

/// <summary>
/// What a file's <c>links</c> entries are against what this computer has: entries and candidates in, states out. No database, no command, no
/// address and no credential store. The file is not trusted: its entries are read defensively and cleaned like an exported entry, and the
/// candidates' text is cleaned the same way before it is compared.
/// </summary>
public static class TeamLinkMatch
{
    public const string Suggested = "suggested", Choose = "choose", Missing = "missing", CheckByName = "checkByName", Ready = "ready", ViaIntegration = "viaIntegration";

    public const string Same = "same", OtherAccount = "otherAccount", Unconfirmed = "unconfirmed", NameOnly = "nameOnly";

    private const string HiddenText = "[hidden]";

    // ---- reading the file

    /// <summary>
    /// The entries of a manifest's <c>links</c>. A missing or non-array <c>links</c> is an older file (<paramref name="old"/>, no entries); an
    /// empty array is not. A malformed entry, one of an unknown type, one with no key and a repeated key are left out.
    /// </summary>
    public static IReadOnlyList<LinkEntryData> Parse(JsonNode? links, out bool old)
    {
        old = links is not JsonArray;
        var result = new List<LinkEntryData>();
        if (links is not JsonArray array) return result;
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in array.OfType<JsonObject>())
        {
            if (result.Count >= TeamLinks.MaxEntries) break;
            var key = Str(item, "key").Trim();
            var type = Str(item, "type");
            if (key.Length == 0 || key.Length > 100 || !TeamLinks.Types.Contains(type) || !keys.Add(key)) continue;
            result.Add(ParseEntry(item, key, type));
        }
        return result;
    }

    /// <summary>The entries of an older file: its Connections by name (the file says nothing about their service or account).</summary>
    public static IReadOnlyList<LinkEntryData> FromNeeds(TeamNeeds needs)
    {
        var result = new List<LinkEntryData>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var n in needs.Connections)
        {
            var hidden = new HashSet<string>(StringComparer.Ordinal);
            var name = TeamLinkClean.Cut(TeamLinkClean.Text(n.Name, hidden, "label"), TeamLinks.MaxName);
            if (name.Trim().Length == 0 || !names.Add(name)) continue;
            result.Add(new LinkEntryData("connection:" + TeamLinkClean.Cut(name, 90), TeamLinks.Connection, name, new LinkService(), null, [], [], null, [], "", Ordered(hidden), []));
        }
        return result;
    }

    private static LinkEntryData ParseEntry(JsonObject o, string key, string type)
    {
        var hidden = new HashSet<string>(StringComparer.Ordinal);
        foreach (var h in StringList(o["hidden"], 10)) if (HiddenParts.Contains(h)) hidden.Add(h);

        var name = TeamLinkClean.Cut(TeamLinkClean.Text(Str(o, "name"), hidden, "label"), TeamLinks.MaxName);
        var service = CleanService(o["service"] is JsonObject s ? ServiceOf(s) : new LinkService(), hidden);
        string? account = null;
        if (Str(o, "account").Trim() is { Length: > 0 } rawAccount)
            account = CleanAccount(rawAccount, hidden);

        var fields = (o["fields"] as JsonArray ?? []).OfType<JsonObject>().Take(TeamLinks.MaxFields).Select(f => new LinkField(
            TeamLinkClean.Cut(TeamLinkClean.Text(Str(f, "key"), hidden, "label"), TeamLinks.MaxLabel),
            TeamLinkClean.Cut(TeamLinkClean.Text(Str(f, "label"), hidden, "label"), TeamLinks.MaxLabel),
            f["secret"] is JsonValue sv && sv.TryGetValue<bool>(out var b) && b)).ToList();
        var scopes = StringList(o["scopes"], TeamLinks.MaxList).Select(x => TeamLinkClean.Cut(TeamLinkClean.Text(x, hidden, "label"), TeamLinks.MaxPattern)).ToList();
        var neededBy = StringList(o["neededBy"], TeamLinks.MaxNeededBy).Select(x => TeamLinkClean.Cut(TeamLinkClean.Text(x, hidden, "label"), TeamLinks.MaxName)).ToList();
        var rules = new List<string>();
        foreach (var p in StringList(o["rules"], TeamLinks.MaxList))
        {
            var one = new HashSet<string>(StringComparer.Ordinal);
            var clean = TeamLinkClean.Text(p, one, "label");
            // The same as an export: a pattern that was cut, reworded or had a part left out is never kept (it could allow more than the original).
            if (one.Count > 0 || clean != p || clean.Length > TeamLinks.MaxPattern || clean.Contains(HiddenText, StringComparison.Ordinal)) { hidden.Add("label"); continue; }
            rules.Add(clean);
        }
        var note = TeamLinkClean.Cut(TeamLinkClean.Text(Str(o, "note"), hidden, "note"), TeamLinks.MaxNote);
        var connection = Str(o, "connection").Trim() is { Length: > 0 } c && c.Length <= 100 ? c : null;
        return new LinkEntryData(key, type, name, service, account, fields, scopes, connection, neededBy, note, Ordered(hidden), rules) { Setup = TeamLinkGuide.FromFile(o["setup"], type, service) };
    }

    private static readonly string[] HiddenOrder = ["address", "args", "account", "note", "label"];
    private static readonly HashSet<string> HiddenParts = new(HiddenOrder, StringComparer.Ordinal);

    private static List<string> Ordered(HashSet<string> hidden) => [.. HiddenOrder.Where(hidden.Contains)];

    private static LinkService ServiceOf(JsonObject s) => new(
        Address: Str(s, "address") is { Length: > 0 } a ? a : null,
        Command: Str(s, "command") is { Length: > 0 } c ? c : null,
        Args: s["args"] is JsonArray ? StringList(s["args"], TeamLinks.MaxArgs) : null,
        Imap: Str(s, "imap") is { Length: > 0 } i ? i : null,
        Smtp: Str(s, "smtp") is { Length: > 0 } m ? m : null,
        Provider: Str(s, "provider") is { Length: > 0 } p ? p : null);

    /// <summary>A service with every part cleaned the way an export cleans it. What was left out is added to <paramref name="hidden"/>.</summary>
    public static LinkService CleanService(LinkService s, ISet<string> hidden)
    {
        string? Text(string? v) => string.IsNullOrEmpty(v) ? null : TeamLinkClean.Cut(TeamLinkClean.Text(v, hidden, "address"), TeamLinks.MaxName);
        return new LinkService(
            Address: string.IsNullOrEmpty(s.Address) ? null : TeamLinkClean.Cut(TeamLinkClean.Url(s.Address, hidden, "address"), TeamLinks.MaxService),
            Command: string.IsNullOrEmpty(s.Command) ? null : TeamLinkClean.Cut(TeamLinkClean.Text(TeamLinkClean.FileName(s.Command), hidden, "args"), TeamLinks.MaxName),
            Args: s.Args is null ? null : [.. TeamLinkClean.Args([.. s.Args.Take(TeamLinks.MaxArgs)], hidden).Select(a => TeamLinkClean.Cut(a, TeamLinks.MaxService))],
            Imap: Text(s.Imap), Smtp: Text(s.Smtp), Provider: Text(s.Provider));
    }

    private static string? CleanAccount(string account, ISet<string> hidden)
    {
        var one = new HashSet<string>(StringComparer.Ordinal);
        var clean = TeamLinkClean.Text(account, one, "account");
        if (one.Count > 0 || TeamLinkClean.TokenLike(account)) { hidden.Add("account"); return null; }
        return TeamLinkClean.Cut(clean, TeamLinks.MaxAccount);
    }

    private static string Str(JsonObject o, string key) => o[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";

    private static List<string> StringList(JsonNode? node, int max) =>
        [.. (node as JsonArray ?? []).Select(n => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null).OfType<string>().Take(max)];

    // ---- the match

    /// <summary>
    /// The state of each entry against what is here. <paramref name="old"/>: an older file, matched by type and name only
    /// (<see cref="CheckByName"/>), never preselected.
    /// </summary>
    public static IReadOnlyList<LinkMatchResult> Match(IReadOnlyList<LinkEntryData> entries, IReadOnlyList<LinkCandidateData> candidates, bool old = false)
    {
        var here = candidates.Select(Clean).ToList();
        var results = new List<LinkMatchResult>();
        foreach (var entry in entries)
        {
            if (old) { results.Add(ByName(entry, here)); continue; }
            results.Add(MatchOne(entry, entries, here));
        }
        return results;
    }

    private static LinkCandidateData Clean(LinkCandidateData c)
    {
        var hidden = new HashSet<string>(StringComparer.Ordinal);
        var name = TeamLinkClean.Cut(TeamLinkClean.Text(c.Name, hidden, "label"), TeamLinks.MaxName);
        var account = string.IsNullOrWhiteSpace(c.Account) ? null : CleanAccount(c.Account.Trim(), hidden);
        return c with { Name = name, Service = CleanService(c.Service, hidden), Account = account };
    }

    /// <summary>
    /// Whether the person's choice may be linked for the matched entry, the one rule for an import and for <c>teams.readyLink</c>: a candidate may. Any
    /// other target only when the person confirmed its service (<see cref="LinkChoice.ConfirmedService"/>): it is here, has the entry's type and its
    /// service line is still that text. Its rules never come along then: a rule written for one service does not go to another.
    /// </summary>
    /// <param name="here">What this computer has now; asked only for a target that is no candidate.</param>
    public static bool MayLink(LinkMatchResult match, LinkChoice choice, Func<IReadOnlyList<LinkCandidateData>> here)
    {
        if (match.Candidates.Any(c => c.Id == choice.TargetId)) return true;
        if (choice.ConfirmedService is not { } confirmed || choice.WithRules) return false;
        return Target(match.Entry.Type, choice.TargetId, here()) is { } target && string.Equals(target.Service.Line(), confirmed, StringComparison.Ordinal);
    }

    /// <summary>What is here under that type and id, cleaned as a candidate is, or null: what <see cref="MayLink"/> compares and <c>integrations.linkTarget</c> shows.</summary>
    public static LinkCandidateData? Target(string type, long id, IReadOnlyList<LinkCandidateData> here) =>
        here.FirstOrDefault(c => c.Id == id && c.Type == type) is { } target ? Clean(target) : null;

    private static LinkMatchResult ByName(LinkEntryData entry, List<LinkCandidateData> here)
    {
        var named = here.Where(c => c.Type == entry.Type && string.Equals(c.Name, entry.Name, StringComparison.OrdinalIgnoreCase)).OrderBy(c => c.Id)
            .Select(c => Out(c, NameOnly)).ToList();
        return new LinkMatchResult(entry, named.Count > 0 ? CheckByName : Missing, named, null, null);
    }

    private static LinkMatchResult MatchOne(LinkEntryData entry, IReadOnlyList<LinkEntryData> all, List<LinkCandidateData> here)
    {
        var ofType = here.Where(c => c.Type == entry.Type).ToList();
        var key = ServiceKey(entry.Service);
        var serviceHidden = ServiceHidden(entry);
        var accountUnknown = entry.Account is null || entry.Hidden.Contains("account") || entry.Account.Contains(HiddenText, StringComparison.Ordinal);
        var takesSignIn = entry.Connection is not null || entry.Fields.Count > 0 || entry.Account is not null;

        var unknownService = key.Length == 0;
        var cut = Cut(entry.Service) || Cut(entry.Account);
        var equalAccount = new HashSet<long>();
        var found = new List<(LinkCandidateData C, string Match)>();
        if (key.Length > 0 || entry.Type == TeamLinks.Connection)
            foreach (var c in ofType.Where(c => ServiceKey(c.Service) == key))
            {
                string match;
                var accountsEqual = !accountUnknown && c.Account is not null
                    && string.Equals(entry.Account!.Trim(), c.Account.Trim(), StringComparison.OrdinalIgnoreCase);
                if (unknownService || entry.Type == TeamLinks.Cli)
                    // no known service, or a command that signs in by itself: the account is never confirmed
                    match = !accountUnknown && c.Account is not null && !accountsEqual ? OtherAccount : Unconfirmed;
                else if (!takesSignIn && !c.TakesSignIn) match = Same;
                else if (accountUnknown || c.Account is null) match = Unconfirmed;
                else match = accountsEqual ? Same : OtherAccount;
                // a part left out of the file, or cut to its maximum length, cannot be confirmed
                if (match == Same && (serviceHidden || cut || Cut(c.Service) || Cut(c.Account))) match = Unconfirmed;
                found.Add((c, match));
                if (accountsEqual && match == Unconfirmed) equalAccount.Add(c.Id);
            }

        var ordered = found.OrderBy(f => f.Match == Same ? 0 : f.Match == Unconfirmed ? 1 : 2).ThenBy(f => equalAccount.Contains(f.C.Id) ? 0 : 1)
            .ThenBy(f => f.C.Name, StringComparer.OrdinalIgnoreCase).ThenBy(f => f.C.Id)
            .Select(f => Out(f.C, f.Match)).ToList();

        string? differs = null;
        if (key.Length > 0)
        {
            var twin = ofType.Where(c => string.Equals(c.Name, entry.Name, StringComparison.OrdinalIgnoreCase) && ServiceKey(c.Service) != key && c.Service.Line().Length > 0)
                .OrderBy(c => c.Id).FirstOrDefault();
            if (twin is not null) differs = $"file: {entry.Service.Line()}; here: {twin.Service.Line()}";
        }

        var sames = found.Where(f => f.Match == Same).ToList();
        string state;
        long? suggested = null;
        if (IsViaIntegration(entry, all)) state = ViaIntegration;
        else if (sames.Any(f => f.C.EveryTeam)) state = Ready;
        else if (entry.Type == TeamLinks.Cli && !serviceHidden && !cut && found.Any(f => f.C.EveryTeam && !Cut(f.C.Service))) state = Ready;
        else if (sames.Count == 1) { state = Suggested; suggested = sames[0].C.Id; }
        else if (found.Count > 0) state = Choose;
        else state = Missing;
        return new LinkMatchResult(entry, state, ordered, suggested, differs);
    }

    private static readonly int[] CutLengths = [TeamLinks.MaxName, TeamLinks.MaxAccount, TeamLinks.MaxService];

    private static bool CutText(string? t) => t is { Length: > 0 } && t[^1] == '\u2026' && CutLengths.Contains(t.Length);

    /// <summary>Whether a compared text was cut to its maximum length, so a difference after the cut cannot be seen.</summary>
    private static bool Cut(string? account) => CutText(account);

    private static bool Cut(LinkService s) =>
        new[] { s.Address, s.Command, s.Imap, s.Smtp, s.Provider }.Concat(s.Args ?? []).Any(CutText);

    private static LinkCandidateMatch Out(LinkCandidateData c, string match) => new(c.Id, c.Name, c.Service.Line(), c.Account, match, c.Works);

    private static bool IsViaIntegration(LinkEntryData entry, IReadOnlyList<LinkEntryData> all) =>
        entry.Type == TeamLinks.Connection && entry.NeededBy.Count > 0
        && entry.NeededBy.All(n => n.StartsWith("integration ", StringComparison.Ordinal) || n.StartsWith("API ", StringComparison.Ordinal)
            || n.StartsWith("website ", StringComparison.Ordinal) || n.StartsWith("email ", StringComparison.Ordinal))
        && all.Any(e => e.Connection == entry.Key);

    /// <summary>Whether a part the entry compares was left out, or its text holds a left-out part: the file is not trusted, so its <c>hidden</c> list may be missing or wrong.</summary>
    public static bool ServiceHidden(LinkEntryData e)
    {
        var s = e.Service;
        var address = !string.IsNullOrEmpty(s.Address) || !string.IsNullOrEmpty(s.Imap) || !string.IsNullOrEmpty(s.Smtp) || !string.IsNullOrEmpty(s.Provider);
        var command = !string.IsNullOrEmpty(s.Command) || s.Args is { Count: > 0 };
        if (address && e.Hidden.Contains("address") || command && e.Hidden.Contains("args")) return true;
        return new[] { s.Address, s.Command, s.Imap, s.Smtp, s.Provider }.Concat(s.Args ?? []).Any(t => t is not null && t.Contains(HiddenText, StringComparison.Ordinal));
    }

    /// <summary>
    /// What makes two services the same: the scheme, the host in lower case, the port (the default filled in) and the path without its last slash
    /// for an address; the program's file name without a Windows ending and its arguments for a command;the hosts and ports of a mailbox; the provider. "" when nothing is known.
    /// </summary>
    public static string ServiceKey(LinkService s)
    {
        var parts = new List<string>();
        if (!string.IsNullOrEmpty(s.Address)) parts.Add("a=" + AddressKey(s.Address));
        if (!string.IsNullOrEmpty(s.Command)) parts.Add("c=" + TeamLinkClean.WithoutWindowsEnding(s.Command.Trim()).ToLowerInvariant());
        if (s.Args is { Count: > 0 } args) parts.Add("g=" + string.Join('\u0001', args));
        if (!string.IsNullOrEmpty(s.Imap)) parts.Add("i=" + s.Imap.Trim().ToLowerInvariant());
        if (!string.IsNullOrEmpty(s.Smtp)) parts.Add("s=" + s.Smtp.Trim().ToLowerInvariant());
        if (!string.IsNullOrEmpty(s.Provider)) parts.Add("p=" + s.Provider.Trim().ToLowerInvariant());
        return string.Join('\u0002', parts);
    }

    private static string AddressKey(string address)
    {
        var text = address.Trim();
        if (Uri.TryCreate(text, UriKind.Absolute, out var u) && u.Host.Length > 0)
            return $"{u.Scheme.ToLowerInvariant()}://{u.Host.ToLowerInvariant()}:{u.Port.ToString(CultureInfo.InvariantCulture)}{u.AbsolutePath.TrimEnd('/')}";
        return text.TrimEnd('/').ToLowerInvariant();
    }

    // ---- what the preview says

    /// <summary>
    /// The key of the entry that describes a missing Connection called <paramref name="name"/>: the one Connection entry of that name, or null
    /// when none does or more than one could.
    /// </summary>
    public static string? LinkKeyFor(IReadOnlyList<LinkEntryData> entries, string name)
    {
        var same = entries.Where(e => e.Type == TeamLinks.Connection && string.Equals(e.Name.Trim(), name.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
        return same.Count == 1 ? same[0].Key : null;
    }

    /// <summary>One result as the contract's <c>ImportLink</c>; the Connection an entry uses is written by its name.</summary>
    public static JsonObject ToJson(LinkMatchResult r, IReadOnlyList<LinkEntryData> all)
    {
        var e = r.Entry;
        var used = e.Uses ?? (e.Connection is { } k ? all.FirstOrDefault(x => x.Key == k && x.Type == TeamLinks.Connection) : null);
        var connection = used?.Name;
        static JsonArray Strings(IEnumerable<string> items) => new(items.Select(s => (JsonNode?)s).ToArray());
        return new JsonObject
        {
            ["key"] = e.Key, ["type"] = e.Type, ["name"] = e.Name, ["service"] = e.Service.Line(), ["account"] = e.Account,
            ["fields"] = new JsonArray(e.Fields.Select(f => (JsonNode?)new JsonObject { ["key"] = f.Key, ["label"] = f.Label, ["secret"] = f.Secret }).ToArray()),
            ["scopes"] = Strings(e.Scopes), ["connection"] = connection, ["neededBy"] = Strings(e.NeededBy), ["note"] = e.Note,
            ["hidden"] = Strings(e.Hidden), ["rules"] = Strings(e.Rules),
            ["state"] = r.State,
            ["candidates"] = new JsonArray(r.Candidates.Select(c => (JsonNode?)new JsonObject
            {
                ["id"] = c.Id, ["name"] = c.Name, ["service"] = c.Service, ["account"] = c.Account, ["match"] = c.Match, ["works"] = c.Works,
            }).ToArray()),
            ["suggestedId"] = r.SuggestedId, ["differs"] = r.Differs,
            ["setup"] = TeamLinkGuide.ToJson(e, used),
        };
    }
}
