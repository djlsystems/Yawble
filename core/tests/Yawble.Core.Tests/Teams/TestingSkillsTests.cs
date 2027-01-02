using System.Text.RegularExpressions;
using Yawble.Core.Skills;
using Xunit;

namespace Yawble.Core.Tests.Teams;

/// <summary>The built-in testing-strategy, host-programs and test-health-review skills: who sees them, what they say, and that they stay repository-neutral.</summary>
public class TestingSkillsTests
{
    private static string Body(string name) =>
        string.Join(' ', SkillCatalog.BuiltIns.Single(s => s.Name == name).Body.Split((char[])['\n', ' '], StringSplitOptions.RemoveEmptyEntries));

    [Fact]
    public void TheSkillsAreOfferedToTheRightRoles()
    {
        var strategy = SkillCatalog.BuiltIns.Single(s => s.Name == "testing-strategy");
        Assert.True(strategy.OfferedTo("manager"));
        Assert.True(strategy.OfferedTo("member"));
        foreach (var name in new[] { "host-programs", "test-health-review" })
        {
            var skill = SkillCatalog.BuiltIns.Single(s => s.Name == name);
            Assert.True(skill.OfferedTo("manager"));
            Assert.False(skill.OfferedTo("member"));
        }
    }

    [Fact]
    public void TestingStrategy_NamesTheLevelsReuseSelectionFlakesReportingAndCaps()
    {
        var body = Body("testing-strategy");
        foreach (var point in new[]
                 {
                     "## Levels", "changed-test selection", "full suite once per tested commit", "release run",
                     "test_runs", "inputHash", "runAnyway", "reused run T<n>", "ran T<n>", "full suite passed on <commit>",
                     "jest --findRelatedTests", "vitest related", "pytest-testmon", "go test", "dotnet test --filter", "Nx or Turborepo",
                     "build a small selector", "run everything",
                     "run that test alone, once", "Never loop retries", "never rerun the whole suite to check one test",
                     "The full suite belongs to the release", "a host run filtered to those tests", "rerun only the failing tests",
                     "results file", "JUnit XML", "TRX", "Playwright JSON", "never a fixed sleep", "never run real system programs",
                     "maxRunsPerDeliverable", "returns the T number of the run going or already ended", "`runAnyway` reruns it", "One full run per deliverable", "never one per card",
                 })
            Assert.Contains(point, body);
    }

    [Fact]
    public void HostPrograms_NamesTheRequestFieldsTheComingFieldsAndTheRules()
    {
        var body = Body("host-programs");
        foreach (var point in new[]
                 {
                     "browsers", "SQL", "signing", "Not worth it", "commit", "`inputs`", "`reusePassedOf`", "`maxRunsPerDeliverable`",
                     "`usualDurationSec`", "`resultsFile`", "`printsProgress`", "`exitCodes`", "are fields of `program_request`",
                     "join it", "already ended (passed or", "stopped or timed-out run is not reused", "A failure that tested nothing", "`runAnyway` always starts a new run",
                     "One run per deliverable", "never a run per card", "temporary files", "real system settings",
                 })
            Assert.Contains(point, body);
        Assert.DoesNotContain("Not fields yet", body);
    }

    [Fact]
    public void TheTestNamesKind_AndTheNeverAskToRunTests_RuleAreInTheSkillsAndTheManagerRole()
    {
        var manager = Yawble.Core.Teams.RoleTexts.Manager.Replace("\r", "").Replace("\n", " ");
        foreach (var text in new[] { Body("host-programs"), Body("testing-strategy"), manager })
            foreach (var point in new[]
                     {
                         "an always-allowed host program can run the tests", "ever open a decision asking the person to run tests",
                         "\"I'll run them myself\"", "a full-suite run or skipping", "not for a manual run",
                     })
                Assert.Contains(point, text, StringComparison.OrdinalIgnoreCase);
        foreach (var text in new[] { Body("host-programs"), Body("testing-strategy") })
            foreach (var point in new[] { "`names` parameter", "joined by `|`", "classes you wrote or changed", "failing test names", "coverage map", "caught by the full suite at release" })
                Assert.Contains(point, text);
        Assert.Contains("\"kind\":\"names\",\"max\":50", Body("host-programs"));
        Assert.Contains("letters, digits, `_` and `.`", Body("host-programs"));
        Assert.Contains("4000 characters", Body("host-programs"));
    }

    [Fact]
    public void TestHealthReview_ReadsTheRunsWritesTheReportAndChangesNoCode()
    {
        var body = Body("test-health-review");
        foreach (var point in new[]
                 {
                     "test_runs", "slowest", "runs per deliverable", "reused", "flaky", "total test time over time",
                     "test-health-<date>.md", "backlog item", "Change no code", "without telling members",
                     "split a long suite", "inputs", "quarantine",
                 })
            Assert.Contains(point, body);
    }

    /// <summary>The backlog is the person's: an agent files only a fault that was seen; anything else is a suggestion in its report.</summary>
    [Fact]
    public void OnlyARealFaultIsFiledUnasked_EverywhereTheTextsSpeakOfTheBacklog()
    {
        static string Flat(string s) => Regex.Replace(s, @"\s+", " ");
        var manager = Flat(Yawble.Core.Teams.RoleTexts.Manager);
        Assert.Contains("On your own, add one only for a real bug or issue", manager);
        Assert.Contains("Anything else needs the person's yes first", manager);
        Assert.Contains("Suggestions, not filed", manager);
        Assert.Contains("Suggestions, not filed", Flat(Body("wrap-up")));
        Assert.Contains("File a backlog item only for a real fault", Flat(Body("test-health-review")));
        foreach (var text in new[] { manager, Flat(Body("wrap-up")), Flat(Body("testing-strategy")), Flat(Body("test-health-review")) })
        {
            Assert.DoesNotContain("file follow-up", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("files follow-up", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("file a backlog item for one", text);
            Assert.DoesNotContain("one backlog item per finding", text, StringComparison.OrdinalIgnoreCase);
        }
        var tool = Yawble.Core.Gateway.McpBusServer.ToolList().Select(n => n!.AsObject()).Single(o => o["name"]!.GetValue<string>() == "backlog");
        Assert.Contains("only for a real bug or issue that was seen going wrong", tool["description"]!.GetValue<string>());
    }

    [Fact]
    public void TestHealthReview_CountsProcessesNotRows_AndSplitsReusedFromAttached()
    {
        var body = Body("test-health-review");
        foreach (var point in new[]
                 {
                     "Count processes, not rows", "`reused: true` or with `coveredBy` set is not a separate run",
                     "Never add its duration", "never count its failure as another failed run", "\"T249 attached to T248\"",
                     "`coveredBy` wins", "reused from an earlier run", "attached to a run going at the time (`coveredBy`)",
                     "summed only over rows that ran (`reused: false` and no `coveredBy`)",
                 })
            Assert.Contains(point, body);
    }

    [Fact]
    public void TheSkillsAreRepositoryNeutral_AndTheRoleTextsPointToTestingStrategy()
    {
        foreach (var name in new[] { "testing-strategy", "host-programs", "test-health-review" })
        {
            var text = SkillCatalog.BuiltIns.Single(s => s.Name == name).Body;
            foreach (var banned in new[] { "Yawble", "yawble", "scripts\\", "test.ps1", "desktop-e2e", "Engineering Team", "YAWBLE" })
                Assert.DoesNotContain(banned, text);
            Assert.False(Regex.IsMatch(text, @"\bB\d{3}\b"), name + " names a B-number");
        }
        foreach (var name in new[] { "member", "manager", "dev-tools", "testing-a-web-app", "testing-console-apps" })
            Assert.Contains("(skills_get testing-strategy)", Body(name));
    }
}
