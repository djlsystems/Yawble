using Microsoft.Data.Sqlite;
using Yawble.Core.Storage;

namespace Yawble.Core.Integrations;

/// <summary>
/// The file of a CLI on this computer: the one stored for it (integrations.path: the person chose it, or Detect kept it)
/// while that file is still there, else the one <see cref="CliLookup"/> finds. The database is read at each call, so a
/// choice counts at once. A database that cannot be read, or none, leaves the lookup.
/// </summary>
public sealed class CliFiles(string? connectionString, CliLookupHost? host = null)
{
    /// <summary>With no database: only the lookup.</summary>
    public static CliFiles LookupOnly { get; } = new(null);

    public CliLookupHost Host { get; } = host ?? CliLookupHost.ForThisComputer;

    /// <summary>The stored file of a CLI (its name in any letter case) when it is still there, or null.</summary>
    public string? Stored(string name)
    {
        if (connectionString is null) return null;
        try
        {
            using var c = Db.OpenReadOnly(connectionString);
            return c.Scalar("SELECT path FROM integrations WHERE kind = 'cli' AND name = $n COLLATE NOCASE;", ("$n", name)) is string { Length: > 0 } path
                && Host.FileExists(path) ? path : null;
        }
        catch (Exception e) when (e is SqliteException or InvalidOperationException or ArgumentException or IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>The stored file, else the one the lookup finds, or null.</summary>
    public string? Find(string name) => Stored(name) ?? CliLookup.Find(name, Host);
}
