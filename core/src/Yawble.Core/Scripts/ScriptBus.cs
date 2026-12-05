using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Yawble.Core.Gateway;

namespace Yawble.Core.Scripts;

/// <summary>One run as the calls it makes see it.</summary>
/// <param name="Trigger">What started it ({ kind, ... }).</param>
/// <param name="Settings">The script's setting values with the manifest's defaults.</param>
/// <param name="Test">A Test run: tells, host tasks and changing integration calls are simulated, no heavy-work lease is taken; saved values are its own.</param>
/// <param name="TellReplies">A Test run's made-up replies, by the told member's name.</param>
/// <param name="RestartOf">The interrupted run this one starts again (after the app restarted); null otherwise.</param>
public sealed record ScriptRunContext(long RunId, ScriptUse Script, JsonNode? Trigger, JsonObject Settings, bool Test,
    JsonObject? TellReplies = null, long? RestartOf = null);

/// <summary>The app refused a script's call; the message is for the person who reads the run's log.</summary>
public sealed class ScriptRefusal(string message) : Exception(message);

/// <summary>Marks time a run spends waiting on an agent, on the person or for the heavy-work lease, which does not count toward its timeout.</summary>
public interface IScriptWaits
{
    /// <summary>Waiting from now until the returned object is disposed.</summary>
    IDisposable Waiting();
}

/// <summary>The calls that reach beyond the run itself: tell, integration.call, hostTask.run, heavyWork.begin, heavyWork.end.</summary>
public interface IScriptCalls
{
    bool Knows(string method);

    /// <summary>Makes the call; throws <see cref="ScriptRefusal"/> when it is refused. May take as long as it takes.</summary>
    Task<JsonNode?> CallAsync(ScriptRunContext run, string method, JsonObject args, IScriptWaits waits, CancellationToken ct);
}

/// <summary>
/// The bus side of a script run's gateway: what the Yawble module's calls reach at bus.yawble.internal/mcp. JSON-RPC 2.0,
/// one request per POST. Who is calling is this run, never anything in the arguments.
///
/// - <c>run.start</c>: the trigger, the settings, the saved values, whether it is a Test run, and the calls' version.
/// - <c>saved.set</c>, <c>output</c>, <c>report</c>: stored at once.
/// - <c>run.end</c>: the script returned and Node.js is exiting on its own, with its exit code (<see cref="Returned"/>).
/// - Any call <see cref="IScriptCalls"/> knows: answered <c>{ value }</c> when it ends at once, else <c>{ pending }</c>
///   with an id the module asks about again with <c>call.poll</c> (each poll waits a while), so no request is held
///   open for the hours a tell may take.
/// - <c>debug.start</c>, <c>debug.paused</c>, <c>debug.resumed</c>, <c>debug.next</c>, <c>debug.result</c>,
///   <c>debug.breakpoints</c>: the debug helper of a Debug run (<see cref="ScriptDebugSession"/>). Refused for any
///   other run.
/// - Anything else is an error reply. A refusal's message is the error's message.
/// </summary>
public sealed class ScriptBus(ScriptRunContext run, ScriptStore store, IScriptCalls? calls, IScriptWaits waits, CancellationToken runEnds,
    ScriptDebugSession? debug = null) : IBusEndpoint
{
    /// <summary>The version of the calls (the module's API constant).</summary>
    public const int Api = 1;

    /// <summary>How long a call may take and still be answered in its own request.</summary>
    public TimeSpan QuickWait { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>How long one call.poll waits for its call to end.</summary>
    public TimeSpan PollWait { get; init; } = TimeSpan.FromSeconds(20);

    /// <summary>Called after a <c>report</c> is kept, so the window shows it.</summary>
    public Action? Reported { get; init; }

    /// <summary>
    /// Called on <c>run.end</c>: the script returned and Node.js is about to exit on its own, with this exit code (0, or
    /// the process.exitCode the script set). Never called for a throw, an unhandled rejection or process.exit().
    /// </summary>
    public Action<int>? Returned { get; init; }

    private readonly ConcurrentDictionary<string, Task<JsonNode?>> _pending = new();
    private readonly ConcurrentDictionary<string, string> _pendingMethods = new();
    private int _nextCall;
    private int _heavy;

    /// <summary>
    /// What the run holds right now, in words: the heavy-work lease, and each call the app still serves for it (a tell
    /// that waits for its reply, an integration call or a host task that waits). Shown while a Debug run is paused.
    /// </summary>
    public IReadOnlyList<string> Holding()
    {
        var held = new List<string>();
        if (Volatile.Read(ref _heavy) > 0 && !run.Test) held.Add("the heavy-work lease");
        foreach (var (id, method) in _pendingMethods.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            if (!_pending.TryGetValue(id, out var task) || task.IsCompleted) continue;
            held.Add(method switch
            {
                "tell" => "a tell that waits for its reply",
                "integration.call" => "an integration call that waits (for its answer or the person's approval)",
                "hostTask.run" => "a host task that waits (for the person's approval or to end)",
                "heavyWork.begin" => "a place in the heavy-work lease's queue",
                _ => $"a {method} call that waits",
            });
        }
        return held;
    }

    public async Task<BusReply> HandleAsync(byte[] body, CancellationToken ct)
    {
        JsonObject request;
        try
        {
            request = JsonNode.Parse(body) as JsonObject ?? throw new JsonException("not an object");
        }
        catch (JsonException)
        {
            return new BusReply(400, Error(null, -32700, "the request is not JSON-RPC"));
        }
        var id = request["id"]?.DeepClone();
        if (request["method"] is not JsonValue m || !m.TryGetValue<string>(out var method))
            return new BusReply(400, Error(id, -32600, "the request names no method"));
        var args = request["params"] as JsonObject ?? [];
        try
        {
            return new BusReply(200, Result(id, await DispatchAsync(method, args, ct)));
        }
        catch (ScriptRefusal e) { return new BusReply(200, Error(id, -32000, e.Message)); }
        catch (ArgumentException e) { return new BusReply(200, Error(id, -32000, e.Message)); }
        catch (UnknownMethod) { return new BusReply(200, Error(id, -32601, $"'{method}' is not a call a script can make")); }
        catch (OperationCanceledException) when (runEnds.IsCancellationRequested) { return new BusReply(200, Error(id, -32000, "the run is ending")); }
    }

    private async Task<JsonNode?> DispatchAsync(string method, JsonObject args, CancellationToken ct)
    {
        switch (method)
        {
            case "run.start":
                return new JsonObject
                {
                    ["api"] = Api,
                    ["trigger"] = run.Trigger?.DeepClone(),
                    ["settings"] = run.Settings.DeepClone(),
                    ["saved"] = new JsonObject(store.SavedAll(run.Script.Id, run.Test).Select(p => KeyValuePair.Create(p.Key, p.Value?.DeepClone()))),
                    ["test"] = run.Test,
                };
            case "saved.set":
                store.SavedSet(run.Script.Id, Text(args, "name") ?? throw new ArgumentException("saved.set needs a name"), args["value"]?.DeepClone(), run.Test);
                return new JsonObject();
            case "output":
                store.SetResult(run.RunId, args["value"]?.DeepClone());
                return new JsonObject();
            case "run.end":
            {
                var code = args["exitCode"] is JsonValue c && c.TryGetValue<int>(out var n) ? n : 1;
                Returned?.Invoke(code);
                return new JsonObject();
            }
            case "report":
                store.AddReport(run.Script.Id, run.RunId, Text(args, "text"), run.Test);
                Reported?.Invoke();
                return new JsonObject();
            case "call.poll":
            {
                var callId = Text(args, "id") ?? "";
                if (!_pending.TryGetValue(callId, out var task)) throw new ArgumentException("there is no such call to ask about");
                return await AnswerAsync(callId, task, PollWait, ct);
            }
        }
        if (method.StartsWith("debug.", StringComparison.Ordinal)) return await DebugAsync(method, args, ct);
        if (calls is null || !calls.Knows(method)) throw new UnknownMethod();
        var id = "c" + Interlocked.Increment(ref _nextCall).ToString(System.Globalization.CultureInfo.InvariantCulture);
        // The call goes on after this request is answered "pending": it ends with the run, not with the request.
        var started = calls.CallAsync(run, method, args, waits, runEnds);
        if (method is "heavyWork.begin" or "heavyWork.end") started = CountHeavy(method, started);
        _pending[id] = started;
        _pendingMethods[id] = method;
        return await AnswerAsync(id, started, QuickWait, ct);
    }

    /// <summary>Keeps count of the heavyWork calls that began and have not ended (<see cref="Holding"/>).</summary>
    private async Task<JsonNode?> CountHeavy(string method, Task<JsonNode?> call)
    {
        var result = await call;
        if (method == "heavyWork.begin") Interlocked.Increment(ref _heavy);
        else if (Interlocked.Decrement(ref _heavy) < 0) Interlocked.Exchange(ref _heavy, 0);
        return result;
    }

    /// <summary>The debug helper's calls: only a run started as a Debug run has a session to take them.</summary>
    private async Task<JsonNode?> DebugAsync(string method, JsonObject args, CancellationToken ct)
    {
        if (debug is null) throw new ScriptRefusal("this run is not a Debug run: it has no breakpoints");
        switch (method)
        {
            case "debug.start": return debug.Start();
            case "debug.paused": debug.OnPaused(args); return new JsonObject();
            case "debug.resumed": debug.OnResumed(); return new JsonObject();
            case "debug.next":
            {
                using var both = CancellationTokenSource.CreateLinkedTokenSource(ct, runEnds);
                return await debug.NextAsync(PollWait, both.Token);
            }
            case "debug.result": debug.OnResult(args); return new JsonObject();
            case "debug.breakpoints": debug.OnBreakpoints(args); return new JsonObject();
            default: throw new UnknownMethod();
        }
    }

    /// <summary>{ value } when the call ended within <paramref name="wait"/> (a refusal throws), else { pending: id }.</summary>
    private async Task<JsonNode?> AnswerAsync(string id, Task<JsonNode?> call, TimeSpan wait, CancellationToken ct)
    {
        var first = await Task.WhenAny(call, Task.Delay(wait, ct));
        if (first != call)
        {
            ct.ThrowIfCancellationRequested();
            return new JsonObject { ["pending"] = id };
        }
        _pending.TryRemove(id, out _);
        _pendingMethods.TryRemove(id, out _);
        return new JsonObject { ["value"] = (await call)?.DeepClone() };
    }

    private static string? Text(JsonObject o, string key) => o[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static string Result(JsonNode? id, JsonNode? result) =>
        new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result ?? new JsonObject() }.ToJsonString();

    private static string Error(JsonNode? id, int code, string message) =>
        new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["error"] = new JsonObject { ["code"] = code, ["message"] = message } }.ToJsonString();

    private sealed class UnknownMethod : Exception;
}
