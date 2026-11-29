using System.Globalization;
using System.Text.Json.Nodes;

namespace Yawble.Core.Scripts;

/// <summary>
/// A Manager's proposal of a script for its team: a new script (<see cref="ScriptProposalKind.New"/>), or that a script
/// that exists be enabled on the team (<see cref="ScriptProposalKind.Enable"/>; <paramref name="ScriptId"/> is that script).
/// </summary>
/// <param name="Does">What the script would do.</param>
/// <param name="Replaces">The repeated work it would take over (which deliverables, which steps).</param>
/// <param name="Trigger">What should start it, in words; null when the Manager named none.</param>
/// <param name="Files">The Manager's draft files (path to text); null when it gave none.</param>
/// <param name="State">open, created, later or never.</param>
public sealed record ScriptProposal(long Id, long TeamId, string Team, string Name, string Does, string Replaces, string? Trigger, JsonObject? Files,
    string ProposedBy, string State, long? ScriptId, string CreatedAt, string? AnsweredAt, string Kind = ScriptProposalKind.New);

public static class ScriptProposalKind
{
    public const string New = "new", Enable = "enable";
}

public static class ScriptProposalState
{
    public const string Open = "open", Created = "created", Later = "later", Never = "never";
}

/// <summary>The Managers' proposals of scripts (migration 0066; the kind since 0071).</summary>
public sealed class ScriptProposals(string connectionString, TimeProvider? clock = null)
{
    public const int MaxFiles = 20, MaxFileChars = 60_000, MaxTextChars = 2_000;

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    private const string Columns =
        "p.id, p.team_id, t.name, p.name, p.does, p.replaces, p.trigger, p.files, p.proposed_by, p.state, p.script_id, p.created_at, p.answered_at, p.kind";

    /// <param name="scriptId">For <see cref="ScriptProposalKind.Enable"/>: the script that exists.</param>
    public ScriptProposal Add(long teamId, string name, string does, string replaces, string? trigger, JsonObject? files, string proposedBy,
        string kind = ScriptProposalKind.New, long? scriptId = null)
    {
        using var c = Storage.Db.Open(connectionString);
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            INSERT INTO script_proposals (team_id, name, does, replaces, trigger, files, proposed_by, created_at, kind, script_id)
            VALUES ($t, $n, $d, $r, $g, $f, $by, $now, $k, $s) RETURNING id;
            """;
        cmd.Parameters.AddWithValue("$t", teamId);
        cmd.Parameters.AddWithValue("$n", name);
        cmd.Parameters.AddWithValue("$d", does);
        cmd.Parameters.AddWithValue("$r", replaces);
        cmd.Parameters.AddWithValue("$g", (object?)trigger ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$f", (object?)files?.ToJsonString() ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$by", proposedBy);
        cmd.Parameters.AddWithValue("$now", Now());
        cmd.Parameters.AddWithValue("$k", kind);
        cmd.Parameters.AddWithValue("$s", (object?)scriptId ?? DBNull.Value);
        return Get((long)cmd.ExecuteScalar()!)!;
    }

    public ScriptProposal? Get(long id) => Query("WHERE p.id = $a", ("$a", id)).SingleOrDefault();

    /// <summary>The proposals waiting for the person, oldest first: of one team, or of all.</summary>
    public IReadOnlyList<ScriptProposal> Open(long? teamId = null) => teamId is { } t
        ? Query("WHERE p.state = 'open' AND p.team_id = $a ORDER BY p.id", ("$a", t))
        : Query("WHERE p.state = 'open' ORDER BY p.id");

    /// <summary>Every proposal of a team, newest first.</summary>
    public IReadOnlyList<ScriptProposal> OfTeam(long teamId) => Query("WHERE p.team_id = $a ORDER BY p.id DESC", ("$a", teamId));

    /// <summary>Records the person's answer to an open proposal (with the script made, or enabled); false when it is not open.</summary>
    public bool Answer(long id, string state, long? scriptId = null)
    {
        using var c = Storage.Db.Open(connectionString);
        using var cmd = c.CreateCommand();
        cmd.CommandText = "UPDATE script_proposals SET state = $s, script_id = COALESCE($i, script_id), answered_at = $now WHERE id = $id AND state = 'open';";
        cmd.Parameters.AddWithValue("$s", state);
        cmd.Parameters.AddWithValue("$i", (object?)scriptId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$now", Now());
        cmd.Parameters.AddWithValue("$id", id);
        return cmd.ExecuteNonQuery() > 0;
    }

    private string Now() => _clock.GetUtcNow().UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);

    private List<ScriptProposal> Query(string tail, params (string, object)[] args)
    {
        using var c = Storage.Db.Open(connectionString);
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT {Columns} FROM script_proposals p JOIN teams t ON t.id = p.team_id {tail};";
        foreach (var (n, v) in args) cmd.Parameters.AddWithValue(n, v);
        using var r = cmd.ExecuteReader();
        var list = new List<ScriptProposal>();
        while (r.Read())
            list.Add(new ScriptProposal(r.GetInt64(0), r.GetInt64(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5),
                r.IsDBNull(6) ? null : r.GetString(6), r.IsDBNull(7) ? null : JsonNode.Parse(r.GetString(7)) as JsonObject, r.GetString(8), r.GetString(9),
                r.IsDBNull(10) ? null : r.GetInt64(10), r.GetString(11), r.IsDBNull(12) ? null : r.GetString(12), r.GetString(13)));
        return list;
    }
}
