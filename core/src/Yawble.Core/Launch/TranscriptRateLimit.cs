using System.Globalization;
using System.Text.RegularExpressions;

namespace Yawble.Core.Launch;

/// <summary>
/// When a transcript's own ending is a rate or usage limit: the instant to come back, and the reason recorded for it.
/// <see cref="Known"/>: the ending stated that instant; otherwise it is <see cref="TranscriptRateLimit.DefaultWait"/> after
/// the run ended, which the bus replaces by its escalating wait. <see cref="Kind"/> is one of <see cref="UsageLimitKinds"/>;
/// <see cref="Evidence"/> the limit's own line, masked and cut.
/// </summary>
public sealed record TranscriptRate(DateTimeOffset Until, string Reason)
{
    public bool Known { get; init; } = true;
    public string Kind { get; init; } = UsageLimitKinds.Rate;
    public string? Evidence { get; init; }
}

/// <summary>
/// Reads a rate or usage limit from the end of a run's own transcript (the output buffer the launcher already kept).
/// The gateway's time is left alone. A wait is what that ending states (<see cref="UsageLimitEvidence"/>: Retry-After,
/// a reset stamp, clock time or duration, a JSON error's reset fields; the later applicable one); otherwise
/// <see cref="DefaultWait"/> after the run ended, marked not known. An unreadable Retry-After (not a number or a date,
/// negative, or longer than <see cref="MaxReadableWait"/>) states nothing.
/// </summary>
public static class TranscriptRateLimit
{
    /// <summary>How long to wait when the ending states no time: the first step of the bus's unknown-reset wait.</summary>
    public static readonly TimeSpan DefaultWait = TimeSpan.FromMinutes(5);

    /// <summary>A Retry-After longer than this is not believed.</summary>
    public static readonly TimeSpan MaxReadableWait = UsageLimitEvidence.MaxRetryAfter;

    /// <summary>How many non-empty lines at the end of the transcript are the tail.</summary>
    public const int TailLines = 24;

    /// <summary>
    /// The rate limit the transcript ends on, or null when it does not count: the run did not fail, it exited 0,
    /// it ended on a hard limit or a sandbox refusal, the gateway already set <paramref name="gatewayUntil"/>,
    /// the transcript is empty, or a rate-limit line appears only earlier while the tail is a normal answer.
    /// </summary>
    public static TranscriptRate? Read(string? transcript, RunEnd end, int? exitCode, bool hardLimit, bool refused,
        DateTimeOffset? gatewayUntil, DateTimeOffset endedAt, TimeZoneInfo? local = null, IEnumerable<string?>? secrets = null)
    {
        if (gatewayUntil is not null) return null;
        if (end != RunEnd.Failed || exitCode == 0 || hardLimit || refused) return null;
        if (string.IsNullOrWhiteSpace(transcript)) return null;
        if (!TryTail(transcript, out var tail, out var marker)) return null;
        var ended = endedAt.ToUniversalTime();
        var reading = UsageReset.Later(UsageLimitEvidence.FromText(tail, ended, local), UsageLimitEvidence.FromBody(tail, ended));
        var kind = UsageLimitEvidence.NamesAUsageLimit(tail) ? UsageLimitKinds.Usage : reading.Kind;
        var until = reading.At?.ToUniversalTime() ?? DefaultUntil(endedAt);
        return new TranscriptRate(until, Reason)
        {
            Known = reading.At is not null,
            Kind = kind,
            Evidence = UsageLimitEvidence.Evidence(marker, secrets),
        };
    }

    /// <summary>
    /// The reason recorded for a transcript rate limit. It names no time: the instant is the run's retryAfter (the card's
    /// limitResumesAt, the hold's until), which a screen shows in the viewer's own zone.
    /// </summary>
    public const string Reason = "rate limited; the next run waits until the limit resets";

    /// <summary>
    /// True when a rate-limit marker sits in the tail and every non-empty line after it is still part of that
    /// error (Retry-After, an HTTP header, a brace, or a short retry sentence). <paramref name="tail"/> is those
    /// tail lines. A marker only above the tail, or a normal answer after the marker, is not an ending.
    /// </summary>
    private static bool TryTail(string transcript, out string tail, out string marker)
    {
        tail = "";
        marker = "";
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
        marker = tailLines[lastMarker];
        return true;
    }

    private static bool IsMarker(string line) =>
        UsageLimitEvidence.NamesAUsageLimit(line)
        || line.Contains("RESOURCE_EXHAUSTED", StringComparison.OrdinalIgnoreCase)
        || line.Contains("rate limit", StringComparison.OrdinalIgnoreCase)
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
        || RetrySentence.IsMatch(line)
        || UsageLimitEvidence.IsResetSentence(line)
        || JsonLine.IsMatch(line);

    private static DateTimeOffset DefaultUntil(DateTimeOffset endedAt) => endedAt.ToUniversalTime() + DefaultWait;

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
    /// <summary>A line of a JSON error printed after the limit line: a brace, a quoted field, or a closing.</summary>
    private static readonly Regex JsonLine = new(
        @"^(?:data:\s*)?[\{\[""]|^[\}\]],?$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);
}
