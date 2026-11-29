using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Yawble.Core.Gateway;

namespace Yawble.Core.Scripts;

/// <summary>
/// The one tool a turn of a script's own Concierge has, served over the turn's own bus endpoint (the same per-run
/// gateway that serves an agent's tools): <c>script_test_run</c>, a Test run of the files the turn is editing.
///
/// - What runs is the turn's copy as it is at the call (its working directory), not the script's working files: the
///   turn's changes land in the script only when the turn ends.
/// - The run is a Test run as the team the designer runs the script as ("Run as"), in that team's sandbox with that
///   team's setting values: tells, host tasks and changing integration calls are simulated. It is recorded in that
///   team's runs as started by <see cref="StartedBy"/>.
/// - A script no team uses has no sandbox to run in: the tool is refused with what the person has to do.
/// - It waits for the run it started up to <c>wait</c>; a call while that run still goes waits on it again and
///   starts no second run.
/// - The tool reaches nothing else: no other script, no other team, no save, no settings, no trigger.
/// </summary>
/// <param name="script">The script of the turn.</param>
/// <param name="runAs">The team's use the turn test-runs as; null for a script no team uses.</param>
/// <param name="copy">The turn's copy of the working files.</param>
public sealed class ScriptCodeTools(ScriptStore store, ScriptRunner runner, ScriptRow script, ScriptUse? runAs, string copy, TimeSpan wait) : IBusEndpoint
{
    public const string TestRun = "script_test_run";

    /// <summary>Who started the run, as its row keeps it: the window says "Test run by the script's Concierge".</summary>
    public const string StartedBy = "test:script-concierge";

    private static readonly JsonSerializerOptions Plain = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>The run this turn started last.</summary>
    private long? _started;

    /// <summary>What the tool answers for a script no team uses.</summary>
    public static string NotEnabled(string name) =>
        $"refused: {name} is not enabled on any team, so it cannot be test-run: a run is always one team's, in that team's sandbox. Nothing was run. " +
        "Say so in your account: once the person enables it on a team (Teams… in the script's menu on the Scripts page, or the team's settings, Scripts), you can test-run it.";

    public static JsonArray Definitions() =>
    [
        new JsonObject
        {
            ["name"] = TestRun,
            ["description"] = "Test-run this script as it is in your working directory now, and get the outcome, its result and the last lines of its output. " +
                              "It runs as the team the person runs the script as, in that team's sandbox with that team's setting values. Tells, host tasks and " +
                              "changing integration calls are simulated; what the script itself writes to files is written for real. It waits a few minutes " +
                              "for the run to end; call it again to wait on a run that is still going. Refused when no team uses the script.",
            ["inputSchema"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["input"] = new JsonObject { ["description"] = "A sample of what starts the run, as the script's trigger: an object with kind (folder, event, tell, agent, every, cron, once or person) and that kind's fields. Default { kind: person }." },
                    ["settings"] = new JsonObject { ["type"] = "object", ["description"] = "Setting values for this run only, by name." },
                    ["tell_replies"] = new JsonObject { ["type"] = "object", ["description"] = "Made-up replies for the tells the script sends, by member name." },
                },
                ["required"] = new JsonArray(),
                ["additionalProperties"] = false,
            },
        },
    ];

    public async Task<BusReply> HandleAsync(byte[] body, CancellationToken ct)
    {
        JsonNode? parsed;
        try { parsed = JsonNode.Parse(body); }
        catch (JsonException) { return new BusReply(400, Error(null, -32700, "parse error")); }
        if (parsed is JsonArray batch)
        {
            var replies = new JsonArray();
            foreach (var item in batch)
                if (item is JsonObject o && await DispatchAsync(o, ct) is { } reply) replies.Add(reply);
            return replies.Count == 0 ? new BusReply(202, null) : new BusReply(200, replies.ToJsonString());
        }
        if (parsed is not JsonObject message) return new BusReply(400, Error(null, -32600, "invalid request"));
        var single = await DispatchAsync(message, ct);
        return single is null ? new BusReply(202, null) : new BusReply(200, single.ToJsonString());
    }

    private async Task<JsonNode?> DispatchAsync(JsonObject message, CancellationToken ct)
    {
        var id = message["id"]?.DeepClone();
        if (id is null) return null;
        var method = message["method"]?.GetValue<string>();
        JsonNode result;
        switch (method)
        {
            case "initialize":
                var requested = (message["params"] as JsonObject)?["protocolVersion"]?.GetValue<string>();
                result = new JsonObject
                {
                    ["protocolVersion"] = requested is not null && McpBusServer.SupportedProtocolVersions.Contains(requested) ? requested : McpBusServer.SupportedProtocolVersions[0],
                    ["capabilities"] = new JsonObject { ["tools"] = new JsonObject { ["listChanged"] = false } },
                    ["serverInfo"] = new JsonObject { ["name"] = "yawble-script-concierge", ["version"] = CoreInfo.Version },
                    ["instructions"] = "One tool: script_test_run, a Test run of the script as it is in your working directory.",
                };
                break;
            case "ping":
                result = new JsonObject();
                break;
            case "tools/list":
                result = new JsonObject { ["tools"] = Definitions() };
                break;
            case "tools/call":
                var p = message["params"] as JsonObject;
                var (text, isError) = await CallAsync(p?["name"]?.GetValue<string>() ?? "", p?["arguments"] as JsonObject ?? [], ct);
                result = new JsonObject { ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }), ["isError"] = isError };
                break;
            default:
                return JsonNode.Parse(Error(id, -32601, $"method not found: {method}"));
        }
        return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result };
    }

    /// <summary>One tool call without the JSON-RPC framing: the text it answers, and whether that is a refusal.</summary>
    public async Task<(string Text, bool IsError)> CallAsync(string name, JsonObject args, CancellationToken ct)
    {
        if (name != TestRun) return ($"unknown tool: {name}. This turn has one tool, {TestRun}.", true);
        try { return await TestRunAsync(args, ct); }
        catch (ArgumentException e) { return ("refused: " + e.Message, true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ScriptProblem) { return ($"refused: the Test run could not be started: {e.Message}", true); }
    }

    private async Task<(string, bool)> TestRunAsync(JsonObject args, CancellationToken ct)
    {
        if (runAs is null || store.Use(runAs.Id) is not { } use)
            return (runAs is null ? NotEnabled(script.Name)
                : $"refused: {script.Name} is no longer enabled on {runAs.Team}, so it cannot be test-run as that team. Nothing was run. Say so in your account.", true);

        // The run this turn started is still going: wait on it again, and start no second one.
        if (_started is { } going && store.Run(going) is { Status: ScriptRunStatus.Running })
            return (await OutcomeAsync(use, going, ct), false);

        // A copy that grew past what a script may hold (an installed package, say) is not run.
        if (Directory.EnumerateFileSystemEntries(copy, "*", SearchOption.AllDirectories).Take(ScriptWorkingCopy.MaxEntries + 1).Count() > ScriptWorkingCopy.MaxEntries)
            return ($"refused: your working directory holds more than {ScriptWorkingCopy.MaxEntries} files and folders, which is more than a script holds. Remove what the script does not need. Nothing was run.", true);

        var input = args["input"] is { } given ? Node(given, "input") : new JsonObject { ["kind"] = "person" };
        var start = runner.Start(use.Id, StartedBy, input,
            new ScriptRunOptions(Test: true, Working: true, Settings: Obj(args, "settings"), TellReplies: Obj(args, "tell_replies"), Files: copy));
        if (!start.Started || start.RunId is not { } runId)
            return (start.Reason == ScriptRunner.AlreadyRunning
                ? $"refused: {script.Name} is running on {use.Team} now (a run someone else started); one run of a script goes at a time on a team. Nothing was started. Try again when it has ended."
                : $"refused: the Test run did not start: {start.Reason}", true);
        _started = runId;
        return (await OutcomeAsync(use, runId, ct), false);
    }

    /// <summary>Waits for the run up to the wait and says how it stands: its outcome, its result and the last lines of its output.</summary>
    private async Task<string> OutcomeAsync(ScriptUse use, long runId, CancellationToken ct)
    {
        var until = DateTime.UtcNow + wait;
        while (store.Run(runId) is { Status: ScriptRunStatus.Running } && DateTime.UtcNow < until)
            await Task.Delay(TimeSpan.FromMilliseconds(200), ct);
        if (store.Run(runId) is not { } run) return $"Test run {runId} is no longer kept.";
        var sb = new StringBuilder();
        if (run.Status == ScriptRunStatus.Running)
            sb.Append(CultureInfo.InvariantCulture, $"{script.Name}: Test run {run.Id} as {use.Team} is still going after the wait. Call {TestRun} again to wait on it; it starts no second run. The person can stop it on the Scripts page.");
        else
            sb.Append(CultureInfo.InvariantCulture, $"{script.Name}: Test run {run.Id} as {use.Team} {run.Status}{(run.Reason is { } r ? ": " + r : "")}.");
        sb.Append(" It ran the files in your working directory as they were when it started. Tells, host tasks and changing integration calls were simulated.");
        if (run.Result is { } result) sb.Append("\nResult: ").Append(result.ToJsonString(Plain));
        var lines = run.Log.Replace("\r\n", "\n").TrimEnd('\n').Split('\n');
        var tail = string.Join('\n', lines.Skip(Math.Max(0, lines.Length - 40)));
        if (tail.Length > 6000) tail = tail[^6000..];
        if (tail.Length > 0) sb.Append("\nLast lines of its output:\n").Append(tail);
        return sb.ToString();
    }

    /// <summary>A value given as JSON, or as JSON text (a model sends either).</summary>
    private static JsonNode Node(JsonNode given, string name) =>
        given is JsonValue v && v.TryGetValue<string>(out var s) && s.TrimStart().StartsWith('{') ? Parse(s, name) ?? given.DeepClone() : given.DeepClone();

    /// <summary>An object argument given as an object or as JSON text.</summary>
    private static JsonObject? Obj(JsonObject args, string name) => args[name] switch
    {
        null => null,
        JsonObject o => (JsonObject)o.DeepClone(),
        JsonValue v when v.TryGetValue<string>(out var s) && string.IsNullOrWhiteSpace(s) => null,
        JsonValue v when v.TryGetValue<string>(out var s) => Parse(s, name) as JsonObject ?? throw new ArgumentException($"'{name}' must be an object"),
        _ => throw new ArgumentException($"'{name}' must be an object"),
    };

    private static JsonNode? Parse(string text, string name)
    {
        try { return JsonNode.Parse(text); }
        catch (JsonException e) { throw new ArgumentException($"'{name}' is not valid JSON: {e.Message}"); }
    }

    private static string Error(JsonNode? id, int code, string message) => new JsonObject
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id?.DeepClone(),
        ["error"] = new JsonObject { ["code"] = code, ["message"] = message },
    }.ToJsonString();
}
