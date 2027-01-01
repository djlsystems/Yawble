using System.Text.Json.Nodes;
using Yawble.Core.Link;
using Xunit;

namespace Yawble.Core.Tests.Stats;

/// <summary>org.summary's workKey: the key stats.workSeries' rows give the same deliverable, on each computer that holds it.</summary>
public sealed partial class WorkSeriesSharedTeamTests
{
    /// <summary>org.summary of this computer, built from its own source.</summary>
    private async Task<JsonObject> SummaryAsync(Computer pc) =>
        OrgSummary.Build(await new AppOrgSummarySource(pc.Engine, null, null, null, null, null, () => null, Start, _clock).ReadAsync(Ct), _clock.Now);

    private static List<JsonObject> Of(JsonObject summary, string team) =>
        [.. summary["deliverables"]!.AsArray().Select(d => d!.AsObject()).Where(d => d["team"]!.GetValue<string>() == team)];

    private static List<string?> WorkKeysOf(JsonObject summary, string team) => [.. Of(summary, team).Select(d => d["workKey"]?.GetValue<string>())];

    [Fact]
    public async Task TheSummary_GivesADeliverableTheSameWorkKeyOnBothComputers_TheOneOfTheRows()
    {
        var (old, other) = await SeededAsync();
        await other.Engine.ImportTeamAsync(await ExportAsync(old), null, Ct);

        var (here, there) = (await SummaryAsync(old), await SummaryAsync(other));
        TestContext.Current.TestOutputHelper?.WriteLine(Of(here, "Alpha")[0].ToJsonString());
        TestContext.Current.TestOutputHelper?.WriteLine(Of(there, "Alpha")[0].ToJsonString());

        // The open one and the one that expired in the last day; the completed one is days old.
        Assert.Equal(2, WorkKeysOf(here, "Alpha").Count);
        Assert.Equal(WorkKeysOf(here, "Alpha"), WorkKeysOf(there, "Alpha"));
        Assert.Empty(Of(here, "Alpha").Select(d => d["id"]!.GetValue<string>()).Intersect(Of(there, "Alpha").Select(d => d["id"]!.GetValue<string>())));
        foreach (var pc in new[] { old, other })
            Assert.Equal(Keys(await pc.Rows(), "deliverables").Skip(1).Order(), WorkKeysOf(await SummaryAsync(pc), "Alpha").Order());
        // The other computer's own team has its own.
        Assert.Equal(Keys(await other.Rows("Beta"), "deliverables").Order(), WorkKeysOf(there, "Beta").Order());
    }

    [Fact]
    public async Task ADeliverableMadeLaterInEachCopy_HasItsOwnWorkKey()
    {
        var (old, other) = await SeededAsync();
        await other.Engine.ImportTeamAsync(await ExportAsync(old), null, Ct);
        var shared = WorkKeysOf(await SummaryAsync(old), "Alpha");
        var (a, b) = (old.Tell("Alpha", "Ada"), other.Tell("Alpha", "Ada"));
        Assert.Equal(old.NumberOf(a), other.NumberOf(b));

        var (here, there) = (WorkKeysOf(await SummaryAsync(old), "Alpha"), WorkKeysOf(await SummaryAsync(other), "Alpha"));
        Assert.Equal((3, 3), (here.Count, there.Count));
        Assert.Equal(shared.Order(), here.Intersect(there).Order());
    }

    [Fact]
    public async Task ATeamWithoutAUid_OrADeliverableWithoutANumber_HasNoWorkKey_AndTheSummaryStillBuilds()
    {
        var (old, other) = await SeededAsync();
        old.Exec("UPDATE teams SET uid = NULL;");
        other.Exec("UPDATE deliverable_heads SET number = NULL WHERE id = (SELECT max(id) FROM deliverable_heads);");

        var none = Of(await SummaryAsync(old), "Alpha");
        Assert.Equal(2, none.Count);
        Assert.All(none, d => { Assert.True(d.ContainsKey("workKey")); Assert.Null(d["workKey"]); });
        Assert.Equal([true, false, false], WorkKeysOf(await SummaryAsync(other), "Beta").Select(k => k is null));
    }

    [Fact]
    public async Task TheWorkKey_StaysTheSame_AndIsNoChangeOfTheSummary()
    {
        var (old, _) = await SeededAsync();
        var first = await SummaryAsync(old);
        _clock.Advance(TimeSpan.FromSeconds(5));
        var second = await SummaryAsync(old);
        Assert.All(WorkKeysOf(first, "Alpha"), Assert.NotNull);
        Assert.Empty(OrgSummary.Changed(first, second));

        // More work in it changes the section, not the key.
        var keys = WorkKeysOf(second, "Alpha");
        old.Say(old.Deliverable("Alpha", 3), "agent.note", "Alpha/Cy");
        var third = await SummaryAsync(old);
        Assert.Equal(["deliverables"], OrgSummary.Changed(second, third));
        Assert.Equal(keys.Order(), WorkKeysOf(third, "Alpha").Order());
    }
}
