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
public sealed record ScriptRunContext(long RunId, ScriptRow Script, JsonNode? Trigger, JsonObject Settings, bool Test,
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
/// - <c>saved.set</c>, <c>output</c>: stored at once.
/// - Any call <see cref="IScriptCalls"/> knows: answered <c>{ value }</c> when it ends at once, else <c>{ pending }</c>
///   with an id the module asks about again with <c>call.poll</c> (each poll waits a while), so no request is held
///   open for the hours a tell may take.
/// - Anything else is an error reply. A refusal's message is the error's message.
/// </summary>
public sealed class ScriptBus(ScriptRunContext run, ScriptStore store, IScriptCalls? calls, IScriptWaits waits, CancellationToken runEnds) : IBusEndpoint
{
    /// <summary>The version of the calls (the module's API constant).</summary>
    public const int Api = 1;

    /// <summary>How long a call may take and still be answered in its own request.</summary>
    public TimeSpan QuickWait { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>How long one call.poll waits for its call to end.</summary>
    public TimeSpan PollWait { get; init; } = TimeSpan.FromSeconds(20);

    private readonly ConcurrentDictionary<string, Task<JsonNode?>> _pending = new();
    private int _nextCall;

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
            case "call.poll":
            {
                var callId = Text(args, "id") ?? "";
                if (!_pending.TryGetValue(callId, out var task)) throw new ArgumentException("there is no such call to ask about");
                return await AnswerAsync(callId, task, PollWait, ct);
            }
        }
        if (calls is null || !calls.Knows(method)) throw new UnknownMethod();
        var id = "c" + Interlocked.Increment(ref _nextCall).ToString(System.Globalization.CultureInfo.InvariantCulture);
        // The call goes on after this request is answered "pending": it ends with the run, not with the request.
        var started = calls.CallAsync(run, method, args, waits, runEnds);
        _pending[id] = started;
        return await AnswerAsync(id, started, QuickWait, ct);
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
        return new JsonObject { ["value"] = (await call)?.DeepClone() };
    }

    private static string? Text(JsonObject o, string key) => o[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static string Result(JsonNode? id, JsonNode? result) =>
        new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result ?? new JsonObject() }.ToJsonString();

    private static string Error(JsonNode? id, int code, string message) =>
        new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["error"] = new JsonObject { ["code"] = code, ["message"] = message } }.ToJsonString();

    private sealed class UnknownMethod : Exception;
}
