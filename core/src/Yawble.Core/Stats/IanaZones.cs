namespace Yawble.Core.Stats;

/// <summary>
/// An IANA time zone id ("Europe/London") as a <see cref="TimeZoneInfo"/> on every system. On macOS and Linux the system
/// knows IANA ids. On Windows the core runs without ICU (InvariantGlobalization), so TimeZoneInfo knows only Windows ids
/// there: the id is looked up in iana-windows-zones.tsv (IANA id -> Windows id), embedded in the core. The fixed-offset
/// zones Etc/GMT+N and Etc/GMT-N (Etc/GMT+0..+12, Etc/GMT-0..-14, Etc/GMT0) have no Windows id: when neither the system
/// nor the table knows one it is made with that fixed offset, the sign inverted as POSIX has it (Etc/GMT+5 is UTC-05:00,
/// Etc/GMT-14 is UTC+14:00), no DST, so it gives the same offset on every system. Any other spelling is refused.
/// </summary>
public static class IanaZones
{
    public const string ResourceName = "Yawble.Core.Stats.iana-windows-zones.tsv";

    private static readonly Lazy<IReadOnlyDictionary<string, string>> Map = new(Load);

    /// <summary>The Windows id the table gives an IANA id; null when it has none.</summary>
    public static string? WindowsIdOf(string iana) => Map.Value.GetValueOrDefault(iana);

    /// <summary>
    /// The zone of an IANA id; null when it is not one (empty, too long, a Windows id, unknown). Only names of the IANA form
    /// (Area/Location, or UTC, GMT and Etc/...) are taken, so every computer is asked the same thing. The id must be spelled
    /// exactly as a canonical id (a key of the table, or an exact Etc/GMT+N / Etc/GMT-N / Etc/GMT0) before the system is
    /// asked: a case-insensitive file system (APFS, NTFS) opens Etc/GMT+5's file for "etc/gmt+5" and the system then names
    /// the zone as asked, so the system's answer alone cannot refuse a wrong case.
    /// </summary>
    public static TimeZoneInfo? Find(string? id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length > 64 || id != id.Trim()) return null;
        if (!id.All(c => char.IsAsciiLetterOrDigit(c) || c is '/' or '_' or '-' or '+')) return null;
        if (!id.Contains('/') && id is not ("UTC" or "GMT")) return null;
        if (!IsCanonical(id)) return null;
        if (TryFind(id) is { } zone && string.Equals(zone.Id, id, StringComparison.Ordinal)) return zone;
        return FromTable(id);
    }

    /// <summary>Whether the id is spelled exactly (ordinal, case included) as a canonical id: the table's, or an Etc/GMT one.</summary>
    internal static bool IsCanonical(string id) => Map.Value.ContainsKey(id) || EtcGmt(id) is not null;

    /// <summary>
    /// The zone of an IANA id without the system knowing IANA ids (what a core on Windows uses): through the table, else an
    /// Etc/GMT+N or Etc/GMT-N zone made with its fixed offset; null when neither gives one.
    /// </summary>
    internal static TimeZoneInfo? FromTable(string id) =>
        WindowsIdOf(id) is { } windows ? TryFind(windows) : EtcGmt(id);

    /// <summary>
    /// The fixed-offset zone of an id spelled exactly Etc/GMT0, Etc/GMT+N (N 0..12) or Etc/GMT-N (N 0..14), N with no
    /// leading zero; null for anything else. The sign is inverted (POSIX): Etc/GMT+5 is UTC-05:00. Its Id is the id asked.
    /// </summary>
    internal static TimeZoneInfo? EtcGmt(string id)
    {
        const string prefix = "Etc/GMT";
        if (!id.StartsWith(prefix, StringComparison.Ordinal)) return null;
        var rest = id.AsSpan(prefix.Length);
        int hours;
        if (rest is "0") hours = 0;
        else
        {
            if (rest.Length is < 2 or > 3 || rest[0] is not ('+' or '-')) return null;
            var digits = rest[1..];
            if (!digits.ToString().All(char.IsAsciiDigit) || (digits.Length == 2 && digits[0] == '0')) return null;
            var n = int.Parse(digits, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture);
            if (n > (rest[0] == '+' ? 12 : 14)) return null;
            hours = rest[0] == '+' ? -n : n;
        }
        var offset = TimeSpan.FromHours(hours);
        var name = $"(UTC{(offset < TimeSpan.Zero ? "-" : "+")}{offset:hh\\:mm}) {id}";
        return TimeZoneInfo.CreateCustomTimeZone(id, offset, name, id);
    }

    private static TimeZoneInfo? TryFind(string id)
    {
        try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
        catch (Exception e) when (e is TimeZoneNotFoundException or InvalidTimeZoneException or ArgumentException) { return null; }
    }

    private static IReadOnlyDictionary<string, string> Load()
    {
        using var stream = typeof(IanaZones).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"the core has no {ResourceName}");
        using var reader = new StreamReader(stream);
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        while (reader.ReadLine() is { } line)
        {
            if (line.Length == 0 || line[0] == '#') continue;
            var tab = line.IndexOf('\t');
            if (tab > 0) map[line[..tab]] = line[(tab + 1)..];
        }
        return map;
    }
}
