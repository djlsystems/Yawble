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
        // The two halves one after the other, through the text that crosses the cloud, so the preview is what the halves say together.
        var plan = PlanJson(PlanItems(req.Setup, req.Links)).ToJsonString();
        return PreviewFromPlan(plan) ?? new LinkPreview([], [], [], [], [], [], []);
    }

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

    /// <summary>Whether <paramref name="name"/> is what a move calls an entry of this type when <paramref name="first"/> is taken ("Notes (2)" for "Notes").</summary>
    internal static bool IsNumbered(string type, string first, string name) => name.Length > first.Length
        && Enumerable.Range(2, MaxNameTries - 1).Any(n => string.Equals(SuffixOf(type)(first, n), name, StringComparison.OrdinalIgnoreCase));

    /// <summary>Whether a created entry needs a password or a sign-in typed on this computer, and which: the Connection it would be given, or its own variables.</summary>
    private static (bool Needs, string Auth) Needs(SetupEntry e, bool created, SetupEntry? connection)
    {
        if (!created) return (false, "none");   // a reused entry is never written
        if (e.Type == TeamLinks.Connection) return NeedsOf(e);
        if (connection is not null && NeedsOf(connection) is { Needs: true } needs) return needs;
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
