using System.Globalization;
using System.Text.RegularExpressions;

namespace Yawble.Core.Launch;

/// <summary>When a transcript's own ending is a rate limit: the instant to come back, and the reason recorded for it.</summary>
public sealed record TranscriptRate(DateTimeOffset Until, string Reason);

/// <summary>
/// Reads a rate limit from the end of a run's own transcript (the output buffer the launcher already kept).
/// The gateway's time is left alone. A wait is Retry-After from that ending when it can be read (a number of
/// seconds, or an HTTP date); otherwise two minutes after the run ended. An unreadable Retry-After (missing,
/// not a number or a date, negative, or longer than a day) is the same two minutes.
/// </summary>
public static class TranscriptRateLimit
{
    /// <summary>How long to wait when the ending names no readable Retry-After.</summary>
    public static readonly TimeSpan DefaultWait = TimeSpan.FromMinutes(2);

    /// <summary>A Retry-After longer than this is not believed.</summary>
    public static readonly TimeSpan MaxReadableWait = TimeSpan.FromDays(1);

    /// <summary>How many non-empty lines at the end of the transcript are the tail.</summary>
    public const int TailLines = 24;

    /// <summary>
    /// The rate limit the transcript ends on, or null when it does not count: the run did not fail, it exited 0,
    /// it ended on a hard limit or a sandbox refusal, the gateway already set <paramref name="gatewayUntil"/>,
    /// the transcript is empty, or a rate-limit line appears only earlier while the tail is a normal answer.
    /// </summary>
    public static TranscriptRate? Read(string? transcript, RunEnd end, int? exitCode, bool hardLimit, bool refused,
        DateTimeOffset? gatewayUntil, DateTimeOffset endedAt)
    {
        if (gatewayUntil is not null) return null;
        if (end != RunEnd.Failed || exitCode == 0 || hardLimit || refused) return null;
        if (string.IsNullOrWhiteSpace(transcript)) return null;
        if (!TryTail(transcript, out var tail)) return null;
        var until = ResolveUntil(tail, endedAt);
        return new TranscriptRate(until, Reason(until));
    }

    /// <summary>The reason recorded for <paramref name="until"/>, in UTC to the second.</summary>
    public static string Reason(DateTimeOffset until) =>
        "rate limited; next run no sooner than "
        + until.ToUniversalTime().ToString("yyyy-MM-dd HH':'mm':'ss", CultureInfo.InvariantCulture)
        + " UTC";

    /// <summary>
    /// True when a rate-limit marker sits in the tail and every non-empty line after it is still part of that
    /// error (Retry-After, an HTTP header, a brace, or a short retry sentence). <paramref name="tail"/> is those
    /// tail lines. A marker only above the tail, or a normal answer after the marker, is not an ending.
    /// </summary>
    private static bool TryTail(string transcript, out string tail)
    {
        tail = "";
        var lines = transcript.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var nonempty = new List<string>();
        foreach (var raw in lines)
        {
            var line = Ansi.Replace(raw, "").Trim().TrimStart('\uFEFF');
            if (line.Length > 0) nonempty.Add(line);
        }
        if (nonempty.Count == 0) return false;
        var start = Math.Max(0, nonempty.Count - TailLines);
        var tailLines = nonempty.GetRange(start, nonempty.Count - start);
        var lastMarker = -1;
        for (var i = 0; i < tailLines.Count; i++)
            if (IsMarker(tailLines[i])) lastMarker = i;
        if (lastMarker < 0) return false;
        for (var i = lastMarker + 1; i < tailLines.Count; i++)
            if (!IsTrailer(tailLines[i])) return false;
        tail = string.Join("\n", tailLines);
        return true;
    }

    private static bool IsMarker(string line) =>
        line.Contains("rate limit", StringComparison.OrdinalIgnoreCase)
        || line.Contains("rate_limit", StringComparison.OrdinalIgnoreCase)
        || line.Contains("rate-limit", StringComparison.OrdinalIgnoreCase)
        || line.Contains("too many requests", StringComparison.OrdinalIgnoreCase)
        || IsHttp429(line);

    /// <summary>
    /// An HTTP 429: the status line, an error or status code, or the number on its own. A 429 that is only a
    /// count inside a sentence is not one.
    /// </summary>
    private static bool IsHttp429(string line)
    {
        if (!Http429Token.IsMatch(line)) return false;
        if (line.Trim().Equals("429", StringComparison.Ordinal)) return true;
        return Http429.IsMatch(line);
    }

    private static bool IsTrailer(string line) =>
        line.Contains("Retry-After", StringComparison.OrdinalIgnoreCase)
        || HttpHeader.IsMatch(line)
        || (line.Length <= 4 && line.All(c => " \t{}[],".Contains(c)))
        || RetrySentence.IsMatch(line);

    /// <summary>The last Retry-After in the tail when it can be read; otherwise two minutes after the run ended.</summary>
    private static DateTimeOffset ResolveUntil(string tail, DateTimeOffset endedAt)
    {
        var matches = RetryAfter.Matches(tail);
        if (matches.Count == 0) return DefaultUntil(endedAt);
        var value = matches[matches.Count - 1].Groups["v"].Value.Trim().Trim('"');
        return TryWait(value, endedAt) ?? DefaultUntil(endedAt);
    }

    private static DateTimeOffset DefaultUntil(DateTimeOffset endedAt) => endedAt.ToUniversalTime() + DefaultWait;

    private static DateTimeOffset? TryWait(string value, DateTimeOffset endedAt)
    {
        if (value.Length == 0) return null;
        var ended = endedAt.ToUniversalTime();
        if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds))
        {
            if (double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds < 0 || seconds > MaxReadableWait.TotalSeconds)
                return null;
            return ended + TimeSpan.FromSeconds(seconds);
        }
        if (!TryHttpDate(value, out var at)) return null;
        var utc = at.ToUniversalTime();
        var wait = utc - ended;
        if (wait < TimeSpan.Zero || wait > MaxReadableWait) return null;
        return utc;
    }

    private static bool TryHttpDate(string value, out DateTimeOffset at)
    {
        var styles = DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal;
        if (DateTimeOffset.TryParseExact(value, HttpDateFormats, CultureInfo.InvariantCulture, styles, out at))
            return true;
        // A date in words ("Wed, 21 Oct 2015 07:28:00 GMT"), never a bare token such as "soon".
        if (value.Any(char.IsLetter)
            && DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, styles, out at))
            return true;
        at = default;
        return false;
    }

    private static readonly string[] HttpDateFormats =
    [
        "ddd, dd MMM yyyy HH':'mm':'ss 'GMT'",
        "ddd, d MMM yyyy HH':'mm':'ss 'GMT'",
        "ddd, dd MMM yyyy HH':'mm':'ss zzz",
        "dddd, dd'-'MMM'-'yy HH':'mm':'ss 'GMT'",
        "ddd MMM dd HH':'mm':'ss yyyy",
        "ddd MMM  d HH':'mm':'ss yyyy",
    ];

    private static readonly Regex Ansi = new(@"\x1b\[[0-9;]*[A-Za-z]", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex Http429Token = new(@"(?<!\d)429(?!\d)", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex Http429 = new(
        @"(?i)HTTP/\d+(?:\.\d+)?\s+429(?!\d)|\b(?:error|status|code)\b[^.\n]{0,40}?(?<!\d)429(?!\d)",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex HttpHeader = new(
        @"^(?:age|allow|cache-control|connection|content-encoding|content-length|content-type|date|expires|pragma|retry-after|server|transfer-encoding|vary|www-authenticate|x-ratelimit-[\w-]+)\s*:",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex RetrySentence = new(
        @"^(?:error:\s*)?(?:please\s+)?(?:try again|retry)(?:\s+(?:later|shortly|in\s+\d+\s*(?:s|sec|seconds|m|min|minutes)?))?\.?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex RetryAfter = new(
        @"Retry-After\s*:\s*(?<v>[^\r\n]+)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
}
