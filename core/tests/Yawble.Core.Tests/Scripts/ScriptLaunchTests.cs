using System.Text;
using System.Text.Json.Nodes;
using Yawble.Core.Launch;
using Yawble.Core.Policy;
using Yawble.Core.Sandboxing;
using Yawble.Core.Scripts;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Launch;
using Xunit;

namespace Yawble.Core.Tests.Scripts;

/// <summary>
/// A script run as a launch: the member's own launch with the command line swapped for node on a copy of the script,
/// the Yawble module beside it, no agent wall-clock limit, and its output as it arrives. A scripted backend and a fake
/// Node.js only: nothing is started.
/// </summary>
public sealed class ScriptLaunchTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly string _exported = Directory.CreateTempSubdirectory("yawble-script-export-").FullName;

    public ScriptLaunchTests()
    {
        File.WriteAllText(Path.Combine(_exported, "main.js"), "import { log } from 'yawble';\n");
        Directory.CreateDirectory(Path.Combine(_exported, "lib"));
        File.WriteAllText(Path.Combine(_exported, "lib", "pipes.js"), "export {};\n");
    }

    public void Dispose()
    {
        try { Directory.Delete(_exported, true); } catch (IOException) { }
    }

    private static LaunchRequest Request(ScriptLaunch launch) => new("alpha", "dev1", RunKind.Headless, "script", null, Probe: launch);

    private static string[] Env(JsonObject request) => [.. request["process"]!["env"]!.AsArray().Select(e => e!.GetValue<string>())];

    [Fact]
    public async Task TheRequestRunsNodeOnACopyOfTheScript_WithTheModuleBesideIt_AndTheMembersOwnLaunchOtherwise()
    {
        await using var kit = await LaunchKit.StartAsync();
        var node = new FakeNode(@"C:\Program Files\nodejs\node.exe", new Version(22, 11, 0));
        var launch = new ScriptLaunch(_exported, "main.js", node, _ => { });
        JsonObject? seen = null;
        var filesDuringRun = new List<bool>();
        kit.Backend.Script = (request, process) =>
        {
            seen = request;
            var folder = launch.RunFolder!;
            filesDuringRun.AddRange([File.Exists(Path.Combine(folder, "main.js")), File.Exists(Path.Combine(folder, "lib", "pipes.js")),
                File.Exists(Path.Combine(folder, "node_modules", "yawble", "index.js")), File.Exists(Path.Combine(folder, "node_modules", "yawble", "package.json"))]);
            process.Exit(0);
            return Task.CompletedTask;
        };

        var outcome = await kit.Launcher.RunAsync(Request(launch), Ct);

        Assert.Equal(RunEnd.Completed, outcome.End);
        Assert.Equal([true, true, true, true], filesDuringRun);
        var layout = kit.Layout("dev1", AgentCli.Claude);
        Assert.Equal(Path.Combine(layout.Workspace, ScriptLaunch.RunFolderName, outcome.RunKey), launch.RunFolder);
        Assert.Equal(outcome.RunKey, launch.RunKey);
        var process = seen!["process"]!;
        Assert.Equal(CommandLine.Join(layout.Os, [node.Path, Path.Combine(launch.RunFolder!, "main.js")]), process["commandLine"]!.GetValue<string>());
        // The sandbox reads its limit as 32-bit milliseconds: 30 days and a minute fit.
        Assert.Equal((long)(ScriptLaunch.Longest + TimeSpan.FromMinutes(1)).TotalMilliseconds, process["timeout"]!.GetValue<long>());
        Assert.True(process["timeout"]!.GetValue<long>() <= uint.MaxValue);
        Assert.Contains("YAWBLE_SCRIPT=1", Env(seen));
        Assert.Contains("YAWBLE_SCRIPT_DATA=" + Path.Combine(layout.Workspace, "data"), Env(seen));
        Assert.Contains(Env(seen), e => e.StartsWith("YAWBLE_RUN_TOKEN=", StringComparison.Ordinal));

        // Everything but the command line, the timeout and the two variables is the member's own compiled request.
        JsonObject? agent = null;
        kit.Backend.Script = (request, p) => { agent = request; p.Exit(0); return Task.CompletedTask; };
        await kit.Launcher.RunAsync(new LaunchRequest("alpha", "dev1", RunKind.Headless, "hi", null), Ct);
        Assert.Equal(agent!["process"]!["cwd"]!.GetValue<string>(), process["cwd"]!.GetValue<string>());
        static string Without(JsonObject r)
        {
            var copy = (JsonObject)r.DeepClone();
            copy.Remove("process");
            return copy.ToJsonString().Replace("\\\\", "\\");
        }
        // The run token and the gateway's port differ per launch; the grants do not.
        Assert.Equal(Scrub(Without(agent), agent), Scrub(Without(seen), seen));

        launch.CleanUp();
        Assert.False(Directory.Exists(launch.RunFolder));
    }

    /// <summary>A request's text with its own run token, run key, gateway port and (on macOS) the run's own temp folder taken out.</summary>
    private static string Scrub(string text, JsonObject request)
    {
        var token = Env(request).First(e => e.StartsWith("YAWBLE_RUN_TOKEN=", StringComparison.Ordinal))["YAWBLE_RUN_TOKEN=".Length..];
        text = text.Replace(token, "<token>");
        return System.Text.RegularExpressions.Regex.Replace(text, @"127\.0\.0\.1:\d+|""port"":\d+|r-[0-9a-f]{24}|yr-[0-9a-f]{8}", "<run>");
    }

    [Fact]
    public async Task WithoutNode_OrWithAnOldOne_TheLaunchEndsStartFailedWithTheReason_AndNothingIsSpawned()
    {
        await using var kit = await LaunchKit.StartAsync();
        var missing = await kit.Launcher.RunAsync(Request(new ScriptLaunch(_exported, "main.js", new FakeNode(null, null), _ => { })), Ct);
        Assert.Equal((RunEnd.StartFailed, NodeProgram.MissingMessage), (missing.End, missing.Reason));

        var old = await kit.Launcher.RunAsync(Request(new ScriptLaunch(_exported, "main.js", new FakeNode("/usr/bin/node", new Version(18, 20, 1)), _ => { })), Ct);
        Assert.Equal(RunEnd.StartFailed, old.End);
        Assert.Contains("this computer has 18.20.1", old.Reason);

        var noMain = await kit.Launcher.RunAsync(Request(new ScriptLaunch(_exported, "start.js", new FakeNode("/usr/bin/node", new Version(22, 0)), _ => { })), Ct);
        Assert.Equal((RunEnd.StartFailed, "the script's main file start.js is not there"), (noMain.End, noMain.Reason));
        Assert.Empty(kit.Backend.Requests);
    }

    [Fact]
    public async Task ANode20FromAMacsUsrLocalBin_IsRefusedWithTheTooOldMessage()
    {
        await using var kit = await LaunchKit.StartAsync();
        var node = new NodeProgram(p => p == "/usr/local/bin/node", _ => new Version(20, 18, 1));
        var found = node.Find(TargetOs.MacOS, []); // macOS: the system folders every run reads are searched too
        var old = await kit.Launcher.RunAsync(Request(new ScriptLaunch(_exported, "main.js", new FakeNode(found!.Path, found.Version), _ => { })), Ct);
        Assert.Equal((RunEnd.StartFailed, NodeProgram.TooOldMessage(new Version(20, 18, 1))), (old.End, old.Reason));
        Assert.Empty(kit.Backend.Requests);
    }

    [Fact]
    public async Task AScriptRunIsNotCutAtTheMembersWallClockLimit()
    {
        // The member's limit is 60 s; the script goes on for longer (150 s of run time, on a clock the test moves).
        var clock = new SteppedTimeProvider();
        await using var kit = await LaunchKit.StartAsync(wallSec: 60, idleSec: 3600, timeProvider: clock);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        kit.Backend.Script = async (_, process) => { await finish.Task; process.Exit(0); };
        var script = kit.Launcher.RunAsync(Request(new ScriptLaunch(_exported, "main.js", new FakeNode("/usr/bin/node", new Version(22, 0)), _ => { })), Ct);
        await Wait.UntilAsync(() => kit.Backend.Spawned.Count == 1, "the script run started");
        await clock.PolledAfterAsync(20); // past the launcher's own few reads: the supervisor has begun and is polling
        clock.Advance(TimeSpan.FromSeconds(150));
        await clock.PolledAfterAsync();
        Assert.False(script.IsCompleted);
        finish.SetResult();
        var outcome = await script;
        Assert.Equal(RunEnd.Completed, outcome.End);

        // An agent's run at the same limit is cut.
        kit.Backend.Script = async (_, process) => { await Task.Delay(Timeout.Infinite, Ct); process.Exit(0); };
        var agent = kit.Launcher.RunAsync(new LaunchRequest("alpha", "dev1", RunKind.Headless, "hi", null), Ct);
        await Wait.UntilAsync(() => kit.Backend.Spawned.Count == 2, "the agent run started");
        await clock.PolledAfterAsync(20); // past the launcher's own few reads: the supervisor has begun and is polling
        clock.Advance(TimeSpan.FromSeconds(150));
        Assert.Equal(RunEnd.Timeout, (await agent).End);
    }

    [Fact]
    public async Task TheRunsOutputArrivesAtTheSink()
    {
        await using var kit = await LaunchKit.StartAsync();
        var text = new StringBuilder();
        kit.Backend.Stdout = "checking 3 files\ndone\n";
        kit.Backend.Script = async (_, process) => { await Task.Delay(100, Ct); process.Exit(0); };
        var launch = new ScriptLaunch(_exported, "main.js", new FakeNode("/usr/bin/node", new Version(22, 0)),
            bytes => { lock (text) text.Append(Encoding.UTF8.GetString(bytes.Span)); });
        var outcome = await kit.Launcher.RunAsync(Request(launch), Ct);
        Assert.Equal(RunEnd.Completed, outcome.End);
        Assert.Equal("checking 3 files\ndone\n", text.ToString());
    }

    [Fact]
    public void NodeVersionsAreRead() =>
        Assert.Equal([new Version(22, 11, 0), new Version(24, 0, 1), null], new[] { "v22.11.0\n", "24.0.1", "not node" }.Select(NodeProgram.Parse));
}

/// <summary>A Node.js that is "installed" at a path with a version, or (null) not installed.</summary>
internal sealed class FakeNode(string? path, Version? version) : INodeProgram
{
    public string Path => path!;
    public NodeFound? Find(TargetOs os, IReadOnlyList<string> toolFolders) => path is null ? null : new NodeFound(path, version!);
}
