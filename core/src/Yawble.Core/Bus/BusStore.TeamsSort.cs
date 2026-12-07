namespace Yawble.Core.Bus;

/// <summary>A sort the Teams page's table keeps: the column (<see cref="BusStore.TeamsSortKeys"/>) and the direction (asc or desc).</summary>
public sealed record TeamsTableSort(string Key, string Dir);

/// <summary>
/// The Teams page's table sort, kept on this computer (app_meta, key <see cref="TeamsSortKey"/>, as "key dir") so it
/// survives a reload and the cloud's remote view shows the same order as the window. No row means no sort chosen:
/// the teams in the order given.
/// </summary>
public sealed partial class BusStore
{
    public const string TeamsSortKey = "ui.teamsSort";

    /// <summary>The columns the table sorts by, as the screens name them, compared exactly.</summary>
    public static readonly IReadOnlyCollection<string> TeamsSortKeys = ["name", "state", "running", "queued", "last"];

    /// <summary>The directions, compared exactly.</summary>
    public static readonly IReadOnlyCollection<string> TeamsSortDirs = ["asc", "desc"];

    /// <summary>Whether a sort may be kept: a key of <see cref="TeamsSortKeys"/> and a direction of <see cref="TeamsSortDirs"/>.</summary>
    public static bool IsTeamsSort(TeamsTableSort sort) => TeamsSortKeys.Contains(sort.Key) && TeamsSortDirs.Contains(sort.Dir);

    /// <summary>The kept sort; null when none is kept or the kept text is not a sort.</summary>
    public TeamsTableSort? TeamsSort()
    {
        if (Scalar<string?>("SELECT value FROM app_meta WHERE key = $k;", ("$k", TeamsSortKey)) is not { } text) return null;
        var parts = text.Split(' ');
        if (parts.Length != 2) return null;
        var sort = new TeamsTableSort(parts[0], parts[1]);
        return IsTeamsSort(sort) ? sort : null;
    }

    /// <summary>Keeps the sort, or forgets it with null; the caller has checked it with <see cref="IsTeamsSort"/>.</summary>
    public void SetTeamsSort(TeamsTableSort? sort)
    {
        if (sort is null) Exec("DELETE FROM app_meta WHERE key = $k;", ("$k", TeamsSortKey));
        else Exec("INSERT INTO app_meta (key, value) VALUES ($k, $v) ON CONFLICT(key) DO UPDATE SET value = excluded.value;",
            ("$k", TeamsSortKey), ("$v", $"{sort.Key} {sort.Dir}"));
    }
}
