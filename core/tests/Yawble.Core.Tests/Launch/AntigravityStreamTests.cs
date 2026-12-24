using Yawble.Core.Monitor;
using Xunit;

namespace Yawble.Core.Tests.Launch;

/// <summary>
/// The transcript an earlier Antigravity run stored (stream-json: one JSON event per step) still opens as steps in the Monitor.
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
