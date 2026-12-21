using System.Globalization;

namespace Yawble.Core.Tasks;

/// <summary>One report event a host program printed on a line of its own output.</summary>
public abstract record HostRunEvent
{
    /// <summary>A step starts; the previous step ends.</summary>
    public sealed record Step(string Name) : HostRunEvent;

    /// <summary>Work done so far out of the total, with an optional unit ("files", "tests").</summary>
    public sealed record Progress(long Done, long Total, string? Unit) : HostRunEvent;

    /// <summary>A one-line summary of the run.</summary>
    public sealed record Summary(string Text) : HostRunEvent;

    /// <summary>The program's own verdict, with the counts when it gave them.</summary>
    public sealed record Result(bool Passed, int? PassedCount, int? FailedCount, int? SkippedCount) : HostRunEvent;

    /// <summary>The name of one failing test or check.</summary>
    public sealed record Failure(string Name) : HostRunEvent;
}

/// <summary>
/// The line protocol a host program uses to report on a run: a line (stdout or stderr) that starts with
/// <c>::yawble </c> is an event. The line stays in the log as it is; this only reads it. A line that is not an event, or
/// is a malformed one, gives null.
/// <code>
/// ::yawble step &lt;name&gt;
/// ::yawble progress &lt;done&gt;/&lt;total&gt; [&lt;unit&gt;]
/// ::yawble summary &lt;text&gt;
/// ::yawble result passed|failed [&lt;p&gt; passed, &lt;f&gt; failed, &lt;s&gt; skipped]
/// ::yawble failure &lt;name&gt;
/// </code>
/// </summary>
public static class HostRunProtocol
{
    public const string Prefix = "::yawble ";

    public static HostRunEvent? ParseLine(string? line)
    {
        if (line is null || !line.StartsWith(Prefix, StringComparison.Ordinal))
            return null;

        var body = line[Prefix.Length..].Trim();
        var space = body.IndexOfAny([' ', '\t']);
        var verb = space < 0 ? body : body[..space];
        var rest = space < 0 ? "" : body[(space + 1)..].Trim();

        switch (verb)
        {
            case "step":
                return rest.Length == 0 ? null : new HostRunEvent.Step(rest);
            case "summary":
                return rest.Length == 0 ? null : new HostRunEvent.Summary(rest);
            case "failure":
                return rest.Length == 0 ? null : new HostRunEvent.Failure(rest);
            case "progress":
                return ParseProgress(rest);
            case "result":
                return ParseResult(rest);
            default:
                return null;
        }
    }

    private static HostRunEvent? ParseProgress(string rest)
    {
        if (rest.Length == 0)
            return null;
        var space = rest.IndexOfAny([' ', '\t']);
        var fraction = space < 0 ? rest : rest[..space];
        var unit = space < 0 ? "" : rest[(space + 1)..].Trim();

        var slash = fraction.IndexOf('/');
        if (slash <= 0 || slash == fraction.Length - 1)
            return null;
        if (!TryCount(fraction[..slash], out var done) || !TryCount(fraction[(slash + 1)..], out var total))
            return null;
        if (total < 1 || done > total)
            return null;
        return new HostRunEvent.Progress(done, total, unit.Length == 0 ? null : unit);
    }

    private static HostRunEvent? ParseResult(string rest)
    {
        if (rest.Length == 0)
            return null;
        var space = rest.IndexOfAny([' ', '\t']);
        var outcome = space < 0 ? rest : rest[..space];
        var counts = space < 0 ? "" : rest[(space + 1)..].Trim();

        bool passed;
        if (outcome == "passed")
            passed = true;
        else if (outcome == "failed")
            passed = false;
        else
            return null;

        if (counts.Length == 0)
            return new HostRunEvent.Result(passed, null, null, null);

        int? p = null, f = null, s = null;
        foreach (var part in counts.Split(','))
        {
            var words = part.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (words.Length != 2 || !TryCount(words[0], out var n) || n > int.MaxValue)
                return null;
            switch (words[1])
            {
                case "passed" when p is null: p = (int)n; break;
                case "failed" when f is null: f = (int)n; break;
                case "skipped" when s is null: s = (int)n; break;
                default: return null;
            }
        }
        return new HostRunEvent.Result(passed, p, f, s);
    }

    private static bool TryCount(string text, out long value)
    {
        value = 0;
        if (text.Length == 0 || text.Length > 15)
            return false;
        foreach (var c in text)
            if (c < '0' || c > '9')
                return false;
        return long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }
}
