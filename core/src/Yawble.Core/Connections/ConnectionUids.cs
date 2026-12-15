using System.Globalization;
using Microsoft.Data.Sqlite;
using Yawble.Core.Storage;

namespace Yawble.Core.Connections;

/// <summary>A Connection's uid (0103 connections.uid): a UUIDv7 kept as 16 big-endian bytes, made once and never changed.</summary>
public static class ConnectionUids
{
    /// <summary>A new uid for a Connection made at <paramref name="createdAt"/>.</summary>
    public static Guid New(DateTimeOffset createdAt) => Guid.CreateVersion7(createdAt < DateTimeOffset.UnixEpoch ? DateTimeOffset.UnixEpoch : createdAt);

    /// <summary>The uid as the column keeps it.</summary>
    public static byte[] Bytes(Guid uid) => uid.ToByteArray(bigEndian: true);

    /// <summary>The uid from the column.</summary>
    public static Guid Of(byte[] bytes) => new(bytes, bigEndian: true);

    /// <summary>The uid as text, as the manifest and the export write it; null for a row that has none.</summary>
    public static string? Text(byte[]? bytes) => bytes is { Length: 16 } ? Of(bytes).ToString("D") : null;

    /// <summary>The migration's code step: every Connection without a uid gets one from its created_at.</summary>
    public static void Backfill(SqliteConnection c, SqliteTransaction tx)
    {
        var rows = c.Query(tx, "SELECT id, created_at FROM connections WHERE uid IS NULL ORDER BY id;", r => (Id: r.GetInt64(0), CreatedAt: r.GetString(1)));
        foreach (var row in rows)
        {
            var at = DateTimeOffset.TryParse(row.CreatedAt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? t : DateTimeOffset.UtcNow;
            c.Exec(tx, "UPDATE connections SET uid = $u WHERE id = $id;", ("$u", Bytes(New(at))), ("$id", row.Id));
        }
    }
}
