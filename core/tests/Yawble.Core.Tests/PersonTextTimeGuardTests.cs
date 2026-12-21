using System.Text;
using System.Text.RegularExpressions;
using Xunit;
using Yawble.Core.Tests.Gateway;

namespace Yawble.Core.Tests;

/// <summary>
/// A sentence the person reads names no time formatted on the computer: no "UTC" clock time, no date or clock format in
/// its text and no raw ISO time ("O", "u", "s"). The instant goes in its own field and the screen shows it in the
/// viewer's zone. The scan reads every string literal of core/src (plain, verbatim and interpolated, with the literals
/// nested in their holes); raw string literals (SQL, prompts) and comments are skipped. Text only an agent reads, a log
/// line, a file name or a value parsed back is allow-listed below with its reason.
/// </summary>
public class PersonTextTimeGuardTests
{
    /// <summary>
    /// A file (path under core/src/Yawble.Core, or a folder ending in "/", or "*" for any file) and, when given, the
    /// text of the source line the literal starts on. Every entry says why its time may stay.
    /// </summary>
    private sealed record Allowed(string Path, string? Line, string Reason);

    private static readonly Allowed[] Allow =
    [
        // Text only an agent reads: it names its zone (UTC) on purpose, an agent has no viewer's zone.
        new("Bus/AgentRun.cs", null, "the agents' wake text (BatchText): the instant in UTC for the Manager"),
        new("Bus/HeavyLease.cs", null, "the lease tool's answers, read by agents"),
        new("Gateway/McpBusServer.cs", null, "the bus tools' answers, read by agents"),
        new("Integrations/NetworkAsks.cs", null, "network ask refusals, read by agents"),
        new("Integrations/ToolAsks.cs", null, "tool ask refusals, read by agents"),
        new("Integrations/IntegrationService.EmailSend.cs", null, "the email tool's refusals, read by agents"),
        new("Concierge/", null, "the Concierge's prompt and tool answers name their zone; the Concierge words them for the person"),
        new("Bus/DeliverableStall.cs", null, "stall texts the Concierge reads; they name their zone"),
        new("Tasks/HostTaskModels.cs", null, "host task status lines the agents and the Concierge read; they name their zone"),
        // Work in progress elsewhere: its time texts are being moved to instant fields there.
        new("Logs/LogService.cs", null, "its time texts are being moved to instant fields in their own change"),
        new("Teams/TeamPackage.cs", null, "a package's file name carries its day; being reworked in its own change"),
        // The person approves this sentence as it is, so the time is the computer's local time with the zone named.
        new("Scripts/ScriptTriggerSchedules.cs", "local.ToString(\"yyyy-MM-dd HH:mm\"", "a trigger's time in the local zone, the zone and its offset named"),
        // Not sentences: values parsed back, log lines, file names, debug text.
        new("Board/BoardProjector.cs", "TryParseExact(", "parses the stored wake text back"),
        new("Board/BoardTimeline.cs", "TryParseExact(", "parses the stored wake text back"),
        new("Bus/BusEngine.cs", "wake.DueAt.ToString(", "the run-ended payload's wake time, read by agents and parsed back by the board"),
        new("Bus/TriggerSweep.cs", "missed fire(s); next", "a diagnostic log line"),
        new("Credentials/LinkAgentAccess.cs", "renews at {grant.RenewAfter:O}", "a diagnostic log line"),
        new("Link/CloudLink.cs", "{DateTimeOffset.UtcNow:O}\\t", "a line of a tab-separated audit file"),
        new("Logs/FileLogs.cs", "-{now:yyyy-MM-dd}.log", "a log file's name"),
        new("Storage/BackupService.cs", "yyyyMMdd-HHmmss", "a backup file's name"),
        new("Tasks/HostTaskService.cs", "yyyyMMdd-HHmmss", "a host run's log file name"),
        new("Launch/RunProcesses.cs", "started {StartedAt.UtcDateTime.ToString(\"o\"", "identifies a process exactly (Doctor's fix targets), not a sentence"),
        new("*", "public override string ToString()", "debug text of a type, never shown"),
        // Known, outside this guard's first sweep: the computer's local time with no zone. To move to an instant field.
        new("Agents/CliSignIn.cs", "refusal.At.ToLocalTime()", "the last Grok refusal's local time; the shell's sign-in tests read the sentence; to move to an instant field"),
    ];

    /// <summary>A date or clock format in a hole (":yyyy-MM-dd", ":HH:mm") or a raw ISO / sortable one (":O", ":u", ":s").</summary>
    private static readonly Regex HoleFormat = new(@"(yyyy|HH|hh:mm|MMM|mm:ss)|^[OoRrsu]$", RegexOptions.CultureInvariant);

    /// <summary>The same formats given to a ToString in a hole.</summary>
    private static readonly Regex ToStringFormat = new(@"ToString\(\s*@?""(?:[^""]*(?:yyyy|HH|hh:mm|MMM)[^""]*|[OoRrsu])""", RegexOptions.CultureInvariant);

    /// <summary>"UTC" after a space, a hole or a quote ("{at:HH:mm} UTC", " UTC", "'UTC'"), not "(UTC+01:00)" or "UTC" alone.</summary>
    private static readonly Regex UtcWord = new(@"(?<=^|[\s}'])UTC\b", RegexOptions.CultureInvariant);

    [Fact]
    public void NoPersonFacingCoreText_FormatsATimeInUtcOrRawIso()
    {
        var root = Path.Combine(Binaries.RepoRoot, "core", "src", "Yawble.Core");
        var problems = new List<string>();
        var used = new HashSet<Allowed>();
        foreach (var file in Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (rel.StartsWith("obj/", StringComparison.Ordinal) || rel.StartsWith("bin/", StringComparison.Ordinal)) continue;
            var source = File.ReadAllText(file);
            var lines = source.Split('\n');
            foreach (var hit in Scan(source))
            {
                var line = lines[hit.Line - 1].TrimEnd('\r');
                var allowed = Allow.FirstOrDefault(a => Covers(a, rel, line));
                if (allowed is not null) { used.Add(allowed); continue; }
                problems.Add($"{rel}:{hit.Line}: {hit.Why}: {line.Trim()}");
            }
        }
        Assert.True(problems.Count == 0,
            "Person-facing text formats a time (put the instant in its own field, or allow-list agent-only text with its reason):\n" + string.Join('\n', problems));
        // A line entry that matches nothing any more is stale: drop it so it cannot hide a new one.
        var stale = Allow.Where(a => a.Line is not null && !used.Contains(a)).Select(a => $"{a.Path}: {a.Line}").ToList();
        Assert.True(stale.Count == 0, "Allow-list entries that match nothing:\n" + string.Join('\n', stale));
    }

    private static bool Covers(Allowed a, string rel, string line)
    {
        var path = a.Path == "*" || (a.Path.EndsWith('/') ? rel.StartsWith(a.Path, StringComparison.Ordinal) : rel == a.Path);
        return path && (a.Line is null || line.Contains(a.Line, StringComparison.Ordinal));
    }

    // ------------------------------------------------------------------ the scanner's own checks

    [Theory]
    [InlineData("var s = $\"waits until {at:yyyy-MM-dd HH:mm} UTC\";", true)]
    [InlineData("var s = $\"since {at:HH:mm}\";", true)]
    [InlineData("var s = $\"expires {at:O}\";", true)]
    [InlineData("var s = $\"started {at:u}\";", true)]
    [InlineData("var s = $\"ended on {at.UtcDateTime.ToString(\"yyyy-MM-dd\", c)}\";", true)]
    [InlineData("var s = $\"a{(x ? $\" since {at:HH:mm} UTC\" : \"\")}\";", true)]
    [InlineData("var s = t.ToString(\"yyyy-MM-dd HH:mm\") + \" UTC\";", true)]
    [InlineData("var s = $@\"at {at:HH:mm}\";", true)]
    [InlineData("var s = @$\"at {at:HH:mm}\";", true)]
    [InlineData("var s = \"in UTC\";", true)]
    [InlineData("var s = $\"{n:0.0} GB, {(a ? \"yes\" : \"no\")}\";", false)]
    [InlineData("o[\"at\"] = at.ToString(\"O\", CultureInfo.InvariantCulture);", false)]
    [InlineData("var z = \"UTC\";", false)]
    [InlineData("var z = $\"(UTC{sign}{offset:hh\\\\:mm}) {id}\";", false)]
    [InlineData("// a comment that says 14:05 UTC {at:HH:mm}", false)]
    [InlineData("var c = '\"'; var s = \"no time\";", false)]
    [InlineData("var s = $\"{{literal braces}} {n}\";", false)]
    [InlineData("var q = \"\"\"\n SELECT '{at:HH:mm} UTC'\n \"\"\";", false)]
    public void TheScanner_FindsATimeInText_NotInDataOrComments(string code, bool found) =>
        Assert.Equal(found, Scan(code).Any());

    // ------------------------------------------------------------------ the scanner

    private sealed record Hit(int Line, string Why);

    /// <summary>The literals of <paramref name="source"/> that format a time, by the line each starts on.</summary>
    private static List<Hit> Scan(string source)
    {
        var hits = new List<Hit>();
        new Scanner(source, hits).Run();
        return hits;
    }

    private sealed class Scanner(string s, List<Hit> hits)
    {
        private int _i;

        private int Line(int at)
        {
            var n = 1;
            for (var k = 0; k < at && k < s.Length; k++) if (s[k] == '\n') n++;
            return n;
        }

        private char At(int k) => k < s.Length ? s[k] : '\0';

        public void Run()
        {
            while (_i < s.Length) Code(stopAt: null);
        }

        /// <summary>Code until <paramref name="stopAt"/> at depth 0 (a hole's end), skipping comments and chars, reading literals.</summary>
        /// <returns>The hole's format (after its first top-level ':') when stopping at a hole's '}'; else null.</returns>
        private (string Expr, string? Format) Code(char? stopAt)
        {
            var depth = 0;
            var expr = new StringBuilder();
            int? formatFrom = null;
            while (_i < s.Length)
            {
                var c = s[_i];
                if (c == '/' && At(_i + 1) == '/') { while (_i < s.Length && s[_i] != '\n') _i++; continue; }
                if (c == '/' && At(_i + 1) == '*') { var end = s.IndexOf("*/", _i + 2, StringComparison.Ordinal); _i = end < 0 ? s.Length : end + 2; continue; }
                if (c == '\'') { CharLiteral(); continue; }
                if (StartsLiteral(out var length))
                {
                    var from = _i;
                    Literal(length);
                    if (formatFrom is null) expr.Append(s, from, _i - from);
                    continue;
                }
                if (stopAt is not null)
                {
                    if (c is '(' or '[' or '{') depth++;
                    else if (c is ')' or ']' || (c == '}' && depth > 0)) depth--;
                    else if (c == '}' && depth == 0)
                    {
                        _i++;
                        var format = formatFrom is { } f ? s[f..(_i - 1)] : null;
                        return (expr.ToString(), format);
                    }
                    else if (c == ':' && depth == 0 && formatFrom is null && At(_i + 1) != ':' && (_i == 0 || s[_i - 1] != ':'))
                    {
                        formatFrom = _i + 1;
                        _i++;
                        continue;
                    }
                    if (formatFrom is null) expr.Append(c);
                }
                _i++;
                if (stopAt is null) return ("", null);
            }
            return (expr.ToString(), null);
        }

        private void CharLiteral()
        {
            _i++;
            while (_i < s.Length && s[_i] != '\'') _i += s[_i] == '\\' ? 2 : 1;
            _i++;
        }

        /// <summary>Whether a literal starts here: "", @"", $"", $@"", @$"", or a raw one ("""), and the length of its opening.</summary>
        private bool StartsLiteral(out int length)
        {
            length = 0;
            var k = _i;
            while (k < s.Length && s[k] is '$' or '@') k++;
            if (At(k) != '"') return false;
            if (k > _i && _i > 0 && (char.IsLetterOrDigit(s[_i - 1]) || s[_i - 1] == '_')) return false;
            length = k - _i;
            return true;
        }

        private void Literal(int prefix)
        {
            var start = _i;
            var marks = s.Substring(_i, prefix);
            var interpolated = marks.Contains('$');
            var verbatim = marks.Contains('@');
            _i += prefix;
            if (At(_i) == '"' && At(_i + 1) == '"' && At(_i + 2) == '"')
            {
                // A raw string literal: skipped whole (SQL, prompts, JSON).
                var q = _i;
                while (At(q) == '"') q++;
                var quotes = q - _i;
                var close = s.IndexOf(new string('"', quotes), q, StringComparison.Ordinal);
                _i = close < 0 ? s.Length : close + quotes;
                return;
            }
            _i++; // the opening quote
            var text = new StringBuilder();
            var holes = new List<(string Expr, string? Format)>();
            while (_i < s.Length)
            {
                var c = s[_i];
                if (!verbatim && c == '\\') { text.Append(c).Append(At(_i + 1)); _i += 2; continue; }
                if (c == '"')
                {
                    if (verbatim && At(_i + 1) == '"') { text.Append('"'); _i += 2; continue; }
                    _i++;
                    break;
                }
                if (!verbatim && c == '\n') break; // an unterminated line: give up on it
                if (interpolated && c == '{')
                {
                    if (At(_i + 1) == '{') { text.Append('{'); _i += 2; continue; }
                    _i++;
                    holes.Add(Code(stopAt: '}'));
                    text.Append('}'); // the hole's end, so "{x} UTC" reads "} UTC"
                    continue;
                }
                if (interpolated && c == '}' && At(_i + 1) == '}') { text.Append('}'); _i += 2; continue; }
                text.Append(c);
                _i++;
            }
            Judge(start, text.ToString(), holes);
        }

        private void Judge(int start, string text, List<(string Expr, string? Format)> holes)
        {
            foreach (var (expr, format) in holes)
            {
                if (format is not null && HoleFormat.IsMatch(format.Trim())) { hits.Add(new(Line(start), $"a time format ':{format}' in the text")); return; }
                if (ToStringFormat.IsMatch(expr)) { hits.Add(new(Line(start), "a time formatted by ToString in the text")); return; }
            }
            if (text.Contains(' ', StringComparison.Ordinal) || holes.Count > 0)
                if (UtcWord.IsMatch(text)) hits.Add(new(Line(start), "\"UTC\" in the text"));
        }
    }
}
