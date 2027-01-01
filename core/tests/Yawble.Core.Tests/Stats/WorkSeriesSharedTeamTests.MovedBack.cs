using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Xunit;

namespace Yawble.Core.Tests.Stats;

/// <summary>
/// A team that moved away and came back: the person deletes the copy it left before it can come back, and that copy's deliverables and
/// host runs stay in the log beside the ones the team brought. Each counts once here.
/// </summary>
public sealed partial class WorkSeriesSharedTeamTests
{
    private static void EndHostRuns(Computer pc) =>
        pc.Exec("UPDATE host_task_runs SET state = 'done', ended_at = started_at WHERE ended_at IS NULL;");

    /// <summary>Alpha deleted on this computer, as the person does it before the team can come back.</summary>
    private static async Task DeleteAsync(Computer pc)
    {
        EndHostRuns(pc);
        // Nobody read the instructions (no engine runs here), and a team with one waiting is not deleted.
        pc.Exec("INSERT INTO cursors (subscriber, position) SELECT DISTINCT subscriber, (SELECT max(seq) FROM messages) FROM subscriptions WHERE true ON CONFLICT(subscriber) DO UPDATE SET position = excluded.position;");
        pc.Exec("DELETE FROM pending_deliveries;");
        await pc.Engine.DeleteTeamAsync("Alpha", Ct);
        // The app's delete removes the team's folder too; this engine has no repositories, so it does not know where that is.
        foreach (var folder in Directory.GetDirectories(pc.Store.AppDataRoot!, "ALP", SearchOption.AllDirectories)) TestFiles.DeleteTree(folder);
    }

    /// <summary>Alpha comes from the one computer to the other, where its old copy is deleted first.</summary>
    private async Task BackAsync(Computer from, Computer to)
    {
        await DeleteAsync(to);
        await to.Engine.ImportTeamAsync(await ExportAsync(from), null, Ct);
    }

    private static JsonObject AlphaOnly(Computer pc, string? state = null)
    {
        var filter = new JsonObject { ["teamId"] = pc.TeamId("Alpha") };
        if (state is not null) filter["state"] = state;
        return filter;
    }

    private static Task<JsonObject> AlphaSeries(Computer pc, string? state = null) =>
        pc.Series(new JsonObject { ["filter"] = AlphaOnly(pc, state) }.ToJsonString());

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task ATeamThatMovedBack_CountsItsWorkOnce(int times)
    {
        var (old, other) = await SeededAsync();
        EndHostRuns(old);
        var before = await old.Series();
        Assert.Equal(3_600_000, Ms(before, "hostMs").Sum()); // the one tied to a deliverable
        await other.Engine.ImportTeamAsync(await ExportAsync(old), null, Ct);
        for (var i = 0; i < times; i++)
        {
            if (i > 0) await BackAsync(old, other);
            await BackAsync(other, old);
        }

        Assert.Equal(3 * (times + 1), old.Scalar("SELECT count(*) FROM deliverable_heads;")); // what each deleted copy left is still in the log
        var after = await old.Series();
        foreach (var name in new[] { "agentMs", "busyMs", "scriptMs", "hostMs" }) Assert.Equal(Ms(before, name), Ms(after, name));
        Assert.Equal(Buckets(before), Buckets(after)); // everything: the deliverables, agents and peakAgents too
    }

    [Fact]
    public async Task WorkOpenAtTheMove_AndEndedThere_CountsOnce_WithTheEndOfTheRowThatCameBack()
    {
        var (old, other) = await SeededAsync();
        old.HostRun("Alpha", Start.AddDays(5), null, old.Deliverable("Alpha", 3));
        await other.Engine.ImportTeamAsync(await ExportAsync(old), null, Ct);
        other.Say(other.Deliverable("Alpha", 3), MessageTypes.DeliverableCompleted, "Alpha/Cy", """{"delivered":"done"}""");
        other.Exec("UPDATE host_task_runs SET state = 'done', ended_at = $e WHERE ended_at IS NULL;", ("$e", T(_clock.Now)));
        _clock.Advance(TimeSpan.FromDays(3));
        await BackAsync(other, old);

        Assert.Equal(Buckets(await AlphaSeries(other)), Buckets(await AlphaSeries(old)));
        // The row left behind never ends, and is not an open deliverable of the team that came back.
        Assert.All((await AlphaSeries(old, "open"))["buckets"]!.AsArray(), b => Assert.Equal("""{"open":0,"completed":0,"closed":0}""", b!["deliverables"]!.ToJsonString()));
        // Nor does its host run count there: only the run tied to no deliverable does, as on the other computer.
        Assert.Equal(Buckets(await AlphaSeries(other, "open")), Buckets(await AlphaSeries(old, "open")));
        // The rows say the same as on the other computer.
        Assert.Equal((await other.Rows()).ToJsonString(), (await old.Rows()).ToJsonString());
    }

    [Fact]
    public async Task AHostRunOnlyTheDeletedCopyHad_StillCounts()
    {
        var (old, other) = await SeededAsync();
        EndHostRuns(old);
        await other.Engine.ImportTeamAsync(await ExportAsync(old), null, Ct);
        // After the file was made, in the copy that is then deleted.
        old.HostRun("Alpha", Start.AddHours(12), Start.AddHours(14), old.Deliverable("Alpha", 1));
        var before = await old.Series();
        await BackAsync(other, old);

        Assert.Equal(3 * 3_600_000, Ms(before, "hostMs").Sum());
        Assert.Equal(Buckets(before), Buckets(await old.Series()));
    }

    [Fact]
    public async Task ADeletedTeam_WithNoneBack_OrANewOneOfItsName_CountsAsBefore()
    {
        var (old, _) = await SeededAsync();
        await DeleteAsync(old);
        Assert.All((await old.Series())["buckets"]!.AsArray(), b => Assert.Equal("""{"open":0,"completed":0,"closed":0}""", b!["deliverables"]!.ToJsonString()));

        // What the deleted team left is shown for the new one: three deliverables, and the host run tied to one.
        await old.Engine.CreateTeamAsync("Alpha", ct: Ct);
        await old.Engine.AddMemberAsync("Alpha", "Ada", ct: Ct);
        old.Tell("Alpha", "Ada");
        var series = await old.Series();
        var ended = series["buckets"]!.AsArray().Select(b => b!["deliverables"]!).ToList();
        Assert.Equal((1, 1), (ended.Sum(d => d["completed"]!.GetValue<int>()), ended.Sum(d => d["closed"]!.GetValue<int>())));
        Assert.Equal(2, ended.Max(d => d["open"]!.GetValue<int>())); // the one it left open, and the new one
        Assert.Equal(3_600_000, Ms(series, "hostMs").Sum());
        Assert.Equal(4, (await old.Call("deliverables.list"))["counts"]!["all"]!.GetValue<int>());
    }

    [Fact]
    public async Task TheDeliverablesPage_ItsCountsAndCompletedToday_ShowATeamThatMovedBackOnce()
    {
        var (old, other) = await SeededAsync();
        old.Say(old.Deliverable("Alpha", 3), MessageTypes.DeliverableCompleted, "Alpha/Cy", """{"delivered":"done"}""");
        async Task<(int Rows, string Counts)> Page(Computer pc)
        {
            var page = await pc.Call("deliverables.list", """{"tz":"UTC"}""");
            return (page["deliverables"]!.AsArray().Count, page["counts"]!.ToJsonString());
        }
        var before = await Page(old);
        Assert.Equal(1, (await old.Call("deliverables.list", """{"tz":"UTC"}"""))["counts"]!["completedToday"]!.GetValue<int>());
        var left = old.Deliverable("Alpha", 1);
        await other.Engine.ImportTeamAsync(await ExportAsync(old), null, Ct);
        await BackAsync(other, old);

        Assert.Equal(before, await Page(old));
        Assert.NotNull(await old.Engine.DeliverableRowAsync(left, Ct)); // one the deleted copy left still opens by its id
        // A goal that holds only the row left behind still shows it.
        Assert.Equal(left, Assert.Single((await old.Engine.DeliverablesPageAsync(null, null, null, 50, d => d == left, Ct)).Rows).Summary.Id);
    }

    [Fact]
    public async Task TheSummary_ListsATeamThatMovedBackOnce()
    {
        var (old, other) = await SeededAsync();
        var before = WorkKeysOf(await SummaryAsync(old), "Alpha");
        await other.Engine.ImportTeamAsync(await ExportAsync(old), null, Ct);
        await BackAsync(other, old);
        Assert.Equal(before, WorkKeysOf(await SummaryAsync(old), "Alpha"));
    }
}
