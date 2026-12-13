using System.Text.Json.Nodes;
using Yawble.Core.Link;
using Yawble.Core.Provenance;
using Yawble.Core.Ui;
using Xunit;

namespace Yawble.Core.Tests.Stats;

/// <summary>
/// stats.workSeries over the Cloud Link: a plain read. A full viewer and a Visitor both read it, as both read
/// deliverables.list. A Visitor still only reads, and the window's audit log keeps the read out.
/// </summary>
public class WorkSeriesAccessTests
{
    private const string Method = "stats.workSeries";

    private static JsonObject P() => new() { ["filter"] = new JsonObject(), ["from"] = "2026-11-01", ["to"] = "2026-11-30" };

    [Fact]
    public void TheMethod_IsAScreenRead()
    {
        Assert.Contains("stats.", UiRpc.Prefixes);
        Assert.True(UiRpc.Handles(Method));
        Assert.True(RemoteAccess.OnAllowList(Method));
        Assert.True(RemoteAccess.Reads(Method, P()));
        Assert.True(AuditLog.IsReadOnly(Method));
    }

    [Theory]
    [InlineData(RemoteAccess.Full)]
    [InlineData(RemoteAccess.Read)]
    public void FullViewersAndVisitorsReadIt_AsTheyReadTheList(string access)
    {
        Assert.Null(RemoteAccess.Refusal(Method, P(), access));
        Assert.Null(RemoteAccess.Refusal("deliverables.list", new JsonObject(), access));
    }

    [Fact]
    public void AVisitor_StillOnlyReads_AndAFullViewersReadsStayAFullViewers()
    {
        Assert.Equal(RemoteAccess.ReadOnlyRefusal, RemoteAccess.Refusal("stats.somethingNew", new JsonObject(), RemoteAccess.Read));
        Assert.Equal(RemoteAccess.ReadOnlyRefusal, RemoteAccess.Refusal("agents.testSessions", new JsonObject(), RemoteAccess.Read));
        Assert.Equal(RemoteAccess.ReadOnlyRefusal, RemoteAccess.Refusal("logs.prunePreview", new JsonObject(), RemoteAccess.Read));
    }
}
