using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Yawble.Core.Ipc;
using Yawble.Core.Storage;

namespace Yawble.Core.Integrations;

/// <summary>
/// What a name in a team's script stands for. <see cref="Name"/> is what to look up: the name as written when the team has no alias of it,
/// else the entry's present name with its kind ("api:Twilio 2"), so it is that entry and no other. <see cref="Alias"/> is the name a team
/// move had to change, with its kind ("email:Twilio") when it counts only that way, and <see cref="Shown"/> the entry's present one; both null
/// without an alias. <see cref="Removed"/>: the entry was deleted, and nothing may stand in for it.
/// </summary>
public sealed record ScriptName(string Name, string? Alias = null, string? Shown = null, bool Removed = false)
{
    /// <summary>What a call by a removed entry's name is refused with.</summary>
    public string RemovedText => $"'{Alias}' was removed";
}

/// <summary>
/// The names of a team's scripts for APIs and mailboxes that a team move renamed here (integration_aliases): "Twilio" is "Twilio 2" for
/// that team, so its scripts work unchanged.
/// - The alias wins over an entry that has exactly that name, for that team only: another "Twilio" turned on for all teams is never used silently.
/// - "api:" and "email:" look only at that kind; a name without one is a mailbox's alias first, then an API's, as a script's call reads it.
/// - A row that is kind_only counts only for a name written with its kind: "email:Twilio" is the mailbox, while plain "Twilio" is read without the row.
/// - The row holds the entry's id, so a rename by hand changes nothing. A deleted entry's name is refused, never given to another.
/// </summary>
public sealed partial class IntegrationService
{
    private const string AliasRemoveMethod = "integrations.aliasRemove";

    /// <summary>What <paramref name="name"/> stands for in the scripts of the team.</summary>
    public ScriptName ScriptNameFor(long teamId, string name) => ScriptNameFor(connectionString, teamId, name);

    /// <inheritdoc cref="ScriptNameFor(long, string)"/>
    public static ScriptName ScriptNameFor(string connectionString, long teamId, string name)
    {
        var (kind, bare) = AliasName(name);
        if (bare.Length == 0) return new ScriptName(name);
        using var c = Db.Open(connectionString);
        if (AliasRow(c, teamId, kind, bare) is not { } row) return new ScriptName(name);
        var now = row.Removed || row.Target is null ? null
            : c.Scalar(row.Kind == "email" ? "SELECT name FROM email_integrations WHERE id = $i;" : "SELECT name FROM apis WHERE id = $i;", ("$i", row.Target)) as string;
        var alias = row.KindOnly ? $"{row.Kind}:{row.Alias}" : row.Alias;
        return now is null ? new ScriptName(name, alias, Removed: true) : new ScriptName($"{row.Kind}:{now}", alias, now);
    }

    /// <summary>The kind a script's name is written with ("api", "email", null for none) and the name without it.</summary>
    private static (string? Kind, string Name) AliasName(string? name)
    {
        var n = (name ?? "").Trim();
        foreach (var kind in new[] { "email", "api" })
            if (n.StartsWith(kind + ":", StringComparison.OrdinalIgnoreCase)) return (kind, n[(kind.Length + 1)..].Trim());
        return (null, n);
    }

    /// <summary>The team's alias a script's name reads: a mailbox's before an API's when the name has no kind, and then never one that is kind_only.</summary>
    private static (long Id, string Alias, string Kind, long? Target, bool Removed, bool KindOnly)? AliasRow(SqliteConnection c, long teamId, string? kind, string name)
    {
        var rows = c.Query("""
            SELECT id, alias, kind, target_id, removed, kind_only FROM integration_aliases
            WHERE team_id = $t AND alias = $n AND (kind = $k OR ($k IS NULL AND kind_only = 0)) ORDER BY kind = 'email' DESC LIMIT 1;
            """, r => (r.GetInt64(0), r.GetString(1), r.GetString(2), r.LongOrNull(3), r.GetInt64(4) == 1, r.GetInt64(5) == 1), ("$t", teamId), ("$n", name), ("$k", kind));
        return rows.Count == 0 ? null : rows[0];
    }

    /// <summary>
    /// integrations.aliases { teamId? }: the names a move changed, of one team or of every team, by team, then alias, then kind:
    /// <c>{teamId, team, kind: "api"|"email", alias, name, removed, kindOnly?}</c>. name is the entry's present one and is left out when the entry was
    /// removed. kindOnly is there, and true, when the alias counts only for a name written with its kind; alias is the name without it all the same.
    /// An alias that is the entry's present name (upper and lower case are the same) is left out, since there is nothing to say; its row stays,
    /// because the scripts need it, and it is listed once the entry is renamed. A removed one is always listed.
    /// </summary>
    private JsonArray AliasList(long? teamId)
    {
        using var c = Open();
        return new JsonArray([.. c.Query("""
            SELECT t.id, t.name, l.kind, l.alias, CASE WHEN l.removed = 1 THEN NULL WHEN l.kind = 'email' THEN e.name ELSE a.name END, l.kind_only
            FROM integration_aliases l JOIN teams t ON t.id = l.team_id
            LEFT JOIN apis a ON l.kind = 'api' AND a.id = l.target_id
            LEFT JOIN email_integrations e ON l.kind = 'email' AND e.id = l.target_id
            WHERE ($t IS NULL OR l.team_id = $t) AND (l.removed = 1 OR l.alias IS NOT COALESCE(e.name, a.name))
            ORDER BY t.name COLLATE NOCASE, t.id, l.alias, l.kind;
            """, r =>
            {
                var row = new JsonObject { ["teamId"] = r.GetInt64(0), ["team"] = r.GetString(1), ["kind"] = r.GetString(2), ["alias"] = r.GetString(3) };
                if (!r.IsDBNull(4)) row["name"] = r.GetString(4);
                row["removed"] = r.IsDBNull(4);
                if (r.GetInt64(5) == 1) row["kindOnly"] = true;
                return (JsonNode?)row;
            }, ("$t", teamId))]);
    }

    /// <summary>
    /// integrations.aliasRemove { name, teamId }: the team's scripts read the name as any other again. The person's at this computer's
    /// window only. A name that is both a mailbox's and an API's alias: the one a script reads, the mailbox's; "api:name" names the API's.
    /// One that is kind_only is named with its kind only. No such alias: nothing to do.
    /// </summary>
    private JsonNode AliasRemove(string name, long teamId)
    {
        if (Provenance.Actor.Current?.Via != Provenance.Actor.App) throw new RpcException("forbidden", Link.RemoteAccess.MoveWindowOnlyRefusal);
        var (kind, bare) = AliasName(name);
        if (bare.Length == 0) throw new ArgumentException("which name?");
        using var c = Open();
        if (AliasRow(c, teamId, kind, bare) is { } row) c.Exec("DELETE FROM integration_aliases WHERE id = $i;", ("$i", row.Id));
        return new JsonObject { ["ok"] = true };
    }
}
