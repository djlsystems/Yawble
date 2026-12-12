using System.Text.Json;
using System.Text.Json.Nodes;

namespace Yawble.Core.Teams;

/// <summary>
/// The name of a team's folder under &lt;app data&gt;/teams, as teams.folder stores it (0100). Every path of the team
/// (<see cref="TeamRepos.TeamRoot"/>, its members' folders) is built from it, never from the team's name, so a rename
/// moves nothing on disk. A team made before the folder was stored keeps the folder it had: its name. A new team gets
/// a folder named after its key, with a digit added (2, 3, ...) when a team or a folder on disk already has that name,
/// and a <see cref="MarkerFile"/> in it holding the team's uid.
/// </summary>
public static class TeamFolderNames
{
    /// <summary>The file in a new team's folder that names the team by its uid: {"uid": "..."}.</summary>
    public const string MarkerFile = "team.json";

    /// <summary>
    /// <paramref name="stem"/>, or the stem with the smallest number from 2 up, that <paramref name="taken"/> (asked
    /// ignoring case) does not hold and that is no Windows device name (CON, NUL, COM1...).
    /// </summary>
    public static string Pick(string stem, Func<string, bool> taken)
    {
        if (!TeamRepos.IsWindowsDeviceName(stem) && !taken(stem)) return stem;
        for (var n = 2; ; n++)
        {
            var candidate = stem + n.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (!TeamRepos.IsWindowsDeviceName(candidate) && !taken(candidate)) return candidate;
        }
    }

    /// <summary>Makes the team's folder (when it is not there) and writes its marker; the marker's path.</summary>
    public static string WriteMarker(string teamRoot, Guid uid)
    {
        Directory.CreateDirectory(teamRoot);
        var path = Path.Combine(teamRoot, MarkerFile);
        var json = new JsonObject { ["uid"] = uid.ToString("D") };
        File.WriteAllText(path, json.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n");
        return path;
    }

    /// <summary>The uid a folder's marker holds; null when it has none or it cannot be read.</summary>
    public static Guid? ReadMarker(string teamRoot)
    {
        try
        {
            var path = Path.Combine(teamRoot, MarkerFile);
            if (!File.Exists(path)) return null;
            return JsonNode.Parse(File.ReadAllText(path))?["uid"]?.GetValue<string>() is { } text && Guid.TryParse(text, out var uid) ? uid : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }
}
