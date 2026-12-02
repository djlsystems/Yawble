namespace Yawble.Core.Stats;

/// <summary>
/// An IANA time zone id ("Europe/London") as a <see cref="TimeZoneInfo"/> on every system. On macOS and Linux the system
/// knows IANA ids. On Windows the core runs without ICU (InvariantGlobalization), so TimeZoneInfo knows only Windows ids
/// there: the id is looked up in iana-windows-zones.tsv (IANA id -> Windows id), embedded in the core.
/// </summary>
public static class IanaZones
{
    public const string ResourceName = "Yawble.Core.Stats.iana-windows-zones.tsv";

    private static readonly Lazy<IReadOnlyDictionary<string, string>> Map = new(Load);

    /// <summary>The Windows id the table gives an IANA id; null when it has none.</summary>
    public static string? WindowsIdOf(string iana) => Map.Value.GetValueOrDefault(iana);

    /// <summary>
    /// The zone of an IANA id; null when it is not one (empty, too long, a Windows id, unknown). Only names of the IANA form
    /// (Area/Location, or UTC, GMT and Etc/...) are taken, so every computer is asked the same thing.
    /// </summary>
    public static TimeZoneInfo? Find(string? id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length > 64 || id != id.Trim()) return null;
        if (!id.All(c => char.IsAsciiLetterOrDigit(c) || c is '/' or '_' or '-' or '+')) return null;
        if (!id.Contains('/') && id is not ("UTC" or "GMT")) return null;
        // Exactly as spelled (a system that matches ids ignoring case would take "europe/london" where another refuses it).
        if (TryFind(id) is { } zone && string.Equals(zone.Id, id, StringComparison.Ordinal)) return zone;
        return FromTable(id);
    }

    /// <summary>The zone of an IANA id through the table alone (what a core on Windows uses); null when the table has none.</summary>
    internal static TimeZoneInfo? FromTable(string id) => WindowsIdOf(id) is { } windows ? TryFind(windows) : null;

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
