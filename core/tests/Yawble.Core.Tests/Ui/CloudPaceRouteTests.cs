using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Gateway;
using Yawble.Core.Ipc;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Ui;
using Yawble.Core.Ui.Routes;
using Xunit;

namespace Yawble.Core.Tests.Ui;

/// <summary>runs.cloudPace: what the computer's one Yawble Cloud pacer is doing, as the shell's wait notice reads it.</summary>
public sealed class CloudPaceRouteTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<JsonObject> Ask(BusEngine bus, CloudPacer? pacer)
    {
        var routes = new RouteTable();
        new RunRoutes(bus, () => null, () => pacer).Register(routes);
        var route = routes.Find("runs.cloudPace")!;
        Assert.Equal(RouteKind.Read, route.Kind);
        return (await route.Handler(new RpcArgs(null), Ct))!.AsObject();
    }

    [Fact]
    public async Task AnswersNothingWaiting_ThenTheWaitingCallsAndWhenTheyResume()
    {
        using var db = new TempDb();
        await using var bus = new BusEngine(db.OpenStore(), new UnavailableRunner());
        using var pacer = new CloudPacer(TimeProvider.System, startingLimit: 1);

        var idle = await Ask(bus, pacer);
        Assert.Equal(["waitingCalls", "waitingRuns", "resumesAt", "activeRuns", "now"], idle.Select(kv => kv.Key));
        Assert.Equal((0, 0), (idle["waitingCalls"]!.GetValue<int>(), idle["waitingRuns"]!.GetValue<int>()));
        Assert.Null(idle["resumesAt"]);

        await pacer.WaitAsync("run-a", Ct);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var waiting = pacer.WaitAsync("run-b", cancel.Token);
        var busy = await Ask(bus, pacer);
        Assert.Equal((1, 1, 2), (busy["waitingCalls"]!.GetValue<int>(), busy["waitingRuns"]!.GetValue<int>(), busy["activeRuns"]!.GetValue<int>()));
        Assert.EndsWith("Z", busy["resumesAt"]!.GetValue<string>());
        Assert.True(DateTimeOffset.Parse(busy["resumesAt"]!.GetValue<string>()) > DateTimeOffset.Parse(busy["now"]!.GetValue<string>()));

        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
    }

    [Fact]
    public async Task WithoutAPacer_IsRefused_NotAnEmptyAnswer()
    {
        using var db = new TempDb();
        await using var bus = new BusEngine(db.OpenStore(), new UnavailableRunner());
        await Assert.ThrowsAsync<RpcException>(() => Ask(bus, null));
    }

    [Fact]
    public void IsARead_ForTheAuditLog_TheCloudLink_AndTheScreensDispatcher()
    {
        Assert.True(Yawble.Core.Provenance.AuditLog.IsReadOnly("runs.cloudPace"));
        Assert.Equal(Yawble.Core.Link.RemoteAccess.Kind.Reads, Yawble.Core.Link.RemoteAccess.Kinds["runs.cloudPace"]);
        Assert.True(Yawble.Core.Link.RemoteAccess.OnAllowList("runs.cloudPace"));
        Assert.True(UiRpc.Handles("runs.cloudPace"));
    }
}
