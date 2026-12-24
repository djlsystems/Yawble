using System.Globalization;
using Microsoft.Data.Sqlite;
using Yawble.Core.Email;
using Yawble.Core.Storage;

namespace Yawble.Core.Teams;

/// <summary>The states of an entry in the preview.</summary>
public static class LinkPreviewState
{
    public const string Create = "create", Reuse = "reuse", NotCreated = "notCreated";
}

/// <summary>What the preview says of one entry of the package: what <see cref="TeamLinkCreate.Apply"/> would do with it.</summary>
/// <param name="State"><see cref="LinkPreviewState.Create"/>, <see cref="LinkPreviewState.Reuse"/> or <see cref="LinkPreviewState.NotCreated"/>.</param>
/// <param name="As">The name here when it differs from the package's (created under another name, or reused under another one); else null.</param>
/// <param name="Why">Why it is not created; else null.</param>
/// <param name="Off">A created or reused MCP server or CLI: it stays off until the person allows it.</param>
/// <param name="Auth"><c>password</c>, <c>signin</c> or <c>none</c>.</param>
public sealed record LinkPreviewEntry(string Key, string Type, string Name, string State, string? As, string? Why, bool Off, bool NeedsSecret, string Auth, string Where, bool WhereCut);

/// <summary>One item of a list of the preview, as the wire names it (<c>name</c> and <c>kind</c>; <c>where</c>, <c>whereCut</c>, <c>why</c> and <c>as</c> where the list has them).</summary>
public sealed record LinkPreviewItem(string Name, string Kind, string? Where = null, bool WhereCut = false, string? Why = null, string? As = null);

/// <summary>
/// What a move that creates would do on this computer, by names only: the six lists of the dialog. <see cref="Entries"/> has every entry of the
/// package, a Connection too; the lists leave out a Connection that an integration of the package uses (the dialog names that integration).
/// </summary>
public sealed record LinkPreview(
    IReadOnlyList<LinkPreviewEntry> Entries, IReadOnlyList<LinkPreviewItem> Create, IReadOnlyList<LinkPreviewItem> Reuse, IReadOnlyList<LinkPreviewItem> NeedSecret,
    IReadOnlyList<LinkPreviewItem> Off, IReadOnlyList<LinkPreviewItem> NotCreated, IReadOnlyList<LinkPreviewItem> Renamed);

public sealed partial class TeamLinkCreate
{
    /// <summary>The longest <c>where</c> the preview carries.</summary>
    public const int MaxWhere = 300;

    /// <summary>
    /// One pure read: what <see cref="Apply"/> would do with this package on this computer's rows. It writes nothing, starts nothing, calls nothing and
    /// reads no secret. It uses the code of <see cref="Apply"/> for matching (<see cref="TeamLinkMatch.Match"/>, <see cref="SameOf"/>), for the checks of
    /// each kind (<see cref="CheckEntry"/>, <see cref="HiddenWhy"/>) and for naming (<see cref="NameTaken"/> and the suffix of the kind), and counts the
    /// names that entries of the same package would take. Not known to it: a reused API, website or mailbox that cannot be linked to the team when
    /// <see cref="Apply"/> runs (a row that went in between), and what another writer takes in between.
    /// </summary>
    public LinkPreview Preview(LinkCreateRequest req)
    {
        var entries = new List<LinkPreviewEntry>();
        var reserved = new List<(string Type, string Name)>();
        IReadOnlyList<LinkMatchResult> matches;
        using var c = Db.Open(connectionString);
        matches = TeamLinkMatch.Match(req.Links, TeamLinks.Candidates(c));
        var matchOf = new Dictionary<string, LinkMatchResult>(StringComparer.Ordinal);
        foreach (var m in matches) matchOf.TryAdd(m.Entry.Key, m);
        var made = new Dictionary<string, SetupEntry>(StringComparer.Ordinal);   // the Connections this move would make, by key

        var skipped = req.Setup.Skipped.Select(s => new LinkPreviewEntry("", s.Type, s.Name, LinkPreviewState.NotCreated, null, s.Why, false, false, "none", "", false)).ToList();
        foreach (var e in req.Setup.Entries.Where(e => e.Type == TeamLinks.Connection).Concat(req.Setup.Entries.Where(e => e.Type != TeamLinks.Connection)))
        {
            if (e.NotCreated is not null) { entries.Add(Not(e, e.NotCreated)); continue; }
            if (HiddenWhy(e) is { } hidden) { entries.Add(Not(e, hidden)); continue; }

            if (matchOf.TryGetValue(e.Key, out var match) && match.Entry.Type == e.Type && SameOf(match, e) is { } same)
            {
                var renamedHere = e.Type != TeamLinks.Connection && TeamMoveCreated.AliasKind(e.Type) is not null && !string.Equals(same.Name, e.Name, StringComparison.OrdinalIgnoreCase);
                entries.Add(Of(e, LinkPreviewState.Reuse, renamedHere ? same.Name : null, null));
                continue;
            }

            try
            {
                CheckEntry(e);
                string name;
                var reusedCli = false;
                if (e.Type == TeamLinks.Cli)
                {
                    name = CheckCliName(e);
                    // A CLI is found by its command name: a row of that name is the same program, never a second one under another name.
                    if (c.Query("SELECT name FROM integrations WHERE name = $n;", r => r.GetString(0), ("$n", name)).FirstOrDefault() is { } have) { name = have; reusedCli = true; }
                }
                else name = e.Name;
                if (!reusedCli) name = FreeName(c, e.Type, name, SuffixOf(e.Type), reserved);
                if (reusedCli) { entries.Add(Of(e, LinkPreviewState.Reuse, null, null)); continue; }
                reserved.Add((e.Type, name));
                if (e.Type == TeamLinks.Connection) made[e.Key] = e;
                entries.Add(Of(e, LinkPreviewState.Create, string.Equals(name, e.Name, StringComparison.OrdinalIgnoreCase) ? null : name, null));
            }
            catch (CreateFailure ex) { entries.Add(Not(e, ex.Message)); }
        }

        // what a created entry needs (only an entry this move makes is ever given a secret), and which Connections an integration of the package uses
        var byKey = req.Setup.Entries.ToDictionary(e => e.Key, StringComparer.Ordinal);
        var used = new HashSet<string>(req.Setup.Entries.Where(e => e.Type != TeamLinks.Connection && e.Connection is not null).Select(e => e.Connection!), StringComparer.Ordinal);
        var done = new List<LinkPreviewEntry>();
        foreach (var p in entries)
        {
            var e = byKey.GetValueOrDefault(p.Key);
            if (e is null || p.State == LinkPreviewState.NotCreated) { done.Add(p); continue; }
            var connection = e.Connection is { } ck && made.TryGetValue(ck, out var own) && ConnectionFits(e.Type, own.ConnectionKind ?? "secret") ? own : null;
            var (needs, auth) = Needs(e, p.State == LinkPreviewState.Create, connection);
            var (where, cut) = Where(e, connection);
            done.Add(p with
            {
                Off = e.Type is TeamLinks.Mcp or TeamLinks.Cli, NeedsSecret = needs, Auth = auth,
                Where = needs ? where : "", WhereCut = needs && cut,
            });
        }
        done.InsertRange(0, skipped.Count == 0 ? [] : skipped);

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

    private static LinkPreviewEntry Not(SetupEntry e, string why) => new(e.Key, e.Type, e.Name, LinkPreviewState.NotCreated, null, why, false, false, "none", "", false);

    private static LinkPreviewEntry Of(SetupEntry e, string state, string? asName, string? why) => new(e.Key, e.Type, e.Name, state, asName, why, false, false, "none", "", false);

    /// <summary>The first free name for an entry of this type, by the rule of <see cref="MakeEntry"/>: the entry's own name, then the suffix of its kind.</summary>
    private static string FreeName(SqliteConnection c, string type, string first, Func<string, int, string> suffix, IReadOnlyCollection<(string Type, string Name)> reserved)
    {
        for (var n = 1; n <= MaxNameTries; n++)
        {
            var name = n == 1 ? first : suffix(first, n);
            if (!NameTaken(c, null, type, name, reserved)) return name;
        }
        throw new CreateFailure("no free name was found for it");
    }

    /// <summary>The way a taken name of this kind is numbered.</summary>
    internal static Func<string, int, string> SuffixOf(string type) => type switch
    {
        TeamLinks.Api or TeamLinks.Website => SuffixForApi,
        TeamLinks.Mcp => McpSuffix,
        TeamLinks.Cli => (n, i) => throw new CreateFailure("a CLI of that name is already here"),
        _ => Suffix,
    };

    /// <summary>Whether a created entry needs a password or a sign-in typed on this computer, and which: the Connection it would be given, or its own variables.</summary>
    private static (bool Needs, string Auth) Needs(SetupEntry e, bool created, SetupEntry? connection)
    {
        if (!created) return (false, "none");   // a reused entry is never written
        if (e.Type == TeamLinks.Connection) return NeedsOf(e);
        if (connection is not null) return NeedsOf(connection);
        if (e.Type == TeamLinks.Mcp && e.Transport != "http" && e.Env.Any(v => v.Secret || (v.Open && !v.Secret))) return (true, "password");
        return (false, "none");
    }

    private static (bool Needs, string Auth) NeedsOf(SetupEntry connection)
    {
        if (connection.ConnectionKind == "oauth") return (true, "signin");
        return connection.Fields.Any(f => f.Secret || f.Open) ? (true, "password") : (false, "none");
    }

    /// <summary>The address or command the secret would go to, cut at <see cref="MaxWhere"/>; and whether it was cut.</summary>
    private static (string Where, bool Cut) Where(SetupEntry e, SetupEntry? connection)
    {
        var text = e.Type switch
        {
            TeamLinks.Api or TeamLinks.Website => e.BaseUrl ?? "",
            TeamLinks.Mcp => e.Transport == "http" ? e.Url ?? "" : string.Join(' ', new[] { e.Command ?? "" }.Concat(e.Args)).Trim(),
            TeamLinks.Cli => e.Name,
            TeamLinks.Email => connection?.Fields.FirstOrDefault(f => f.Key == EmailConnection.AddressKey)?.Value ?? "",
            _ => "",
        };
        return text.Length > MaxWhere ? (text[..MaxWhere], true) : (text, false);
    }
}
