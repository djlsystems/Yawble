using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Yawble.Core.Storage;

/// <summary>
/// One statement on an open connection, in one call: run it, read one value, or read its rows. A parameter is a
/// (name, value) pair, the name as the statement writes it ("$id"); a null value is stored as NULL. A parameter the
/// statement does not name is ignored, so one list serves several statements. A call that is given a transaction
/// makes its command part of that transaction.
/// A statement that runs many times in a loop keeps its own prepared command instead: these calls make a new command
/// each time.
/// </summary>
public static class DbCommands
{
    /// <summary>A command for the statement with its parameters bound; the caller disposes it.</summary>
    public static SqliteCommand Command(this SqliteConnection c, string sql, params (string Name, object? Value)[] args) => c.Command(null, sql, args);

    /// <inheritdoc cref="Command(SqliteConnection, string, ValueTuple{string, object?}[])"/>
    public static SqliteCommand Command(this SqliteConnection c, SqliteTransaction? tx, string sql, params (string Name, object? Value)[] args)
    {
        var cmd = c.CreateCommand();
        // A new command already belongs to the connection's open transaction; a given one is named explicitly.
        if (tx is not null) cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return cmd;
    }

    /// <summary>Runs the statement; returns how many rows it changed.</summary>
    public static int Exec(this SqliteConnection c, string sql, params (string Name, object? Value)[] args) => c.Exec(null, sql, args);

    /// <inheritdoc cref="Exec(SqliteConnection, string, ValueTuple{string, object?}[])"/>
    public static int Exec(this SqliteConnection c, SqliteTransaction? tx, string sql, params (string Name, object? Value)[] args)
    {
        using var cmd = c.Command(tx, sql, args);
        return cmd.ExecuteNonQuery();
    }

    /// <summary>The first column of the first row; null when there is no row or the value is NULL.</summary>
    public static object? Scalar(this SqliteConnection c, string sql, params (string Name, object? Value)[] args) => c.Scalar(null, sql, args);

    /// <inheritdoc cref="Scalar(SqliteConnection, string, ValueTuple{string, object?}[])"/>
    public static object? Scalar(this SqliteConnection c, SqliteTransaction? tx, string sql, params (string Name, object? Value)[] args)
    {
        using var cmd = c.Command(tx, sql, args);
        return cmd.ExecuteScalar() is { } v and not DBNull ? v : null;
    }

    /// <summary>The first column of the first row as a whole number; 0 when there is no row or the value is NULL.</summary>
    public static long ScalarLong(this SqliteConnection c, string sql, params (string Name, object? Value)[] args) => c.ScalarLong(null, sql, args);

    /// <inheritdoc cref="ScalarLong(SqliteConnection, string, ValueTuple{string, object?}[])"/>
    public static long ScalarLong(this SqliteConnection c, SqliteTransaction? tx, string sql, params (string Name, object? Value)[] args) =>
        Convert.ToInt64(c.Scalar(tx, sql, args), CultureInfo.InvariantCulture);

    /// <summary>The first column of the first row as text; null when there is no row or the value is NULL.</summary>
    public static string? ScalarString(this SqliteConnection c, string sql, params (string Name, object? Value)[] args) => c.ScalarString(null, sql, args);

    /// <inheritdoc cref="ScalarString(SqliteConnection, string, ValueTuple{string, object?}[])"/>
    public static string? ScalarString(this SqliteConnection c, SqliteTransaction? tx, string sql, params (string Name, object? Value)[] args) =>
        c.Scalar(tx, sql, args) is { } v ? Convert.ToString(v, CultureInfo.InvariantCulture) : null;

    /// <summary>Every row of the statement, each made by <paramref name="map"/> from the reader standing on it.</summary>
    public static List<T> Query<T>(this SqliteConnection c, string sql, Func<SqliteDataReader, T> map, params (string Name, object? Value)[] args) =>
        c.Query(null, sql, map, args);

    /// <inheritdoc cref="Query{T}(SqliteConnection, string, Func{SqliteDataReader, T}, ValueTuple{string, object?}[])"/>
    public static List<T> Query<T>(this SqliteConnection c, SqliteTransaction? tx, string sql, Func<SqliteDataReader, T> map, params (string Name, object? Value)[] args)
    {
        using var cmd = c.Command(tx, sql, args);
        using var r = cmd.ExecuteReader();
        var rows = new List<T>();
        while (r.Read()) rows.Add(map(r));
        return rows;
    }

    /// <summary>The statement's first row made by <paramref name="map"/>; the type's default (null for a class) when there is no row.</summary>
    public static T? QueryFirst<T>(this SqliteConnection c, string sql, Func<SqliteDataReader, T> map, params (string Name, object? Value)[] args) =>
        c.QueryFirst(null, sql, map, args);

    /// <inheritdoc cref="QueryFirst{T}(SqliteConnection, string, Func{SqliteDataReader, T}, ValueTuple{string, object?}[])"/>
    public static T? QueryFirst<T>(this SqliteConnection c, SqliteTransaction? tx, string sql, Func<SqliteDataReader, T> map, params (string Name, object? Value)[] args)
    {
        using var cmd = c.Command(tx, sql, args);
        using var r = cmd.ExecuteReader();
        return r.Read() ? map(r) : default;
    }

    /// <summary>
    /// Runs <paramref name="work"/> as one unit: committed when it returns, and when it throws nothing it wrote is kept
    /// and the exception goes on to the caller.
    /// </summary>
    public static void InTransaction(this SqliteConnection c, Action<SqliteTransaction> work) =>
        c.InTransaction<object?>(tx =>
        {
            work(tx);
            return null;
        });

    /// <inheritdoc cref="InTransaction(SqliteConnection, Action{SqliteTransaction})"/>
    public static T InTransaction<T>(this SqliteConnection c, Func<SqliteTransaction, T> work)
    {
        using var tx = c.BeginTransaction();
        var result = work(tx);
        tx.Commit();
        return result;
    }

    /// <summary>The text in column <paramref name="i"/>, or null when it is NULL.</summary>
    public static string? StringOrNull(this SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);

    /// <summary>The whole number in column <paramref name="i"/>, or null when it is NULL.</summary>
    public static long? LongOrNull(this SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetInt64(i);
}
