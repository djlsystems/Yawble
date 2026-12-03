using System.Text;
using Yawble.Core.Concierge;
using Yawble.Core.Launch;
using Yawble.Core.Monitor;
using Yawble.Core.Policy;
using Yawble.Core.Sandboxing;
using Xunit;

namespace Yawble.Core.Tests.Launch;

/// <summary>
/// Antigravity headless runs with --output-format stream-json: one JSON event per step as it happens. The app reads its
/// final answer (to end the run), the Concierge's reply and tools, and the Monitor's steps from it.
/// The events are in the form agy 1.x prints them (a run that read one file and answered).
/// </summary>
public class AntigravityStreamTests
{
    private const string Clone = "C:/apps/teams/alpha/members/dev/repo";

    private static readonly string[] Events =
    [
        """{"event":"init","init":{"cwd":"C:\\apps\\teams\\alpha\\members\\dev\\repo","tools":["read_file","write_to_file"],"permission_mode":"always-proceed"}}""",
        """{"event":"step_update","step_update":{"step_index":0,"state":"DONE","step_type":"user_input"}}""",
        """{"event":"step_update","step_update":{"step_index":1,"state":"DONE","step_type":"agent_response","duration_seconds":2.2}}""",
        """{"event":"step_update","step_update":{"step_index":2,"state":"ACTIVE","step_type":"tool","tool_name":"read_file","tool_info":{"name":"read_file","parameters":{"Path":"C:\\apps\\teams\\alpha\\members\\dev\\repo\\src\\note.txt"}}}}""",
        """{"event":"step_update","step_update":{"step_index":2,"state":"DONE","step_type":"tool","tool_name":"read_file","tool_info":{"name":"read_file","parameters":{"Path":"C:\\apps\\teams\\alpha\\members\\dev\\repo\\src\\note.txt"},"output":"1 lines, 20 bytes"}}}""",
        """{"event":"step_update","step_update":{"step_index":3,"state":"ACTIVE","step_type":"agent_response","text_delta":"The file "}}""",
        """{"event":"step_update","step_update":{"step_index":3,"state":"ACTIVE","step_type":"agent_response","text_delta":"says \"hello"}}""",
        """{"event":"step_update","step_update":{"step_index":3,"state":"DONE","step_type":"agent_response","text_delta":" ✓\".\n"}}""",
        """{"event":"result","result":{"status":"SUCCESS","response":"The file says \"hello ✓\".\n","duration_seconds":5.7,"num_turns":2}}""",
    ];

    private static void Feed(Action<ReadOnlyMemory<byte>> write, IEnumerable<string> lines, int chunk = 11)
    {
        var bytes = Encoding.UTF8.GetBytes(string.Join("\n", lines) + "\n");
        for (var i = 0; i < bytes.Length; i += chunk) write(bytes.AsMemory(i, Math.Min(chunk, bytes.Length - i)));
    }

    [Fact]
    public void AHeadlessRun_AsksForStreamJson_AndTheFlagIsLocked()
    {
        var layout = Yawble.Core.Tests.Policy.PolicyFixtures.Layout(TargetOs.Windows, AgentCli.Antigravity, new MemberRef("alpha", "dev"));
        var argv = AgentPresets.Arguments(layout, CredentialMode.AntigravityHostSignIn, RunKind.Headless, "the prompt", "s-1", null).ToList();
        var at = argv.IndexOf("--output-format");
        Assert.True(at > 0);
        Assert.Equal("stream-json", argv[at + 1]);
        Assert.True(at < argv.IndexOf("-p"));
        Assert.Equal("the prompt", argv[^1]);
        var interactive = AgentPresets.Arguments(layout, CredentialMode.AntigravityHostSignIn, RunKind.Interactive, null, "s-1", null);
        Assert.DoesNotContain("--output-format", interactive);
    }

    [Fact]
    public void TheResultEvent_IsTheFinalAnswer()
    {
        Assert.True(FinalAnswer.Detects(AgentCli.Antigravity));
        var f = new FinalAnswer(AgentCli.Antigravity);
        Feed(f.Write, Events[..^1]);
        Assert.Null(f.At);
        Feed(f.Write, [Events[^1]]);
        Assert.NotNull(f.At);
    }

    [Fact]
    public void TheConcierge_ReadsTheReplyAsItIsWritten_ItsTools_AndTheFinalResponse()
    {
        var o = new ConciergeOutput(AgentCli.Antigravity);
        Feed(o.Write, Events[..6]);
        Assert.Equal("The file", o.Text);
        Assert.False(o.HasFinal);
        var tool = Assert.Single(o.Tools);
        Assert.Equal("read_file", tool.Name);
        Assert.Contains("note.txt", tool.Detail);

        Feed(o.Write, Events[6..]);
        o.Complete();
        Assert.True(o.HasFinal);
        Assert.Null(o.Error);
        Assert.Equal("The file says \"hello ✓\".", o.Text);
    }

    [Fact]
    public void AFailedResult_IsTheConciergesError()
    {
        var o = new ConciergeOutput(AgentCli.Antigravity);
        Feed(o.Write, ["""{"event":"result","result":{"status":"ERROR","response":"","error":"quota exhausted"}}"""]);
        Assert.Equal("quota exhausted", o.Error);
    }

    [Fact]
    public void TheMonitor_SeesEachToolOnceItIsDone_RelativeToTheClone_AndEachResponse()
    {
        var context = new TranscriptContext("alpha", "dev");
        var steps = Events.SelectMany(l => TranscriptSteps.Parse(l, context, out _)).ToList();
        Assert.Equal(Clone.Replace('/', '\\'), context.Cwd!.Replace('/', '\\'));
        Assert.Equal(
        [
            new ParsedStep("say", "", null),
            new ParsedStep("read", "read_file", "src/note.txt"),
            new ParsedStep("say", "", null),
        ], steps);

        Assert.Equal([new ParsedStep("run", "run_command", "npm test")], TranscriptSteps.Parse(
            """{"event":"step_update","step_update":{"step_index":4,"state":"DONE","step_type":"tool","tool_name":"run_command","tool_info":{"parameters":{"CommandLine":"npm test\nnpm run lint"}}}}""",
            context, out _));
        Assert.Equal([new ParsedStep("bus", "progress", null)], TranscriptSteps.Parse(
            """{"event":"step_update","step_update":{"step_index":5,"state":"DONE","step_type":"tool","tool_name":"call_mcp_tool","tool_info":{"parameters":{"ServerName":"yawble-bus","ToolName":"progress"}}}}""",
            context, out _));
    }
}
