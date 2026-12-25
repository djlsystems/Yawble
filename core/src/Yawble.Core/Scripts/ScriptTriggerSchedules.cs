using System.Globalization;
using System.Text.Json.Nodes;
using Yawble.Core.Bus;

namespace Yawble.Core.Scripts;

/// <summary>
/// A trigger's schedule as the script_trigger_set tool takes it: its JSON Schema, its fields as triggers.save's
/// parameters, the key two schedules are compared by, and when a trigger fires in plain words.
/// </summary>
internal static class ScriptTriggerSchedules
{
    /// <summary>The schedule fields script_trigger_set takes: triggers.save's own names (TriggerRoutes.TriggerDraftOf).</summary>
    public static readonly IReadOnlyList<string> Fields =
        ["kind", "intervalSec", "cron", "timezone", "fireAt", "eventName", "watchRoot", "watchPath", "watchGlob", "quietSec", "fireOn"];

    /// <summary>A trigger's schedule as a tool parameter's JSON Schema.</summary>
    public static JsonObject Schema()
    {
        static JsonObject F(string type, string description) => new() { ["type"] = type, ["description"] = description };
        var properties = new JsonObject
        {
            ["kind"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("every", "cron", "once", "event", "folder"), ["description"] = "When it fires." },
            ["intervalSec"] = F("integer", "every: seconds between fires (at least 10). folder: how often the folder is looked at (default 30)."),
            ["cron"] = F("string", "cron: 5 fields, minute hour day month weekday (e.g. \"0 9 * * 1-5\")."),
            ["timezone"] = F("string", "cron: an IANA or Windows timezone id (e.g. \"Europe/London\")."),
            ["fireAt"] = F("string", "once: when (ISO 8601, in the future). every / cron: an optional start."),
            ["eventName"] = F("string", "event: the event's name (letters, digits, . _ - and * for any), e.g. web.pr."),
            ["watchRoot"] = F("string", "folder: \"documents\" (the team's documents) or \"host\" (a full path on this computer)."),
            ["watchPath"] = F("string", "folder: the folder inside the team's documents, or its full path for host."),
            ["watchGlob"] = F("string", "folder: only files matching this pattern (e.g. *.csv)."),
            ["quietSec"] = F("integer", "folder: how long a change must stay still before it fires (0 to 3600, default 10)."),
            ["fireOn"] = F("string", "folder: added (default for a new trigger), added-or-changed or any."),
        };
        return new JsonObject
        {
            ["type"] = "object",
            ["description"] = "When it fires, in triggers.save's fields: kind and the fields that kind takes.",
            ["properties"] = properties,
            ["required"] = new JsonArray("kind"),
            ["additionalProperties"] = false,
        };
    }

    /// <summary>A schedule argument as triggers.save's parameters: its known fields, each of its own type. An unknown field is refused.</summary>
    public static JsonObject Save(JsonObject schedule)
    {
        var save = new JsonObject();
        foreach (var (field, value) in schedule)
        {
            if (!Fields.Contains(field))
                throw new ArgumentException($"'schedule' has no field '{field}'. Its fields: {string.Join(", ", Fields)}");
            if (value is null) continue;
            save[field] = field is "intervalSec" or "quietSec"
                ? Whole(value) ?? throw new ArgumentException($"schedule.{field} must be a whole number")
                : value is JsonValue v && v.TryGetValue<string>(out var s) ? s : throw new ArgumentException($"schedule.{field} must be text");
        }
        return save;
    }

    /// <summary>A whole number given as any JSON number type or as text.</summary>
    private static long? Whole(JsonNode node) =>
        node is JsonValue v ? (Ipc.RpcArgs.WholeNumber(v, out var i) ? i : v.TryGetValue<string>(out var s) && long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var j) ? j : null) : null;

    /// <summary>A schedule as compared for "its schedule changes": only the fields its kind reads, trimmed as the bus stores them.</summary>
    public static string Key(Triggers.TriggerSchedule s, string? eventName, Triggers.FolderWatch? watch, Triggers.FolderWatch? before)
    {
        var at = s.FireAt?.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
        return s.Kind switch
        {
            Triggers.TriggerKinds.Every => $"every|{s.IntervalSec}|{at}",
            Triggers.TriggerKinds.Cron => $"cron|{s.Cron?.Trim()}|{s.Timezone?.Trim()}|{at}",
            Triggers.TriggerKinds.Once => $"once|{at}",
            Triggers.TriggerKinds.Event => $"event|{eventName?.Trim()}",
            Triggers.TriggerKinds.Folder => $"folder|{s.IntervalSec}|{watch?.Root}|{FolderPath(watch)}|{watch?.Glob}|{watch?.QuietSec}|" +
                                            (watch?.FireOn is { Length: > 0 } on ? on : before?.FireOn ?? Triggers.FolderWatch.Added),
            _ => s.Kind,
        };

        static string? FolderPath(Triggers.FolderWatch? w) =>
            w is null ? null : w.Root == Triggers.FolderWatch.Documents ? (w.Path ?? "").Trim().Replace('\\', '/').Trim('/') : (w.Path ?? "").Trim();
    }

    /// <summary>
    /// When a trigger fires, in plain words: "every 15 minutes", the cron text, the time of a once, the event or the folder.
    /// The person approves this sentence as it is, so a time in it is the computer's local time with its zone named
    /// (<paramref name="zone"/>, the computer's by default), never a bare UTC time.
    /// </summary>
    public static string When(TriggerDraft d, TimeZoneInfo? zone = null)
    {
        var s = d.Schedule;
        zone ??= TimeZoneInfo.Local;
        var start = s.FireAt is { } from ? $", starting {LocalTime(from, zone)}" : "";
        return s.Kind switch
        {
            Triggers.TriggerKinds.Every => $"every {Interval(s.IntervalSec ?? 0)}{start}",
            Triggers.TriggerKinds.Cron => $"on the cron schedule \"{s.Cron?.Trim()}\" ({s.Timezone?.Trim()}){start}",
            Triggers.TriggerKinds.Once => s.FireAt is { } at ? $"once, at {LocalTime(at, zone)}" : "once",
            Triggers.TriggerKinds.Event => $"whenever the event {d.EventName?.Trim()} is published",
            Triggers.TriggerKinds.Folder => d.Watch is { } w
                ? $"when files are {Changes(w)} in " +
                  (w.Root == Triggers.FolderWatch.Documents ? $"the team's documents{(w.Path.Trim().Length > 0 ? "/" + w.Path.Trim().Replace('\\', '/').Trim('/') : "")}" : $"the folder {w.Path.Trim()} on this computer") +
                  (w.Glob is { Length: > 0 } g ? $" matching {g}" : "") + $" (looked at every {Interval(s.IntervalSec ?? Triggers.FolderWatch.DefaultPollSec)})"
                : "when its folder changes",
            _ => s.Kind,
        };
    }

    /// <summary><see cref="When"/> for a reader outside this computer: a folder trigger says what it watches for, never which folder or files.</summary>
    public static string WhenWithoutFolder(TriggerRow t, TimeZoneInfo? zone = null) =>
        t.Schedule.Kind != Triggers.TriggerKinds.Folder
            ? When(new TriggerDraft(t.Id, t.MemberId, t.Name, t.Schedule, "", t.OnlyWhenIdle, t.Enabled, EventName: t.EventName), zone)
            : t.Watch is { } w
                ? $"when files are {Changes(w)} in a folder (looked at every {Interval(t.Schedule.IntervalSec ?? Triggers.FolderWatch.DefaultPollSec)})"
                : "when its folder changes";

    private static string Changes(Triggers.FolderWatch w) =>
        w.FireOn is Triggers.FolderWatch.AddedOrChanged ? "added or changed" : w.FireOn is Triggers.FolderWatch.AnyChange ? "added, changed or removed" : "added";

    /// <summary>"2026-12-14 23:58 (America/New_York, UTC-05:00)": the time in <paramref name="zone"/>, the zone and its offset then.</summary>
    internal static string LocalTime(DateTimeOffset at, TimeZoneInfo zone)
    {
        var local = TimeZoneInfo.ConvertTime(at, zone);
        var offset = local.Offset;
        var sign = offset < TimeSpan.Zero ? "-" : "+";
        return $"{local.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} ({zone.Id}, UTC{sign}{offset.Duration().ToString(@"hh\:mm", CultureInfo.InvariantCulture)})";
    }

    private static string Interval(int seconds) => seconds switch
    {
        > 0 when seconds % 86400 == 0 => Plural(seconds / 86400, "day"),
        > 0 when seconds % 3600 == 0 => Plural(seconds / 3600, "hour"),
        > 0 when seconds % 60 == 0 => Plural(seconds / 60, "minute"),
        _ => Plural(seconds, "second"),
    };

    private static string Plural(int n, string unit) => n == 1 ? unit : $"{n} {unit}s";
}
