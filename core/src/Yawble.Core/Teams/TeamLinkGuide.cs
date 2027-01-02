using System.Text.Json.Nodes;

namespace Yawble.Core.Teams;

/// <summary>
/// What a file's entry says about how it is set up (the entry's optional <c>setup</c>): a Connection's kind, an API's documentation address, and how
/// an API or a remote MCP server signs in. Never a value of a sign-in. A part that held a secret is <see cref="TeamLinkClean.Hidden"/>, whole.
/// </summary>
public sealed record LinkFileSetup(string? ConnectionKind = null, string? DocsUrl = null, string? AuthType = null, string? AuthName = null);

/// <summary>
/// The guided setup's half of an entry: the optional <c>setup</c> in the file, cleaned the same way when it is written and when it is read, and the
/// <c>setup</c> of an ImportLink, from which the window fills its forms. The file is not trusted: a part that was hidden or cut is never given as if
/// it were whole, and nothing at all is given when a text holds characters that cannot be seen.
/// </summary>
internal static class TeamLinkGuide
{
    private static readonly string[] ConnectionKinds = ["secret", "oauth", "website", "email"];
    private static readonly string[] ApiAuthTypes = ["bearer", "header", "query", "basic", "oauth2"];
    private static readonly string[] McpAuthTypes = ["none", "bearer", "header", "oauth"];

    public const string BlockedWhy = "the file's text for it holds hidden characters: set it up by hand";

    // ---- in the file

    /// <summary>The setup of an entry of this type with every part cleaned; null when nothing is left. An unknown value is absent.</summary>
    public static LinkFileSetup? Clean(string type, LinkService service, LinkFileSetup raw)
    {
        LinkFileSetup clean;
        switch (type)
        {
            case TeamLinks.Connection:
                clean = new LinkFileSetup(ConnectionKind: ConnectionKinds.Contains(raw.ConnectionKind) ? raw.ConnectionKind : null);
                break;
            case TeamLinks.Api:
                clean = SignIn(ApiAuthTypes, raw) with { DocsUrl = CleanDocs(raw.DocsUrl) };
                break;
            case TeamLinks.Mcp when !string.IsNullOrEmpty(service.Address):
                clean = SignIn(McpAuthTypes, raw);
                break;
            default:
                return null;
        }
        return clean == new LinkFileSetup() ? null : clean;
    }

    private static LinkFileSetup SignIn(string[] known, LinkFileSetup raw) => !known.Contains(raw.AuthType) ? new LinkFileSetup()
        : new LinkFileSetup(AuthType: raw.AuthType, AuthName: raw.AuthType is "header" or "query" ? CleanName(raw.AuthName) : null);

    private static string? CleanDocs(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var hidden = new HashSet<string>(StringComparer.Ordinal);
        var clean = TeamLinkClean.Url(text, hidden, "docsUrl");
        // A password or a fragment is taken out without a mark in the text: the whole address is then hidden, so it never looks complete.
        if (hidden.Count > 0 || IsHidden(clean)) return TeamLinkClean.Hidden;
        // Kept, so that the reader sees them and fills in nothing (Unseen).
        if (TeamLinkSetup.HasHiddenCharacters(clean)) return TeamLinkClean.Cut(clean, TeamLinks.MaxService);
        if (!Uri.TryCreate(clean, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https") || u.Host.Length == 0 || u.UserInfo.Length > 0) return null;
        return TeamLinkClean.Cut(clean, TeamLinks.MaxService);
    }

    private static string? CleanName(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var hidden = new HashSet<string>(StringComparer.Ordinal);
        var clean = TeamLinkClean.Text(text.Trim(), hidden, "authName");
        return hidden.Count > 0 || IsHidden(clean) ? TeamLinkClean.Hidden : TeamLinkClean.Cut(clean, TeamLinks.MaxName);
    }

    /// <summary>The <c>setup</c> object of a file's entry, or null when there is nothing to say.</summary>
    public static JsonObject? ToFile(LinkFileSetup? setup)
    {
        if (setup is null) return null;
        var o = new JsonObject();
        if (setup.ConnectionKind is not null) o["kind"] = setup.ConnectionKind;
        if (setup.DocsUrl is not null) o["docsUrl"] = setup.DocsUrl;
        if (setup.AuthType is not null) o["authType"] = setup.AuthType;
        if (setup.AuthName is not null) o["authName"] = setup.AuthName;
        return o.Count == 0 ? null : o;
    }

    /// <summary>The setup of a file's entry, cleaned again; null when it has none (an older file) or nothing of it is known.</summary>
    public static LinkFileSetup? FromFile(JsonNode? node, string type, LinkService service)
    {
        if (node is not JsonObject o) return null;
        string? Str(string key) => o[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
        return Clean(type, service, new LinkFileSetup(Str("kind"), Str("docsUrl"), Str("authType"), Str("authName")));
    }

    // ---- for the window

    private static bool IsHidden(string text) => text.Contains(TeamLinkClean.Hidden, StringComparison.Ordinal);

    private static bool IsCut(string text, int max) => text.Length == max && text[^1] == '\u2026';

    /// <summary>The text when it is whole; null, with its part named, when something was left out of it or it was cut.</summary>
    private static string? Whole(string? text, int max, string part, ISet<string> missing)
    {
        if (string.IsNullOrEmpty(text)) return null;
        if (!IsHidden(text) && !IsCut(text, max)) return text;
        missing.Add(part);
        return null;
    }

    /// <summary>A Connection's kind: what the file says, else what its fields say.</summary>
    private static string KindOf(LinkEntryData e)
    {
        if (e.Setup?.ConnectionKind is { } kind) return kind;
        bool Has(string key) => e.Fields.Any(f => string.Equals(f.Key, key, StringComparison.Ordinal));
        return Has("imapHost") ? "email" : Has("site") ? "website" : Has("client_id") || Has("token_endpoint") ? "oauth" : "secret";
    }

    /// <summary>Whether a text that a form would be filled from holds characters that cannot be seen. A note is only shown, as plain text, so it does not count.</summary>
    private static bool Unseen(LinkEntryData e)
    {
        var s = e.Service;
        var texts = new[] { e.Name, e.Account, s.Address, s.Command, s.Imap, s.Smtp, s.Provider, e.Setup?.DocsUrl, e.Setup?.AuthName }
            .Concat(s.Args ?? []).Concat(e.Fields.SelectMany(f => new[] { f.Key, f.Label }));
        return TeamLinkSetup.ShowsNothing(e.Name) || texts.Any(TeamLinkSetup.HasHiddenCharacters);
    }

    /// <summary>The contract's <c>LinkSetup</c> of an entry; <paramref name="uses"/> is the entry of the Connection it uses, or null when that is not known.</summary>
    public static JsonObject ToJson(LinkEntryData e, LinkEntryData? uses)
    {
        if (Unseen(e) || (uses is not null && Unseen(uses))) return Shape(null, new LinkService(), null, null, null, [], BlockedWhy);
        var missing = new HashSet<string>(StringComparer.Ordinal);
        Whole(e.Name, TeamLinks.MaxName, "label", missing);
        var setup = e.Setup;
        return Shape(e.Type == TeamLinks.Connection ? KindOf(e) : null, WholeService(e, missing), Whole(setup?.DocsUrl, TeamLinks.MaxService, "docsUrl", missing), setup,
            uses is null ? null : UsesJson(uses), missing, null, Whole(setup?.AuthName, TeamLinks.MaxName, "authName", missing));
    }

    private static JsonObject Shape(string? kind, LinkService s, string? docsUrl, LinkFileSetup? setup, JsonObject? uses, IEnumerable<string> missing, string? blocked, string? authName = null) => new()
    {
        ["connectionKind"] = kind, ["address"] = s.Address, ["command"] = s.Command, ["args"] = Strings(s.Args ?? []), ["imap"] = s.Imap, ["smtp"] = s.Smtp, ["provider"] = s.Provider,
        ["docsUrl"] = docsUrl, ["authType"] = setup?.AuthType, ["authName"] = authName, ["uses"] = uses, ["hidden"] = Strings(Ordered(missing)), ["blocked"] = blocked,
    };

    /// <summary>
    /// The service with only its whole parts. The file's own list of hidden parts counts too: a part can be left out with no mark in the text (a
    /// password in an address). A list of arguments as long as the limit may have lost some, so it is not whole.
    /// </summary>
    private static LinkService WholeService(LinkEntryData e, ISet<string> missing)
    {
        var s = e.Service;
        var addressHidden = e.Hidden.Contains("address");
        if (addressHidden) missing.Add("address");
        string? Address(string? text, int max) => Whole(text, max, "address", missing) is { } whole && !addressHidden ? whole : null;
        // A server's "host:port" is cut in its middle when the host was: no host holds that character.
        string? Server(string? text)
        {
            if (text is null || !text.Contains('\u2026')) return Address(text, TeamLinks.MaxName);
            missing.Add("address");
            return null;
        }
        var args = s.Args ?? [];
        var argsHidden = e.Hidden.Contains("args");
        if (argsHidden) missing.Add("args");
        var command = Whole(s.Command, TeamLinks.MaxName, "args", missing);
        // With arguments, what was left out is one of them or is marked in the command; without, it can only be the command.
        if (argsHidden && args.Count == 0) command = null;
        // A file written on Windows has the program's ending; the lookup, the install text and the choice of a file go by the name without it.
        if (command is not null) command = TeamLinkClean.WithoutWindowsEnding(command);
        var whole = args.Select(a => a.Length == 0 || Whole(a, TeamLinks.MaxService, "args", missing) is not null).ToList();
        if (args.Count >= TeamLinks.MaxArgs) missing.Add("args");
        var keep = !argsHidden && args.Count < TeamLinks.MaxArgs && whole.All(w => w);
        return new LinkService(Address(s.Address, TeamLinks.MaxService), command, keep ? args : [], Server(s.Imap), Server(s.Smtp), Address(s.Provider, TeamLinks.MaxName));
    }

    private static JsonObject UsesJson(LinkEntryData e)
    {
        var missing = new HashSet<string>(e.Hidden, StringComparer.Ordinal);
        var service = WholeService(e, missing);
        var fields = e.Fields.Where(f => Whole(f.Key, TeamLinks.MaxLabel, "label", missing) is not null & (f.Label.Length == 0 || Whole(f.Label, TeamLinks.MaxLabel, "label", missing) is not null)).ToList();
        var (name, account, note) = (Whole(e.Name, TeamLinks.MaxName, "label", missing), Whole(e.Account, TeamLinks.MaxAccount, "account", missing), Whole(e.Note, TeamLinks.MaxNote, "note", missing));
        return new JsonObject
        {
            ["name"] = name ?? "", ["connectionKind"] = KindOf(e), ["account"] = account,
            ["fields"] = new JsonArray([.. fields.Select(f => (JsonNode?)new JsonObject { ["key"] = f.Key, ["label"] = f.Label, ["secret"] = f.Secret })]),
            ["note"] = note ?? "", ["hidden"] = Strings(Ordered(missing)), ["imap"] = service.Imap, ["smtp"] = service.Smtp,
        };
    }

    private static readonly string[] Parts = ["address", "args", "account", "note", "label", "docsUrl", "authName"];

    private static IEnumerable<string> Ordered(IEnumerable<string> missing) => Parts.Where(missing.Contains);

    private static JsonArray Strings(IEnumerable<string> items) => new([.. items.Select(s => (JsonNode?)s)]);
}
