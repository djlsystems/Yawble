using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Yawble.Core.Launch;

/// <summary>What kind of limit stopped a run: a short rate limit, a usage (plan, session or quota) limit, or Yawble Cloud's monthly limit.</summary>
public static class UsageLimitKinds
{
    /// <summary>Too many requests in a short time: the member alone waits.</summary>
    public const string Rate = "rate";

    /// <summary>The account's plan, session, weekly or quota limit: every member on the same agent account waits.</summary>
    public const string Usage = "usage";

    /// <summary>Yawble Cloud's monthly usage limit (402 usage_limit): no time to wait for; a person must act, or the cloud must accept calls again.</summary>
    public const string Monthly = "monthly";

    public static bool IsAccountWide(string? kind) => kind is Usage or Monthly;
}

/// <summary>
/// The fields a rate-limited run's details carry (the failed row's <c>run</c> object), read by the bus's hold, resume and
/// screens. retryAfter is absent for an untimed limit.
/// </summary>
public static class UsageLimitFields
{
    public const string RetryAfter = "retryAfter";
    /// <summary>One of <see cref="UsageLimitKinds"/>.</summary>
    public const string Kind = "limitKind";
    /// <summary>True when a provider stated retryAfter; false when the bus chose it (the unknown-reset wait).</summary>
    public const string ResetKnown = "resetKnown";
    /// <summary>True for a limit no time ends (a person acts, or the service accepts calls again).</summary>
    public const string ActionRequired = "actionRequired";
    /// <summary>The limit's own words, masked then cut.</summary>
    public const string Evidence = "limitEvidence";
    /// <summary>The agent CLI (a built-in id) and the member's credential choice whose account is limited.</summary>
    public const string Agent = "agent", Credential = "credential";
    /// <summary>"agent" (every member on that account waits) or "member" (only that member).</summary>
    public const string Scope = "holdScope";
    /// <summary>The hold's key: "agent:&lt;agent&gt;/&lt;credential&gt;" or "member:&lt;team&gt;/&lt;name&gt;".</summary>
    public const string Key = "holdKey";
    /// <summary>For an unknown reset, the step of the escalating wait taken (0: 5 minutes).</summary>
    public const string Step = "backoffStep";
}

/// <summary>
/// When a limit said to come back. <paramref name="At"/> is null when nothing readable said; <paramref name="Known"/> is true only
/// when a provider's header, body or sentence stated the time. <paramref name="Kind"/> is one of <see cref="UsageLimitKinds"/>.
/// </summary>
public sealed record UsageReset(DateTimeOffset? At, bool Known, string Kind)
{
    public static UsageReset Unknown(string kind) => new(null, false, kind);

    /// <summary>The later applicable of two readings: a known time beats none, the later time beats the earlier, an account-wide kind beats a rate.</summary>
    public static UsageReset Later(UsageReset? a, UsageReset? b)
    {
        if (a is null) return b ?? Unknown(UsageLimitKinds.Rate);
        if (b is null) return a;
        var kind = Wider(a.Kind, b.Kind);
        if (a.At is null) return b with { Kind = kind };
        if (b.At is null) return a with { Kind = kind };
        return (a.At >= b.At ? a : b) with { Kind = kind };
    }

    private static string Wider(string a, string b) =>
        a == UsageLimitKinds.Monthly || b == UsageLimitKinds.Monthly ? UsageLimitKinds.Monthly
        : a == UsageLimitKinds.Usage || b == UsageLimitKinds.Usage ? UsageLimitKinds.Usage
        : UsageLimitKinds.Rate;
}

/// <summary>
/// Reads a provider's limit from what the gateway sees (a 429's headers and body) and what a run printed (its transcript), for
/// the agent CLIs: claude, codex, copilot, grok, grok-unified and yawble-agent. Only words, fields and headers those CLIs and the
/// model providers (Google's quota errors included) are known to send are read; anything else is no reading. Nothing here calls anything.
/// <list type="bullet">
/// <item>Headers: Retry-After (seconds or a date), anthropic-ratelimit-unified-reset (unix) with -status rejected (then the
/// -5h-reset, -7d-reset or -overage-reset the -representative-claim names), an API key's anthropic-ratelimit-requests, -tokens,
/// -input-tokens and -output-tokens -reset (RFC 3339; those with -remaining 0), Codex's
/// x-codex-primary-* and x-codex-secondary-* (used-percent, reset-after-seconds, reset-at), x-ratelimit-reset-* (seconds or "1m30s").</item>
/// <item>Bodies: JSON error objects (after a BOM, warning or info lines, or an empty {} before them) with type or code
/// usage_limit_reached, rate_limit_*, insufficient_quota or RESOURCE_EXHAUSTED, and resets_at, resets_in_seconds,
/// reset_after_seconds, retry_after or a details retryDelay.</item>
/// <item>Sentences: "limit reached|&lt;unix&gt;", "resets 3pm (Europe/London)", "try again at Jan 5th, 2026 3:04 PM",
/// "try again in 2 days 3 hours 4 minutes", "Please retry in 41.5s", "Retry-After: 30".</item>
/// </list>
/// Of several readings the later applicable reset wins. A time in the past means now; one further off than
/// <see cref="MaxReset"/> is not believed.
/// </summary>
public static partial class UsageLimitEvidence
{
    /// <summary>A reset further off than this is not believed (a weekly window and a day's slack).</summary>
    public static readonly TimeSpan MaxReset = TimeSpan.FromDays(8);

    /// <summary>A Retry-After longer than this is not believed: the same ceiling as any other reset.</summary>
    public static readonly TimeSpan MaxRetryAfter = MaxReset;

    /// <summary>How much evidence (masked first, then cut) a failed row keeps.</summary>
    public const int MaxEvidence = 240;

    // ------------------------------------------------------------------ headers

    /// <summary>The reset a 429's headers state, or an unknown reading of kind rate when none does.</summary>
    public static UsageReset FromHeaders(IEnumerable<KeyValuePair<string, IEnumerable<string>>> headers, DateTimeOffset now)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, values) in headers)
            if (values.FirstOrDefault() is { } v && !map.ContainsKey(name.Trim())) map[name.Trim()] = v.Trim();
        return FromHeaders(name => map.GetValueOrDefault(name), now);
    }

    /// <summary>The same, with each header read by name (any case).</summary>
    public static UsageReset FromHeaders(Func<string, string?> header, DateTimeOffset now)
    {
        UsageReset? best = null;
        void Add(DateTimeOffset? at, string kind) { if (at is { } t) best = UsageReset.Later(best, new UsageReset(t, true, kind)); }

        if (header("Retry-After") is { } ra) Add(RetryAfterValue(ra, now), UsageLimitKinds.Rate);

        // Anthropic's unified limit: the reset in unix seconds; status "rejected" is the plan's limit itself, and then the
        // window the representative claim names (5h, 7d, overage) says when it lifts.
        var rejected = string.Equals(header("anthropic-ratelimit-unified-status")?.Trim(), "rejected", StringComparison.OrdinalIgnoreCase);
        var unifiedAt = header("anthropic-ratelimit-unified-reset") is { } unified ? Stamp(unified, now) : null;
        if (rejected)
        {
            Add(ClaudeRejectedReset(header, unifiedAt, now), UsageLimitKinds.Usage);
        }
        else Add(unifiedAt, UsageLimitKinds.Rate);

        // An API key's own limits: each family states its reset as an RFC 3339 time. Those with nothing remaining apply;
        // when no family says how much remains, the latest reset stated applies.
        AddApiKeyReset(header, now, Add);

        // Codex: a primary (session) and a secondary (weekly) window. Those at or over 100% apply; when none says so, every
        // window that names a reset applies. The later applicable reset wins.
        var windows = new List<(double? Used, DateTimeOffset? At)>();
        foreach (var w in new[] { "primary", "secondary" })
        {
            var used = Number(header($"x-codex-{w}-used-percent"));
            DateTimeOffset? at = null;
            if (header($"x-codex-{w}-reset-at") is { } resetAt) at = Stamp(resetAt, now);
            if (at is null && Number(header($"x-codex-{w}-reset-after-seconds")) is { } after && after >= 0 && after <= MaxReset.TotalSeconds)
                at = now + TimeSpan.FromSeconds(after);
            if (used is not null || at is not null) windows.Add((used, at));
        }
        if (windows.Count > 0)
        {
            var full = windows.Where(w => w.Used >= 100).ToList();
            var applicable = full.Count > 0 ? full : windows;
            var kind = full.Count > 0 ? UsageLimitKinds.Usage : UsageLimitKinds.Rate;
            foreach (var w in applicable) Add(w.At, kind);
            if (full.Count > 0 && best is not null) best = best with { Kind = UsageLimitKinds.Usage };
            else if (full.Count > 0) best = UsageReset.Unknown(UsageLimitKinds.Usage);
        }

        foreach (var name in new[] { "x-ratelimit-reset-requests", "x-ratelimit-reset-tokens", "x-ratelimit-reset" })
            if (header(name) is { } v && Duration(v) is { } span && span <= MaxReset) Add(now + span, UsageLimitKinds.Rate);

        return best ?? UsageReset.Unknown(UsageLimitKinds.Rate);
    }

    /// <summary>
    /// The reset of a rejected Claude plan limit: that of the window the representative claim names, else the unified reset,
    /// else the later of the windows stated. Null when none reads.
    /// </summary>
    private static DateTimeOffset? ClaudeRejectedReset(Func<string, string?> header, DateTimeOffset? unifiedAt, DateTimeOffset now)
    {
        DateTimeOffset? Window(string name) => header($"anthropic-ratelimit-unified-{name}-reset") is { } v ? Stamp(v, now) : null;
        var windows = new (string Name, DateTimeOffset? At)[] { ("5h", Window("5h")), ("7d", Window("7d")), ("overage", Window("overage")) };

        var claim = header("anthropic-ratelimit-unified-representative-claim")?.Trim().ToLowerInvariant().Replace('-', '_') ?? "";
        string? named = claim switch
        {
            "" => null,
            _ when claim.Contains("overage") => "overage",
            _ when claim.StartsWith("five") || claim.StartsWith("5h") || claim.StartsWith("5_h") => "5h",
            _ when claim.StartsWith("seven") || claim.StartsWith("7d") || claim.StartsWith("7_d") => "7d",
            _ => null,
        };
        if (named is not null && windows.First(w => w.Name == named).At is { } representative) return representative;
        if (unifiedAt is { } unified) return unified;
        DateTimeOffset? latest = null;
        foreach (var w in windows)
            if (w.At is { } at && (latest is null || at > latest)) latest = at;
        return latest;
    }

    private static void AddApiKeyReset(Func<string, string?> header, DateTimeOffset now, Action<DateTimeOffset?, string> add)
    {
        var exhausted = new List<DateTimeOffset>();
        var unstated = new List<DateTimeOffset>();
        foreach (var family in new[] { "requests", "tokens", "input-tokens", "output-tokens" })
        {
            if (header($"anthropic-ratelimit-{family}-reset") is not { } raw || Stamp(raw, now) is not { } at) continue;
            if (Number(header($"anthropic-ratelimit-{family}-remaining")) is { } remaining)
            {
                if (remaining <= 0) exhausted.Add(at);
            }
            else unstated.Add(at);
        }
        var chosen = exhausted.Count > 0 ? exhausted : unstated;
        if (chosen.Count > 0) add(chosen.Max(), UsageLimitKinds.Rate);
    }

    // ------------------------------------------------------------------ bodies

    /// <summary>
    /// The reset a JSON error body states (the first object that names a limit, after a BOM and any warning or info lines),
    /// or null when no JSON object in <paramref name="text"/> names one.
    /// </summary>
    public static UsageReset? FromBody(string? text, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        text = text.TrimStart(Bom);
        UsageReset? found = null;
        var bytes = Encoding.UTF8.GetBytes(text);
        var at = 0;
        var tries = 0;
        while (at < bytes.Length && tries++ < 64)
        {
            var open = Array.IndexOf(bytes, (byte)'{', at);
            if (open < 0) break;
            var reader = new Utf8JsonReader(bytes.AsSpan(open), new JsonReaderOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            JsonDocument? doc = null;
            try
            {
                if (JsonDocument.TryParseValue(ref reader, out doc) && doc is not null)
                {
                    if (FromJson(doc.RootElement, now) is { } r) found = UsageReset.Later(found, r);
                    at = open + (int)reader.BytesConsumed;
                    continue;
                }
            }
            catch (JsonException) { }
            finally { doc?.Dispose(); }
            at = open + 1;
        }
        return found;
    }

    private static UsageReset? FromJson(JsonElement root, DateTimeOffset now)
    {
        if (root.ValueKind != JsonValueKind.Object) return null;
        var error = Prop(root, "error");
        var holder = error is { ValueKind: JsonValueKind.Object } e ? e : root;
        var code = string.Join(" ", new[] { Str(holder, "type"), Str(holder, "code"), Str(holder, "status"), Str(root, "code"),
            error is { ValueKind: JsonValueKind.String } s ? s.GetString() : null }.Where(x => !string.IsNullOrWhiteSpace(x)));
        var message = Str(holder, "message") ?? Str(root, "message")
            ?? (error is { ValueKind: JsonValueKind.String } errorText ? errorText.GetString() : null) ?? "";
        string? kind = null;
        if (UsageCode().IsMatch(code)) kind = UsageLimitKinds.Usage;
        else if (RateCode().IsMatch(code)) kind = UsageQuota().IsMatch(message) ? UsageLimitKinds.Usage : UsageLimitKinds.Rate;
        else if (UsageQuota().IsMatch(message)) kind = UsageLimitKinds.Usage;
        else if (RateWords().IsMatch(message)) kind = UsageLimitKinds.Rate;
        if (kind is null) return null;

        UsageReset reading = UsageReset.Unknown(kind);
        foreach (var o in new[] { holder, root }.Distinct())
        {
            if (Prop(o, "resets_at") is { } ra && StampOf(ra, now) is { } t1) reading = UsageReset.Later(reading, new(t1, true, kind));
            foreach (var name in new[] { "resets_in_seconds", "reset_after_seconds", "retry_after", "retryAfter", "retry_after_seconds" })
                if (Prop(o, name) is { } v && SecondsOf(v) is { } secs && secs >= 0 && secs <= MaxReset.TotalSeconds)
                    reading = UsageReset.Later(reading, new(now + TimeSpan.FromSeconds(secs), true, kind));
            if (Prop(o, "details") is { ValueKind: JsonValueKind.Array } details)
                foreach (var d in details.EnumerateArray())
                    if (d.ValueKind == JsonValueKind.Object && Str(d, "retryDelay") is { } delay && Duration(delay) is { } span && span <= MaxReset)
                        reading = UsageReset.Later(reading, new(now + span, true, kind));
        }
        // A message's own sentence ("try again in 41s") when the fields say nothing.
        if (reading.At is null && FromText(message, now, TimeZoneInfo.Utc) is { At: not null } said) reading = said with { Kind = kind };
        return reading;
    }

    // ------------------------------------------------------------------ sentences

    /// <summary>
    /// The limit a run's own words state, or null when they name no limit. A clock time with no zone is read in
    /// <paramref name="local"/> (the CLI runs on this computer and prints its local time).
    /// </summary>
    public static UsageReset? FromText(string? text, DateTimeOffset now, TimeZoneInfo? local = null)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        text = text.Replace(Bom, ' ');
        string? kind = UsageQuota().IsMatch(text) || UsageCode().IsMatch(text) ? UsageLimitKinds.Usage
            : RateWords().IsMatch(text) || RateCode().IsMatch(text) ? UsageLimitKinds.Rate : null;
        var at = ResetIn(text, now, local ?? TimeZoneInfo.Local);
        if (kind is null && at is null) return null;
        kind ??= UsageLimitKinds.Rate;
        return at is { } t ? new UsageReset(t, true, kind) : UsageReset.Unknown(kind);
    }

    /// <summary>The later of every reset the words state, or null.</summary>
    internal static DateTimeOffset? ResetIn(string text, DateTimeOffset now, TimeZoneInfo local)
    {
        DateTimeOffset? best = null;
        void Add(DateTimeOffset? t) { if (t is { } v && (best is null || v > best)) best = v; }

        foreach (Match m in EpochStamp().Matches(text)) Add(Stamp(m.Groups[1].Value, now));
        foreach (Match m in RetryAfterLine().Matches(text))
        {
            // An HTTP date carries a comma ("Mon, 01 Jun 2026 ..."); a JSON field ends at one.
            var whole = m.Groups["v"].Value.Trim().TrimEnd('}', ',').Trim().Trim('"', '\'');
            var first = whole.Split(',', '}')[0].Trim().Trim('"', '\'');
            Add(RetryAfterValue(whole, now) ?? RetryAfterValue(first, now));
        }
        foreach (Match m in InDuration().Matches(text))
            if (Duration(m.Groups["d"].Value) is { } span && span <= MaxReset) Add(now + span);
        foreach (Match m in IsoStamp().Matches(text))
            if (DateTimeOffset.TryParse(m.Value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var iso))
                Add(Clamp(iso, now));
        foreach (Match m in AtClock().Matches(text)) Add(Clock(m, now, local));
        return best;
    }

    /// <summary>A "resets 3pm", "at 3:04 PM (America/New_York)", "at Jan 5th, 2026 3:04 PM" or "at 09:30 UTC" as the next such instant.</summary>
    private static DateTimeOffset? Clock(Match m, DateTimeOffset now, TimeZoneInfo local)
    {
        if (!int.TryParse(m.Groups["h"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var hour)) return null;
        var minute = m.Groups["min"].Success && int.TryParse(m.Groups["min"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var mm) ? mm : 0;
        var meridiem = m.Groups["ap"].Value.Replace(".", "").ToLowerInvariant();
        if (meridiem.Length > 0)
        {
            if (hour is < 1 or > 12) return null;
            hour = meridiem.StartsWith('p') ? (hour == 12 ? 12 : hour + 12) : (hour == 12 ? 0 : hour);
        }
        else if (!m.Groups["min"].Success) return null; // a bare number ("at 3") is not a time
        if (hour is < 0 or > 23 || minute is < 0 or > 59) return null;

        var zone = local;
        var zoneText = (m.Groups["zp"].Success ? m.Groups["zp"].Value : m.Groups["z"].Value).Trim();
        if (zoneText.Length > 0)
        {
            if (FindZone(zoneText) is not { } z) return null; // a zone named but not known here is no time at all
            zone = z;
        }

        var inZone = TimeZoneInfo.ConvertTime(now, zone);
        int? month = m.Groups["mon"].Success ? MonthOf(m.Groups["mon"].Value) : null;
        int? day = m.Groups["day"].Success && int.TryParse(m.Groups["day"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var dd) ? dd : null;
        int? year = m.Groups["year"].Success && int.TryParse(m.Groups["year"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var yy) ? yy : null;
        if (month is not null && day is not null)
        {
            var y = year ?? inZone.Year;
            for (var tryYear = y; tryYear <= y + (year is null ? 1 : 0); tryYear++)
            {
                if (day > DateTime.DaysInMonth(tryYear, month.Value)) return null;
                var wall = new DateTime(tryYear, month.Value, day.Value, hour, minute, 0, DateTimeKind.Unspecified);
                if (zone.IsInvalidTime(wall)) wall = wall.AddHours(1);
                var instant = new DateTimeOffset(wall, zone.GetUtcOffset(wall));
                if (year is not null || instant > now - TimeSpan.FromDays(1)) return Clamp(instant, now);
            }
            return null;
        }
        var date = inZone.Date;
        for (var add = 0; add < 3; add++)
        {
            var wall = date.AddDays(add).AddHours(hour).AddMinutes(minute);
            if (zone.IsInvalidTime(wall)) continue; // the hour a zone skips: the next day's
            var instant = new DateTimeOffset(DateTime.SpecifyKind(wall, DateTimeKind.Unspecified), zone.GetUtcOffset(wall));
            if (instant > now) return instant;
        }
        return null;
    }

    private static TimeZoneInfo? FindZone(string name)
    {
        var n = name.Trim().Trim('(', ')').Trim();
        if (n.Equals("UTC", StringComparison.OrdinalIgnoreCase) || n.Equals("GMT", StringComparison.OrdinalIgnoreCase) || n == "Z")
            return TimeZoneInfo.Utc;
        try { return TimeZoneInfo.FindSystemTimeZoneById(n); }
        catch (Exception e) when (e is TimeZoneNotFoundException or InvalidTimeZoneException or ArgumentException) { return null; }
    }

    private static int? MonthOf(string word)
    {
        var w = word.Trim().TrimEnd('.').ToLowerInvariant();
        if (w.Length < 3) return null;
        string[] months = ["jan", "feb", "mar", "apr", "may", "jun", "jul", "aug", "sep", "oct", "nov", "dec"];
        var i = Array.IndexOf(months, w[..3]);
        return i < 0 ? null : i + 1;
    }

    /// <summary>True when a line names a usage (plan, session, quota) limit, as the seven CLIs print one.</summary>
    public static bool NamesAUsageLimit(string line) => UsageQuota().IsMatch(line) || UsageCode().IsMatch(line);

    /// <summary>True when a line is a limit's own follow-on sentence: when it resets, try again, upgrade, wait or switch model.</summary>
    public static bool IsResetSentence(string line) => line.Length <= 200 && ResetSentence().IsMatch(line);

    [GeneratedRegex(@"\b(resets?|try" + Gap + @"+again|upgrade|wait|switch" + Gap + @"+to|/upgrade|/model|/usage|limit" + Gap + @"+will)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ResetSentence();

    // ------------------------------------------------------------------ masking

    /// <summary>
    /// <paramref name="text"/> as evidence a row may keep: every secret given and every token-shaped string masked FIRST,
    /// then control characters dropped and white space made single, then cut to <paramref name="max"/> characters.
    /// </summary>
    public static string? Evidence(string? text, IEnumerable<string?>? secrets = null, int max = MaxEvidence)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var masked = Mask(text, secrets);
        var sb = new StringBuilder(Math.Min(masked.Length, max + 1));
        var space = false;
        foreach (var c in masked)
        {
            if (char.IsWhiteSpace(c) || char.IsControl(c)) { space = sb.Length > 0; continue; }
            if (char.GetUnicodeCategory(c) is UnicodeCategory.Format or UnicodeCategory.Surrogate or UnicodeCategory.PrivateUse) continue;
            if (space) sb.Append(' ');
            space = false;
            sb.Append(c);
            if (sb.Length > max) break;
        }
        if (sb.Length == 0) return null;
        return sb.Length > max ? sb.ToString(0, max).TrimEnd() + "…" : sb.ToString();
    }

    /// <summary>Every secret given, and anything shaped like a model or sign-in token, replaced by &lt;redacted&gt;.</summary>
    public static string Mask(string text, IEnumerable<string?>? secrets = null)
    {
        if (secrets is not null)
            foreach (var s in secrets.Where(s => !string.IsNullOrEmpty(s) && s!.Length >= 4).OrderByDescending(s => s!.Length))
                text = text.Replace(s!, "<redacted>", StringComparison.Ordinal);
        return TokenLike().Replace(text, "<redacted>");
    }

    // ------------------------------------------------------------------ values

    /// <summary>A Retry-After value: seconds (0 to <see cref="MaxRetryAfter"/>) or an HTTP date no further ahead than that; null otherwise.</summary>
    internal static DateTimeOffset? RetryAfterValue(string value, DateTimeOffset now)
    {
        value = value.Trim();
        if (value.Length == 0) return null;
        if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds))
        {
            if (double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds < 0 || seconds > MaxRetryAfter.TotalSeconds) return null;
            return now + TimeSpan.FromSeconds(seconds);
        }
        if (!value.Any(char.IsLetter)) return null;
        if (!DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var at)) return null;
        var wait = at - now;
        return wait < TimeSpan.Zero || wait > MaxRetryAfter ? null : at;
    }

    /// <summary>A reset stamp: unix seconds (or milliseconds), or an ISO date. A past one is now; one too far off is null.</summary>
    internal static DateTimeOffset? Stamp(string value, DateTimeOffset now)
    {
        value = value.Trim().Trim('"');
        if (long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var n))
        {
            if (n > 100_000_000_000) n /= 1000; // milliseconds
            if (n < 1_000_000_000) return null;
            try { return Clamp(DateTimeOffset.FromUnixTimeSeconds(n), now); }
            catch (ArgumentOutOfRangeException) { return null; }
        }
        if (value.Length >= 10 && char.IsDigit(value[0])
            && DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var at))
            return Clamp(at, now);
        return null;
    }

    private static DateTimeOffset? StampOf(JsonElement v, DateTimeOffset now) => v.ValueKind switch
    {
        JsonValueKind.Number when v.TryGetInt64(out var n) => Stamp(n.ToString(CultureInfo.InvariantCulture), now),
        JsonValueKind.Number when v.TryGetDouble(out var d) && d is > 0 and < 1e15 => Stamp(((long)d).ToString(CultureInfo.InvariantCulture), now),
        JsonValueKind.String => Stamp(v.GetString()!, now),
        _ => null,
    };

    private static double? SecondsOf(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.Number when v.TryGetDouble(out var d) && !double.IsNaN(d) => d,
        JsonValueKind.String => Number(v.GetString()) ?? Duration(v.GetString()!)?.TotalSeconds,
        _ => null,
    };

    private static DateTimeOffset? Clamp(DateTimeOffset at, DateTimeOffset now)
    {
        if (at - now > MaxReset) return null;
        return at < now ? now : at;
    }

    private static double? Number(string? s) =>
        s is not null && double.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && !double.IsNaN(d) && !double.IsInfinity(d) ? d : null;

    /// <summary>"90", "41.5s", "1m30s", "6ms", "2h13m", "2 days 3 hours 4 minutes", "5 min" as a span; null when none of it reads.</summary>
    internal static TimeSpan? Duration(string text)
    {
        var t = text.Trim();
        if (t.Length == 0) return null;
        if (double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out var plain))
            return plain is >= 0 and < 1e9 ? TimeSpan.FromSeconds(plain) : null;
        var total = TimeSpan.Zero;
        var any = false;
        foreach (Match p in DurationPart().Matches(t))
        {
            if (!double.TryParse(p.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) || v < 0 || v > 1e6) continue;
            var unit = p.Groups[2].Value.ToLowerInvariant();
            total += unit switch
            {
                "ms" or "msec" or "msecs" or "millisecond" or "milliseconds" => TimeSpan.FromMilliseconds(v),
                _ when unit.StartsWith('d') => TimeSpan.FromDays(v),
                _ when unit.StartsWith('h') => TimeSpan.FromHours(v),
                _ when unit.StartsWith('m') => TimeSpan.FromMinutes(v),
                _ => TimeSpan.FromSeconds(v),
            };
            any = true;
        }
        return any ? total : null;
    }

    private static JsonElement? Prop(JsonElement o, string name)
    {
        if (o.ValueKind != JsonValueKind.Object) return null;
        foreach (var p in o.EnumerateObject())
            if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)) return p.Value;
        return null;
    }

    private static string? Str(JsonElement o, string name) => Prop(o, name) is { } v
        ? v.ValueKind switch { JsonValueKind.String => v.GetString(), JsonValueKind.Number => v.GetRawText(), _ => null }
        : null;

    // ------------------------------------------------------------------ the words

    /// <summary>Between two words: space, underscore, colon, any dash, or a replacement character.</summary>
    private const string Gap = @"[\s_:\p{Pd}\p{Sm}\p{So}-[|]]";

    /// <summary>The byte order mark a CLI's output may start with.</summary>
    private const char Bom = (char)0xFEFF;

    /// <summary>A plan, session, weekly, spend or quota limit, in the words the seven CLIs and their providers print.</summary>
    [GeneratedRegex(
        @"(usage" + Gap + @"+limit|spend(?:ing)?" + Gap + @"+limit|session" + Gap + @"+limit|monthly" + Gap + @"+(usage" + Gap + @"+|request" + Gap + @"+|spend" + Gap + @"+)?limit"
        + @"|weekly" + Gap + @"+limit|\d+" + Gap + @"*hour" + Gap + @"+limit|hit" + Gap + @"+your" + Gap + @"+(usage" + Gap + @"+)?limit"
        + @"|limit" + Gap + @"+reached|quota" + Gap + @"+(exceeded|limit|exhausted)|exceeded" + Gap + @"+your" + Gap + @"+(current" + Gap + @"+)?(usage|plan|quota)"
        + @"|out" + Gap + @"+of" + Gap + @"+credits|credit" + Gap + @"+balance|insufficient" + Gap + @"+(credit|quota)|premium" + Gap + @"+request"
        + @"|credits?" + Gap + @"+exhausted|exhausted" + Gap + @"+your" + Gap + @"+(capacity|quota|credits?)"
        + @"|monthly" + Gap + @"+(?:[a-z]+" + Gap + @"+){0,3}quota\b|no" + Gap + @"+quota" + Gap + @"+(?:remaining|left)|quota" + Gap + @"+(?:remaining" + Gap + @"+)?(?:is" + Gap + @"+)?(?:used" + Gap + @"+up|depleted))",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UsageQuota();

    [GeneratedRegex(@"\b(usage_limit_reached|usage_limit|insufficient_quota|quota_exceeded)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UsageCode();

    [GeneratedRegex(@"\b(rate_limit\w*|rate_limited|RESOURCE_EXHAUSTED|too_many_requests)\b|(?<!\d)429(?!\d)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RateCode();

    [GeneratedRegex(@"(rate" + Gap + @"*limit|too" + Gap + @"+many" + Gap + @"+requests)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RateWords();

    /// <summary>"Claude AI usage limit reached|1758326400": a unix stamp after a pipe.</summary>
    [GeneratedRegex(@"limit" + Gap + @"+reached" + Gap + @"*\|" + Gap + @"*(\d{9,13})", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EpochStamp();

    [GeneratedRegex(@"retry" + Gap + @"*after[""']?\s*[:=]\s*(?<v>[^\r\n]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RetryAfterLine();

    /// <summary>"try again in 2 days 3 hours", "retry in 41.5s", "resets in 3h 12m", "wait 1 minute", "back in 5 min".</summary>
    [GeneratedRegex(
        @"(?:try" + Gap + @"+again|retry|resets?|available" + Gap + @"+again|back|wait)" + Gap + @"+(?:in" + Gap + @"+|for" + Gap + @"+|after" + Gap + @"+)?(?:about" + Gap + @"+)?"
        + @"(?<d>(?:\d+(?:\.\d+)?\s*(?:milliseconds?|ms|days?|d|hours?|hrs?|h|minutes?|mins?|m|seconds?|secs?|s)(?![a-z])[\s,]*(?:and\s+)?)+)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex InDuration();

    [GeneratedRegex(@"(\d+(?:\.\d+)?)\s*(milliseconds?|msecs?|ms|days?|d|hours?|hrs?|h|minutes?|mins?|m|seconds?|secs?|s)(?![a-z])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DurationPart();

    [GeneratedRegex(@"\b\d{4}-\d{2}-\d{2}[T ]\d{2}:\d{2}(?::\d{2}(?:\.\d+)?)?\s*(?:Z|UTC|[+-]\d{2}:?\d{2})", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex IsoStamp();

    /// <summary>
    /// "resets 3pm", "reset at 09:30 (UTC)", "try again at 3:04 PM", "try again at Jan 5th, 2026 3:04 PM (Europe/London)",
    /// "will reset at Dec 15 1am UTC".
    /// </summary>
    [GeneratedRegex(
        @"(?:resets?|try" + Gap + @"+again|available" + Gap + @"+again|retry)" + Gap + @"*(?:at|on)?" + Gap + @"*"
        + @"(?:(?<mon>Jan|Feb|Mar|Apr|May|Jun|Jul|Aug|Sep|Sept|Oct|Nov|Dec)[a-z]*\.?\s+(?<day>\d{1,2})(?:st|nd|rd|th)?,?\s+(?:(?<year>\d{4}),?\s+)?(?:at\s+)?)?"
        + @"(?<h>\d{1,2})(?::(?<min>\d{2}))?\s*(?<ap>a\.?m\.?|p\.?m\.?)?(?![\d:])"
        + @"(?:\s*\((?<zp>[A-Za-z_]+(?:/[A-Za-z_+\-]+){0,2})\)|\s+(?<z>UTC|GMT)\b)?",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AtClock();

    /// <summary>Token-shaped strings: API keys, bearer values, GitHub, xAI, Google and Yawble Cloud tokens, JWTs.</summary>
    [GeneratedRegex(
        @"(?:Bearer\s+[A-Za-z0-9._~+/=\-]{8,}|\bsk-[A-Za-z0-9_\-]{8,}|\bxai-[A-Za-z0-9_\-]{8,}|\bgh[pousr]_[A-Za-z0-9]{8,}|\bgithub_pat_[A-Za-z0-9_]{8,}"
        + @"|\bya29\.[A-Za-z0-9_\-]{8,}|\bAIza[0-9A-Za-z_\-]{20,}|\byat_[A-Za-z0-9_\-\.~+/=]+|\beyJ[A-Za-z0-9_\-]{6,}\.[A-Za-z0-9_\-]{6,}\.[A-Za-z0-9_\-]{6,})",
        RegexOptions.CultureInvariant)]
    private static partial Regex TokenLike();
}
