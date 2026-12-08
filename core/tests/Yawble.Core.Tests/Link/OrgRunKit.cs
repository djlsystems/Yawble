using System.Text.Json.Nodes;
using Yawble.Core.Ipc;
using Yawble.Core.Link;

namespace Yawble.Core.Tests.Link;

/// <summary>
/// The calls an org action's steps make, played by the test: each is recorded (method, params, user, step id), may wait
/// for the test, may be refused, and <c>settings.set {key, value}</c> changes <see cref="FakeSettings"/>.
/// </summary>
internal sealed class FakeStepCalls(FakeSettings settings) : IOrgStepCalls
{
    public sealed record Call(string Method, JsonObject Params, string User, string ActionId);

    public List<Call> Calls { get; } = [];
    public Dictionary<string, RpcException> Refuse { get; } = new(StringComparer.Ordinal);
    public TaskCompletionSource? Gate { get; set; }
    public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public string[] Methods
    {
        get { lock (Calls) return [.. Calls.Select(c => c.Method)]; }
    }

    public async Task<JsonNode?> CallAsync(string method, JsonObject parameters, string user, string actionId, CancellationToken ct)
    {
        lock (Calls) Calls.Add(new Call(method, (JsonObject)parameters.DeepClone(), user, actionId));
        Entered.TrySetResult();
        if (Gate is { } g) await g.Task.WaitAsync(ct);
        if (Refuse.TryGetValue(method, out var refusal)) throw refusal;
        if (method == "settings.set") settings.Set((string)parameters["key"]!, parameters["value"]);
        return new JsonObject { ["ok"] = true, ["method"] = method };
    }
}

/// <summary>A method journalled here (<c>settings.set</c>): its state is the value of params.key, null when unset.</summary>
internal sealed class FakeSettings : IJournalledMethod
{
    private readonly Dictionary<string, JsonNode?> _values = new(StringComparer.Ordinal);

    public List<string> Restored { get; } = [];

    public JsonNode? Get(string key)
    {
        lock (_values) return _values.TryGetValue(key, out var v) ? v?.DeepClone() : null;
    }

    public void Set(string key, JsonNode? value)
    {
        lock (_values) _values[key] = value?.DeepClone();
    }

    public Task<JsonNode?> ReadStateAsync(JsonObject parameters, CancellationToken ct) => Task.FromResult(Get((string)parameters["key"]!));

    public Task RestoreAsync(JsonObject parameters, JsonNode? before, CancellationToken ct)
    {
        var key = (string)parameters["key"]!;
        lock (Restored) Restored.Add(key);
        lock (_values)
        {
            if (before is null) _values.Remove(key);
            else _values[key] = before.DeepClone();
        }
        return Task.CompletedTask;
    }
}

/// <summary>yawble-agent played by the test: records each task and undo, and exits as told.</summary>
internal sealed class FakeAgentSteps : IOrgAgentSteps
{
    public List<(string Id, OrgAgentTask Task)> Runs { get; } = [];
    public List<string> Undos { get; } = [];
    public int RunExit { get; set; }
    public int UndoExit { get; set; }

    public Task<OrgAgentOutcome> RunAsync(string actionId, OrgAgentTask task, CancellationToken ct)
    {
        lock (Runs) Runs.Add((actionId, task));
        return Task.FromResult(new OrgAgentOutcome(RunExit, RunExit == 0 ? "Edited 2 files" : "the model refused", "{\"type\":\"result\"}"));
    }

    public Task<OrgAgentOutcome> UndoAsync(string actionId, CancellationToken ct)
    {
        lock (Undos) Undos.Add(actionId);
        return Task.FromResult(new OrgAgentOutcome(UndoExit, $"undo exit {UndoExit}", ""));
    }
}

/// <summary>
/// The org actions wired with the real run and rollback handlers (as CoreServices wires them), over
/// <see cref="ActionsRig"/>: the journal in the rig's data folder, <c>settings.set</c> journalled here by
/// <see cref="FakeSettings"/>, the calls and yawble-agent played by the test.
/// </summary>
internal sealed class OrgRunRig : IDisposable
{
    public ActionsRig R { get; }
    public FakeSettings Settings { get; } = new();
    public FakeStepCalls Calls { get; }
    public IOrgAgentSteps Agent { get; private set; }
    public OrgUndoJournal Journal { get; private set; } = null!;

    public OrgRunRig(string? setting = OrgActionsSetting.RunAndTell, IOrgAgentSteps? agent = null)
    {
        R = new ActionsRig(setting: setting);
        Calls = new FakeStepCalls(Settings);
        Agent = agent ?? new FakeAgentSteps();
        Wire();
    }

    public FakeAgentSteps FakeAgent => (FakeAgentSteps)Agent;

    private void Wire()
    {
        Journal = new OrgUndoJournal(R.Dir, R.Store);
        var journalled = new Dictionary<string, IJournalledMethod> { ["settings.set"] = Settings };
        R.Client.SetHandler(OrgActionKind.Run, new OrgRunHandler(R.Client, Calls, Journal, Agent, journalled));
        R.Client.SetHandler(OrgActionKind.Rollback, new OrgRollbackHandler(R.Client, Calls, Journal, Agent, journalled));
    }

    /// <summary>The app stops and starts again on the same data folder.</summary>
    public void Restart()
    {
        R.Restart();
        Wire();
        R.Connect();
    }

    public static JsonObject Step(int n, string method, JsonObject? p = null, JsonObject? undo = null, string? summary = null) => new()
    {
        ["n"] = n, ["method"] = method, ["params"] = p ?? new JsonObject(), ["summary"] = summary ?? $"Step {n} summary", ["undo"] = undo,
    };

    public static JsonObject Set(int n, string key, string value) => Step(n, "settings.set", new JsonObject { ["key"] = key, ["value"] = value });

    public static JsonObject UndoStep(int n, JsonObject? undo = null) => new() { ["n"] = n, ["undo"] = undo };

    public JsonObject RunOf(string id, params JsonObject[] steps) => R.Keys.Message(FakeOrgKeys.Bytes(FakeOrgKeys.Draft("run", id, ActionsRig.Org,
        ActionsRig.Instance, "run_Z9y8X7w6V5u4", R.Clock.Now, R.Clock.Now.AddHours(72), R.Keys.Current.Kid, new JsonArray(steps))));

    public JsonObject RollbackOf(string id, string of, params JsonObject[] steps) => R.Keys.Message(FakeOrgKeys.Bytes(FakeOrgKeys.Draft("rollback", id,
        ActionsRig.Org, ActionsRig.Instance, "run_Rb1Rb2Rb3Rb4", R.Clock.Now, R.Clock.Now.AddHours(24), R.Keys.Current.Kid, new JsonArray(steps),
        rollbackOf: new JsonObject { ["run"] = "run_Z9y8X7w6V5u4", ["bundleId"] = of })));

    /// <summary>Sends a bundle and waits until every bundle started has ended.</summary>
    public async Task<JsonObject> SendAsync(JsonObject message, string id)
    {
        await R.Handle(message);
        await R.Client.IdleAsync();
        return R.Result(id);
    }

    public void Dispose() => R.Dispose();
}

/// <summary>
/// A stand-in yawble-agent binary on this computer: it writes its arguments and YAWBLE_INSTANCE_ID to files beside it,
/// prints a stream-json result line for a task, and for <c>undo</c> prints one JSON line and exits with FAKE_UNDO_EXIT.
/// </summary>
internal static class FakeAgentBinary
{
    public static string Make(string dir)
    {
        Directory.CreateDirectory(dir);
        if (OperatingSystem.IsWindows())
        {
            var cmd = Path.Combine(dir, "yawble-agent.cmd");
            File.WriteAllText(cmd, string.Join("\r\n",
                "@echo off",
                "echo %* > \"%~dp0args.txt\"",
                "echo %YAWBLE_INSTANCE_ID% > \"%~dp0instance.txt\"",
                "cd > \"%~dp0cwd.txt\"",
                "if \"%1\"==\"undo\" goto undo",
                "echo {\"type\":\"system\",\"subtype\":\"init\"}",
                "echo {\"type\":\"result\",\"result\":\"Edited 2 files\"}",
                "exit /b %FAKE_RUN_EXIT%",
                ":undo",
                "echo {\"summary\":\"undo said %FAKE_UNDO_EXIT%\"}",
                "exit /b %FAKE_UNDO_EXIT%",
                ""));
            return cmd;
        }
        var sh = Path.Combine(dir, "yawble-agent");
        File.WriteAllText(sh, string.Join("\n",
            "#!/bin/sh",
            "d=$(dirname \"$0\")",
            "echo \"$@\" > \"$d/args.txt\"",
            "echo \"$YAWBLE_INSTANCE_ID\" > \"$d/instance.txt\"",
            "pwd > \"$d/cwd.txt\"",
            "if [ \"$1\" = undo ]; then echo \"{\\\"summary\\\":\\\"undo said $FAKE_UNDO_EXIT\\\"}\"; exit \"$FAKE_UNDO_EXIT\"; fi",
            "echo '{\"type\":\"system\",\"subtype\":\"init\"}'",
            "echo '{\"type\":\"result\",\"result\":\"Edited 2 files\"}'",
            "exit \"$FAKE_RUN_EXIT\"",
            ""));
        File.SetUnixFileMode(sh, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return sh;
    }

    public static string Read(string dir, string file) => File.ReadAllText(Path.Combine(dir, file)).Trim();
}
