using System.Text.Json.Nodes;
using Yawble.Core.Provenance;
using Yawble.Core.Tasks;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Teams;
using Xunit;

namespace Yawble.Core.Tests.Tasks;

/// <summary>
/// A program whose dependency is missing on this computer keeps its approval, refuses to run with "waiting: &lt;what is
/// missing&gt;", and runs once the probe finds the dependency, checked again at each request (no restart). The computer
/// is a <see cref="FakeDependencyProbe"/>; nothing real is probed.
/// </summary>
[Trait("Speed", "Slow")]
public class ProgramWaitingTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The entry saved and approved with Always allow; the probe knows the stand-in program and nothing else.</summary>
    private static async Task<(HostTask Task, FakeDependencyProbe Probe)> ApprovedAsync(TaskFixture f)
    {
        var probe = new FakeDependencyProbe().WithProgram(StandInTask.ProgramName, "stand-in");
        f.Svc.Probe = probe;
        using (Actor.Use(Actor.Window)) await f.SaveAsync(f.Def());
        var ask = await f.Request();
        using (Actor.Use(Actor.Window)) await f.Finish(await f.Svc.ApproveAsync(ask.AskId!.Value, always: true, Ct));
        return (f.Svc.Store.Task(f.TeamId, "build")!, probe);
    }

    private static TeamProgramNeed Need(params TeamToolchainNeed[] toolchains) =>
        new() { Name = "build", Program = StandInTask.ProgramName, Repo = "main", Toolchains = toolchains };

    [Fact]
    public async Task AMissingToolchain_RefusesWithWhatIsMissing_KeepsTheApproval_AndRunsOnceItIsInstalled()
    {
        using var f = new TaskFixture();
        var (task, probe) = await ApprovedAsync(f);
        f.Svc.Store.SetNeeds(task.Id, Need(new TeamToolchainNeed { Name = "dotnet", MinVersion = "10" }));

        var refused = await f.Request();
        Assert.Equal(RequestKind.Refused, refused.Kind);
        Assert.Equal(ProgramWaiting.Precondition, refused.Precondition);
        Assert.Contains("waiting: dotnet is not installed (install the .NET SDK 10 or newer)", refused.Text);
        Assert.NotNull(f.Svc.Store.Approval(task.Id)); // the approval is kept
        Assert.Null(f.Svc.Store.PendingAsk(task.Id)); // and nothing was put before the person
        Assert.StartsWith("waiting: dotnet is not installed", f.Svc.Store.Waiting(task.Id));

        var rpc = new HostTaskRpc(f.Svc, _ => ["main"]);
        JsonNode listed;
        using (Actor.Use(Actor.Window)) listed = (await rpc.DispatchAsync("tasks.list", new JsonObject { ["teamId"] = f.TeamId }, Ct))!["tasks"]![0]!;
        Assert.StartsWith("waiting: ", listed["waiting"]!.GetValue<string>());

        probe.WithToolchain("dotnet", "10.0.100"); // installed while the app runs
        var started = await f.Request();
        Assert.Equal(RequestKind.Started, started.Kind);
        Assert.Equal(0, (await f.Finish(started)).ExitCode);
        Assert.Null(f.Svc.Store.Waiting(task.Id));
    }

    [Fact]
    public async Task AnOlderToolchain_AndAMissingProgram_AreEachNamedWithTheirFix()
    {
        using var f = new TaskFixture();
        var (task, probe) = await ApprovedAsync(f);
        probe.WithToolchain("node", "v18.19.0");
        f.Svc.Store.SetNeeds(task.Id, Need(new TeamToolchainNeed { Name = "node", MinVersion = "20" }) with { Program = "pwsh" });

        var refused = await f.Request();
        Assert.Equal(RequestKind.Refused, refused.Kind);
        Assert.Contains("waiting: the program 'pwsh' is not on this computer's PATH (install it, or give its full path)", refused.Text);
        Assert.Contains("node v18.19.0 is older than 20 (install Node.js 20 or newer)", refused.Text);
        Assert.Contains("keeps its approval", refused.Text);
    }

    [Fact]
    public async Task ThePersonsRunNow_IsRefusedTheSameWay()
    {
        using var f = new TaskFixture();
        var (task, probe) = await ApprovedAsync(f);
        f.Svc.Store.SetNeeds(task.Id, Need(new TeamToolchainNeed { Name = "git" }));

        var refused = await f.Svc.RunNowAsync(f.TeamId, "build", Ct);
        Assert.Equal(RequestKind.Refused, refused.Kind);
        Assert.Contains("waiting: git is not installed (install Git)", refused.Text);

        probe.WithToolchain("git", "2.45.1.windows.1");
        var run = await f.Svc.RunNowAsync(f.TeamId, "build", Ct);
        Assert.Equal(RequestKind.Started, run.Kind);
        await f.Finish(run);
    }

    [Fact]
    public async Task AProgramWithNoRecordedNeeds_NeverAsksTheProbe()
    {
        using var f = new TaskFixture();
        var (_, probe) = await ApprovedAsync(f);
        Assert.Equal(RequestKind.Started, (await f.Request()).Kind);
        Assert.Empty(probe.Asked);
    }

    [Fact]
    public void AProgramInsideARepository_IsNotLookedForOnThePath()
    {
        var probe = new FakeDependencyProbe();
        Assert.Empty(ProgramWaiting.Missing(new TeamProgramNeed { Program = "scripts/build.ps1" }, probe));
        Assert.Empty(probe.Asked);
        Assert.Null(ProgramWaiting.Text([]));
    }
}
