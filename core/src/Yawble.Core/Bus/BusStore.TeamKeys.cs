using System.Text.Json;
using KeyRules = Yawble.Core.Teams.TeamKeys;

namespace Yawble.Core.Bus;

/// <summary>
/// A team's key as Settings > Teams shows it (0098): its uid (text form), its key, whether the org confirmed the key,
/// and its old keys (aliases), oldest first.
/// </summary>
public sealed record TeamKeyRow(long TeamId, string Name, string Uid, string Key, bool KeyConfirmed, IReadOnlyList<string> Aliases);

/// <summary>Who holds a key (0098): the team, and whether it is that team's old key (an alias) rather than its key.</summary>
public sealed record TeamKeyHolder(long TeamId, string TeamName, bool IsAlias);

/// <summary>Team keys and uids (0098 teams.uid, teams.key, teams.key_confirmed, team_key_aliases).</summary>
public sealed partial class BusStore
{
    /// <summary>Every team's key row, in id order.</summary>
    public IReadOnlyList<TeamKeyRow> TeamKeys() => ReadTeamKeys("");

    /// <summary>One team's key row; null when there is no such team.</summary>
    public TeamKeyRow? TeamKey(long teamId) => ReadTeamKeys("WHERE t.id = $id", ("$id", teamId)).SingleOrDefault();

    private List<TeamKeyRow> ReadTeamKeys(string where, params (string, object?)[] args)
    {
        var aliases = new Dictionary<long, List<string>>();
        using (var a = Command("SELECT team_id, key FROM team_key_aliases ORDER BY retired_at, rowid;"))
        using (var r = a.ExecuteReader())
            while (r.Read())
            {
                if (!aliases.TryGetValue(r.GetInt64(0), out var list)) aliases[r.GetInt64(0)] = list = [];
                list.Add(r.GetString(1));
            }
        using var cmd = Command($"SELECT t.id, t.name, t.uid, t.key, t.key_confirmed FROM teams t {where} ORDER BY t.id;", args);
        using var rows = cmd.ExecuteReader();
        var result = new List<TeamKeyRow>();
        while (rows.Read())
        {
            var id = rows.GetInt64(0);
            var uid = rows.IsDBNull(2) ? "" : KeyRules.UidOf((byte[])rows.GetValue(2)).ToString("D");
            result.Add(new TeamKeyRow(id, rows.GetString(1), uid, rows.IsDBNull(3) ? "" : rows.GetString(3), rows.GetInt64(4) == 1,
                aliases.TryGetValue(id, out var own) ? own : []));
        }
        return result;
    }

    /// <summary>The team's uid; null when there is no such team or it has none.</summary>
    public Guid? TeamUid(long teamId) =>
        Scalar<byte[]?>("SELECT uid FROM teams WHERE id = $id;", ("$id", teamId)) is { } bytes ? KeyRules.UidOf(bytes) : null;

    /// <summary>Who holds the key, ignoring case: a team as its key, or a team as one of its old keys; null when free.</summary>
    public TeamKeyHolder? KeyHolder(string key)
    {
        using var cmd = Command("""
            SELECT t.id, t.name, 0 FROM teams t WHERE t.key = $k COLLATE NOCASE
            UNION ALL
            SELECT t.id, t.name, 1 FROM team_key_aliases a JOIN teams t ON t.id = a.team_id WHERE a.key = $k COLLATE NOCASE
            LIMIT 1;
            """, ("$k", key));
        using var r = cmd.ExecuteReader();
        return r.Read() ? new TeamKeyHolder(r.GetInt64(0), r.GetString(1), r.GetInt64(2) == 1) : null;
    }

    /// <summary>Whether any team holds the key, as its key or an old key (ignoring case).</summary>
    public bool KeyTaken(string key) => KeyHolder(key) is not null;

    /// <summary>
    /// Gives the team <paramref name="key"/> (checked by the caller: the rule, and no other team holds it). Its key until
    /// now becomes one of its old keys; the new key, if it was one of its old keys, is one no longer.
    /// </summary>
    public void SetTeamKey(long teamId, string key, bool confirmed)
    {
        var old = Scalar<string?>("SELECT key FROM teams WHERE id = $id;", ("$id", teamId));
        Exec("DELETE FROM team_key_aliases WHERE team_id = $id AND key = $k COLLATE NOCASE;", ("$id", teamId), ("$k", key));
        // The new key may differ from the old one only in case: then there is no old key to keep.
        if (old is not null && !string.Equals(old, key, StringComparison.OrdinalIgnoreCase))
            Exec("INSERT INTO team_key_aliases (key, team_id, retired_at) VALUES ($k, $id, $at);", ("$k", old.ToUpperInvariant()), ("$id", teamId), ("$at", Now()));
        Exec("UPDATE teams SET key = $k, key_confirmed = $c WHERE id = $id;", ("$k", key), ("$c", confirmed ? 1 : 0), ("$id", teamId));
    }

    /// <summary>Marks the team's key confirmed by the org (or not).</summary>
    public void SetTeamKeyConfirmed(long teamId, bool confirmed) =>
        Exec("UPDATE teams SET key_confirmed = $c WHERE id = $id;", ("$c", confirmed ? 1 : 0), ("$id", teamId));

    /// <summary>A clash the org found for a team: a value another team of the org holds. Kept until a later confirm finds it freed.</summary>
    public sealed record StoredKeyClash(string TeamUid, Yawble.Core.Teams.TeamKeyClash Clash);

    /// <summary>The clashes the org found, for every team.</summary>
    public IReadOnlyList<StoredKeyClash> KeyClashes()
    {
        if (AppDefault(ClashesKey) is not { } json) return [];
        try { return JsonSerializer.Deserialize<List<StoredKeyClash>>(json) ?? []; }
        catch (JsonException) { return []; }
    }

    /// <summary>Replaces the clashes of one team (empty: none left).</summary>
    public void SetKeyClashes(string teamUid, IReadOnlyList<Yawble.Core.Teams.TeamKeyClash> clashes)
    {
        var all = KeyClashes().Where(c => !string.Equals(c.TeamUid, teamUid, StringComparison.OrdinalIgnoreCase)).ToList();
        all.AddRange(clashes.Select(c => new StoredKeyClash(teamUid, c)));
        SetAppDefault(ClashesKey, all.Count == 0 ? null : JsonSerializer.Serialize(all));
    }

    /// <summary>Drops one old key of a team, and the clashes recorded for it. True when the team had it.</summary>
    public bool ReleaseTeamKeyAlias(long teamId, string key)
    {
        var uid = Scalar<string?>("SELECT uid FROM teams WHERE id = $id;", ("$id", teamId));
        var had = Scalar<long>("SELECT COUNT(*) FROM team_key_aliases WHERE team_id = $id AND key = $k COLLATE NOCASE;", ("$id", teamId), ("$k", key)) > 0;
        Exec("DELETE FROM team_key_aliases WHERE team_id = $id AND key = $k COLLATE NOCASE;", ("$id", teamId), ("$k", key));
        if (uid is not null)
        {
            var all = KeyClashes();
            var kept = all.Where(c => !(string.Equals(c.TeamUid, uid, StringComparison.OrdinalIgnoreCase) && c.Clash.Kind == "alias"
                && string.Equals(c.Clash.Value, key, StringComparison.OrdinalIgnoreCase))).ToList();
            if (kept.Count != all.Count) SetAppDefault(ClashesKey, kept.Count == 0 ? null : JsonSerializer.Serialize(kept));
        }
        return had;
    }

    /// <summary>Where the uids of deleted teams the org has not yet freed are kept (app_defaults).</summary>
    public const string PendingDeletesKey = "teams.pendingKeyDeletes";

    /// <summary>The deleted teams whose keys and branch part the org still holds.</summary>
    public IReadOnlyList<string> PendingKeyDeletes()
    {
        if (AppDefault(PendingDeletesKey) is not { } json) return [];
        try { return JsonSerializer.Deserialize<List<string>>(json) ?? []; }
        catch (JsonException) { return []; }
    }

    /// <summary>Adds (or, with <paramref name="pending"/> false, removes) a deleted team's uid from the list the org must still be told.</summary>
    public void SetPendingKeyDelete(string uid, bool pending)
    {
        var all = PendingKeyDeletes().Where(u => !string.Equals(u, uid, StringComparison.OrdinalIgnoreCase)).ToList();
        if (pending) all.Add(uid);
        SetAppDefault(PendingDeletesKey, all.Count == 0 ? null : JsonSerializer.Serialize(all));
    }

    /// <summary>Where the clashes are kept (app_defaults).</summary>
    public const string ClashesKey = "teams.keyClashes";

    /// <summary>The teams the migration gave a key, still there, for the one-time notice; empty once dismissed.</summary>
    public IReadOnlyList<TeamKeyRow> TeamKeyNotice()
    {
        if (AppDefault(KeyRules.NoticeKey) is not { } json) return [];
        long[] ids;
        try { ids = JsonSerializer.Deserialize<long[]>(json) ?? []; }
        catch (JsonException) { return []; }
        var wanted = ids.ToHashSet();
        return TeamKeys().Where(t => wanted.Contains(t.TeamId)).ToList();
    }

    /// <summary>The notice is dismissed: it does not come back.</summary>
    public void DismissTeamKeyNotice() => SetAppDefault(KeyRules.NoticeKey, null);
}
