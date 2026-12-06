namespace Yawble.Core.Bus;

/// <summary>
/// The Teams page's view (tiles or details), kept on this computer (app_meta, key <see cref="TeamsViewKey"/>) so it
/// survives a reload and the cloud's remote view of this computer, whose opaque origin keeps no localStorage, shows the
/// same view as the window.
/// </summary>
public sealed partial class BusStore
{
    public const string TeamsViewKey = "ui.teamsView";

    /// <summary>The Teams page's views, as kept and as the screens name them.</summary>
    public const string TeamsViewTiles = "tiles", TeamsViewDetails = "details";

    /// <summary>The views that may be kept, compared exactly.</summary>
    public static readonly IReadOnlyCollection<string> TeamsViews = [TeamsViewTiles, TeamsViewDetails];

    /// <summary>The kept view; tiles when none is kept or the kept text is not one of <see cref="TeamsViews"/>.</summary>
    public string TeamsView() =>
        Scalar<string?>("SELECT value FROM app_meta WHERE key = $k;", ("$k", TeamsViewKey)) is { } text && TeamsViews.Contains(text)
            ? text : TeamsViewTiles;

    /// <summary>Keeps the view; the caller has checked it is one of <see cref="TeamsViews"/>.</summary>
    public void SetTeamsView(string view) =>
        Exec("INSERT INTO app_meta (key, value) VALUES ($k, $v) ON CONFLICT(key) DO UPDATE SET value = excluded.value;",
            ("$k", TeamsViewKey), ("$v", view));
}
