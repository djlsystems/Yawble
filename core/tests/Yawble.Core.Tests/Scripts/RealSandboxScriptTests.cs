using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Yawble.Core.Launch;
using Yawble.Core.Policy;
using Yawble.Core.Sandboxing;
using Yawble.Core.Scripts;
using Yawble.Core.Tests.Guardrail;
using Yawble.Core.Tests.Launch;
using Xunit;

namespace Yawble.Core.Tests.Scripts;

/// <summary>
/// A script run for real: the person's Node.js in a member's REAL sandbox, importing the Yawble module and calling the
/// app through the run's real gateway (its trigger, a saved value, its result), with its output arriving as it prints.
/// Off unless YAWBLE_REAL_SCRIPT=1: it starts a sandbox and Node.js on this computer.
/// </summary>
[Collection(RealSandboxGuardrailCollection.Name)]
[Trait("Speed", "Slow")]
public class RealSandboxScriptTests(ITestOutputHelper output)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Main = """
        import { trigger, settings, saved, log, output, test, folders } from 'yawble';
        import { writeFileSync, readFileSync } from 'node:fs';
        import { join } from 'node:path';
        import { helper } from './lib/helper.js';

        log('started by', trigger.kind, 'with', trigger.added.length, 'file');
        log('threshold', settings.threshold, 'test', test);
        const runs = saved.get('runs', 0) + 1;
        await saved.set('runs', runs);
        writeFileSync(join(folders.data, 'note.txt'), helper('written by the script'));
        log(readFileSync(join(folders.data, 'note.txt'), 'utf8'));
        await output({ runs, node: process.versions.node.split('.')[0] });
        try { await fetch('https://example.com/'); log('fetch: reached a host that is not allowed'); }
        catch (e) { log('fetch: refused'); }
        """;

    [Fact]
    public async Task AScriptRunsUnderNodeInAMembersSandbox_AndReachesTheAppThroughItsGateway()
    {
        if (Environment.GetEnvironmentVariable("YAWBLE_REAL_SCRIPT") != "1") Assert.Skip("a real script run in the sandbox: set YAWBLE_REAL_SCRIPT=1");
        RealSandboxHost.SkipUnlessAvailable();
        await using var kit = GuardrailKit.Create(realHome: Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            clis: Yawble.Core.Agents.CliDetectorRegistry.ForThisHost(), realGateway: true);

        long team, member;
        using (var c = new SqliteConnection(kit.ConnectionString))
        {
            c.Open();
            long One(string sql) { using var cmd = c.CreateCommand(); cmd.CommandText = sql; return (long)cmd.ExecuteScalar()!; }
            team = One("INSERT INTO teams (name, created_at) VALUES ('scripts', '2026-11-28T00:00:00Z') RETURNING id;");
            member = One($"INSERT INTO members (team_id, name, role, created_at) VALUES ({team}, 'logger', 'member', '2026-11-28T00:00:00Z') RETURNING id;");
        }
        var store = new ScriptStore(kit.ConnectionString);
        var script = ScriptTestKit.Enabled(store, team, "logger", "Logger", "", member);
        var runId = store.StartRun(script.Id, "person", null, null, test: false, working: true);

        var exported = Directory.CreateTempSubdirectory("yawble-real-script-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(exported, "main.js"), Main);
            Directory.CreateDirectory(Path.Combine(exported, "lib"));
            File.WriteAllText(Path.Combine(exported, "lib", "helper.js"), "export const helper = (s) => s.toUpperCase();\n");

            var printed = new StringBuilder();
            var launch = new ScriptLaunch(exported, "main.js", new NodeProgram(), bytes => { lock (printed) printed.Append(Encoding.UTF8.GetString(bytes.Span)); });
            var context = new ScriptRunContext(runId, script, new JsonObject { ["kind"] = "folder", ["added"] = new JsonArray("a.jpg") }, new JsonObject { ["threshold"] = 0.6 }, Test: false);
            var bus = new ScriptBus(context, store, calls: null, new FakeWaits(), Ct);
            var host = kit.Host with { ToolFoldersNow = () => HostTools.Detect(kit.Host.AppDataRoot) };
            var launcher = new SandboxLauncher(host, new SqliteMemberDirectory(kit.ConnectionString),
                new PolicyStore(kit.ConnectionString, canonicalize: HostPathCanonicalizer.Canonicalize), new FakeCredentialModes(),
                new GatewayRunFactory(kit.Gateways), RealSandboxHost.Backend(), new RunRecordStore(kit.ConnectionString), new RunRegistry());

            var outcome = await launcher.RunAsync(new LaunchRequest("scripts", "logger", RunKind.Headless, "script", null, Probe: launch, Tools: bus), Ct);
            launch.CleanUp();

            var text = printed.ToString().Replace("\r\n", "\n");
            output.WriteLine($"end {outcome.End} {outcome.Reason} exit {outcome.Exit?.ExitCode}\n{text}");
            RealSandbox.Report($"a script in the sandbox: end {outcome.End} {outcome.Reason}\n{text}");
            Assert.Equal(RunEnd.Completed, outcome.End);
            Assert.Contains("started by folder with 1 file\n", text);
            Assert.Contains("threshold 0.6 test false\n", text);
            Assert.Contains("WRITTEN BY THE SCRIPT\n", text);
            Assert.Contains("fetch: refused\n", text); // no host is on the allow list
            Assert.Equal(1, store.SavedAll(script.Id, test: false)["runs"]!.GetValue<int>());
            var result = store.Run(runId)!.Result!;
            Assert.Equal(1, result["runs"]!.GetValue<int>());
            Assert.True(int.Parse(result["node"]!.GetValue<string>()) >= NodeProgram.Minimum.Major);
            Assert.False(Directory.Exists(launch.RunFolder));
        }
        finally
        {
            try { Directory.Delete(exported, recursive: true); } catch (IOException) { }
        }
    }

    private const string DebugMain = """
        import { log, output } from 'yawble';
        import { helper } from './lib/helper.js';
        const count = 3;
        const shout = helper('paused here');
        log(shout, count);
        await output({ count });
        """;

    /// <summary>
    /// A Debug run in the sandbox: the helper thread inside the run's own process reaches the app through the run's real
    /// gateway, stops at a breakpoint in the main file and in a file it imports, answers an expression, and goes on.
    /// Nothing but the command line and two variables differs from any other run: no port, no inspect option.
    /// </summary>
    [Fact]
    public async Task ADebugRunInAMembersSandbox_StopsAtItsBreakpoints_AndGoesOnWhenTold()
    {
        if (Environment.GetEnvironmentVariable("YAWBLE_REAL_SCRIPT") != "1") Assert.Skip("a real script run in the sandbox: set YAWBLE_REAL_SCRIPT=1");
        RealSandboxHost.SkipUnlessAvailable();
        await using var kit = GuardrailKit.Create(realHome: Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            clis: Yawble.Core.Agents.CliDetectorRegistry.ForThisHost(), realGateway: true);

        long team, member;
        using (var c = new SqliteConnection(kit.ConnectionString))
        {
            c.Open();
            long One(string sql) { using var cmd = c.CreateCommand(); cmd.CommandText = sql; return (long)cmd.ExecuteScalar()!; }
            team = One("INSERT INTO teams (name, created_at) VALUES ('scripts', '2026-11-28T00:00:00Z') RETURNING id;");
            member = One($"INSERT INTO members (team_id, name, role, created_at) VALUES ({team}, 'logger', 'member', '2026-11-28T00:00:00Z') RETURNING id;");
        }
        var store = new ScriptStore(kit.ConnectionString);
        var script = ScriptTestKit.Enabled(store, team, "logger", "Logger", "", member);
        var runId = store.StartRun(script.Id, "person", null, null, test: false, working: true, debug: true);

        var exported = Directory.CreateTempSubdirectory("yawble-real-script-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(exported, "main.js"), DebugMain.ReplaceLineEndings("\n"));
            Directory.CreateDirectory(Path.Combine(exported, "lib"));
            File.WriteAllText(Path.Combine(exported, "lib", "helper.js"), "export const helper = (s) => {\n  return s.toUpperCase();\n};\n");

            var printed = new StringBuilder();
            var launch = new ScriptLaunch(exported, "main.js", new NodeProgram(), bytes => { lock (printed) printed.Append(Encoding.UTF8.GetString(bytes.Span)); }, debug: true);
            var context = new ScriptRunContext(runId, script, new JsonObject { ["kind"] = "person" }, [], Test: false);
            using var session = new ScriptDebugSession(runId, script.Id, [new ScriptBreakpoint("main.js", 5), new ScriptBreakpoint("lib/helper.js", 2)],
                new FakeWaits(), TimeProvider.System, () => { });
            var bus = new ScriptBus(context, store, calls: null, new FakeWaits(), Ct, session);
            var host = kit.Host with { ToolFoldersNow = () => HostTools.Detect(kit.Host.AppDataRoot) };
            var launcher = new SandboxLauncher(host, new SqliteMemberDirectory(kit.ConnectionString),
                new PolicyStore(kit.ConnectionString, canonicalize: HostPathCanonicalizer.Canonicalize), new FakeCredentialModes(),
                new GatewayRunFactory(kit.Gateways), RealSandboxHost.Backend(), new RunRecordStore(kit.ConnectionString), new RunRegistry());

            // The person: at each pause, note the place and a value, then Continue.
            var pauses = new List<string>();
            var waiting = new SemaphoreSlim(0);
            session.Changed += s => { if (s.Paused is not null) waiting.Release(); };
            var person = Task.Run(async () =>
            {
                for (var i = 0; i < 2; i++)
                {
                    if (!await waiting.WaitAsync(TimeSpan.FromMinutes(2), Ct)) return;
                    var paused = session.Paused!;
                    var value = await session.EvaluateAsync(0, i == 0 ? "s" : "count + 1", Ct);
                    lock (pauses) pauses.Add($"{paused.Reason} {paused.File}:{paused.Line} {value["value"]?["text"]}");
                    await session.CommandAsync("resume", null, Ct);
                }
            }, Ct);

            var outcome = await launcher.RunAsync(new LaunchRequest("scripts", "logger", RunKind.Headless, "script", null, Probe: launch, Tools: bus), Ct);
            launch.CleanUp();
            await person.WaitAsync(TimeSpan.FromSeconds(30), Ct);

            var text = printed.ToString().Replace("\r\n", "\n");
            output.WriteLine($"end {outcome.End} {outcome.Reason} exit {outcome.Exit?.ExitCode}\n{string.Join("\n", pauses)}\n{text}");
            RealSandbox.Report($"a Debug run in the sandbox: end {outcome.End} {outcome.Reason}\n{string.Join("\n", pauses)}\n{text}");
            Assert.Equal(RunEnd.Completed, outcome.End);
            Assert.Equal(["breakpoint lib/helper.js:2 \"paused here\"", "breakpoint main.js:5 4"], pauses);
            Assert.Contains("PAUSED HERE 3\n", text);
            Assert.Equal(3, store.Run(runId)!.Result!["count"]!.GetValue<int>());
        }
        finally
        {
            try { Directory.Delete(exported, recursive: true); } catch (IOException) { }
        }
    }
}
