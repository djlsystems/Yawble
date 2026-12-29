using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Yawble.Core.Policy;
using Yawble.Core.Scripts;
using Yawble.Core.Tests.Bus;
using Xunit;

namespace Yawble.Core.Tests.Scripts;

/// <summary>
/// The debug helper for real: the person's Node.js runs the module's debug entry on a small script, outside any
/// sandbox, and its helper thread talks to a real <see cref="ScriptBus"/> and <see cref="ScriptDebugSession"/> through
/// an HTTP listener of this test on the loopback (the stand-in for the run's gateway). The test is the person: it
/// waits for each pause and gives the commands. Skipped when no Node.js of the least version is on PATH, and a run that
/// calls the app is skipped where Node.js is refused a loopback connection ("connect EACCES", an agent's sandbox). The scripts
/// touch nothing outside their temporary folder.
/// </summary>
[Trait("Speed", "Slow")]
public sealed class ScriptDebugNodeTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(30);
    private const string Token = "run-token-for-this-test";

    private const string Main = """
        const start = 20;
        import { log } from 'yawble';
        import { double } from './lib/math.js';
        function work(n) {

          const inner = { a: 1, list: [1, 2, 3], text: 'hi' };
          const d = double(n);
          return d + inner.a;
        }
        const result = work(start);
        log('result', result);
        await new Promise((r) => setTimeout(r, 30));
        const broken = undefined;
        broken.field.deep = 1;
        """;

    private const string Math = """
        export function double(x) {
          const y = x * 2;
          return y;
        }
        """;

    private readonly TempDb _db = new();
    private readonly ScriptStore _store;
    private readonly ScriptUse _script;
    private readonly long _team;
    private readonly string _folder = Directory.CreateTempSubdirectory("yawble-debug-node-").FullName;
    private readonly List<Process> _started = [];

    public ScriptDebugNodeTests()
    {
        _store = new ScriptStore(_db.ConnectionString);
        Yawble.Core.Tests.Scripts.ScriptTestKit.OffsetUseIds(_db);
        _team = ScriptTestKit.Team(_db, "ops");
        _script = ScriptTestKit.Enabled(_store, _team, "sorter", "Sorter", "", ScriptTestKit.Member(_db, _team, "Sorter"));
    }

    public void Dispose()
    {
        foreach (var p in _started)
        {
            try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            p.Dispose();
        }
        _db.Dispose();
        try { Directory.Delete(_folder, recursive: true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>The Node.js on PATH; the test is skipped without one of the least version scripts need.</summary>
    private static string Node(bool reachesTheApp = true)
    {
        var folders = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var os = OperatingSystem.IsWindows() ? TargetOs.Windows : OperatingSystem.IsMacOS() ? TargetOs.MacOS : TargetOs.Linux;
        var found = new NodeProgram().Find(os, folders);
        if (found is null) Assert.Skip("Node.js is not on PATH");
        if (found.Version < NodeProgram.Minimum) Assert.Skip($"Node.js {found.Version} on PATH is older than {NodeProgram.Minimum}");
        if (reachesTheApp && LoopbackRefused(found.Path) is { } refusal)
            Assert.Skip($"this computer refuses Node.js a connection to the loopback (an agent's sandbox), so the run cannot reach this test's stand-in gateway: {refusal}");
        return found.Path;
    }

    private static readonly object LoopbackLock = new();
    private static readonly Dictionary<string, string?> LoopbackChecked = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The refusal ("connect EACCES 127.0.0.1:...") when this Node.js may not connect to a listener of this test on the
    /// loopback; null when it connects, or when it fails for any other reason (the test then runs and says why).
    /// </summary>
    private static string? LoopbackRefused(string node)
    {
        lock (LoopbackLock)
        {
            if (LoopbackChecked.TryGetValue(node, out var known)) return known;
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            string? refusal = null;
            try
            {
                var port = ((IPEndPoint)listener.LocalEndpoint).Port;
                var accept = listener.AcceptTcpClientAsync(Ct).AsTask();
                var info = new ProcessStartInfo(node) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
                info.ArgumentList.Add("-e");
                // destroy(), not end(): after end() Node.js stays until this side closes too, which it does only once the probe has ended.
                info.ArgumentList.Add($"require('net').connect({port}, '127.0.0.1').on('connect', function () {{ this.destroy(); }}).on('error', (e) => {{ console.error(e.message); process.exitCode = 1; }});");
                info.Environment.Remove("NODE_OPTIONS");
                using var probe = Process.Start(info)!;
                var error = probe.StandardError.ReadToEndAsync(Ct);
                _ = probe.StandardOutput.ReadToEndAsync(Ct);
                if (!probe.WaitForExit(Soon)) { try { probe.Kill(entireProcessTree: true); } catch (InvalidOperationException) { } }
                var text = error.Wait(Soon) ? error.Result.Trim() : "";
                if (!accept.IsCompletedSuccessfully && text.Contains("connect EACCES 127.0.0.1", StringComparison.Ordinal)) refusal = text;
                if (accept.IsCompletedSuccessfully) accept.Result.Dispose();
            }
            finally { listener.Stop(); }
            LoopbackChecked[node] = refusal;
            return refusal;
        }
    }

    /// <summary>One Debug run of a script in the temporary folder: its session, its bus behind a loopback listener, and its process.</summary>
    private sealed class Run(Process process, ScriptDebugSession session, StringBuilder output, TcpListener listener, CancellationTokenSource stop) : IDisposable
    {
        private readonly Queue<ScriptPause?> _changes = new();
        private readonly SemaphoreSlim _changed = new(0);

        public Process Process => process;
        public ScriptDebugSession Session => session;
        public string Output { get { lock (output) return output.ToString().Replace("\r\n", "\n"); } }
        public List<(ScriptBreakpoint From, int To)> Moved { get; } = [];

        public void Watch()
        {
            session.Changed += s => { lock (_changes) _changes.Enqueue(s.Paused); _changed.Release(); };
            session.Moved += (_, from, to) => { lock (Moved) Moved.Add((from, to)); };
        }

        /// <summary>The next pause of the run (what it says in between, that it went on, is passed over).</summary>
        public async Task<ScriptPause> NextPauseAsync()
        {
            while (true)
            {
                if (!await _changed.WaitAsync(Soon, Ct)) Assert.Fail("the run did not pause; its output so far:\n" + Output);
                ScriptPause? change;
                lock (_changes) change = _changes.Dequeue();
                if (change is not null) return change;
            }
        }

        /// <summary>How many changes of the run (a pause, going on) have come in and not been waited for.</summary>
        public int Unseen { get { lock (_changes) return _changes.Count; } }

        /// <summary>Gives a move and waits for the pause it leads to.</summary>
        public async Task<ScriptPause> MoveAsync(string move)
        {
            await session.CommandAsync(move, null, Ct);
            return await NextPauseAsync();
        }

        public async Task<int> ExitAsync()
        {
            await process.WaitForExitAsync(Ct).WaitAsync(Soon, Ct);
            return process.ExitCode;
        }

        public void Dispose()
        {
            stop.Cancel();
            listener.Stop();
            session.Dispose();
        }
    }

    private Run Start(string node, string main, string? mainText = null, bool debugEnv = true, params ScriptBreakpoint[] breakpoints) =>
        StartIn(_folder, _script, node, main, mainText, debugEnv, breakpoints);

    /// <summary>One Debug run of <paramref name="script"/> in its own run folder.</summary>
    private Run StartIn(string folder, ScriptUse script, string node, string main, string? mainText, bool debugEnv, params ScriptBreakpoint[] breakpoints)
    {
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "main.js"), (mainText ?? Main).ReplaceLineEndings("\n"));
        Directory.CreateDirectory(Path.Combine(folder, "lib"));
        File.WriteAllText(Path.Combine(folder, "lib", "math.js"), Math.ReplaceLineEndings("\n"));
        ScriptLaunch.WriteModule(Path.Combine(folder, "node_modules", "yawble"));

        var runId = _store.StartRun(script.Id, "person", null, null, test: false, working: true, debug: true);
        var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var session = new ScriptDebugSession(runId, script.Id, breakpoints, new FakeWaits(), TimeProvider.System, () => { });
        var bus = new ScriptBus(new ScriptRunContext(runId, script, new JsonObject { ["kind"] = "person" }, [], Test: false), _store, calls: null, new FakeWaits(), stop.Token, session)
            { PollWait = TimeSpan.FromSeconds(2) };
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        _ = Task.Run(() => ServeAsync(listener, bus, stop.Token), stop.Token);

        var info = new ProcessStartInfo(node)
        {
            WorkingDirectory = folder, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true,
        };
        info.ArgumentList.Add(Path.Combine(folder, "node_modules", "yawble", ScriptLaunch.DebugEntry));
        foreach (var name in new[] { "NODE_OPTIONS", "HTTPS_PROXY", "https_proxy", "http_proxy", "ALL_PROXY", "all_proxy", "NO_PROXY", "no_proxy" }) info.Environment.Remove(name);
        info.Environment["HTTP_PROXY"] = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
        info.Environment["YAWBLE_RUN_TOKEN"] = Token;
        info.Environment["YAWBLE_SCRIPT"] = "1";
        info.Environment["YAWBLE_SCRIPT_DATA"] = folder;
        if (debugEnv) (info.Environment["YAWBLE_SCRIPT_DEBUG"], info.Environment["YAWBLE_SCRIPT_MAIN"]) = ("1", main);
        else { info.Environment.Remove("YAWBLE_SCRIPT_DEBUG"); info.Environment.Remove("YAWBLE_SCRIPT_MAIN"); }

        var output = new StringBuilder();
        var process = new Process { StartInfo = info };
        process.OutputDataReceived += (_, e) => { if (e.Data is not null) lock (output) output.Append(e.Data).Append('\n'); };
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) lock (output) output.Append(e.Data).Append('\n'); };
        var run = new Run(process, session, output, listener, stop);
        run.Watch();
        process.Start();
        _started.Add(process);
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return run;
    }

    /// <summary>The run's gateway, as far as the module needs it: each POST's JSON-RPC body goes to the run's bus when it carries the run's token.</summary>
    private static async Task ServeAsync(TcpListener listener, ScriptBus bus, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await listener.AcceptTcpClientAsync(ct); }
            catch (Exception e) when (e is OperationCanceledException or SocketException or ObjectDisposedException) { return; }
            _ = Task.Run(async () =>
            {
                using (client)
                {
                    try
                    {
                        var stream = client.GetStream();
                        var buffer = new List<byte>();
                        var one = new byte[4096];
                        int headerEnd;
                        while ((headerEnd = IndexOfHeaderEnd(buffer)) < 0)
                        {
                            var n = await stream.ReadAsync(one, ct);
                            if (n == 0) return;
                            buffer.AddRange(one.AsSpan(0, n));
                        }
                        var head = Encoding.ASCII.GetString([.. buffer.Take(headerEnd)]);
                        var lines = head.Split("\r\n");
                        var length = int.Parse(lines.First(l => l.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)).Split(':', 2)[1].Trim());
                        var authorized = lines[0].StartsWith("POST http://bus.yawble.internal/mcp ", StringComparison.Ordinal) && lines.Contains($"Authorization: Bearer {Token}");
                        while (buffer.Count < headerEnd + 4 + length)
                        {
                            var n = await stream.ReadAsync(one, ct);
                            if (n == 0) return;
                            buffer.AddRange(one.AsSpan(0, n));
                        }
                        var reply = authorized ? await bus.HandleAsync([.. buffer.Skip(headerEnd + 4).Take(length)], ct) : new Yawble.Core.Gateway.BusReply(401, "{}");
                        var body = Encoding.UTF8.GetBytes(reply.Json ?? "{}");
                        await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {reply.Status} OK\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n"), ct);
                        await stream.WriteAsync(body, ct);
                    }
                    catch (Exception e) when (e is OperationCanceledException or IOException or SocketException or ObjectDisposedException) { }
                }
            }, ct);
        }
    }

    private static int IndexOfHeaderEnd(List<byte> bytes)
    {
        for (var i = 0; i + 3 < bytes.Count; i++)
            if (bytes[i] == 13 && bytes[i + 1] == 10 && bytes[i + 2] == 13 && bytes[i + 3] == 10) return i;
        return -1;
    }

    private static string Name(JsonNode property) => property["name"]!.GetValue<string>();
    private static string Text(JsonNode property) => property["value"]!["text"]!.GetValue<string>();

    [Fact]
    public async Task ADebugRun_StopsAtItsBreakpoints_Steps_ShowsItsValues_PausesOnAnUncaughtError_AndGoesOnToItsEnd()
    {
        var node = Node();
        using var run = Start(node, "main.js", null, true, new ScriptBreakpoint("main.js", 1), new ScriptBreakpoint("main.js", 5), new ScriptBreakpoint("lib/math.js", 2));
        var session = run.Session;

        // The first line of the main file holds a breakpoint: the helper was ready before the file was imported.
        var paused = await run.NextPauseAsync();
        Assert.Equal(("breakpoint", "main.js", 1), (paused.Reason, paused.File, paused.Line));
        Assert.Equal("(top level)", paused.Frames[0].Function);
        Assert.DoesNotContain("result", run.Output);

        // A breakpoint on a line that cannot hold one is where the inspector put it: the next line that can.
        paused = await run.MoveAsync("resume");
        Assert.Equal(("breakpoint", "main.js", 6), (paused.Reason, paused.File, paused.Line));
        Assert.Equal([(new ScriptBreakpoint("main.js", 5), 6)], run.Moved);
        Assert.Equal(["work", "(top level)"], paused.Frames.Where(f => f.Own).Select(f => f.Function));

        // A breakpoint in a file the main file imports.
        paused = await run.MoveAsync("resume");
        Assert.Equal(("breakpoint", "lib/math.js", 2), (paused.Reason, paused.File, paused.Line));
        Assert.Equal([("double", "lib/math.js"), ("work", "main.js"), ("(top level)", "main.js")], paused.Frames.Where(f => f.Own).Select(f => (f.Function, f.File!)));
        Assert.Contains(paused.Frames, f => !f.Own); // Node's own frames are there, marked as not the script's

        // An expression in the selected frame, one that throws, and the frame's variables.
        Assert.Equal("60", (await session.EvaluateAsync(0, "x * 3", Ct))["value"]!["text"]!.GetValue<string>());
        Assert.Equal("20", (await session.EvaluateAsync(1, "n", Ct))["value"]!["text"]!.GetValue<string>()); // the caller's frame
        Assert.StartsWith("ReferenceError: nope is not defined", (await session.EvaluateAsync(0, "nope.x", Ct))["error"]!.GetValue<string>());
        var local = paused.Frames[0].Scopes.First(s => s.Type == "local");
        var variables = (await session.PropertiesAsync(local.Ref, Ct))["properties"]!.AsArray();
        Assert.Equal([("x", "20")], variables.Select(v => (Name(v!), Text(v!))));

        // Step out, back in the caller; step over stays in it; an object opens one level at a time.
        paused = await run.MoveAsync("stepOut");
        Assert.Equal(("step", "main.js", "work"), (paused.Reason, paused.File, paused.Frames[0].Function));
        paused = await run.MoveAsync("stepOver");
        Assert.Equal(("step", "main.js", "work"), (paused.Reason, paused.File, paused.Frames[0].Function));
        variables = (await session.PropertiesAsync(paused.Frames[0].Scopes.First(s => s.Type == "local").Ref, Ct))["properties"]!.AsArray();
        Assert.Equal("40", Text(variables.Single(v => Name(v!) == "d")!));
        var inner = variables.Single(v => Name(v!) == "inner")!["value"]!;
        Assert.Equal(("object", "Object"), (inner["type"]!.GetValue<string>(), inner["text"]!.GetValue<string>()));
        var opened = (await session.PropertiesAsync(inner["ref"]!.GetValue<string>(), Ct))["properties"]!.AsArray();
        Assert.Equal([("a", "1"), ("list", "Array(3)"), ("text", "\"hi\"")], opened.Select(v => (Name(v!), Text(v!))));
        var list = opened.Single(v => Name(v!) == "list")!["value"]!;
        Assert.Equal("array", list["subtype"]!.GetValue<string>());
        Assert.Contains(("1", "2"), (await session.PropertiesAsync(list["ref"]!.GetValue<string>(), Ct))["properties"]!.AsArray().Select(v => (Name(v!), Text(v!))));

        // A breakpoint set while the run goes; step into a call of the Yawble module passes over it (not the script's code).
        session.SetBreakpoints([new ScriptBreakpoint("main.js", 11)]);
        paused = await run.MoveAsync("resume");
        Assert.Equal(("breakpoint", "main.js", 11), (paused.Reason, paused.File, paused.Line));
        paused = await run.MoveAsync("stepInto");
        Assert.Equal(("step", "main.js", "(top level)"), (paused.Reason, paused.File, paused.Frames[0].Function));
        Assert.InRange(paused.Line, 11, 12);

        // An uncaught error pauses at the throw, with the values as they were, before the run fails.
        paused = await run.MoveAsync("resume");
        Assert.Equal(("error", "main.js", 14), (paused.Reason, paused.File, paused.Line));
        Assert.StartsWith("TypeError: Cannot read properties of undefined (reading 'field')", paused.Error);
        Assert.DoesNotContain("TypeError", run.Output); // not failed yet
        Assert.Equal("61", (await session.EvaluateAsync(0, "start + result", Ct))["value"]!["text"]!.GetValue<string>());
        var atThrow = (await session.PropertiesAsync(paused.Frames[0].Scopes[0].Ref, Ct))["properties"]!.AsArray();
        Assert.Equal("undefined", Text(atThrow.Single(v => Name(v!) == "broken")!));
        Assert.Equal("41", Text(atThrow.Single(v => Name(v!) == "result")!));

        // Continue: the run fails as it would have, and ends at once.
        await session.CommandAsync("resume", null, Ct);
        Assert.Equal(1, await run.ExitAsync());
        Assert.Contains("TypeError: Cannot read properties of undefined (reading 'field')", run.Output);
        Assert.Contains("main.js:14", run.Output);
        Assert.Contains("result 41\n", run.Output);
        Assert.DoesNotContain("debugger", run.Output, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task TwoDebugRunsAtOnce_EachStopsAtItsOwnBreakpoint_SteppingOneLeavesTheOtherWhereItIs_AndBothRunToTheirEnd()
    {
        var node = Node();
        var other = ScriptTestKit.Enabled(_store, _team, "counter", "Counter", "", ScriptTestKit.Member(_db, _team, "Counter"));
        const string first = """
            let a = 1;
            a = a + 1;
            a = a + 1;
            console.log('a is', a);
            """;
        const string second = """
            let b = 10;
            b = b * 2;
            b = b * 2;
            console.log('b is', b);
            """;
        using var one = StartIn(Path.Combine(_folder, "one"), _script, node, "main.js", first, true, new ScriptBreakpoint("main.js", 2));
        using var two = StartIn(Path.Combine(_folder, "two"), other, node, "main.js", second, true, new ScriptBreakpoint("main.js", 3));

        // Each stops at its own breakpoint, with its own values.
        var pausedOne = await one.NextPauseAsync();
        var pausedTwo = await two.NextPauseAsync();
        Assert.Equal(("breakpoint", "main.js", 2), (pausedOne.Reason, pausedOne.File, pausedOne.Line));
        Assert.Equal(("breakpoint", "main.js", 3), (pausedTwo.Reason, pausedTwo.File, pausedTwo.Line));
        Assert.Equal("1", (await one.Session.EvaluateAsync(0, "a", Ct))["value"]!["text"]!.GetValue<string>());
        Assert.Equal("20", (await two.Session.EvaluateAsync(0, "b", Ct))["value"]!["text"]!.GetValue<string>());

        // Stepping the first twice leaves the second where it is: still paused at its line, its value unchanged.
        pausedOne = await one.MoveAsync("stepOver");
        Assert.Equal(("step", 3), (pausedOne.Reason, pausedOne.Line));
        pausedOne = await one.MoveAsync("stepOver");
        Assert.Equal(("step", 4), (pausedOne.Reason, pausedOne.Line));
        Assert.Equal("3", (await one.Session.EvaluateAsync(0, "a", Ct))["value"]!["text"]!.GetValue<string>());
        Assert.Equal(0, two.Unseen);
        Assert.Equal(("breakpoint", 3), (two.Session.Paused!.Reason, two.Session.Paused.Line));
        Assert.Equal("20", (await two.Session.EvaluateAsync(0, "b", Ct))["value"]!["text"]!.GetValue<string>());
        Assert.False(two.Process.HasExited);

        // Stepping the second leaves the first where it is.
        pausedTwo = await two.MoveAsync("stepOver");
        Assert.Equal(("step", 4), (pausedTwo.Reason, pausedTwo.Line));
        Assert.Equal("40", (await two.Session.EvaluateAsync(0, "b", Ct))["value"]!["text"]!.GetValue<string>());
        Assert.Equal(0, one.Unseen);
        Assert.Equal(("step", 4), (one.Session.Paused!.Reason, one.Session.Paused.Line));
        Assert.Equal("3", (await one.Session.EvaluateAsync(0, "a", Ct))["value"]!["text"]!.GetValue<string>());
        Assert.Equal("", one.Output);
        Assert.Equal("", two.Output);

        // Both run to their end, each with its own output.
        await two.Session.CommandAsync("resume", null, Ct);
        Assert.Equal(0, await two.ExitAsync());
        Assert.False(one.Process.HasExited);
        await one.Session.CommandAsync("resume", null, Ct);
        Assert.Equal(0, await one.ExitAsync());
        Assert.Equal("a is 3\n", one.Output);
        Assert.Equal("b is 40\n", two.Output);
    }

    [Fact]
    public async Task ADebugRunWithNothingToStopAt_RunsToItsEnd_AndAnErrorTheScriptCatchesIsNotShown()
    {
        var node = Node();
        const string script = """
            import { log, trigger } from 'yawble';
            async function risky() { await null; throw new Error('handled later'); }
            try { null.field; } catch { log('caught one'); }
            await risky().catch(() => log('caught two'));
            try { await risky(); } catch { log('caught three'); }
            log('done', trigger.kind, process.argv[1].endsWith('main.js'));
            """;
        using var run = Start(node, "main.js", script);
        Assert.Equal(0, await run.ExitAsync());
        Assert.Equal("caught one\ncaught two\ncaught three\ndone person true\n", run.Output);
        Assert.Null(run.Session.Paused);
    }

    [Fact]
    public async Task APausedRun_CanBeStopped_AndAStatementThatSaysDebuggerPauses()
    {
        var node = Node();
        using var run = Start(node, "main.js", "const kept = 5;\ndebugger;\nconsole.log('went on');\n");
        var paused = await run.NextPauseAsync();
        Assert.Equal(("debugger", "main.js", 2), (paused.Reason, paused.File, paused.Line));
        Assert.Equal("5", (await run.Session.EvaluateAsync(0, "kept", Ct))["value"]!["text"]!.GetValue<string>());

        // Stop while paused: the process is ended from outside, as the sandbox ends it, and goes at once.
        run.Process.Kill(entireProcessTree: true);
        await run.ExitAsync();
        Assert.DoesNotContain("went on", run.Output);
    }

    [Fact]
    public async Task AStepOverACallThatCatchesItsOwnError_LandsOnTheNextLine_AndAStepIntoConsoleLogStaysInTheScript()
    {
        var node = Node();
        const string script = """
            function safe() { try { JSON.parse('{bad'); } catch { return 1; } }
            const a = safe();
            const b = a + 1;
            console.log('b is', b);
            const c = b + 1;
            """;
        using var run = Start(node, "main.js", script, true, new ScriptBreakpoint("main.js", 2));
        var paused = await run.NextPauseAsync();
        Assert.Equal(("breakpoint", 2), (paused.Reason, paused.Line));
        // The error inside safe() is the script's own business: the step goes over the call, and is still a step.
        paused = await run.MoveAsync("stepOver");
        Assert.Equal(("step", "main.js", 3, "(top level)"), (paused.Reason, paused.File, paused.Line, paused.Frames[0].Function));
        paused = await run.MoveAsync("stepOver");
        Assert.Equal(("step", 4), (paused.Reason, paused.Line));
        // Step into console.log: Node's own code is passed over, and the pause is in the script.
        paused = await run.MoveAsync("stepInto");
        Assert.Equal(("step", "main.js", true), (paused.Reason, paused.File, paused.Frames[0].Own));
        Assert.InRange(paused.Line, 4, 5);
        await run.Session.CommandAsync("resume", null, Ct);
        Assert.Equal(0, await run.ExitAsync());
        Assert.Equal("b is 2\n", run.Output);
    }

    [Fact]
    public async Task TheDebugEntry_RefusesToRunTheScriptWithoutBreakpoints_WhenItWasNotStartedAsADebugRun()
    {
        var node = Node(reachesTheApp: false); // refused before it calls the app: runs where the loopback is refused too
        using var run = Start(node, "main.js", "console.log('ran anyway');\n", debugEnv: false);
        Assert.Equal(1, await run.ExitAsync());
        Assert.Contains("this Debug run cannot hold breakpoints: it was not started as a Debug run", run.Output);
        Assert.DoesNotContain("ran anyway", run.Output);
    }
}
