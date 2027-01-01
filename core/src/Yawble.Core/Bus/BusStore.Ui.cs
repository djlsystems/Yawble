namespace Yawble.Core.Bus;

/// <summary>A member as the UI lists it: the bus row plus its 0006 settings. <paramref name="Role"/> is manager or member;
/// <paramref name="HireRole"/> is the catalog role it was hired as (0059), null when hired without one.</summary>
public sealed record MemberRow(
    long Id, long TeamId, string Team, string Name, string Role, string Cli, string Instructions, string Model, string Credential, string? HireRole = null);

public sealed record TeamRow(long Id, string Name, string? RepoPath, string CreatedAt, string? PausedAt = null, string? ArchivedAt = null, int? DeliverableExpiryDays = null, string? DrainState = null)
{
    public bool Paused => PausedAt is not null;
    public bool Archived => ArchivedAt is not null;
}

/// <summary>The UI's reads and edits of teams and members (0002_bus plus 0006_ui).</summary>
public sealed partial class BusStore
{
    public IReadOnlyList<TeamRow> Teams() => ReadTeams("");

    /// <summary>One team by id; null when there is none. One row read.</summary>
    public TeamRow? Team(long id) => ReadTeams("WHERE t.id = $id", ("$id", id)).SingleOrDefault();

    /// <summary>The id of the team of this name that has a member; null when there is none. One row read.</summary>
    public long? TeamIdOf(string name) =>
        Scalar<long?>("SELECT t.id FROM teams t WHERE t.name = $n AND EXISTS (SELECT 1 FROM members m WHERE m.team_id = t.id);", ("$n", name));

    private List<TeamRow> ReadTeams(string where, params (string, object?)[] args)
    {
        using var cmd = Command($"SELECT t.id, t.name, s.repo_path, t.created_at, t.paused_at, t.archived_at, s.deliverable_expiry_days, t.drain_state FROM teams t LEFT JOIN team_settings s ON s.team_id = t.id {where} ORDER BY t.id;", args);
        using var r = cmd.ExecuteReader();
        var list = new List<TeamRow>();
        while (r.Read())
            list.Add(new TeamRow(r.GetInt64(0), r.GetString(1), r.IsDBNull(2) ? null : Yawble.Core.Teams.StoredPaths.Whole(AppDataRoot, r.GetString(2)), r.GetString(3),
                r.IsDBNull(4) ? null : r.GetString(4), r.IsDBNull(5) ? null : r.GetString(5), r.IsDBNull(6) ? null : r.GetInt32(6), r.IsDBNull(7) ? null : r.GetString(7)));
        return list;
    }

    /// <summary>The members that are a script's (members.kind), every team's.</summary>
    public IReadOnlySet<long> ScriptMemberIds()
    {
        using var cmd = Command("SELECT id FROM members WHERE kind = 'script';");
        using var r = cmd.ExecuteReader();
        var set = new HashSet<long>();
        while (r.Read()) set.Add(r.GetInt64(0));
        return set;
    }

    // ---- team actions (0016) ----

    /// <summary>Teams that take no new runs: paused or archived.</summary>
    public IReadOnlySet<long> HeldTeams()
    {
        using var cmd = Command("SELECT id FROM teams WHERE paused_at IS NOT NULL OR archived_at IS NOT NULL;");
        using var r = cmd.ExecuteReader();
        var set = new HashSet<long>();
        while (r.Read()) set.Add(r.GetInt64(0));
        return set;
    }

    public void SetPaused(long teamId, bool paused) =>
        Exec("UPDATE teams SET paused_at = $at WHERE id = $id;", ("$at", paused ? Now() : null), ("$id", teamId));

    /// <summary>Whether the organization's Kill Switch holds every team paused on this computer (0110).</summary>
    public bool KillHeld() => Scalar<long>("SELECT count(*) FROM kill_switch_hold;") > 0;

    /// <summary>Sets or clears the Kill Switch hold. Setting it twice keeps the first time.</summary>
    public void SetKillHeld(bool held)
    {
        if (held) Exec("INSERT OR IGNORE INTO kill_switch_hold (id, held_at) VALUES (1, $at);", ("$at", Now()));
        else Exec("DELETE FROM kill_switch_hold;");
    }

    /// <summary>The team's drain (0105): its state ("draining" or "drained"), the state it had before ("running" or "paused") and when it began; null when it is not draining.</summary>
    public (string State, string Prior, string StartedAt)? DrainOf(long teamId)
    {
        using var cmd = Command("SELECT drain_state, drain_prior, drain_started_at FROM teams WHERE id = $id;", ("$id", teamId));
        using var r = cmd.ExecuteReader();
        if (!r.Read() || r.IsDBNull(0)) return null;
        return (r.GetString(0), r.IsDBNull(1) ? "running" : r.GetString(1), r.IsDBNull(2) ? "" : r.GetString(2));
    }

    /// <summary>Records the team's drain, or clears it when <paramref name="state"/> is null. The start time and prior state stay while the state changes.</summary>
    public void SetDrain(long teamId, string? state, string? prior = null)
    {
        if (state is null)
            Exec("UPDATE teams SET drain_state = NULL, drain_prior = NULL, drain_started_at = NULL WHERE id = $id;", ("$id", teamId));
        else if (prior is not null)
            Exec("UPDATE teams SET drain_state = $s, drain_prior = $p, drain_started_at = $at WHERE id = $id;", ("$s", state), ("$p", prior), ("$at", Now()), ("$id", teamId));
        else
            Exec("UPDATE teams SET drain_state = $s WHERE id = $id;", ("$s", state), ("$id", teamId));
    }

    /// <summary>The teams that are draining now (not yet drained): a restart finishes their drain.</summary>
    public IReadOnlyList<long> DrainingTeams()
    {
        using var cmd = Command("SELECT id FROM teams WHERE drain_state = 'draining' ORDER BY id;");
        using var r = cmd.ExecuteReader();
        var list = new List<long>();
        while (r.Read()) list.Add(r.GetInt64(0));
        return list;
    }

    /// <summary>Writes the write-ahead log into the database file and empties it, so a copy of the file alone is whole.</summary>
    public void CheckpointWal() => Exec("PRAGMA wal_checkpoint(TRUNCATE);");

    public void SetArchived(long teamId, bool archived) =>
        Exec(archived ? "UPDATE teams SET archived_at = $at, paused_at = coalesce(paused_at, $at) WHERE id = $id;" : "UPDATE teams SET archived_at = NULL WHERE id = $id;",
            ("$at", Now()), ("$id", teamId));

    /// <summary>The team's queued runs leave the queue (its work stays undelivered and queues again on resume).</summary>
    public void DequeueTeamRuns(long teamId) =>
        Exec("DELETE FROM run_queue WHERE kind = 'run' AND member_id IN (SELECT id FROM members WHERE team_id = $t);", ("$t", teamId));

    public string TeamEnvJson(long teamId) => Scalar<string?>("SELECT env FROM teams WHERE id = $id;", ("$id", teamId)) ?? "{}";

    public void SetTeamEnv(long teamId, string json) => Exec("UPDATE teams SET env = $e WHERE id = $id;", ("$e", json), ("$id", teamId));

    /// <summary>"Allow localhost (macOS)" (0054): off unless the person turned it on for this team.</summary>
    public bool TeamAllowsLocalhost(long teamId) => Scalar<long?>("SELECT allow_localhost FROM teams WHERE id = $id;", ("$id", teamId)) is { } v && v != 0;

    public void SetTeamAllowsLocalhost(long teamId, bool on) => Exec("UPDATE teams SET allow_localhost = $v WHERE id = $id;", ("$v", on ? 1 : 0), ("$id", teamId));

    /// <summary>New hiring is on unless the person turned it off for this team.</summary>
    public bool TeamAllowsHiring(long teamId) => Scalar<long?>("SELECT allow_hiring FROM teams WHERE id = $id;", ("$id", teamId)) is not { } v || v != 0;

    public void SetTeamAllowsHiring(long teamId, bool on) => Exec("UPDATE teams SET allow_hiring = $v WHERE id = $id;", ("$v", on ? 1 : 0), ("$id", teamId));

    /// <summary>A member's instructions that have not started: dropped, and its queue place with them. The count.</summary>
    public int DropWaiting(long memberId, string qualified)
    {
        var n = Scalar<long>("SELECT count(*) FROM pending_deliveries WHERE subscriber = $s AND started = 0;", ("$s", qualified));
        Exec("DELETE FROM pending_deliveries WHERE subscriber = $s AND started = 0;", ("$s", qualified));
        Exec("DELETE FROM run_queue WHERE member_id = $m AND kind = 'run';", ("$m", memberId));
        return (int)n;
    }

    /// <summary>Deletes a team, everything of its members on the bus and its code events (its messages stay in the log).</summary>
    public void DeleteTeam(long teamId)
    {
        foreach (var m in TeamMembers(teamId))
        {
            Exec("DELETE FROM subscriptions WHERE subscriber = $s;", ("$s", m.Qualified));
            Exec("DELETE FROM cursors WHERE subscriber = $s;", ("$s", m.Qualified));
            Exec("DELETE FROM pending_deliveries WHERE subscriber = $s;", ("$s", m.Qualified));
            Exec("DELETE FROM member_settings WHERE member_id = $id;", ("$id", m.Id));
            Exec("DELETE FROM member_policy WHERE member_id = $id;", ("$id", m.Id));
        }
        Exec("DELETE FROM run_queue WHERE member_id IN (SELECT id FROM members WHERE team_id = $t);", ("$t", teamId));
        // The Monitor's code events go with the team.
        Exec("DELETE FROM code_events WHERE team_id = $t;", ("$t", teamId));
        Exec("DELETE FROM teams WHERE id = $t;", ("$t", teamId));
    }

    public IReadOnlyList<MemberRow> MemberRows(long? teamId = null, long? memberId = null)
    {
        using var cmd = Command(
            """
            SELECT m.id, m.team_id, t.name, m.name, m.role, m.cli, m.instructions, coalesce(s.model, ''), coalesce(s.credential, 'default'), m.hire_role
            FROM members m JOIN teams t ON t.id = m.team_id LEFT JOIN member_settings s ON s.member_id = m.id
            WHERE ($team IS NULL OR m.team_id = $team) AND ($id IS NULL OR m.id = $id)
            ORDER BY m.team_id, CASE m.role WHEN 'manager' THEN 0 ELSE 1 END, m.id;
            """, ("$team", teamId), ("$id", memberId));
        using var r = cmd.ExecuteReader();
        var list = new List<MemberRow>();
        while (r.Read())
        {
            list.Add(new MemberRow(r.GetInt64(0), r.GetInt64(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5),
                r.GetString(6), r.GetString(7), r.GetString(8), r.IsDBNull(9) ? null : r.GetString(9)));
        }
        return list;
    }

    public void SetTeamRepo(long teamId, string? repoPath) =>
        Exec("""
            INSERT INTO team_settings (team_id, repo_path, updated_at) VALUES ($t, $r, $at)
            ON CONFLICT (team_id) DO UPDATE SET repo_path = excluded.repo_path, updated_at = excluded.updated_at;
            """, ("$t", teamId), ("$r", repoPath is null ? null : Yawble.Core.Teams.StoredPaths.Store(AppDataRoot, repoPath)), ("$at", Now()));

    public void UpdateMember(long memberId, string cli, string instructions, string model, string credential)
    {
        Exec("UPDATE members SET cli = $c, instructions = $i WHERE id = $id;", ("$c", cli), ("$i", instructions), ("$id", memberId));
        Exec("""
            INSERT INTO member_settings (member_id, model, credential, updated_at) VALUES ($id, $m, $cr, $at)
            ON CONFLICT (member_id) DO UPDATE SET model = excluded.model, credential = excluded.credential, updated_at = excluded.updated_at;
            """, ("$id", memberId), ("$m", model), ("$cr", credential), ("$at", Now()));
    }

    /// <summary>
    /// Deletes a member with everything that addresses it: subscriptions, cursor, pending deliveries, queue entry,
    /// runs and their items (cascade), settings and policy. Its messages stay in the log. Its network and folder asks still waiting for the
    /// person are closed (a later hire with the same name starts with none); returns how many of each.
    /// </summary>
    public (int NetworkAsks, int FolderAsks) DeleteMember(MemberRef member)
    {
        var closed = Integrations.NetworkAskService.CloseForRemovedMember(_connection, _tx, member.Id, member.TeamId, member.Qualified, Now());
        var closedFolders = Integrations.FolderAskService.CloseForRemovedMember(_connection, _tx, member.Id, Now());
        Exec("DELETE FROM subscriptions WHERE subscriber = $s;", ("$s", member.Qualified));
        Exec("DELETE FROM cursors WHERE subscriber = $s;", ("$s", member.Qualified));
        Exec("DELETE FROM pending_deliveries WHERE subscriber = $s;", ("$s", member.Qualified));
        Exec("DELETE FROM member_settings WHERE member_id = $id;", ("$id", member.Id));
        Exec("DELETE FROM member_policy WHERE member_id = $id;", ("$id", member.Id));
        Exec("DELETE FROM members WHERE id = $id;", ("$id", member.Id));
        return (closed, closedFolders);
    }

    /// <summary>
    /// needs_decision messages from a team's members that the person has not answered yet (<see cref="DecisionAnswers"/>):
    /// a question is answered by a reply to it, or by a later reply to another question of the same member in the same
    /// deliverable (a second run asking twice). A nudge or any other later tell in the person's name answers nothing.
    /// Only questions in deliverables that have not ended: one in a completed, closed or expired deliverable is an old
    /// question (<see cref="OldDecisions"/>), not an open one. Nor is one in a deliverable that a deleted copy of the team left
    /// and the team brought back: the question came back with it, and that one is open.
    /// </summary>
    public IReadOnlyList<Message> OpenDecisions(string team) =>
        ReadOpenDecisions(
            """
            type = $type AND source LIKE $prefix ESCAPE '\'
            """,
            ("$type", MessageTypes.NeedsDecision), ("$prefix", TeamPrefix(team)));

    /// <summary>
    /// Every team's open questions (<see cref="OpenDecisions(string)"/>'s rule) from one statement, by team name, oldest
    /// first within a team. A reader that shows all teams asks once, not once per team.
    /// </summary>
    public IReadOnlyDictionary<string, IReadOnlyList<Message>> OpenDecisionsByTeam() =>
        ReadOpenDecisions("type = $type AND instr(source, '/') > 1", ("$type", MessageTypes.NeedsDecision))
            .GroupBy(m => m.Source[..m.Source.IndexOf('/')], StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<Message>)[.. g], StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The open questions among these messages, oldest first. One statement, which also says which of them are in a deliverable of a
    /// deleted team; only when one is, the deliverables that could have replaced it are read, once for all of them.
    /// </summary>
    private List<Message> ReadOpenDecisions(string where, params (string, object?)[] args)
    {
        var open = new List<Message>();
        var left = new HashSet<long>();
        using (var cmd = Command(
            $"""
            SELECT seq, type, payload, source, correlation_id, causation_seq, depth, occurred_at,
                   EXISTS (SELECT 1 FROM deliverable_heads d WHERE d.id = messages.correlation_id AND d.team_id IS NOT NULL AND d.number IS NOT NULL
                           AND d.team_id NOT IN (SELECT id FROM teams))
            FROM messages WHERE {where}{Unanswered}{NotEnded} ORDER BY seq;
            """, args))
        using (var r = cmd.ExecuteReader())
            while (r.Read())
            {
                var m = new Message(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetInt64(4),
                    r.IsDBNull(5) ? null : r.GetInt64(5), r.GetInt32(6), ParseTime(r.GetString(7)));
                open.Add(m);
                if (r.GetInt64(8) != 0) left.Add(m.CorrelationId);
            }
        if (left.Count == 0) return open;
        var teams = Teams();
        var teamById = teams.ToDictionary(t => t.Id);
        var byQualified = AllMembers().GroupBy(m => m.Qualified, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        // The row that came back has the same number (it is part of the key), so no other deliverable is read.
        var heads = BusFacts.HeadsOfTeams(DeliverableHeads(numberedAs: left), teamById, teams.ToDictionary(t => t.Name, StringComparer.OrdinalIgnoreCase),
            byQualified, teamId: null, only: null);
        var replaced = BusFacts.ReplacedOf(this, heads, teamById);
        open.RemoveAll(m => replaced.ContainsKey(m.CorrelationId));
        return open;
    }

    /// <summary>
    /// A team's old questions, oldest first: unanswered (the same <see cref="DecisionAnswers"/> rule) in deliverables that
    /// have ended, each with how its deliverable ended and when (its newest end; for an expiry, its last activity, as the
    /// Deliverables page's endedAt). One statement.
    /// </summary>
    public IReadOnlyList<OldDecision> OldDecisions(string team)
    {
        using var cmd = Command(
            $"""
            SELECT m.seq, m.type, m.payload, m.source, m.correlation_id, m.causation_seq, m.depth, m.occurred_at, e.type, e.occurred_at, e.payload
            FROM messages m JOIN deliverable_heads h ON h.id = m.correlation_id JOIN messages e ON e.seq = h.last_end
            WHERE m.type = $type AND m.source LIKE $prefix ESCAPE '\'
              AND (h.last_instr IS NULL OR h.last_instr < h.last_end)
              AND {DecisionAnswers.UnansweredSql("m")}
            ORDER BY m.seq;
            """,
            ("$type", MessageTypes.NeedsDecision), ("$prefix", TeamPrefix(team)));
        using var r = cmd.ExecuteReader();
        var list = new List<OldDecision>();
        while (r.Read())
        {
            var question = new Message(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetInt64(4),
                r.IsDBNull(5) ? null : r.GetInt64(5), r.GetInt32(6), ParseTime(r.GetString(7)));
            var endType = r.GetString(8);
            var endedAt = ParseTime(r.GetString(9));
            // As the Deliverables page's endedAt: an expired deliverable ended at its last activity (the expiry's endedAt).
            if (endType == MessageTypes.DeliverableExpired) endedAt = ExpiredEnd(r.GetString(10)) ?? endedAt;
            list.Add(new OldDecision(question, OldDecision.StateOf(endType), endedAt));
        }
        return list;
    }

    private static string TeamPrefix(string team) => team.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "/%";

    // Not answered: no reply to the question, and no later reply to another question of the same asker in the deliverable.
    private static readonly string Unanswered = "\n  AND " + DecisionAnswers.UnansweredSql("messages");

    // Its deliverable has not ended (BusStore.DeliverableEnded's rule: no end newer than its newest instruction).
    private const string NotEnded =
        "\n  AND NOT EXISTS (SELECT 1 FROM deliverable_heads h WHERE h.id = messages.correlation_id" +
        " AND h.last_end IS NOT NULL AND (h.last_instr IS NULL OR h.last_instr < h.last_end))";

    /// <summary>A member's newest run (its card shows the reason: completed, failed, stopped...), found through ix_runs_member.</summary>
    public RunRow? LastRun(long memberId) =>
        ReadRuns("WHERE member_id = $m ORDER BY id DESC LIMIT 1", ("$m", memberId)).FirstOrDefault();
}
