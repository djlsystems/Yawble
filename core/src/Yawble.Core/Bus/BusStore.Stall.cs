using System.Globalization;

namespace Yawble.Core.Bus;

/// <summary>The stall watcher's grace period, kept on this computer (app_meta, key <see cref="StallGraceKey"/>).</summary>
public sealed partial class BusStore
{
    public const string StallGraceKey = "bus.stallGraceMinutes";

    /// <summary>The kept grace period in minutes; null when none is kept or the kept text is not a whole number.</summary>
    public int? StallGraceMinutes() =>
        Scalar<string?>("SELECT value FROM app_meta WHERE key = $k;", ("$k", StallGraceKey)) is { } text
        && int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : null;

    /// <summary>Keeps the grace period (the caller has checked its range); null forgets it.</summary>
    public void SetStallGraceMinutes(int? minutes)
    {
        if (minutes is { } m)
            Exec("INSERT INTO app_meta (key, value) VALUES ($k, $v) ON CONFLICT(key) DO UPDATE SET value = excluded.value;",
                ("$k", StallGraceKey), ("$v", m.ToString(CultureInfo.InvariantCulture)));
        else Exec("DELETE FROM app_meta WHERE key = $k;", ("$k", StallGraceKey));
    }
}
