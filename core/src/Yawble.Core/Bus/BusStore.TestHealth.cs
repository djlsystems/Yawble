using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Yawble.Core.Bus;

/// <summary>The reads behind the test-health review item.</summary>
public sealed partial class BusStore
{
    private const string LastTestHealthReviewSql =
        "SELECT seq, occurred_at FROM messages WHERE type LIKE 'agent.instruction.%' AND instr(payload, '\"testHealthReview\"') > 0 " +
        "AND json_valid(payload) AND json_extract(payload, '$.testHealthReview') = $t ORDER BY seq DESC LIMIT 1;";

    /// <summary>The newest test-health review item queued for this team: its seq and when it was queued; null before the first.</summary>
    public (long Seq, DateTimeOffset At)? LastTestHealthReviewItem(long teamId)
    {
        using var cmd = Command(LastTestHealthReviewSql, ("$t", teamId));
        using var r = cmd.ExecuteReader();
        return r.Read() ? (r.GetInt64(0), DateTimeOffset.Parse(r.GetString(1), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)) : null;
    }

    /// <summary>When the last test-health review was queued for this team, as stored (ISO 8601); null before the first. Read on the caller's connection (Team settings' line).</summary>
    public static string? LastTestHealthReviewAt(SqliteConnection connection, long teamId)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = LastTestHealthReviewSql;
        cmd.Parameters.AddWithValue("$t", teamId);
        using var r = cmd.ExecuteReader();
        return r.Read() ? r.GetString(1) : null;
    }

    /// <summary>When the last test-health review was queued for this team; null before the first.</summary>
    public DateTimeOffset? LastTestHealthReview(long teamId) => LastTestHealthReviewItem(teamId)?.At;

    /// <summary>Whether a test-health review of this team is queued or running: its deliverable has not ended.</summary>
    public bool OpenTestHealthReview(long teamId)
    {
        using var cmd = Command(
            "SELECT seq FROM messages WHERE type LIKE 'agent.instruction.%' AND instr(payload, '\"testHealthReview\"') > 0 " +
            "AND json_valid(payload) AND json_extract(payload, '$.testHealthReview') = $t ORDER BY seq DESC;", ("$t", teamId));
        var seqs = new List<long>();
        using (var r = cmd.ExecuteReader())
            while (r.Read()) seqs.Add(r.GetInt64(0));
        return seqs.Any(s => !DeliverableEnded(s));
    }

    /// <summary>
    /// When each deliverable of this team that was declared complete after message <paramref name="afterSeq"/> was last declared,
    /// not counting the retrospectives and reviews the app roots itself.
    /// </summary>
    public IReadOnlyList<DateTimeOffset> CompletedDeliverablesSince(long teamId, long afterSeq)
    {
        using var cmd = Command(
            """
            SELECT max(m.occurred_at) FROM messages m
            JOIN deliverable_teams dt ON dt.deliverable = m.correlation_id AND dt.team_id = $t
            JOIN messages root ON root.seq = m.correlation_id
            WHERE m.type = $done AND m.seq > $after
              AND instr(root.payload, '"retroOf"') = 0 AND instr(root.payload, '"lessonsReview"') = 0 AND instr(root.payload, '"testHealthReview"') = 0
            GROUP BY m.correlation_id;
            """, ("$t", teamId), ("$after", afterSeq), ("$done", MessageTypes.DeliverableCompleted));
        using var r = cmd.ExecuteReader();
        var list = new List<DateTimeOffset>();
        while (r.Read()) list.Add(DateTimeOffset.Parse(r.GetString(0), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind));
        return list;
    }

    /// <summary>The team a test-health review item is for, when this message is one (its payload's testHealthReview); null otherwise.</summary>
    public static long? TestHealthReviewOf(Message m) => TestHealthReviewOf(m.Type, m.Payload);

    /// <summary><see cref="TestHealthReviewOf(Message)"/> from a message's type and payload.</summary>
    public static long? TestHealthReviewOf(string type, string payload)
    {
        if (!type.StartsWith(MessageTypes.InstructionPrefix, StringComparison.Ordinal) || !payload.Contains("\"testHealthReview\"", StringComparison.Ordinal)) return null;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(payload);
            return doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object && doc.RootElement.TryGetProperty("testHealthReview", out var v) && v.TryGetInt64(out var id) ? id : null;
        }
        catch (System.Text.Json.JsonException) { return null; }
    }
}
