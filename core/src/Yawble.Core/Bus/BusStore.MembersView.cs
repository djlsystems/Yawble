namespace Yawble.Core.Bus;

/// <summary>
/// The member list's view (tiles or details), kept on this computer (app_meta, key <see cref="MembersViewKey"/>) so it
/// survives a reload. One setting for every team's member list. The cloud's remote view of this computer, whose opaque
/// origin keeps no localStorage, shows the same view as the window.
/// </summary>
public sealed partial class BusStore
{
    public const string MembersViewKey = "ui.membersView";

    /// <summary>The member list's views, as kept and as the screens name them.</summary>
    public const string MembersViewTiles = "tiles", MembersViewDetails = "details";

    /// <summary>The views that may be kept, compared exactly.</summary>
    public static readonly IReadOnlyCollection<string> MembersViews = [MembersViewTiles, MembersViewDetails];

    /// <summary>The kept view; tiles when none is kept or the kept text is not one of <see cref="MembersViews"/>.</summary>
    public string MembersView() =>
        Scalar<string?>("SELECT value FROM app_meta WHERE key = $k;", ("$k", MembersViewKey)) is { } text && MembersViews.Contains(text)
            ? text : MembersViewTiles;

    /// <summary>Keeps the view; the caller has checked it is one of <see cref="MembersViews"/>.</summary>
    public void SetMembersView(string view) =>
        Exec("INSERT INTO app_meta (key, value) VALUES ($k, $v) ON CONFLICT(key) DO UPDATE SET value = excluded.value;",
            ("$k", MembersViewKey), ("$v", view));
}
