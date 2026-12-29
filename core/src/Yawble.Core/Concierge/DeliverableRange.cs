using System.Globalization;

namespace Yawble.Core.Concierge;

/// <summary>
/// The time range team_deliverables takes: "today" or "yesterday" (the local calendar day, 23 or 25 hours long when the
/// clock changes), or from and to as local dates (YYYY-MM-DD; to is a whole day, and left out means through today).
/// </summary>
public static class DeliverableRange
{
    public const string Forms = "range \"today\" or \"yesterday\", or from and to as local dates (YYYY-MM-DD; to may be left out for through today; from may not be after to)";

    /// <summary>The range as UTC instants (From inclusive, To exclusive) and its words in local time; null when none was given.</summary>
    public sealed record Resolved(DateTimeOffset From, DateTimeOffset To, string Words);

    /// <summary>Reads the arguments; a wrong or reversed range throws an ArgumentException that names the forms.</summary>
    public static Resolved? Parse(string? range, string? from, string? to, DateTimeOffset now, TimeZoneInfo zone)
    {
        range = range?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(range) && string.IsNullOrWhiteSpace(from) && string.IsNullOrWhiteSpace(to)) return null;
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
        DateOnly first, last;
        if (!string.IsNullOrEmpty(range))
        {
            if (!string.IsNullOrWhiteSpace(from) || !string.IsNullOrWhiteSpace(to)) throw Refusal("range cannot be combined with from or to");
            (first, last) = range switch
            {
                "today" => (today, today),
                "yesterday" => (today.AddDays(-1), today.AddDays(-1)),
                _ => throw Refusal($"range \"{range}\" is not one of the forms"),
            };
        }
        else
        {
            if (string.IsNullOrWhiteSpace(from)) throw Refusal("to needs from");
            first = Date("from", from);
            last = string.IsNullOrWhiteSpace(to) ? today : Date("to", to);
            if (first > last) throw Refusal($"from {first:yyyy-MM-dd} is after to {last:yyyy-MM-dd}");
        }
        var start = StartOf(first, zone);
        var end = StartOf(last.AddDays(1), zone);
        var words = first == last
            ? $"{first:yyyy-MM-dd} ({zone.Id}, {(end - start).TotalHours.ToString("0.#", CultureInfo.InvariantCulture)} hours)"
            : $"{first:yyyy-MM-dd} to {last:yyyy-MM-dd} inclusive ({zone.Id})";
        return new Resolved(start, end, words);
    }

    /// <summary>The first instant of a local day (the first one that exists when the clock skips midnight; the earlier when it happens twice).</summary>
    public static DateTimeOffset StartOf(DateOnly day, TimeZoneInfo zone)
    {
        var local = day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
        while (zone.IsInvalidTime(local)) local = local.AddMinutes(30);
        var offset = zone.IsAmbiguousTime(local) ? zone.GetAmbiguousTimeOffsets(local).Max() : zone.GetUtcOffset(local);
        return new DateTimeOffset(local, offset).ToUniversalTime();
    }

    private static DateOnly Date(string name, string text) =>
        DateOnly.TryParseExact(text.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
            ? d : throw Refusal($"{name} \"{text.Trim()}\" is not a date");

    private static ArgumentException Refusal(string why) =>
        new($"refused: the time range is wrong ({why}). Use {Forms}. Nothing was read.");
}
