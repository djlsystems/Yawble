using System.Text.Json.Nodes;

namespace Yawble.Core.Teams;

/// <summary>One entry of <c>move.ready</c>'s lists: its name here, its kind, and its name on the old computer when that differs. No address.</summary>
public sealed record MoveLinkItem(string Name, string Kind, string? Was = null);

/// <summary>
/// What a move that creates tells the cloud about the team's Connections and integrations, by the rule of the preview: a Connection is an item of its
/// own only when no integration of the package uses it, else what it still needs stands at the integrations that use it.
/// </summary>
/// <param name="NeedSecret">What the person must still type or sign in to.</param>
/// <param name="Off">The MCP servers and CLIs that wait for the person's Allow, so not a reused one that is on for all teams here.</param>
public sealed record MoveLinkLists(IReadOnlyList<MoveLinkItem> Created, IReadOnlyList<MoveLinkItem> Reused, IReadOnlyList<MoveLinkItem> NeedSecret, IReadOnlyList<MoveLinkItem> Off)
{
    /// <summary>The longest list of the message.</summary>
    public const int MaxItems = 50;

    public static MoveLinkLists Of(SetupData setup, LinkCreateResult made)
    {
        var created = ByKey(made.Created);
        var reused = ByKey(made.Reused);
        var missing = made.Missing.Select(m => m.Key).ToHashSet(StringComparer.Ordinal);
        var kinds = new Dictionary<string, string>(StringComparer.Ordinal);   // the Connections made here, by key
        foreach (var e in setup.Entries)
            if (e.Type == TeamLinks.Connection && created.ContainsKey(e.Key)) kinds.TryAdd(e.Key, e.ConnectionKind ?? "secret");
        var used = setup.Entries.Where(e => e.Type != TeamLinks.Connection && e.Connection is not null).Select(e => e.Connection!).ToHashSet(StringComparer.Ordinal);

        bool ConnectionNeeds(string key) => kinds.TryGetValue(key, out var kind) && (kind == "oauth" || missing.Contains(key));
        List<MoveLinkItem> c = [], r = [], n = [], o = [];
        foreach (var e in setup.Entries.Where(e => e.Type == TeamLinks.Connection && !used.Contains(e.Key)).Concat(setup.Entries.Where(e => e.Type != TeamLinks.Connection)))
        {
            var isNew = created.TryGetValue(e.Key, out var here);
            if (!isNew && !reused.TryGetValue(e.Key, out here)) continue;
            var name = TeamLinkCreate.CleanText(here!.Name, TeamLinkCreate.MaxWireName);
            var item = new MoveLinkItem(name, e.Type, string.Equals(here.Name, e.Name, StringComparison.OrdinalIgnoreCase) ? null : TeamLinkCreate.CleanText(e.Name, TeamLinkCreate.MaxWireName));
            (isNew ? c : r).Add(item);
            var needs = isNew && (e.Type == TeamLinks.Connection ? ConnectionNeeds(e.Key)
                : missing.Contains(e.Key) || (e.Connection is { } ck && kinds.TryGetValue(ck, out var kind) && TeamLinkCreate.ConnectionFits(e.Type, kind) && ConnectionNeeds(ck)));
            if (needs) n.Add(item);
            if (e.Type is TeamLinks.Mcp or TeamLinks.Cli && !here.OnForAll) o.Add(item);
        }
        return new MoveLinkLists(c, r, n, o);
    }

    private static Dictionary<string, LinkMade> ByKey(IReadOnlyList<LinkMade> entries)
    {
        var byKey = new Dictionary<string, LinkMade>(StringComparer.Ordinal);
        foreach (var m in entries) byKey.TryAdd(m.Key, m);
        return byKey;
    }

    /// <summary>Puts <c>linksCreated</c>, <c>linksReused</c>, <c>linksNeedSecret</c> and <c>linksOff</c> into the message; an empty list is <c>[]</c>.</summary>
    public void AddTo(JsonObject message)
    {
        static JsonArray List(IReadOnlyList<MoveLinkItem> items) => new([.. items.Take(MaxItems).Select(i =>
        {
            var o = new JsonObject { ["name"] = i.Name, ["kind"] = i.Kind };
            if (i.Was is not null) o["was"] = i.Was;
            return (JsonNode?)o;
        })]);
        message["linksCreated"] = List(Created);
        message["linksReused"] = List(Reused);
        message["linksNeedSecret"] = List(NeedSecret);
        message["linksOff"] = List(Off);
    }

    /// <summary>
    /// The two counts of a move that carried secrets: the team's variables together with the values written into created entries, and what the person
    /// must set again: the variables that were not restored, each field a created entry still has open, and one for each sign-in.
    /// </summary>
    public static (int Carried, int SetAgain) Count(ImportedSecrets variables, LinkCreateResult made) =>
        (variables.Restored.Count + made.ValuesWritten,
            variables.SetAgainItems.Count(i => i.Kind == SecretItem.TeamEnvKind) + made.Missing.Sum(m => m.SecretFields.Count + m.OpenFields.Count) + made.NeedsReconnect.Count);
}
