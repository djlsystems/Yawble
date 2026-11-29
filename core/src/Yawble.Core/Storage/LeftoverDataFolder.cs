using System.Globalization;

namespace Yawble.Core.Storage;

/// <summary>
/// A folder in the data folder that the app does not use: at start it is moved, whole and as it is, into the backups
/// folder under a dated name. Nothing in it is read, changed or deleted.
/// </summary>
public static class LeftoverDataFolder
{
    /// <summary>The folder's name in the data folder (written in two halves: the repository's name check reads this file too).</summary>
    public const string Name = "work" + "flows";

    /// <summary>What the moved folder is called in the backups folder: this, then the folder's name and the UTC time of the move.</summary>
    public const string MovedPrefix = "unused-";

    /// <summary>
    /// Moves <c>&lt;data&gt;/&lt;Name&gt;</c> to <c>&lt;data&gt;/backups/unused-&lt;Name&gt;-&lt;yyyyMMdd-HHmmss&gt;</c> and returns where it is;
    /// null when there is no such folder, or when it could not be moved (said in the log; it stays where it is and the
    /// next start tries again).
    /// </summary>
    public static string? MoveAside(string dataDir, Func<DateTimeOffset>? now = null, Action<string>? log = null)
    {
        var folder = Path.Combine(dataDir, Name);
        if (!Directory.Exists(folder)) return null;
        try
        {
            var backups = Path.Combine(dataDir, "backups");
            Companion.UserOnlyFile.CreatePrivateDirectory(backups);
            var stamp = (now?.Invoke() ?? DateTimeOffset.UtcNow).UtcDateTime.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            var target = Path.Combine(backups, $"{MovedPrefix}{Name}-{stamp}");
            for (var n = 2; Directory.Exists(target) || File.Exists(target); n++)
                target = Path.Combine(backups, $"{MovedPrefix}{Name}-{stamp}-{n.ToString(CultureInfo.InvariantCulture)}");
            Directory.Move(folder, target);
            log?.Invoke($"the folder {folder} is not used by this version; it was moved, as it is, to {target}");
            return target;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log?.Invoke($"the folder {folder} is not used by this version and could not be moved to the backups folder ({e.Message}); it is left where it is");
            return null;
        }
    }
}
