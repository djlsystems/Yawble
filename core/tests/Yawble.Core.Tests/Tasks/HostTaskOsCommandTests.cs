using System.Text.Json.Nodes;
using Yawble.Core.Provenance;
using Yawble.Core.Tasks;
using Xunit;

namespace Yawble.Core.Tests.Tasks;

/// <summary>
/// Host tasks with a different command on some systems: one default command plus optional windows, linux and macos commands.
/// The approval hash covers all of them, a task with one command keeps the hash it was approved at, and a computer the task has
/// no command for says "not set up for &lt;system&gt;" instead of failing. Fake commands only: the test program's stand-in.
/// </summary>
[Trait("Speed", "Slow")]
public class HostTaskOsCommandTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Other => HostOs.Current == HostOs.Windows ? HostOs.Linux : HostOs.Windows;

    private static OsCommand Fake(string program, params string[] args) => new(program, args);

    private static HostTaskDef WithOs(HostTaskDef d, params (string Os, OsCommand Command)[] commands) =>
        d with { OsCommands = commands.ToDictionary(c => c.Os, c => c.Command) };

    [Fact]
    public void ATaskWithOneCommandKeepsTheHashItWasApprovedAt()
    {
        var d = HostTaskDef.Make("build", "fake-tool", ["one", "two"], envNames: ["B", "A"], watch: ["w.txt"]);
        var (json, hash) = TaskPinning.Definition(7, d, "/x/fake-tool");
        // The definition as it was written before commands per system existed: no os_commands key at all.
        Assert.DoesNotContain("os_commands", json);
        var node = JsonNode.Parse(json)!.AsObject();
        Assert.Equal(["version", "team", "repo", "program", "args", "workdir", "timeout_s", "env_names", "watch", "pin_mode"], node.Select(kv => kv.Key).ToArray());
        Assert.Equal(TaskPinning.Sha256(json), hash);
        // An empty set is the same single command.
        Assert.Equal(hash, TaskPinning.Definition(7, d with { OsCommands = new Dictionary<string, OsCommand>() }, "/x/fake-tool").Hash);
    }

    [Fact]
    public void TheHashCoversEverySystemsCommand_InAnyOrder()
    {
        var d = HostTaskDef.Make("build", "fake-tool", ["one"]);
        string H(HostTaskDef x) => TaskPinning.Definition(7, x, "/x/fake-tool").Hash;
        var one = H(d);
        var withBoth = WithOs(d, (HostOs.Windows, Fake("fake.cmd", "a")), (HostOs.Linux, Fake("fake.sh", "b")));
        Assert.NotEqual(one, H(withBoth));
        Assert.Equal(H(withBoth), H(WithOs(d, (HostOs.Linux, Fake("fake.sh", "b")), (HostOs.Windows, Fake("fake.cmd", "a")))));
        // A change to either system's program or arguments, or a system added, asks again, even for the system this computer is not.
        Assert.NotEqual(H(withBoth), H(WithOs(d, (HostOs.Windows, Fake("fake.cmd", "a")), (HostOs.Linux, Fake("fake2.sh", "b")))));
        Assert.NotEqual(H(withBoth), H(WithOs(d, (HostOs.Windows, Fake("fake.cmd", "a2")), (HostOs.Linux, Fake("fake.sh", "b")))));
        Assert.NotEqual(H(withBoth), H(WithOs(d, (HostOs.Windows, Fake("fake.cmd", "a")), (HostOs.Linux, Fake("fake.sh", "b")), (HostOs.MacOs, Fake("m")))));
    }

    [Fact]
    public void ForOsPicksTheSystemsCommand_ElseTheDefault_ElseNothing()
    {
        var d = HostTaskDef.Make("build", "default-tool", ["d"]);
        Assert.Same(d, d.ForOs(HostOs.Linux));
        var some = WithOs(d, (HostOs.Linux, Fake("linux-tool", "l")));
        Assert.Equal("linux-tool", some.ForOs(HostOs.Linux)!.Program);
        Assert.Equal(["l"], some.ForOs(HostOs.Linux)!.Args);
        Assert.Equal("default-tool", some.ForOs(HostOs.Windows)!.Program);
        var noDefault = some with { Program = "", Args = [] };
        Assert.Null(noDefault.ForOs(HostOs.MacOs));
        Assert.Equal("linux-tool", noDefault.ForOs(HostOs.Linux)!.Program);
    }

    [Fact]
    public void ValidationRefusesAnUnknownSystem_ABlankProgram_ANoCommandAtAll_AndAnInlineShellOnOneSystem()
    {
        var d = HostTaskDef.Make("build", "fake-tool", ["one"]);
        HostTaskRules.Validate(WithOs(d, (HostOs.MacOs, Fake("mac-tool"))));
        HostTaskRules.Validate(WithOs(d with { Program = "", Args = [] }, (HostOs.Windows, Fake("win-tool"))));
        Assert.Contains("not a system", Assert.Throws<ArgumentException>(() => HostTaskRules.Validate(WithOs(d, ("beos", Fake("x"))))).Message);
        Assert.Contains("which program on Linux", Assert.Throws<ArgumentException>(() => HostTaskRules.Validate(WithOs(d, (HostOs.Linux, Fake(" "))))).Message);
        Assert.Contains("which program", Assert.Throws<ArgumentException>(() => HostTaskRules.Validate(d with { Program = "", Args = [] })).Message);
        var shell = Assert.Throws<ArgumentException>(() => HostTaskRules.Validate(WithOs(d, (HostOs.Linux, Fake("bash", "-c", "x")))));
        Assert.StartsWith("on Linux: ", shell.Message);
        Assert.Contains("inline command", shell.Message);
        Assert.Contains("on Windows: ", Assert.Throws<ArgumentException>(() => HostTaskRules.Validate(WithOs(d, (HostOs.Windows, Fake("fake", "a\nb"))))).Message);
    }

    [Fact]
    public async Task TheCommandsSurviveTheStore_AndATaskSavedWithoutAnyHasNone()
    {
        using var f = new TaskFixture();
        await f.SaveAsync(f.Def("plain"));
        Assert.Empty(f.Svc.Store.Task(f.TeamId, "plain")!.Def.OsCommands);
        var saved = await f.SaveAsync(WithOs(f.Def("multi"), (HostOs.Linux, Fake("fake-l", "x y", "z")), (HostOs.MacOs, Fake("fake-m"))));
        var back = f.Svc.Store.Task(f.TeamId, "multi")!.Def;
        Assert.Equal(["linux", "macos"], back.OsCommands.Keys.Order().ToArray());
        Assert.Equal("fake-l", back.OsCommands["linux"].Program);
        Assert.Equal(["x y", "z"], back.OsCommands["linux"].Args);
        Assert.Equal(saved.Def.OsCommands.Count, back.OsCommands.Count);
    }

    [Fact]
    public async Task TheRpcTakesAndGivesTheCommands_AndABlankSystemIsLeftOut()
    {
        using var f = new TaskFixture();
        var rpc = new HostTaskRpc(f.Svc, _ => ["main"]);
        var def = new JsonObject
        {
            ["name"] = "multi", ["program"] = StandInTask.ProgramName, ["args"] = new JsonArray(StandInTask.ScriptArgument, f.ScriptPath),
            ["osCommands"] = new JsonObject
            {
                ["linux"] = new JsonObject { ["program"] = "fake-l", ["args"] = new JsonArray("a") },
                ["windows"] = new JsonObject { ["program"] = "", ["args"] = new JsonArray() },
            },
        };
        using (Actor.Use(Actor.Window)) await rpc.DispatchAsync("tasks.save", new JsonObject { ["teamId"] = f.TeamId, ["def"] = def }, Ct);
        var stored = f.Svc.Store.Task(f.TeamId, "multi")!.Def;
        Assert.Equal(["linux"], stored.OsCommands.Keys.ToArray());
        JsonNode? list;
        using (Actor.Use(Actor.Window)) list = await rpc.DispatchAsync("tasks.list", new JsonObject { ["teamId"] = f.TeamId }, Ct);
        var shown = list!["tasks"]!.AsArray().Single()!["def"]!["osCommands"]!;
        Assert.Equal("fake-l", shown["linux"]!["program"]!.GetValue<string>());
        Assert.Equal("a", shown["linux"]!["args"]![0]!.GetValue<string>());
    }

    [Fact]
    public async Task ThisSystemsCommandRuns_NotTheDefault()
    {
        using var f = new TaskFixture();
        var stand = f.Def("multi");
        var def = WithOs(stand with { Program = "fake-default-never-installed", Args = [] }, (HostOs.Current, Fake(stand.Program, [.. stand.Args])));
        await f.SaveAsync(def);
        var ask = await f.Request("multi");
        Assert.Equal(RequestKind.Asked, ask.Kind);
        var started = await f.Svc.ApproveAsync(ask.AskId!.Value, always: true, Ct);
        var run = await f.Finish(started);
        Assert.Equal(0, run.ExitCode);
        Assert.Contains("hello", File.ReadAllText(run.LogPath!));
    }

    [Fact]
    public async Task ASystemWithoutACommandRunsTheDefault()
    {
        using var f = new TaskFixture();
        var def = WithOs(f.Def("multi"), (Other, Fake("fake-other-never-installed")));
        await f.SaveAsync(def);
        var ask = await f.Request("multi");
        Assert.Equal(RequestKind.Asked, ask.Kind);
        var run = await f.Finish(await f.Svc.ApproveAsync(ask.AskId!.Value, always: false, Ct));
        Assert.Equal(0, run.ExitCode);
    }

    [Fact]
    public async Task WithNoCommandForThisSystemAndNoDefault_TheTaskSaysNotSetUp_AndNothingIsAsked()
    {
        using var f = new TaskFixture();
        var def = WithOs(f.Def("multi") with { Program = "", Args = [] }, (Other, Fake("fake-other-never-installed")));
        var saved = await f.SaveAsync(def);
        var label = HostOs.Label(HostOs.Current);

        var r = await f.Request("multi");
        Assert.Equal(RequestKind.Refused, r.Kind);
        Assert.Contains($"not set up for {label}", r.Text);
        Assert.Null(f.Svc.Store.PendingAsk(saved.Id));

        var preview = await f.Svc.PreviewAsync(f.TeamId, saved.Def, Ct);
        Assert.StartsWith($"not set up for {label}", preview.Refusal!.Message);
    }

    [Fact]
    public async Task ChangingAnotherSystemsCommandRemovesTheStandingApproval_ButAnUnchangedSaveKeepsIt()
    {
        using var f = new TaskFixture();
        var stand = f.Def("multi");
        var def = WithOs(stand, (Other, Fake("fake-other", "1")));
        await f.SaveAsync(def);
        var ask = await f.Request("multi");
        await f.Finish(await f.Svc.ApproveAsync(ask.AskId!.Value, always: true, Ct));
        Assert.Equal(RequestKind.Started, (await RunAgain(f)).Kind);

        await f.SaveAsync(def with { RunsAtOnce = 2 }); // not pinned: the approval stays
        Assert.Equal(RequestKind.Started, (await RunAgain(f)).Kind);

        await f.SaveAsync(WithOs(stand, (Other, Fake("fake-other", "2")))); // the other system's command changed
        Assert.Equal(RequestKind.Asked, (await f.Request("multi")).Kind);
    }

    private static async Task<TaskRequestResult> RunAgain(TaskFixture f)
    {
        var r = await f.Request("multi");
        if (r.RunId is { } id) await f.Svc.WaitForRunAsync(id);
        return r;
    }
}
