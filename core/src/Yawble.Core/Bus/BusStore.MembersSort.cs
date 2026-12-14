namespace Yawble.Core.Bus;

/// <summary>A sort the member list's table keeps: the column (<see cref="BusStore.MembersSortKeys"/>) and the direction (asc or desc).</summary>
public sealed record MembersTableSort(string Key, string Dir);

/// <summary>
/// The member list's table sort, kept on this computer (app_meta, key <see cref="MembersSortKey"/>, as "key dir") so it
/// survives a reload and the cloud's remote view shows the same order as the window. One setting for every team's
/// member list. No row means no sort chosen: the members in the order given.
/// </summary>
public sealed partial class BusStore
{
    public const string MembersSortKey = "ui.membersSort";

    /// <summary>The columns the table sorts by, as the screens name them, compared exactly.</summary>
    public static readonly IReadOnlyCollection<string> MembersSortKeys = ["name", "role", "report", "agent", "status", "activity"];

    /// <summary>The directions, compared exactly.</summary>
    public static readonly IReadOnlyCollection<string> MembersSortDirs = ["asc", "desc"];

    /// <summary>Whether a sort may be kept: a key of <see cref="MembersSortKeys"/> and a direction of <see cref="MembersSortDirs"/>.</summary>
    public static bool IsMembersSort(MembersTableSort sort) => MembersSortKeys.Contains(sort.Key) && MembersSortDirs.Contains(sort.Dir);

    /// <summary>The kept sort; null when none is kept or the kept text is not a sort.</summary>
    public MembersTableSort? MembersSort()
    {
        if (Scalar<string?>("SELECT value FROM app_meta WHERE key = $k;", ("$k", MembersSortKey)) is not { } text) return null;
        var parts = text.Split(' ');
        if (parts.Length != 2) return null;
        var sort = new MembersTableSort(parts[0], parts[1]);
        return IsMembersSort(sort) ? sort : null;
    }

    /// <summary>Keeps the sort, or forgets it with null; the caller has checked it with <see cref="IsMembersSort"/>.</summary>
    public void SetMembersSort(MembersTableSort? sort)
    {
        if (sort is null) Exec("DELETE FROM app_meta WHERE key = $k;", ("$k", MembersSortKey));
        else Exec("INSERT INTO app_meta (key, value) VALUES ($k, $v) ON CONFLICT(key) DO UPDATE SET value = excluded.value;",
            ("$k", MembersSortKey), ("$v", $"{sort.Key} {sort.Dir}"));
    }
}
