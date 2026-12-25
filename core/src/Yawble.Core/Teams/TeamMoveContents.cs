using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Yawble.Core.Board;
using Yawble.Core.Bus;
using Yawble.Core.Scripts;
using Yawble.Core.Storage;

namespace Yawble.Core.Teams;

/// <summary>How large a team is: its database rows, and about how large the package of an essentials export is.</summary>
public sealed record MoveSize(long DbBytes, long EstimateBytes)
{
    /// <summary>The preview's <c>size</c>; without <c>fileBytes</c> when the folder was not measured in time.</summary>
    public JsonObject ToJson(MoveFiles? files)
    {
        var size = new JsonObject { ["dbBytes"] = DbBytes };
        if (files is not null) size["fileBytes"] = files.Bytes;
        size["estimateBytes"] = EstimateBytes;
        return size;
    }
}

/// <summary>The bytes of files on the disk: of a team's whole folder, or of everything a running move counts.</summary>
public sealed record MoveFiles(long Bytes);

/// <summary>
/// What comes along when a team moves, as the source's preview lists it for the person: members, repositories, scripts with their triggers, and open work.
/// It goes to the cloud, so it holds names and words only: no path, no address, no file pattern, no instruction and no setting. Each list is cut to its
/// cap and its total counts everything.
/// </summary>
internal static class TeamMoveContents
{
    public const int MaxMembers = 200, MaxRepositories = 100, MaxScripts = 100, MaxTriggers = 10;
    public const int MaxName = 100, MaxRole = 40, MaxVersion = 40, MaxRepository = 200, MaxTriggerText = 100;

    private const string Off = " (off)";

    /// <summary>At most <paramref name="max"/> characters, never cut through the middle of a character of two halves.</summary>
    public static string Cut(string text, int max) =>
        text.Length <= max ? text : text[..(char.IsHighSurrogate(text[max - 1]) ? max - 1 : max)];

    /// <summary>
    /// The preview's <c>app</c>: this computer's version and that it answers what the Move dialog asks. With <c>dialog</c> the cloud stops a move early for
    /// a name or a key that is taken, or a full disk, so both sides answer it only together with those fields. <c>schema</c> is the number of this app's
    /// newest migration: a computer with a lower one refuses the package, so the move is stopped before anything is paused.
    /// </summary>
    public static JsonObject App(string? version = null) =>
        new() { ["version"] = Cut(version ?? CoreInfo.Version, MaxVersion), ["dialog"] = 1, ["schema"] = SchemaMigrator.Newest };

    /// <summary>The team's agents, each with the role it was hired for, else manager or member. Scripts have a list of their own.</summary>
    public static JsonObject Members(SqliteConnection c, long teamId) =>
        List("members", MaxMembers, c.Query("SELECT name, coalesce(nullif(trim(hire_role), ''), role) FROM members WHERE team_id = $t AND kind = 'agent' ORDER BY id;",
            r => (Name: r.GetString(0), Role: r.GetString(1)), ("$t", teamId)).ToList(),
            m => new JsonObject { ["name"] = Cut(m.Name, MaxName), ["role"] = Cut(m.Role, MaxRole) });

    /// <summary>The repositories the package will carry, each by the name a program gives ("main" for the team's own) and its base branch.</summary>
    public static JsonObject Repositories(SqliteConnection c, long teamId, string? appRoot)
    {
        var repos = new List<(string Name, string Branch)>();
        if (appRoot is not null && StoredPaths.TeamRoot(c, appRoot, teamId) is { } teamRoot)
            repos.AddRange(c.Query("""
                SELECT name, base_branch, path FROM (
                    SELECT 0 AS extra, 'main' AS name, base_branch, path FROM team_repos WHERE team_id = $t
                    UNION ALL SELECT 1, name, base_branch, path FROM team_extra_repos WHERE team_id = $t AND writable = 1)
                WHERE path <> '' ORDER BY extra, name;
                """, r => (Name: r.GetString(0), Branch: r.GetString(1), Path: r.GetString(2)), ("$t", teamId)).ToList()
                .Where(r => Directory.Exists(StoredPaths.Whole(teamRoot, r.Path))).Select(r => (r.Name, r.Branch)));
        return List("repositories", MaxRepositories, repos, r => new JsonObject { ["name"] = Cut(r.Name, MaxRepository), ["branch"] = Cut(r.Branch, MaxRepository) });
    }

    /// <summary>The scripts the team uses, by name, each with its triggers.</summary>
    public static JsonObject Scripts(SqliteConnection c, long teamId, IReadOnlyList<TriggerRow> triggers)
    {
        var of = triggers.ToLookup(t => t.MemberId);
        return List("scripts", MaxScripts, c.Query("SELECT s.name, u.member_id FROM script_uses u JOIN scripts s ON s.id = u.script_id WHERE u.team_id = $t ORDER BY s.name COLLATE NOCASE, u.id;",
            r => (Name: r.GetString(0), Member: r.GetInt64(1)), ("$t", teamId)).ToList(),
            s => new JsonObject
            {
                ["name"] = Cut(s.Name, MaxName),
                ["triggers"] = new JsonArray([.. of[s.Member].Take(MaxTriggers).Select(t => (JsonNode)new JsonObject { ["kind"] = "schedule", ["text"] = TriggerText(t) })]),
            });
    }

    /// <summary>When the trigger fires, in words, without a folder or file pattern; one that is switched off ends in "(off)", also when the words are cut.</summary>
    public static string TriggerText(TriggerRow t)
    {
        var when = ScriptTriggerSchedules.WhenWithoutFolder(t);
        return t.Enabled ? Cut(when, MaxTriggerText) : Cut(when, MaxTriggerText - Off.Length) + Off;
    }

    /// <summary>
    /// What is still open: backlog items not marked implemented (the only state that is the person's word that one is finished) and not archived, the open
    /// deliverables, the board's cards outside Done, and the members with a run going.
    /// </summary>
    public static JsonObject Work(SqliteConnection c, long teamId, int openDeliverables, int running) => new()
    {
        ["work"] = new JsonObject
        {
            ["backlog"] = c.ScalarLong("SELECT count(*) FROM backlog_items WHERE team_id = $t AND state <> 'implemented' AND archived_at IS NULL;", ("$t", teamId)),
            ["openDeliverables"] = openDeliverables,
            ["openCards"] = c.ScalarLong("SELECT count(*) FROM board_cards WHERE team_id = $t AND lane <> $done AND cleared_at IS NULL;", ("$t", teamId), ("$done", Lanes.Done)),
            ["running"] = running,
        },
    };

    private static JsonObject List<T>(string field, int max, IReadOnlyCollection<T> all, Func<T, JsonObject> item) => new()
    {
        [field] = new JsonArray([.. all.Take(max).Select(i => (JsonNode)item(i))]), [field + "Total"] = all.Count,
    };
}
