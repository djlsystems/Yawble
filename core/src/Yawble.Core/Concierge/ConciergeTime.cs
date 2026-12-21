using System.Globalization;

namespace Yawble.Core.Concierge;

/// <summary>
/// The one way the Concierge's text shows a time: this computer's local time with the zone named, as the person reads it
/// ("2026-12-20 09:05 (America/New_York)"). Times stay UTC in storage and on the wire; only the words for the Concierge
/// go through here.
/// </summary>
public static class ConciergeTime
{
    private static readonly AsyncLocal<TimeZoneInfo?> Override = new();

    /// <summary>The zone the text uses: this computer's, unless a test set another.</summary>
    public static TimeZoneInfo Zone => Override.Value ?? TimeZoneInfo.Local;

    /// <summary>Uses <paramref name="zone"/> until the result is disposed (tests only; flows with the async context).</summary>
    public static IDisposable Use(TimeZoneInfo zone)
    {
        var before = Override.Value;
        Override.Value = zone;
        return new Restore(before);
    }

    /// <summary>"2026-12-20 09:05 (America/New_York)".</summary>
    public static string Text(DateTimeOffset at) => Text(at, Zone);

    /// <summary>The time in the given zone, with the zone named.</summary>
    public static string Text(DateTimeOffset at, TimeZoneInfo zone) =>
        $"{TimeZoneInfo.ConvertTime(at, zone).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} ({zone.Id})";

    /// <summary>The same for a stored ISO-8601 time; text that is not a time comes back as it is.</summary>
    public static string Text(string? iso) =>
        iso is null ? ""
        : DateTimeOffset.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? Text(at) : iso;

    private sealed class Restore(TimeZoneInfo? before) : IDisposable
    {
        public void Dispose() => Override.Value = before;
    }
}
