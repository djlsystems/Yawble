using System.Globalization;

namespace Yawble.Core.Bus;

/// <summary>The size of every tile on the Teams list, as the person dragged it: one width and height for all tiles.</summary>
public sealed record TeamTileSize(int W, int H)
{
    public const int MinW = 280, MaxW = 4096, MinH = 200, MaxH = 640;
}

/// <summary>
/// The Teams list's tile size, kept on this computer (app_meta, key <see cref="TeamTilesKey"/>, value "w,h") so the window
/// and the cloud's remote view of this computer show the same size. The remote view runs in an opaque origin whose
/// localStorage does not last, so the screens cannot keep it themselves there.
/// </summary>
public sealed partial class BusStore
{
    public const string TeamTilesKey = "ui.teamTiles";

    /// <summary>The kept size; null when none is kept (or the kept text is not a size in the limits).</summary>
    public TeamTileSize? TeamTiles()
    {
        if (Scalar<string?>("SELECT value FROM app_meta WHERE key = $k;", ("$k", TeamTilesKey)) is not { } text) return null;
        var parts = text.Split(',');
        return parts.Length == 2
            && int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var w)
            && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var h)
            && w is >= TeamTileSize.MinW and <= TeamTileSize.MaxW && h is >= TeamTileSize.MinH and <= TeamTileSize.MaxH
            ? new TeamTileSize(w, h) : null;
    }

    /// <summary>Keeps the size; null forgets it (the screens' default applies).</summary>
    public void SetTeamTiles(TeamTileSize? size)
    {
        if (size is null) Exec("DELETE FROM app_meta WHERE key = $k;", ("$k", TeamTilesKey));
        else Exec("INSERT INTO app_meta (key, value) VALUES ($k, $v) ON CONFLICT(key) DO UPDATE SET value = excluded.value;",
            ("$k", TeamTilesKey), ("$v", string.Create(CultureInfo.InvariantCulture, $"{size.W},{size.H}")));
    }
}
