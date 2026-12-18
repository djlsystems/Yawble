using System.Text;

namespace Yawble.Core.Bus;

/// <summary>
/// The one way a team's name is written and compared: trimmed, with every run of white space (spaces, tabs, no-break
/// spaces, line breaks) as one plain space. Two names are the same team when their normalised forms match ignoring
/// letter case.
/// </summary>
public static class TeamNames
{
    /// <summary>The name trimmed, each run of white space one ' '. Null gives "".</summary>
    public static string Normalize(string? name)
    {
        if (string.IsNullOrEmpty(name)) return "";
        var sb = new StringBuilder(name.Length);
        var pending = false;
        foreach (var c in name)
        {
            if (char.IsWhiteSpace(c) || c == (char)0x200B || c == (char)0xFEFF) { pending = sb.Length > 0; continue; }
            if (pending) { sb.Append(' '); pending = false; }
            sb.Append(c);
        }
        return sb.ToString();
    }

    /// <summary>Whether the two names are one team's name: normalised, then equal ignoring letter case.</summary>
    public static bool Same(string? a, string? b) =>
        string.Equals(Normalize(a), Normalize(b), StringComparison.OrdinalIgnoreCase);

    /// <summary>The first item whose name is the same team name as <paramref name="typed"/>; null when none is (or the name is empty).</summary>
    public static T? Find<T>(IEnumerable<T> items, Func<T, string?> nameOf, string? typed) where T : class =>
        Normalize(typed).Length == 0 ? null : items.FirstOrDefault(i => Same(nameOf(i), typed));

    /// <summary>The team <paramref name="typed"/> names: by its uid (any case) or by its name; null when none is.</summary>
    public static TeamSummary? FindTeam(IEnumerable<TeamSummary> teams, string? typed)
    {
        var list = teams as IReadOnlyList<TeamSummary> ?? teams.ToList();
        if (typed is not null && Guid.TryParse(typed.Trim(), out _)
            && list.FirstOrDefault(t => string.Equals(t.Uid, typed.Trim(), StringComparison.OrdinalIgnoreCase)) is { } byUid) return byUid;
        return Find(list, t => t.Name, typed);
    }

    /// <summary>
    /// A tool call's "team" given as a team's uid becomes the team's name, in place, so every tool that reads the team by name
    /// takes the uid too. A name, a text that names no team, or a call without a team is left as it is.
    /// </summary>
    public static async Task NameUidAsync(BusEngine bus, System.Text.Json.Nodes.JsonObject? args, CancellationToken ct)
    {
        if (args?["team"] is not System.Text.Json.Nodes.JsonValue v || !v.TryGetValue<string>(out var s) || !Guid.TryParse(s.Trim(), out _)) return;
        if (FindTeam(await bus.TeamsAsync(ct).ConfigureAwait(false), s) is { } team) args["team"] = team.Name;
    }

    /// <summary>The refusal text for a team name that matches none: the name as typed, in quotes, and the real team names.</summary>
    public static string NotFound(string? typed, IEnumerable<string> names) =>
        $"there is no team '{typed}'. Teams: {string.Join(", ", names)}";
}
