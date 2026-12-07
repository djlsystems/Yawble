using Yawble.Core.Agents;

namespace Yawble.Core.Tests.Agents.YawbleAgent;

/// <summary>
/// A fake yawble-agent: answers the commands the app runs on the host ("--version", "models --json") from what the test
/// sets, and records each one. Never the real program. <see cref="Stream"/> holds a headless run's stream-json in the form
/// yawble-agent prints it (internal/headless/stream.go: every line a JSON object from a Go map, so its keys come out in
/// alphabetical order; the four line types are system/init, assistant, user/tool_result and result).
/// </summary>
internal sealed class FakeYawbleAgent : ICliProcessRunner
{
    public const string Clone = "C:/apps/teams/alpha/members/dev/repo";

    /// <summary>What "yawble-agent --version" prints (cobra's template "yawble-agent {{.Version}}\n").</summary>
    public string VersionOutput { get; set; } = "yawble-agent 2026.12.05.1\n";

    /// <summary>What "yawble-agent models --json" prints: an indented array, each {contextWindow, format, id, model}.</summary>
    public string ModelsOutput { get; set; } = """
        [
          {
            "contextWindow": 400000,
            "format": "OpenAI",
            "id": "gpt-5.4-mini",
            "model": "gpt-5.4-mini"
          },
          {
            "contextWindow": 200000,
            "format": "OpenAI",
            "id": "team-coder",
            "model": "gpt-5.1-codex"
          }
        ]
        """;

    public int ExitCode { get; set; }

    public string Stderr { get; set; } = "";

    public bool TimesOut { get; set; }

    public List<CliProbeCommand> Commands { get; } = [];

    public Task<CliProbeResult> RunAsync(CliProbeCommand command, CancellationToken ct)
    {
        lock (Commands) Commands.Add(command);
        if (TimesOut) return Task.FromResult(new CliProbeResult(null, "", "", true));
        var stdout = command.Arguments switch
        {
            ["--version"] => VersionOutput,
            ["models", "--json"] => ModelsOutput,
            _ => "",
        };
        return Task.FromResult(new CliProbeResult(ExitCode, stdout, Stderr, false));
    }

    /// <summary>
    /// A headless run that listed the clone, read a file, edited it, ran a command, called a bus tool and answered: the lines
    /// yawble-agent -p ... --output-format stream-json prints, in order.
    /// </summary>
    public static readonly string[] Stream =
    [
        """{"cwd":"C:\\apps\\teams\\alpha\\members\\dev\\repo","model":"gpt-5.4-mini","session_id":"s-1","subtype":"init","tools":["read","list","glob","grep","todo","write","edit","web_fetch","web_search","shell","mcp__bus__progress","mcp__bus__handback"],"type":"system","version":"2026.12.05.1"}""",
        """{"message":{"content":[{"text":"Looking.","type":"text"},{"id":"c1","input":{"path":"."},"name":"list","type":"tool_use"}]},"session_id":"s-1","type":"assistant"}""",
        """{"message":{"content":[{"content":"src\nREADME.md","is_error":false,"tool_use_id":"c1","type":"tool_result"}]},"session_id":"s-1","type":"user"}""",
        """{"message":{"content":[{"id":"c2","input":{"path":"C:\\apps\\teams\\alpha\\members\\dev\\repo\\src\\note.txt"},"name":"read","type":"tool_use"}]},"session_id":"s-1","type":"assistant"}""",
        """{"message":{"content":[{"content":"hello","is_error":false,"tool_use_id":"c2","type":"tool_result"}]},"session_id":"s-1","type":"user"}""",
        """{"message":{"content":[{"id":"c3","input":{"new_string":"hello ✓","old_string":"hello","path":"src/note.txt"},"name":"edit","type":"tool_use"},{"id":"c4","input":{"command":"dotnet test\n--no-build","timeout_seconds":300},"name":"shell","type":"tool_use"}]},"session_id":"s-1","type":"assistant"}""",
        """{"message":{"content":[{"content":"edited src/note.txt","is_error":false,"tool_use_id":"c3","type":"tool_result"}]},"session_id":"s-1","type":"user"}""",
        """{"message":{"content":[{"content":"Failed!  - Failed: 1, Passed: 9\n[exit code 1]","is_error":true,"tool_use_id":"c4","type":"tool_result"}]},"session_id":"s-1","type":"user"}""",
        """{"message":{"content":[{"id":"c5","input":{"status":"fixing the test"},"name":"mcp__bus__progress","type":"tool_use"},{"id":"c6","input":{"pattern":"TODO","path":"src"},"name":"grep","type":"tool_use"},{"id":"c7","input":{"items":[{"status":"done","text":"read"}]},"name":"todo","type":"tool_use"},{"id":"c8","input":{"url":"https://example.org/doc"},"name":"web_fetch","type":"tool_use"}]},"session_id":"s-1","type":"assistant"}""",
        """{"message":{"content":[{"content":"ok","is_error":false,"tool_use_id":"c5","type":"tool_result"}]},"session_id":"s-1","type":"user"}""",
        """{"message":{"content":[{"text":"The file says \"hello ✓\".","type":"text"}]},"session_id":"s-1","type":"assistant"}""",
        """{"duration_ms":5712,"is_error":false,"model":"gpt-5.4-mini","num_turns":5,"result":"The file says \"hello ✓\".","session_id":"s-1","subtype":"success","type":"result","usage":{"cached_input_tokens":2,"input_tokens":3012,"output_tokens":211}}""",
    ];

    /// <summary>What it prints when it stops before the run starts (no init line; stream.go's fail()), e.g. with no configuration.</summary>
    public const string NotConfigured =
        """{"duration_ms":1,"is_error":true,"model":"","num_turns":0,"result":"yawble-agent is not configured. Run yawble-agent (interactive) or yawble-agent config once.","session_id":"s-1","subtype":"error_during_execution","type":"result","usage":{"cached_input_tokens":0,"input_tokens":0,"output_tokens":0}}""";

    /// <summary>A run that stopped at --max-turns: its last line.</summary>
    public const string MaxTurns =
        """{"duration_ms":9000,"is_error":true,"model":"gpt-5.4-mini","num_turns":100,"result":"","session_id":"s-1","subtype":"error_max_turns","type":"result","usage":{"cached_input_tokens":0,"input_tokens":1,"output_tokens":1}}""";
}
