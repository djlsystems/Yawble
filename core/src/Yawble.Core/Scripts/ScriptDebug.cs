using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace Yawble.Core.Scripts;

/// <summary>A group of variables of a paused frame (local, block, closure, module): <paramref name="Ref"/> opens it.</summary>
public sealed record ScriptDebugScope(string Type, string? Name, string Ref);

/// <summary>One frame of a paused run's call stack.</summary>
/// <param name="Id">What the run calls the frame (given back to it to evaluate there).</param>
/// <param name="File">The script's file (its path inside the script's folder); null for a frame inside Node.js or the Yawble module.</param>
/// <param name="Line">Counted from 1.</param>
public sealed record ScriptDebugFrame(string Id, string Function, string? File, int Line, int Column, IReadOnlyList<ScriptDebugScope> Scopes)
{
    /// <summary>A frame of the script's own code.</summary>
    public bool Own => File is not null;
}

/// <summary>Where a Debug run is paused.</summary>
/// <param name="Reason">"breakpoint", "step", "error" (an uncaught error, paused at the throw) or "debugger" (a debugger statement).</param>
/// <param name="File">The file of the script's own frame nearest the top; null when no frame is the script's.</param>
/// <param name="Error">The uncaught error's text, for "error".</param>
public sealed record ScriptPause(string Reason, string? File, int Line, string? Error, IReadOnlyList<ScriptDebugFrame> Frames, DateTimeOffset Since);

/// <summary>
/// One Debug run's session: the breakpoints it was started with, where it is paused, and the commands the person gives
/// it. Two sides meet here.
///
/// - The run's side (the debug helper inside the run's own process, through <see cref="ScriptBus"/>): it asks for the
///   breakpoints (<see cref="Start"/>), says where it paused and that it went on (<see cref="OnPaused"/>,
///   <see cref="OnResumed"/>), asks for the next command and waits a while for one (<see cref="NextAsync"/>), answers
///   it (<see cref="OnResult"/>) and says where a breakpoint landed (<see cref="OnBreakpoints"/>).
/// - The person's side (the window): <see cref="CommandAsync"/> queues a command (resume, stepOver, stepInto, stepOut,
///   evaluate, properties) and waits for the run's answer; <see cref="SetBreakpoints"/> changes the breakpoints of the
///   going run.
///
/// Time: while the run is paused its timeout clock is stopped. A run paused for <see cref="IdleLimit"/> with no command
/// from the person is stopped, with that reason. Everything the run says is cut to size before it is kept.
/// </summary>
public sealed class ScriptDebugSession : IDisposable
{
    /// <summary>A run paused this long with nothing done is stopped.</summary>
    public static readonly TimeSpan IdleLimit = TimeSpan.FromMinutes(30);

    public const string IdleReason = "it was paused for 30 minutes with nothing done";
    public const string NotPaused = "the run is not paused";
    public const string Ended = "the run ended";

    public const int MaxFrames = 50, MaxScopes = 12, MaxProperties = 200, MaxText = 500, MaxExpression = 4000;

    public static readonly IReadOnlyList<string> Moves = ["resume", "stepOver", "stepInto", "stepOut"];

    private readonly IScriptWaits _waits;
    private readonly TimeProvider _clock;
    private readonly Action _idle;
    private readonly Lock _lock = new();
    private readonly Channel<JsonObject> _commands = Channel.CreateUnbounded<JsonObject>();
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonObject>> _answers = new();
    private IReadOnlyList<ScriptBreakpoint> _breakpoints;
    private ScriptPause? _paused;
    private IDisposable? _pauseWait;
    private ITimer? _idleTimer;
    private int _nextCommand;
    private bool _over;

    /// <param name="waits">The run's clock: time paused is time waiting.</param>
    /// <param name="idle">Called once when the run sat paused for <see cref="IdleLimit"/> with nothing done.</param>
    public ScriptDebugSession(long runId, long scriptId, IReadOnlyList<ScriptBreakpoint> breakpoints, IScriptWaits waits, TimeProvider clock, Action idle)
    {
        RunId = runId;
        ScriptId = scriptId;
        _breakpoints = breakpoints;
        _waits = waits;
        _clock = clock;
        _idle = idle;
    }

    public long RunId { get; }
    public long ScriptId { get; }

    /// <summary>How long a paused run may sit with nothing done before it is stopped (<see cref="IdleLimit"/>; tests shorten it).</summary>
    public TimeSpan IdleAfter { get; init; } = IdleLimit;

    /// <summary>How long the person's command waits for the run's answer.</summary>
    public TimeSpan CommandWait { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>Where the run is paused; null while it goes.</summary>
    public ScriptPause? Paused { get { lock (_lock) return _paused; } }

    /// <summary>What the run holds while it is paused, in words (its slot, the heavy-work lease, calls that wait); set by the run's bus.</summary>
    public Func<IReadOnlyList<string>>? Holding { get; set; }

    /// <summary>The run paused, or went on.</summary>
    public event Action<ScriptDebugSession>? Changed;

    /// <summary>The run found a breakpoint on a line that cannot hold one: it is on <c>To</c> now.</summary>
    public event Action<ScriptDebugSession, ScriptBreakpoint, int>? Moved;

    // ------------------------------------------------------------------ the run's side

    /// <summary>debug.start: the breakpoints to set before the script's first line runs.</summary>
    public JsonObject Start()
    {
        lock (_lock) return new JsonObject { ["breakpoints"] = BreakpointsJson(_breakpoints) };
    }

    /// <summary>debug.paused { reason, error, frames: [{ id, function, file, line, column, scopes: [{ type, name, ref }] }] }.</summary>
    public void OnPaused(JsonObject args)
    {
        var frames = new List<ScriptDebugFrame>();
        foreach (var node in (args["frames"] as JsonArray ?? []).Take(MaxFrames))
        {
            if (node is not JsonObject f || Text(f, "id") is not { Length: > 0 and <= 400 } id) continue;
            var scopes = new List<ScriptDebugScope>();
            foreach (var s in (f["scopes"] as JsonArray ?? []).Take(MaxScopes))
                if (s is JsonObject scope && Text(scope, "ref") is { Length: > 0 and <= 400 } reference)
                    scopes.Add(new ScriptDebugScope(Cut(Text(scope, "type") ?? "local", 40), Text(scope, "name") is { Length: > 0 } n ? Cut(n, 200) : null, reference));
            frames.Add(new ScriptDebugFrame(id, Cut(Text(f, "function") is { Length: > 0 } fn ? fn : "(top level)", 200),
                Text(f, "file") is { Length: > 0 } file ? Cut(file, 400) : null, Math.Max(1, Int(f, "line") ?? 1), Math.Max(1, Int(f, "column") ?? 1), scopes));
        }
        var reason = Text(args, "reason") is "breakpoint" or "step" or "error" or "debugger" ? Text(args, "reason")! : "breakpoint";
        var place = frames.FirstOrDefault(f => f.Own);
        var pause = new ScriptPause(reason, place?.File, place?.Line ?? 0, reason == "error" ? Cut(Text(args, "error") ?? "an uncaught error", MaxText) : null,
            frames, _clock.GetUtcNow());
        lock (_lock)
        {
            if (_over) return;
            _paused = pause;
            _pauseWait ??= _waits.Waiting();
            RestartIdleLocked();
        }
        Changed?.Invoke(this);
    }

    /// <summary>debug.resumed: the run goes on.</summary>
    public void OnResumed()
    {
        lock (_lock)
        {
            if (_paused is null) return;
            ClearPauseLocked();
        }
        Changed?.Invoke(this);
    }

    /// <summary>debug.next: the next command for the run, { command: { id, kind, ... } }; {} when none came within <paramref name="wait"/>.</summary>
    public async Task<JsonObject> NextAsync(TimeSpan wait, CancellationToken ct)
    {
        lock (_lock)
        {
            if (_over) return [];
        }
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(wait);
        try
        {
            while (await _commands.Reader.WaitToReadAsync(limit.Token))
                if (_commands.Reader.TryRead(out var command)) return new JsonObject { ["command"] = command };
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        return [];
    }

    /// <summary>debug.result { id, value | error }: the run's answer to a command.</summary>
    public void OnResult(JsonObject args)
    {
        if (Text(args, "id") is { } id && _answers.TryRemove(id, out var waiting)) waiting.TrySetResult((JsonObject)args.DeepClone());
    }

    /// <summary>debug.breakpoints { resolved: [{ file, line, actual }] }: where breakpoints landed that could not stay on their line.</summary>
    public void OnBreakpoints(JsonObject args)
    {
        foreach (var node in (args["resolved"] as JsonArray ?? []).Take(ScriptStore.MaxBreakpoints))
        {
            if (node is not JsonObject r || Text(r, "file") is not { } file || Int(r, "line") is not { } line || Int(r, "actual") is not { } actual || actual == line) continue;
            bool known;
            lock (_lock)
            {
                known = _breakpoints.Contains(new ScriptBreakpoint(file, line));
                if (known) _breakpoints = [.. _breakpoints.Where(b => b != new ScriptBreakpoint(file, line) && b != new ScriptBreakpoint(file, actual)), new ScriptBreakpoint(file, actual)];
            }
            if (known) Moved?.Invoke(this, new ScriptBreakpoint(file, line), actual);
        }
    }

    // ------------------------------------------------------------------ the person's side

    /// <summary>
    /// Gives the run a command and waits for its answer: resume, stepOver, stepInto, stepOut (the answer is empty),
    /// evaluate { frame, expression } (a value), properties { ref } ({ properties, more }). Throws
    /// <see cref="ScriptProblem"/> when the run is not paused, did not answer in time, or refused.
    /// </summary>
    /// <param name="byPerson">False for a reader that is not the person (a tool, the code concierge): the wait of a run left paused does not start again.</param>
    public async Task<JsonObject> CommandAsync(string kind, JsonObject? args, CancellationToken ct, bool byPerson = true)
    {
        var command = args is null ? [] : (JsonObject)args.DeepClone();
        var id = "d" + Interlocked.Increment(ref _nextCommand).ToString(CultureInfo.InvariantCulture);
        command["id"] = id;
        command["kind"] = kind;
        var answer = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_lock)
        {
            if (_over) throw new ScriptProblem(Ended);
            if (_paused is null) throw new ScriptProblem(NotPaused);
            if (byPerson) RestartIdleLocked(); // the person did something
            _answers[id] = answer;
        }
        _commands.Writer.TryWrite(command);
        JsonObject result;
        try { result = await answer.Task.WaitAsync(CommandWait, _clock, ct); }
        catch (TimeoutException)
        {
            _answers.TryRemove(id, out _);
            throw new ScriptProblem("the run did not answer");
        }
        // A run that ended as it was told to go on did what was asked: its last move has no answer.
        if (Text(result, "error") is { } error && !(error == Ended && Moves.Contains(kind))) throw new ScriptProblem(Cut(error, MaxText));
        return result["value"] as JsonObject is { } value ? (JsonObject)value.DeepClone() : [];
    }

    /// <summary>Evaluates an expression in a frame of the paused stack: { value: { type, subtype, text, ref } }, or { error } when it throws.</summary>
    public async Task<JsonObject> EvaluateAsync(int frame, string expression, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(expression)) throw new ScriptProblem("there is nothing to evaluate");
        if (expression.Length > MaxExpression) throw new ScriptProblem($"an expression is at most {MaxExpression} characters");
        var answer = await CommandAsync("evaluate", new JsonObject { ["frame"] = Frame(frame).Id, ["expression"] = expression }, ct);
        return Text(answer, "error") is { } error
            ? new JsonObject { ["error"] = Cut(error, MaxText) }
            : new JsonObject { ["value"] = Value(answer["value"] as JsonObject) };
    }

    /// <summary>What an object (or a frame's group of variables) holds, one level: { properties: [{ name, value }], more }.</summary>
    public async Task<JsonObject> PropertiesAsync(string reference, CancellationToken ct, bool byPerson = true)
    {
        if (reference.Length is 0 or > 400) throw new ScriptProblem("there is no such object");
        var answer = await CommandAsync("properties", new JsonObject { ["ref"] = reference }, ct, byPerson);
        var all = answer["properties"] as JsonArray ?? [];
        var properties = new JsonArray();
        foreach (var node in all.Take(MaxProperties))
            if (node is JsonObject p)
                properties.Add(new JsonObject { ["name"] = Cut(Text(p, "name") ?? "", 200), ["value"] = Value(p["value"] as JsonObject) });
        return new JsonObject { ["properties"] = properties, ["more"] = Math.Max(0, all.Count - MaxProperties) + Math.Max(0, Int(answer, "more") ?? 0) };
    }

    /// <summary>A value as the run described it, cut to size: its type, its text, and a ref when it can be opened.</summary>
    private static JsonObject Value(JsonObject? v) => new()
    {
        ["type"] = Cut(v is null ? "undefined" : Text(v, "type") ?? "undefined", 40),
        ["subtype"] = v is not null && Text(v, "subtype") is { } sub ? Cut(sub, 40) : null,
        ["text"] = Cut(v is null ? "undefined" : Text(v, "text") ?? "", MaxText),
        ["ref"] = v is not null && Text(v, "ref") is { Length: > 0 and <= 400 } r ? r : null,
    };

    /// <summary>The frame at a place in the paused stack; throws <see cref="ScriptProblem"/> when the run is not paused or has no such frame.</summary>
    public ScriptDebugFrame Frame(int index)
    {
        var paused = Paused ?? throw new ScriptProblem(NotPaused);
        return index >= 0 && index < paused.Frames.Count ? paused.Frames[index] : throw new ScriptProblem("there is no such frame");
    }

    /// <summary>The breakpoints changed while the run goes: it sets these and no others.</summary>
    public void SetBreakpoints(IReadOnlyList<ScriptBreakpoint> breakpoints)
    {
        lock (_lock)
        {
            if (_over) return;
            _breakpoints = breakpoints;
        }
        var id = "d" + Interlocked.Increment(ref _nextCommand).ToString(CultureInfo.InvariantCulture);
        _commands.Writer.TryWrite(new JsonObject { ["id"] = id, ["kind"] = "setBreakpoints", ["breakpoints"] = BreakpointsJson(breakpoints) });
    }

    /// <summary>The run is over: nothing waits on it any more.</summary>
    public void Dispose()
    {
        bool wasPaused;
        lock (_lock)
        {
            if (_over) return;
            _over = true;
            wasPaused = _paused is not null;
            ClearPauseLocked();
        }
        _commands.Writer.TryComplete();
        foreach (var (id, waiting) in _answers)
            if (_answers.TryRemove(id, out _)) waiting.TrySetResult(new JsonObject { ["error"] = Ended });
        if (wasPaused) Changed?.Invoke(this);
    }

    // ------------------------------------------------------------------ plumbing

    private void ClearPauseLocked()
    {
        _paused = null;
        _pauseWait?.Dispose();
        _pauseWait = null;
        _idleTimer?.Dispose();
        _idleTimer = null;
    }

    private void RestartIdleLocked()
    {
        _idleTimer?.Dispose();
        _idleTimer = _clock.CreateTimer(_ =>
        {
            lock (_lock)
            {
                if (_over || _paused is null) return;
            }
            _idle();
        }, null, IdleAfter, Timeout.InfiniteTimeSpan);
    }

    private static JsonArray BreakpointsJson(IEnumerable<ScriptBreakpoint> breakpoints) =>
        new([.. breakpoints.Select(b => (JsonNode?)new JsonObject { ["file"] = b.Path, ["line"] = b.Line })]);

    private static string Cut(string text, int max) => text.Length <= max ? text : text[..max] + "…";

    private static string? Text(JsonObject o, string key) => o[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static int? Int(JsonObject o, string key) =>
        o[key] is JsonValue v ? v.TryGetValue<int>(out var i) ? i : v.TryGetValue<double>(out var d) && d is >= 0 and < int.MaxValue ? (int)d : null : null;
}
