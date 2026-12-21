using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Yawble.Core.Tasks;

/// <summary>One failing test from a results file; the message is its first lines.</summary>
public sealed record HostRunFailure(string Name, string Message);

/// <summary>What a test results file came to. Format is "junit", "trx" or "playwright".</summary>
public sealed record HostRunResultsFile(string Format, int Passed, int Failed, int Skipped, IReadOnlyList<HostRunFailure> Failures);

/// <summary>
/// Reads a test results file (JUnit XML, TRX or Playwright JSON) into counts and the failing tests. Pure: a file that is
/// missing, too big, unreadable, not one of the three formats or malformed gives null; nothing here throws. XML is read
/// with DTDs prohibited.
/// </summary>
public static class HostRunResults
{
    public const int MaxFailures = 200;
    public const int MaxMessageLines = 5;
    public const int MaxMessageChars = 2000;
    public const long MaxFileBytes = 64L * 1024 * 1024;

    private static readonly Regex Ansi = new("\u001b\\[[0-9;]*[A-Za-z]", RegexOptions.Compiled);

    public static HostRunResultsFile? ReadFile(string? path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path))
                return null;
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > MaxFileBytes)
                return null;
            return Parse(File.ReadAllText(path));
        }
        catch
        {
            return null;
        }
    }

    public static HostRunResultsFile? Parse(string? content)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(content))
                return null;
            var text = content.TrimStart('\uFEFF', ' ', '\t', '\r', '\n');
            if (text.StartsWith('{'))
                return ParsePlaywright(text);
            if (text.StartsWith('<'))
                return ParseXml(text);
            return null;
        }
        catch
        {
            return null;
        }
    }

    private static HostRunResultsFile? ParseXml(string text)
    {
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersFromEntities = 0 };
        using var sr = new StringReader(text);
        using var reader = XmlReader.Create(sr, settings);
        var doc = XDocument.Load(reader);
        var root = doc.Root;
        if (root is null)
            return null;
        return root.Name.LocalName switch
        {
            "testsuites" or "testsuite" => ParseJUnit(root),
            "TestRun" => ParseTrx(root),
            _ => null,
        };
    }

    private static HostRunResultsFile ParseJUnit(XElement root)
    {
        int passed = 0, failed = 0, skipped = 0;
        var failures = new List<HostRunFailure>();
        foreach (var tc in root.Descendants().Where(e => e.Name.LocalName == "testcase"))
        {
            var bad = tc.Elements().FirstOrDefault(e => e.Name.LocalName is "failure" or "error");
            if (bad is not null)
            {
                failed++;
                if (failures.Count < MaxFailures)
                {
                    var cls = (string?)tc.Attribute("classname");
                    var name = (string?)tc.Attribute("name") ?? "";
                    var full = string.IsNullOrEmpty(cls) ? name : string.IsNullOrEmpty(name) ? cls : cls + "." + name;
                    var message = (string?)bad.Attribute("message");
                    if (string.IsNullOrWhiteSpace(message))
                        message = bad.Value;
                    failures.Add(new HostRunFailure(full, Shorten(message)));
                }
            }
            else if (tc.Elements().Any(e => e.Name.LocalName == "skipped"))
                skipped++;
            else
                passed++;
        }
        return new HostRunResultsFile("junit", passed, failed, skipped, failures);
    }

    private static HostRunResultsFile ParseTrx(XElement root)
    {
        int passed = 0, failed = 0, skipped = 0;
        var failures = new List<HostRunFailure>();
        foreach (var r in root.Descendants().Where(e => e.Name.LocalName == "UnitTestResult"))
        {
            var outcome = (string?)r.Attribute("outcome") ?? "";
            if (outcome is "Passed" or "Completed")
                passed++;
            else if (outcome is "Failed" or "Error" or "Timeout" or "Aborted")
            {
                failed++;
                if (failures.Count < MaxFailures)
                {
                    var message = r.Descendants().FirstOrDefault(e => e.Name.LocalName == "Message")?.Value ?? "";
                    failures.Add(new HostRunFailure((string?)r.Attribute("testName") ?? "", Shorten(message)));
                }
            }
            else
                skipped++;
        }
        return new HostRunResultsFile("trx", passed, failed, skipped, failures);
    }

    private static HostRunResultsFile? ParsePlaywright(string text)
    {
        if (JsonNode.Parse(text) is not JsonObject root || root["suites"] is not JsonArray suites)
            return null;
        var acc = new PlaywrightCounts();
        foreach (var s in suites)
            WalkSuite(s as JsonObject, [], acc);
        return new HostRunResultsFile("playwright", acc.Passed, acc.Failed, acc.Skipped, acc.Failures);
    }

    private sealed class PlaywrightCounts
    {
        public int Passed, Failed, Skipped;
        public List<HostRunFailure> Failures { get; } = [];
    }

    private static void WalkSuite(JsonObject? suite, List<string> titles, PlaywrightCounts acc)
    {
        if (suite is null)
            return;
        var here = new List<string>(titles);
        var title = suite["title"]?.GetValue<string>();
        if (!string.IsNullOrEmpty(title))
            here.Add(title);

        if (suite["specs"] is JsonArray specs)
            foreach (var spec in specs.OfType<JsonObject>())
            {
                var specTitle = spec["title"]?.GetValue<string>() ?? "";
                if (spec["tests"] is not JsonArray tests)
                    continue;
                foreach (var test in tests.OfType<JsonObject>())
                {
                    var results = test["results"] as JsonArray;
                    var last = results?.OfType<JsonObject>().LastOrDefault();
                    var status = test["status"]?.GetValue<string>();
                    switch (status)
                    {
                        case "expected" or "flaky":
                            acc.Passed++;
                            continue;
                        case "skipped":
                            acc.Skipped++;
                            continue;
                    }
                    var raw = last?["status"]?.GetValue<string>();
                    if (status is null && raw is "passed")
                    {
                        acc.Passed++;
                        continue;
                    }
                    if (status is null && raw is "skipped")
                    {
                        acc.Skipped++;
                        continue;
                    }
                    acc.Failed++;
                    if (acc.Failures.Count < MaxFailures)
                    {
                        var message = last?["error"]?["message"]?.GetValue<string>()
                            ?? (last?["errors"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault()?["message"]?.GetValue<string>()
                            ?? "";
                        var name = string.Join(" > ", here.Append(specTitle).Where(t => t.Length > 0));
                        acc.Failures.Add(new HostRunFailure(name, Shorten(message)));
                    }
                }
            }

        if (suite["suites"] is JsonArray inner)
            foreach (var s in inner)
                WalkSuite(s as JsonObject, here, acc);
    }

    private static string Shorten(string? message)
    {
        if (string.IsNullOrEmpty(message))
            return "";
        var clean = Ansi.Replace(message, "").Replace("\r\n", "\n").Replace('\r', '\n').Trim();
        var lines = clean.Split('\n');
        var joined = string.Join("\n", lines.Take(MaxMessageLines).Select(l => l.TrimEnd()));
        return joined.Length > MaxMessageChars ? joined[..MaxMessageChars] : joined;
    }
}
