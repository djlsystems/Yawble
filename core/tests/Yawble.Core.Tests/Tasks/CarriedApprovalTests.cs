using System.Text.Json.Nodes;
using Yawble.Core.Provenance;
using Yawble.Core.Tasks;
using Xunit;

namespace Yawble.Core.Tests.Tasks;

/// <summary>
/// An approval carried to another computer (another team, another checkout) covers a run there only when the command,
/// the program's binary and the pinned files match what it approved; otherwise the person is asked again, with the reason.
/// Two <see cref="TaskFixture"/>s play the source and the destination; the program is the test's stand-in.
/// </summary>
[Trait("Speed", "Slow")]
public class CarriedApprovalTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The source: the entry saved, approved with Always allow by the person, run once, and its pin read for the move.</summary>
    private static async Task<CarriedPin> ApprovedPinAsync(TaskFixture source, string pinMode = PinModes.Files)
    {
        using (Actor.Use(Actor.Window)) await source.SaveAsync(source.Def(pinMode: pinMode));
        var ask = await source.Request();
        Assert.Equal(RequestKind.Asked, ask.Kind);
        using (Actor.Use(Actor.Window)) await source.Finish(await source.Svc.ApproveAsync(ask.AskId!.Value, always: true, Ct));
        var pin = await source.Svc.CarriedPinAsync(source.Svc.Store.Task(source.TeamId, "build")!, Ct);
        Assert.NotNull(pin);
        return pin! with { From = "SOURCE-PC" };
    }

    /// <summary>The destination: the same entry saved in its own team and checkout, with the carried approval stored as an import does.</summary>
    private static async Task<HostTask> CarriedAsync(TaskFixture dest, CarriedPin pin, string pinMode = PinModes.Files)
    {
        using (Actor.Use(Actor.Window)) await dest.SaveAsync(dest.Def(pinMode: pinMode));
        var task = dest.Svc.Store.Task(dest.TeamId, "build")!;
        dest.Svc.Store.MarkAllowed(task.Id, here: true);
        dest.Svc.Store.SetCarriedApproval(task.Id, pin, "person", "app", "2026-12-20T10:00:00.0000000+00:00");
        return task;
    }

    [Fact]
    public async Task ACarriedApprovalThatMatchesHere_RunsWithoutAsking_AndBecomesThisComputersOwn()
    {
        using var source = new TaskFixture();
        using var dest = new TaskFixture();
        var pin = await ApprovedPinAsync(source);
        var task = await CarriedAsync(dest, pin);
        Assert.Equal("always", await dest.Svc.ApprovalStateAsync(task, Ct));

        var r = await dest.Request();
        Assert.Equal(RequestKind.Started, r.Kind);
        Assert.Equal(0, (await dest.Finish(r)).ExitCode);

        var now = dest.Svc.Store.Approval(task.Id)!;
        Assert.Null(now.CarriedJson);
        Assert.NotEqual(CarriedPin.Unmatched, now.DefinitionHash);
        Assert.Equal("person", now.ApprovedBy); // who approved it there is kept
        Assert.Equal(RequestKind.Started, (await dest.Request()).Kind); // and it covers the next run as an approval made here
    }

    [Fact]
    public async Task ADifferentProgramBinary_IsAskedAgain_WithTheReason_AndTheApprovalIsKeptUntilAnswered()
    {
        using var source = new TaskFixture();
        using var dest = new TaskFixture();
        var pin = await ApprovedPinAsync(source) with { ProgramId = "sha256:" + new string('0', 64), ProgramPath = @"C:\Tools\stand-in.exe" };
        var task = await CarriedAsync(dest, pin);
        Assert.Equal("always-but-changed", await dest.Svc.ApprovalStateAsync(task, Ct));

        var r = await dest.Request();
        Assert.Equal(RequestKind.Asked, r.Kind);
        Assert.Contains("the approval carried from SOURCE-PC does not cover it here", r.Text);
        Assert.Contains("resolves to a different binary on this computer", r.Text);
        Assert.Contains(@"C:\Tools\stand-in.exe", r.Text);

        var detail = JsonNode.Parse(dest.Svc.Store.Ask(r.AskId!.Value)!.DetailJson!)!;
        Assert.StartsWith("Asked again on this computer: ", detail["warnings"]![0]!.GetValue<string>()); // the request's card shows it
        Assert.Equal("SOURCE-PC", detail["carried"]!["from"]!.GetValue<string>());
        Assert.Single(detail["carried"]!["reasons"]!.AsArray());
        Assert.Null(detail["changed"]);
        Assert.NotNull(dest.Svc.Store.Approval(task.Id)!.CarriedJson); // nothing ran and nothing was replaced

        using (Actor.Use(Actor.Window)) Assert.Equal(0, (await dest.Finish(await dest.Svc.ApproveAsync(r.AskId!.Value, always: true, Ct))).ExitCode);
        Assert.Null(dest.Svc.Store.Approval(task.Id)!.CarriedJson); // the person's answer here replaces the carried one
        Assert.Equal(RequestKind.Started, (await dest.Request()).Kind);
    }

    [Fact]
    public async Task APinnedFileThatDiffersHere_IsAskedAgain_NamingTheFile()
    {
        using var source = new TaskFixture();
        using var dest = new TaskFixture();
        var pin = await ApprovedPinAsync(source);
        dest.Write(dest.ScriptPath, "print something else");
        dest.Commit("another script");
        await CarriedAsync(dest, pin);

        var r = await dest.Request();
        Assert.Equal(RequestKind.Asked, r.Kind);
        Assert.Contains($"the file {dest.ScriptPath} differs from the one approved", r.Text);
        Assert.DoesNotContain("binary", r.Text);
    }

    [Fact]
    public async Task ACommandThatDiffers_IsAskedAgain_NamingTheFields()
    {
        using var source = new TaskFixture();
        using var dest = new TaskFixture();
        var pin = await ApprovedPinAsync(source);
        using (Actor.Use(Actor.Window)) await dest.SaveAsync(dest.Def(timeout: 120));
        var task = dest.Svc.Store.Task(dest.TeamId, "build")!;
        dest.Svc.Store.MarkAllowed(task.Id, here: true);
        dest.Svc.Store.SetCarriedApproval(task.Id, pin, "person", "app", "2026-12-20T10:00:00.0000000+00:00");

        var r = await dest.Request();
        Assert.Equal(RequestKind.Asked, r.Kind);
        Assert.Contains("the command differs from the one approved (timeout_s)", r.Text);
    }

    [Fact]
    public async Task InCommitMode_AnotherCommit_IsAskedAgain()
    {
        using var source = new TaskFixture();
        using var dest = new TaskFixture();
        var pin = await ApprovedPinAsync(source, PinModes.Commit);
        await CarriedAsync(dest, pin with { Commit = new string('a', 40) }, PinModes.Commit);

        var r = await dest.Request();
        Assert.Equal(RequestKind.Asked, r.Kind);
        Assert.Contains("and the approval was for commit aaaaaaaa", r.Text);
    }

    [Fact]
    public async Task AMemberThatMayNotAsk_IsRefusedWithTheReason()
    {
        using var source = new TaskFixture();
        using var dest = new TaskFixture();
        var pin = await ApprovedPinAsync(source) with { ProgramId = "sha256:" + new string('1', 64) };
        await CarriedAsync(dest, pin);

        var r = await dest.Svc.RequestAsync(dest.TeamId, "build", "need it", "Alpha/Bob", 1, 7, Ct, mayAsk: false);
        Assert.Equal(RequestKind.Refused, r.Kind);
        Assert.Contains("resolves to a different binary", r.Text);
        Assert.Contains("Only your team's Manager may ask", r.Text);
    }

    private sealed class NoGit : Yawble.Core.Teams.ITeamRepoBundler
    {
        public Yawble.Core.Teams.RepoBundleInfo Bundle(string repoPath, string bundleFile) => throw new InvalidOperationException("no repositories here");
        public void Restore(string bundleFile, string destPath, string? fromPart, string? toPart) => throw new InvalidOperationException("no repositories here");
    }

    /// <summary>The source's team exported with its approvals' pins and imported into the destination's database as "Alpha2"; returns its id there.</summary>
    private static async Task<long> MovedAsync(TaskFixture source, TaskFixture dest)
    {
        var pins = new Dictionary<string, CarriedPin>();
        foreach (var task in source.Svc.Store.Tasks(source.TeamId))
            if (await source.Svc.CarriedPinAsync(task, Ct) is { } pin) pins[task.Def.Name] = pin with { From = "SOURCE-PC" };
        var root = Directory.CreateDirectory(Path.Combine(source.Db.Dir, "team")).FullName;
        var file = Path.Combine(source.Db.Dir, "alpha.yawble-team");
        Yawble.Core.Teams.TeamPackage.Export(source.Db.ConnectionString, source.TeamId, file, new Yawble.Core.Teams.ExportSource(root, null, []), new NoGit(), pins: pins);
        var app = Directory.CreateDirectory(Path.Combine(dest.Db.Dir, "app")).FullName;
        using var store = dest.Db.OpenStore();
        return Yawble.Core.Teams.TeamPackageImport.Apply(file, dest.Db.ConnectionString, "Alpha2", new Yawble.Core.Teams.ImportContext
        {
            AppRoot = app, DataDir = Path.Combine(app, "data"), BranchPartRefusal = _ => null, KeyTaken = store.KeyTaken, FolderTaken = store.FolderTaken,
            Bundler = new NoGit(), TempDir = Directory.CreateDirectory(Path.Combine(dest.Db.Dir, "import-temp")).FullName,
        }).TeamId;
    }

    [Fact]
    public async Task AnImportedApproval_WhosePinDiffersHere_IsAskedAgainWithTheReason_NotRun()
    {
        using var source = new TaskFixture();
        using var dest = new TaskFixture();
        await ApprovedPinAsync(source);
        dest.Write(dest.ScriptPath, "print something else");
        dest.Commit("another script");
        var team = await MovedAsync(source, dest);
        var task = dest.Svc.Store.Task(team, "build")!;
        Assert.NotNull(dest.Svc.Store.Approval(task.Id)!.CarriedJson);

        var r = await dest.Svc.RequestAsync(team, "build", "need it", "Alpha2/Ada", 1, 7, Ct);
        Assert.Equal(RequestKind.Asked, r.Kind);
        Assert.Null(r.RunId);
        Assert.Contains("the approval carried from SOURCE-PC does not cover it here", r.Text);
        Assert.Contains($"the file {dest.ScriptPath} differs from the one approved", r.Text);
        Assert.NotNull(dest.Svc.Store.Approval(task.Id)!.CarriedJson); // kept until the person answers
    }

    [Fact]
    public async Task AnImportedApproval_ThatMatchesHere_Runs()
    {
        using var source = new TaskFixture();
        using var dest = new TaskFixture();
        await ApprovedPinAsync(source);
        var team = await MovedAsync(source, dest);

        var r = await dest.Svc.RequestAsync(team, "build", "need it", "Alpha2/Ada", 1, 7, Ct);
        Assert.Equal(RequestKind.Started, r.Kind);
        Assert.Equal(0, (await dest.Finish(r)).ExitCode);
        Assert.Null(dest.Svc.Store.Approval(dest.Svc.Store.Task(team, "build")!.Id)!.CarriedJson); // now this computer's own
    }

    [Fact]
    public void ThePortableCommand_LeavesOutTheTeamTheFolderAndTheConnectionsIds()
    {
        var def = HostTaskDef.Make("build", "dotnet", ["test"]) with
        {
            Folder = @"C:\work",
            EnvFromConnections = [new EnvBinding("TOKEN", "conn-1", "token", "Deploy")],
        };
        var there = ApprovalPin.Portable(def);
        var here = ApprovalPin.Portable(def with { Folder = @"D:\elsewhere", EnvFromConnections = [new EnvBinding("TOKEN", "conn-77", "token", "Deploy")] });
        Assert.Equal(there, here);
        var node = JsonNode.Parse(there)!.AsObject();
        Assert.False(node.ContainsKey("team"));
        Assert.False(node.ContainsKey("folder"));
        Assert.Equal("dotnet", node["program"]!.GetValue<string>());
        Assert.NotEqual(there, ApprovalPin.Portable(def with { EnvFromConnections = [new EnvBinding("TOKEN", "conn-1", "token", "Other")] }));
    }

    [Fact]
    public void APinRoundTripsThroughItsJson()
    {
        var pin = new CarriedPin
        {
            From = "PC", Command = """{"program":"dotnet","args":["test"]}""", Program = "dotnet", ProgramPath = @"C:\dotnet\dotnet.exe", ProgramId = "sha256:ab",
            PinMode = PinModes.Commit, Commit = "c0ffee", Files = [("scripts/run.task", "b10b"), (@"C:\x\tool.cfg", "sha256:cd")],
        };
        var back = CarriedPin.Parse(pin.ToJson());
        Assert.Equal(pin.ToJson(), back.ToJson());
        Assert.Equal(pin.Files, back.Files);
        Assert.Equal("PC", back.From);
    }
}
