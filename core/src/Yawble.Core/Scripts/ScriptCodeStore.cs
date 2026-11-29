using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Yawble.Core.Concierge;

namespace Yawble.Core.Scripts;

/// <summary>One message of a script's chat with its code concierge (0067).</summary>
public sealed record ScriptCodeMessage(long Id, long ScriptId, string Role, string Text, string At, string? State, string? Error, string? Cli,
    IReadOnlyList<ConciergeToolUse> Tools, ScriptChanges? Changes, string? SavedCommit, string? Undo)
{
    public const string UndoReady = "ready", UndoDone = "undone";
}

/// <summary>The real names a script's code may use: its team's integrations, agent members and host tasks.</summary>
public sealed record ScriptTeamNames(IReadOnlyList<string> Integrations, IReadOnlyList<string> Members, IReadOnlyList<string> HostTasks);

/// <summary>
/// What the code concierge keeps: each script's chat, the agent and the model picked for it, and (read only) the names of the
/// things its team has. A script's chat goes when the script does.
/// </summary>
public sealed class ScriptCodeStore(string connectionString, TimeProvider? clock = null)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    private const string Columns = "id, script_id, role, text, at, state, error, cli, tools, changes, saved_commit, undo";

    /// <summary>The agent picked for a script's chat; null when none was picked.</summary>
    public string? Agent(long scriptId) => Scalar("SELECT code_agent FROM scripts WHERE id = $s;", ("$s", scriptId)) as string;

    /// <summary>Picks the agent. The model picked for the script (0070) is kept only when <paramref name="keepModel"/>: a model belongs to its agent.</summary>
    public void SetAgent(long scriptId, string? agent, bool keepModel = false) =>
        Execute($"UPDATE scripts SET code_agent = $a{(keepModel ? "" : ", code_model = NULL")} WHERE id = $s;", ("$a", (object?)agent ?? DBNull.Value), ("$s", scriptId));

    /// <summary>The model picked for a script's chat (0070); null: the agent's default.</summary>
    public string? Model(long scriptId) => Scalar("SELECT code_model FROM scripts WHERE id = $s;", ("$s", scriptId)) as string;

    /// <summary>Picks the model of the script's agent; null or empty: the agent's default.</summary>
    public void SetModel(long scriptId, string? model) =>
        Execute("UPDATE scripts SET code_model = $m WHERE id = $s;", ("$m", string.IsNullOrEmpty(model) ? DBNull.Value : model), ("$s", scriptId));

    public long AddUser(long scriptId, string text) =>
        Convert.ToInt64(Scalar("INSERT INTO script_code_messages (script_id, role, text, at) VALUES ($s, 'user', $t, $at) RETURNING id;",
            ("$s", scriptId), ("$t", text), ("$at", Now())), CultureInfo.InvariantCulture);

    /// <summary>The agent's account of a turn, with what the turn changed; <paramref name="undo"/>: Undo can put the files back.</summary>
    public long AddAssistant(long scriptId, string text, string state, string? error, string cli, IReadOnlyList<ConciergeToolUse> tools,
        ScriptChanges changes, string? savedCommit, bool undo) =>
        Convert.ToInt64(Scalar("""
            INSERT INTO script_code_messages (script_id, role, text, at, state, error, cli, tools, changes, saved_commit, undo)
            VALUES ($s, 'assistant', $t, $at, $state, $e, $cli, $tools, $changes, $commit, $undo) RETURNING id;
            """,
            ("$s", scriptId), ("$t", text), ("$at", Now()), ("$state", state), ("$e", (object?)error ?? DBNull.Value), ("$cli", cli),
            ("$tools", JsonSerializer.Serialize(tools, Json)), ("$changes", JsonSerializer.Serialize(changes, Json)),
            ("$commit", (object?)savedCommit ?? DBNull.Value), ("$undo", undo ? (object)ScriptCodeMessage.UndoReady : DBNull.Value)), CultureInfo.InvariantCulture);

    public IReadOnlyList<ScriptCodeMessage> Messages(long scriptId) =>
        Query($"SELECT {Columns} FROM script_code_messages WHERE script_id = $s ORDER BY id;", ("$s", scriptId));

    public ScriptCodeMessage? Message(long id) => Query($"SELECT {Columns} FROM script_code_messages WHERE id = $i;", ("$i", id)).SingleOrDefault();

    /// <summary>The newest turn's account, the only one Undo is offered for.</summary>
    public ScriptCodeMessage? LatestTurn(long scriptId) =>
        Query($"SELECT {Columns} FROM script_code_messages WHERE script_id = $s AND role = 'assistant' ORDER BY id DESC LIMIT 1;", ("$s", scriptId)).SingleOrDefault();

    /// <summary>No earlier turn of the script can be undone any more (a new turn starts).</summary>
    public void ClearUndo(long scriptId) =>
        Execute("UPDATE script_code_messages SET undo = NULL WHERE script_id = $s AND undo = 'ready';", ("$s", scriptId));

    public void Undone(long id) => Execute("UPDATE script_code_messages SET undo = 'undone' WHERE id = $i;", ("$i", id));

    /// <summary>The team's integrations (those it may use), agent members and host tasks, by name.</summary>
    public ScriptTeamNames TeamNames(long teamId) => new(
        Names("SELECT a.name FROM apis a WHERE a.enabled_all = 1 OR EXISTS (SELECT 1 FROM api_teams t WHERE t.api_id = a.id AND t.team_id = $t) ORDER BY a.name;", teamId),
        Names("SELECT name || CASE role WHEN 'manager' THEN ' (the Manager)' ELSE '' END FROM members WHERE team_id = $t AND kind = 'agent' ORDER BY role, name;", teamId),
        Names("SELECT name FROM host_tasks WHERE team_id = $t ORDER BY name;", teamId));

    private string Now() => _clock.GetUtcNow().ToString("O", CultureInfo.InvariantCulture);

    private List<string> Names(string sql, long teamId)
    {
        using var c = Storage.Db.Open(connectionString);
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("$t", teamId);
        using var r = cmd.ExecuteReader();
        var list = new List<string>();
        while (r.Read()) list.Add(r.GetString(0));
        return list;
    }

    private List<ScriptCodeMessage> Query(string sql, params (string, object)[] args)
    {
        using var c = Storage.Db.Open(connectionString);
        using var cmd = Command(c, sql, args);
        using var r = cmd.ExecuteReader();
        var list = new List<ScriptCodeMessage>();
        while (r.Read())
        {
            string? Text(int i) => r.IsDBNull(i) ? null : r.GetString(i);
            list.Add(new ScriptCodeMessage(r.GetInt64(0), r.GetInt64(1), r.GetString(2), r.GetString(3), r.GetString(4), Text(5), Text(6), Text(7),
                Text(8) is { } tools ? JsonSerializer.Deserialize<List<ConciergeToolUse>>(tools, Json) ?? [] : [],
                Text(9) is { } changes ? JsonSerializer.Deserialize<ScriptChanges>(changes, Json) : null, Text(10), Text(11)));
        }
        return list;
    }

    private void Execute(string sql, params (string, object)[] args)
    {
        using var c = Storage.Db.Open(connectionString);
        using var cmd = Command(c, sql, args);
        cmd.ExecuteNonQuery();
    }

    private object? Scalar(string sql, params (string, object)[] args)
    {
        using var c = Storage.Db.Open(connectionString);
        using var cmd = Command(c, sql, args);
        return cmd.ExecuteScalar() is { } v and not DBNull ? v : null;
    }

    private static SqliteCommand Command(SqliteConnection c, string sql, (string, object)[] args)
    {
        var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value);
        return cmd;
    }
}
