using System.Text;
using Yawble.Core.Concierge;
using Yawble.Core.Launch;
using Yawble.Core.Monitor;
using Yawble.Core.Policy;
using Xunit;

namespace Yawble.Core.Tests.Agents.YawbleAgent;

/// <summary>
/// Yawble Agent headless runs (-p --output-format stream-json): one JSON object per line, the events Claude Code prints, with
/// yawble-agent's own tools. The app reads the final answer (to end the run), the Concierge's reply and tools, and the
/// Monitor's steps from it. The lines are the fake's (<see cref="FakeYawbleAgent.Stream"/>), in the form the CLI prints.
/// </summary>
public class YawbleAgentStreamTests
{
    private static void Feed(Action<ReadOnlyMemory<byte>> write, IEnumerable<string> lines, int chunk = 7)
    {
        var bytes = Encoding.UTF8.GetBytes(string.Join("\n", lines) + "\n");
        for (var i = 0; i < bytes.Length; i += chunk) write(bytes.AsMemory(i, Math.Min(chunk, bytes.Length - i)));
    }

    [Fact]
    public void TheResultLine_IsTheFinalAnswer_AndNothingBeforeIt()
    {
        Assert.True(FinalAnswer.Detects(AgentCli.YawbleAgent));
        var f = new FinalAnswer(AgentCli.YawbleAgent);
        Feed(f.Write, FakeYawbleAgent.Stream[..^1]);
        Assert.Null(f.At);
        Feed(f.Write, [FakeYawbleAgent.Stream[^1]]);
        Assert.NotNull(f.At);
    }

    [Fact]
    public void ARunThatStopsBeforeItStarts_PrintsOnlyAResultLine_WhichEndsItToo()
    {
        var f = new FinalAnswer(AgentCli.YawbleAgent);
        Feed(f.Write, ["retrying in 1s (attempt 1): 503", FakeYawbleAgent.NotConfigured]);
        Assert.NotNull(f.At);
    }

    [Fact]
    public void ALineThatIsNotTheResult_OrNotJson_NeverEndsTheRun()
    {
        var f = new FinalAnswer(AgentCli.YawbleAgent);
        Feed(f.Write, ["result", "{\"type\":\"results\"}", "{\"type\":\"result\"", "[{\"type\":\"result\"}]", "  {\"subtype\":\"result\"}"]);
        Assert.Null(f.At);
    }

    [Fact]
    public void TheConcierge_ShowsTheAnswer_AndEveryToolButItsTaskList()
    {
        var o = new ConciergeOutput(AgentCli.YawbleAgent);
        Feed(o.Write, FakeYawbleAgent.Stream[..^1]);
        Assert.False(o.HasFinal);
        Assert.Equal("Looking.\n\nThe file says \"hello ✓\".", o.Text);
        Assert.Equal(["list", "read", "edit", "shell", "progress", "grep", "web_fetch"], o.Tools.Select(t => t.Name));
        Assert.Contains("command: dotnet test", o.Tools.Single(t => t.Name == "shell").Detail!);

        Feed(o.Write, [FakeYawbleAgent.Stream[^1]]);
        Assert.True(o.HasFinal);
        Assert.Null(o.Error);
        Assert.Equal("The file says \"hello ✓\".", o.Text);
    }

    [Fact]
    public void TheConcierge_ReportsTheCliError_FromAnErrorResult()
    {
        var o = new ConciergeOutput(AgentCli.YawbleAgent);
        Feed(o.Write, [FakeYawbleAgent.NotConfigured]);
        Assert.True(o.HasFinal);
        Assert.StartsWith("yawble-agent is not configured.", o.Error!);

        // Stopped at --max-turns with an empty result: the subtype says why, and the answer is that empty result (as Claude's).
        var turns = new ConciergeOutput(AgentCli.YawbleAgent);
        Feed(turns.Write, [FakeYawbleAgent.Stream[1], FakeYawbleAgent.MaxTurns]);
        Assert.Equal("error_max_turns", turns.Error);
        Assert.Equal("", turns.Text);
    }

    [Fact]
    public void TheMonitor_ReadsEachToolAsItsStep_WithItsTargetRelativeToTheClone()
    {
        var context = new TranscriptContext("alpha", "dev");
        var steps = FakeYawbleAgent.Stream.SelectMany(l => TranscriptSteps.Parse(l, context, out _)).ToList();

        Assert.Equal(@"C:\apps\teams\alpha\members\dev\repo", context.Cwd);
        Assert.Equal(
        [
            new ParsedStep("say", "", null),
            new ParsedStep("search", "list", null), // the clone itself (".")
            new ParsedStep("read", "read", "src/note.txt"),
            new ParsedStep("edit", "edit", "src/note.txt"),
            new ParsedStep("run", "shell", "dotnet test"),
            new ParsedStep("bus", "progress", null),
            new ParsedStep("search", "grep", "TODO"),
            new ParsedStep("plan", "todo", null),
            new ParsedStep("web", "web_fetch", "https://example.org/doc"),
            new ParsedStep("say", "", null),
        ], steps);
    }

    [Theory]
    [InlineData("write", """{"path":"docs/new.md","content":"x"}""", "create", "docs/new.md")]
    [InlineData("glob", """{"pattern":"**/*.cs"}""", "search", "**/*.cs")]
    [InlineData("web_search", """{"query":"cobra flags"}""", "web", "cobra flags")]
    [InlineData("mcp__github__search", """{"q":"x"}""", "tool", null)]
    [InlineData("some_new_tool", """{}""", "tool", null)]
    public void EveryOtherToolOfItsOwn_IsAStepToo(string name, string input, string kind, string? target)
    {
        var context = new TranscriptContext("alpha", "dev") { Cwd = @"C:\apps\teams\alpha\members\dev\repo" };
        var line = $$"""{"message":{"content":[{"id":"c1","input":{{input}},"name":"{{name}}","type":"tool_use"}]},"session_id":"s","type":"assistant"}""";
        var step = Assert.Single(TranscriptSteps.Parse(line, context, out _));
        Assert.Equal(kind, step.Kind);
        Assert.Equal(target, step.Target);
        if (name.StartsWith("mcp__", StringComparison.Ordinal)) Assert.Equal("github/search", step.Tool);
    }

    [Fact]
    public void AnEmptyReply_AndAToolCallWithoutInput_AreReadWithoutFailing()
    {
        var context = new TranscriptContext("alpha", "dev");
        Assert.Empty(TranscriptSteps.Parse("""{"message":{"content":[]},"session_id":"s","type":"assistant"}""", context, out _));
        var step = Assert.Single(TranscriptSteps.Parse("""{"message":{"content":[{"id":"c1","input":{},"name":"read","type":"tool_use"}]},"session_id":"s","type":"assistant"}""", context, out _));
        Assert.Equal(new ParsedStep("read", "read", null), step);
    }
}
