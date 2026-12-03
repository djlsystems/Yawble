using System.Text.Json.Nodes;
using Yawble.Core.Link;
using Yawble.Core.Provenance;
using Yawble.Core.Ui;
using Xunit;

namespace Yawble.Core.Tests.Stats;

/// <summary>
/// stats.workSeries over the Cloud Link: a read under the "Work statistics" group, on until the person at this computer
/// turns it off (Settings > Cloud Link). While it is on, a full viewer and a Visitor both read it, as both read
/// deliverables.list; while it is off, both are refused with the group's sentence. Other groups' reads stay a full
/// viewer's, and the window's audit log keeps the read out.
/// </summary>
public class WorkSeriesAccessTests
{
    private const string Method = "stats.workSeries";

    private static JsonObject P() => new() { ["filter"] = new JsonObject(), ["from"] = "2026-11-01", ["to"] = "2026-11-30" };

    [Fact]
    public void TheMethod_IsAScreenRead_InTheWorkStatisticsGroup()
    {
        Assert.Contains("stats.", UiRpc.Prefixes);
        Assert.True(UiRpc.Handles(Method));
        Assert.True(RemoteAccess.OnAllowList(Method));
        Assert.True(RemoteAccess.Reads(Method, P()));
        Assert.Equal(CloudGroup.WorkStats, RemoteAccess.GroupOf(Method, P()));
        Assert.True(AuditLog.IsReadOnly(Method));
        Assert.Equal(("workStats", "Work statistics"), (CloudAllows.Key(CloudGroup.WorkStats), CloudAllows.Label(CloudGroup.WorkStats)));
        Assert.Equal([CloudGroup.WorkStats], CloudAllows.ReadGroups);
    }

    [Theory]
    [InlineData(RemoteAccess.Full)]
    [InlineData(RemoteAccess.Read)]
    public void WhileTheGroupIsOn_FullViewersAndVisitorsReadIt_AsTheyReadTheList(string access)
    {
        var on = CloudAllows.None.With(CloudGroup.WorkStats, true);
        Assert.Null(RemoteAccess.Refusal(Method, P(), on, access));
        Assert.Null(RemoteAccess.Refusal(Method, P(), CloudAllows.All, access));
        Assert.Null(RemoteAccess.Refusal("deliverables.list", new JsonObject(), on, access));
    }

    [Theory]
    [InlineData(RemoteAccess.Full)]
    [InlineData(RemoteAccess.Read)]
    public void WhileTheGroupIsOff_EveryViewerIsRefused_WithTheGroupsSentence(string access)
    {
        var everyOther = CloudAllows.All.With(CloudGroup.WorkStats, false);
        Assert.Equal(CloudAllows.Refusal(CloudGroup.WorkStats), RemoteAccess.Refusal(Method, P(), everyOther, access));
        Assert.Equal(CloudAllows.Refusal(CloudGroup.WorkStats), RemoteAccess.Refusal(Method, P(), CloudAllows.None, access));
        Assert.Contains("'Work statistics'", CloudAllows.Refusal(CloudGroup.WorkStats));
        // The list itself needs no group.
        Assert.Null(RemoteAccess.Refusal("deliverables.list", new JsonObject(), CloudAllows.None, access));
    }

    [Fact]
    public void AVisitor_StillOnlyReads_AndOtherGroupsReadsStayAFullViewers()
    {
        Assert.Equal(RemoteAccess.ReadOnlyRefusal, RemoteAccess.Refusal("stats.somethingNew", new JsonObject(), CloudAllows.All, RemoteAccess.Read));
        Assert.Equal(RemoteAccess.ReadOnlyRefusal, RemoteAccess.Refusal("agents.testSessions", new JsonObject(), CloudAllows.All, RemoteAccess.Read));
        Assert.Equal(RemoteAccess.ReadOnlyRefusal, RemoteAccess.Refusal("logs.prunePreview", new JsonObject(), CloudAllows.All, RemoteAccess.Read));
    }

    [Fact]
    public void AVisitorsAllows_AreTheReadGroupsThatAreOn_Only()
    {
        Assert.Equal(CloudAllows.None.With(CloudGroup.WorkStats, true), CloudAllows.All.ForVisitor());
        Assert.Equal(CloudAllows.None, CloudAllows.All.With(CloudGroup.WorkStats, false).ForVisitor());
        var json = CloudAllows.All.ForVisitor().ToJson();
        Assert.True(json["workStats"]!.GetValue<bool>());
        Assert.False(json["hostPrograms"]!.GetValue<bool>());
    }

    [Fact]
    public void TheGroup_IsKeptInTheLinksSettings_OnByDefault()
    {
        var settings = new LinkSettings("https://example.test", "i", "s", null, null, null);
        Assert.True(settings.Allows.WorkStats);
        Assert.False(settings.Allows.Has(CloudGroup.Logs));
        Assert.False(settings.WithAllows(settings.Allows.Apply(new JsonObject { ["workStats"] = false })).Allows.WorkStats);
        var on = settings.WithAllows(CloudAllows.None.Apply(new JsonObject { ["workStats"] = true }));
        Assert.True(on.AllowWorkStats);
        Assert.True(on.Allows.Has(CloudGroup.WorkStats));
        Assert.False(on.Allows.Has(CloudGroup.Logs));
    }
}
