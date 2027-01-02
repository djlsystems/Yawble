using System.Globalization;
using System.Text.Json.Nodes;

namespace Yawble.Core.Teams;

/// <summary>What the two ends of a team move share about the comparison of their long-lived keys: the states of an answer, the times and the small files.</summary>
internal static class TeamMovePairs
{
    /// <summary>A code is to be compared and nobody here has answered (or, before it is shown, may still be).</summary>
    public const string Waiting = "none";

    /// <summary>Both computers know each other: no code is shown.</summary>
    public const string NotNeeded = "not_needed";

    public const string Same = "same";
    public const string Refused = "refused";

    /// <summary>How many comparisons may wait on one computer; one more is refused and the oldest is never dropped for it.</summary>
    public const int MaxWaiting = 8;

    /// <summary>How long a code waits for the person, from when this computer showed it, by its own clock.</summary>
    public static readonly TimeSpan Wait = TimeSpan.FromMinutes(10);

    /// <summary>How long an answer is kept.</summary>
    public static readonly TimeSpan Life = TimeSpan.FromDays(2);

    /// <summary>A time further in the future than <see cref="TeamMoveSource.ClockSlack"/> means the clock was set back: how old it is can no longer be told.</summary>
    public static bool Over(DateTimeOffset now, DateTimeOffset since, TimeSpan life) => now - since >= life || now - since < -TeamMoveSource.ClockSlack;

    public static DateTimeOffset? Time(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var text)
        && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at) ? at : null;

    public static string Text(DateTimeOffset time) => time.ToString("O", CultureInfo.InvariantCulture);

    public static bool Flag(JsonNode? node) => node is JsonValue v && v.TryGetValue<bool>(out var on) && on;

    public static byte[]? Bytes(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var text) ? Convert.FromBase64String(text) : null;

    /// <summary>A small file of a move, or null when there is none or it cannot be read.</summary>
    public static JsonObject? Read(string file)
    {
        try { return File.Exists(file) ? JsonNode.Parse(File.ReadAllText(file)) as JsonObject : null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { return null; }
    }

    public static void Write(string file, JsonObject content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var tmp = file + ".tmp";
        File.WriteAllText(tmp, content.ToJsonString());
        File.Move(tmp, file, true);
    }

    public static void Delete(string file)
    {
        try { File.Delete(file); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    public static string[] Files(string dir, string suffix)
    {
        try { return Directory.Exists(dir) ? Directory.GetFiles(dir, "*" + suffix) : []; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }
}
