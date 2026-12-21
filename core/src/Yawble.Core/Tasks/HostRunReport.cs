using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Yawble.Core.Tasks;

/// <summary>One step a program announced: when it started, and when it ended (null while it runs). Times are UTC ISO 8601.</summary>
public sealed record HostRunStepRecord(string Name, string StartedAt, string? EndedAt);

public sealed record HostRunProgressRecord(long Done, long Total, string? Unit);

public sealed record HostRunVerdict(bool Passed, int? PassedCount, int? FailedCount, int? SkippedCount);

/// <summary>What a run's own <c>::yawble</c> lines reported, as far as it got.</summary>
public sealed record HostRunEvents(
    IReadOnlyList<HostRunStepRecord> Steps, HostRunProgressRecord? Progress, string? Summary, HostRunVerdict? Result, IReadOnlyList<string> Failures)
{
    public static readonly HostRunEvents Empty = new([], null, null, null, []);
}

/// <summary>Everything kept with an ended run so its report survives a restart: the events, and the results file as it was read.</summary>
public sealed record HostRunStored(HostRunEvents Events, HostRunResultsFile? ResultsFile)
{
    public string ToJson() => JsonSerializer.Serialize(this);

    /// <summary>The stored report, or null when the text is missing or unreadable.</summary>
    public static HostRunStored? FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            var stored = JsonSerializer.Deserialize<HostRunStored>(json);
            return stored?.Events is null ? null : stored with { Events = stored.Events with { Steps = stored.Events.Steps ?? [], Failures = stored.Events.Failures ?? [] } };
        }
        catch (JsonException) { return null; }
    }
}

/// <summary>
/// Collects the report events of one run as its lines arrive (<see cref="Feed"/>), for the live view while the run goes on
/// and to be kept when it ends. Bounded: a program that prints thousands of steps or failures keeps the first ones.
/// </summary>
public sealed class HostRunCollector
{
    public const int MaxSteps = 500, MaxFailures = 200, MaxTextLength = 500;

    private readonly object _gate = new();
    private readonly List<HostRunStepRecord> _steps = [];
    private readonly List<string> _failures = [];
    private HostRunProgressRecord? _progress;
    private string? _summary;
    private HostRunVerdict? _result;

    public void Feed(string? line, DateTimeOffset now)
    {
        if (HostRunProtocol.ParseLine(line) is not { } e) return;
        var at = Iso(now);
        lock (_gate)
        {
            switch (e)
            {
                case HostRunEvent.Step s:
                    CloseOpenStep(at);
                    if (_steps.Count < MaxSteps) _steps.Add(new HostRunStepRecord(Cut(s.Name), at, null));
                    break;
                case HostRunEvent.Progress p:
                    _progress = new HostRunProgressRecord(p.Done, p.Total, p.Unit);
                    break;
                case HostRunEvent.Summary m:
                    _summary = Cut(m.Text);
                    break;
                case HostRunEvent.Result r:
                    _result = new HostRunVerdict(r.Passed, r.PassedCount, r.FailedCount, r.SkippedCount);
                    break;
                case HostRunEvent.Failure f:
                    if (_failures.Count < MaxFailures) _failures.Add(Cut(f.Name));
                    break;
            }
        }
    }

    /// <summary>The run is over: a step still open ends now.</summary>
    public void End(DateTimeOffset now)
    {
        lock (_gate) CloseOpenStep(Iso(now));
    }

    public HostRunEvents Snapshot()
    {
        lock (_gate) return new HostRunEvents([.. _steps], _progress, _summary, _result, [.. _failures]);
    }

    private void CloseOpenStep(string at)
    {
        if (_steps.Count > 0 && _steps[^1].EndedAt is null) _steps[^1] = _steps[^1] with { EndedAt = at };
    }

    private static string Cut(string text) => text.Length <= MaxTextLength ? text : text[..MaxTextLength];

    public static string Iso(DateTimeOffset t) => t.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
}

/// <summary>Finding a run's results file, and the one set of counts a run records from what it reported.</summary>
public static class HostRunReports
{
    /// <summary>The counts and failing test names a run records: the results file's when it was read, else the program's own result line and failure lines.</summary>
    public static (int? Passed, int? Failed, int? Skipped, IReadOnlyList<string>? Failing) Counts(HostRunEvents events, HostRunResultsFile? file)
    {
        if (file is not null)
            return (file.Passed, file.Failed, file.Skipped, [.. file.Failures.Select(f => f.Name)]);
        var r = events.Result;
        IReadOnlyList<string>? failing = events.Failures.Count > 0 ? events.Failures : null;
        return (r?.PassedCount, r?.FailedCount, r?.SkippedCount, failing);
    }

    /// <summary>
    /// The newest file under <paramref name="workDir"/> that <paramref name="pattern"/> (a path, or a glob with <c>*</c>, <c>**</c> and
    /// <c>?</c>) names and that was written at or after <paramref name="notBefore"/>, so a file an earlier run left is never read as
    /// this run's. Null when none, or when the pattern leaves the folder (rooted, or a <c>..</c> part).
    /// </summary>
    public static string? FindResultsFile(string workDir, string? pattern, DateTimeOffset notBefore)
    {
        if (string.IsNullOrWhiteSpace(pattern) || !Directory.Exists(workDir)) return null;
        var rel = pattern.Trim().Replace('\\', '/');
        if (rel.StartsWith('/') || rel.Contains(':') || rel.Split('/').Any(part => part == "..")) return null;
        try
        {
            var root = Path.GetFullPath(workDir);
            IEnumerable<string> candidates;
            if (rel.IndexOfAny(['*', '?']) < 0)
                candidates = [Path.GetFullPath(Path.Combine(root, rel))];
            else
            {
                var regex = GlobRegex(rel);
                var firstWild = rel.IndexOfAny(['*', '?']);
                var baseRel = firstWild > 0 && rel.LastIndexOf('/', firstWild) is var slash and >= 0 ? rel[..slash] : "";
                var start = baseRel.Length == 0 ? root : Path.GetFullPath(Path.Combine(root, baseRel));
                if (!Directory.Exists(start)) return null;
                candidates = Directory.EnumerateFiles(start, "*", SearchOption.AllDirectories)
                    .Where(f => regex.IsMatch(Path.GetRelativePath(root, f).Replace('\\', '/')));
            }
            return candidates
                .Where(f => IsUnder(root, f) && File.Exists(f) && File.GetLastWriteTimeUtc(f) >= notBefore.UtcDateTime)
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }

    private static bool IsUnder(string root, string path) =>
        path.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static Regex GlobRegex(string glob)
    {
        var sb = new System.Text.StringBuilder("^");
        for (var i = 0; i < glob.Length; i++)
        {
            var c = glob[i];
            if (c == '*' && i + 1 < glob.Length && glob[i + 1] == '*')
            {
                i++;
                if (i + 1 < glob.Length && glob[i + 1] == '/') { i++; sb.Append("(?:.*/)?"); }
                else sb.Append(".*");
            }
            else if (c == '*') sb.Append("[^/]*");
            else if (c == '?') sb.Append("[^/]");
            else sb.Append(Regex.Escape(c.ToString()));
        }
        sb.Append('$');
        return new Regex(sb.ToString(), OperatingSystem.IsWindows() ? RegexOptions.IgnoreCase : RegexOptions.None, TimeSpan.FromSeconds(2));
    }
}
