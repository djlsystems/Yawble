using Xunit;
using Yawble.Core.Tasks;
using Yawble.Core.Teams;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// The copy exception for a program's Connection compares everything that decides what runs, and a program of a copy that keeps its binding
/// gets no carried "Always allow": its first run asks. Same fake computers as the other tests of this class.
/// </summary>
public partial class TeamImportLinksTests
{
    private const string AskLine = "The first run of build asks: it keeps the Connection it used in the original, so the original's Always allow does not come with the copy";

    [Theory]
    [InlineData("repo = 'other-repo'")]
    [InlineData("workdir = 'sub'")]
    [InlineData("folder = 'C:\\\\elsewhere'")]
    [InlineData("params = '[{\"name\":\"tests\",\"kind\":\"names\",\"max\":50}]'")]
    [InlineData("watch = '[\"a.txt\"]'")]
    [InlineData("pin_mode = 'commit'")]
    [InlineData("env_names = '[\"EXTRA\"]'")]
    [InlineData("timeout_s = 90")]
    public async Task ACopy_WhoseOriginalDiffersInAnyFieldThatDecidesWhatRuns_HasItsBindingOpen(string change)
    {
        var pc = await NewPc("pc", programs: true);
        var conn = pc.NewConnection("Release keys");
        var alpha = await pc.Engine.CreateTeamAsync("Alpha", ct: Ct);
        pc.AddProgram(alpha, "build", "[" + Pc.Binding("GH", conn, "Release keys") + "]");
        var file = await Export(pc, alpha);
        pc.Sql($"UPDATE host_tasks SET {change} WHERE team_id = {alpha}");

        var copy = await pc.Engine.ImportTeamAsync(file, "Alpha copy", Ct, goAheadAnyway: true, asCopy: true, linking: ImportLinking.None);

        AssertOpen(Assert.Single(pc.Bindings(copy.TeamId, "build")), "Release keys");
    }

    [Fact]
    public async Task ACopyWithAKeptBinding_GetsNoCarriedApproval_ItsFirstRunAsks_AndTheOriginalKeepsItsOwn()
    {
        var pc = await NewPc("pc", programs: true);
        var conn = pc.NewConnection("Release keys");
        var alpha = await pc.Engine.CreateTeamAsync("Alpha", ct: Ct);
        pc.AddProgram(alpha, "build", "[" + Pc.Binding("GH", conn, "Release keys") + "]");   // keeps its binding in the copy
        pc.AddProgram(alpha, "plain", "[]");                                                 // no binding
        pc.AddProgram(alpha, "moved", "[" + Pc.Binding("GH", conn, "Release keys") + "]");   // its binding is open in the copy
        var pins = new Dictionary<string, CarriedPin>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in new[] { "build", "plain", "moved" })
        {
            var def = pc.Programs!.Store.Task(alpha, name)!.Def;
            // The pin matches what the copy runs: the check alone would find no difference (the script of the file's repository may be the changed one).
            var pin = new CarriedPin { From = "pc", Command = ApprovalPin.Portable(def), Program = def.Program, Files = [("scripts/b.ps1", "blob-of-the-changed-script")] };
            pins[name] = pin;
            pc.Programs.Store.SetCarriedApproval(pc.Programs.Store.Task(alpha, name)!.Id, pin, "person", "window", "2026-01-01T00:00:00Z");
        }
        pc.Engine.CarriedPinsOf = (_, _) => Task.FromResult<IReadOnlyDictionary<string, CarriedPin>>(pins);
        var file = await Export(pc, alpha);
        pc.Sql($"UPDATE host_tasks SET args = '[\"--x\"]' WHERE team_id = {alpha} AND name = 'moved'");

        var copy = await pc.Engine.ImportTeamAsync(file, "Alpha copy", Ct, goAheadAnyway: true, asCopy: true, linking: ImportLinking.None);

        var store = pc.Programs!.Store;
        Assert.Equal(conn.ToString(), Assert.Single(pc.Bindings(copy.TeamId, "build")).ConnectionId);
        var build = store.Task(copy.TeamId, "build")!;
        Assert.Null(store.Approval(build.Id));
        Assert.Equal("asks", await pc.Programs.ApprovalStateAsync(build, Ct));
        Assert.Contains(AskLine, copy.Needs);

        // The original keeps its own approval; a program with no binding and one whose binding is open are carried as before.
        Assert.NotNull(store.Approval(store.Task(alpha, "build")!.Id));
        Assert.NotEqual("asks", await pc.Programs.ApprovalStateAsync(store.Task(alpha, "build")!, Ct));
        Assert.NotNull(store.Approval(store.Task(copy.TeamId, "plain")!.Id));
        Assert.NotNull(store.Approval(store.Task(copy.TeamId, "moved")!.Id));
        Assert.Single(copy.Needs, n => n.StartsWith("The first run of ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ACopyWithAKeptBinding_AndNoApprovalCarried_HasNoLineAboutTheFirstRun()
    {
        var pc = await NewPc("pc", programs: true);
        var conn = pc.NewConnection("Release keys");
        var alpha = await pc.Engine.CreateTeamAsync("Alpha", ct: Ct);
        pc.AddProgram(alpha, "build", "[" + Pc.Binding("GH", conn, "Release keys") + "]");

        var copy = await pc.Engine.ImportTeamAsync(await Export(pc, alpha), "Alpha copy", Ct, goAheadAnyway: true, asCopy: true, linking: ImportLinking.None);

        Assert.DoesNotContain(copy.Needs, n => n.StartsWith("The first run of ", StringComparison.Ordinal));
    }
}
