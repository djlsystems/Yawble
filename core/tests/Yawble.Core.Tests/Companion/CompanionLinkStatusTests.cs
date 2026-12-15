using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Companion;
using Yawble.Core.Concierge;
using Yawble.Core.Ipc;
using Yawble.Core.Link;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Ui;
using Xunit;

namespace Yawble.Core.Tests.Companion;

/// <summary>
/// The companion's system_status reads the Cloud Link through the route the companion's calls really take
/// (CompanionHost.Route over the Concierge's route over a window that, like the real one, does not serve link.*), with a
/// real CloudLink behind it: attached, not attached, and nothing secret in the answer.
/// </summary>
public sealed class CompanionLinkStatusTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly TempDb _db = new();
    private readonly BusEngine _bus;

    public CompanionLinkStatusTests()
    {
        _bus = new BusEngine(_db.OpenStore(), new UnavailableRunner());
    }

    public void Dispose()
    {
        _bus.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _db.Dispose();
    }

    private static Func<string, JsonObject?, CancellationToken, Task<JsonNode?>> RealRoute(CloudLink link)
    {
        // The window's own methods: link.* is not among them, as in the app.
        Task<JsonNode?> Window(string method, JsonObject? p, CancellationToken ct) =>
            UiRpc.Handles(method) ? Task.FromResult<JsonNode?>(new JsonObject()) : throw new RpcException("unknown_method", $"no method named '{method}'");
        var concierge = ConciergeService.Route(Window, () => null);
        return CompanionHost.Route(concierge, (_, _, _) => Task.FromResult<JsonNode?>(new JsonArray()), () => link.Status());
    }

    private async Task<string> StatusAsync(CloudLink link) =>
        await new ConciergeReadTools(_bus, RealRoute(link), _db.ConnectionString, remote: true, companion: true).CallAsync("system_status", [], Ct);

    [Fact]
    public async Task TheWindowAloneDoesNotServeLinkStatus_SoTheCompanionRouteMustOfferIt()
    {
        Assert.False(UiRpc.Handles("link.status"));
        await using var link = new CloudLink(_db.Dir, (_, _, _) => Task.FromResult<JsonNode?>(null), new AppEvents());
        var answer = await RealRoute(link)("link.status", null, Ct);
        Assert.NotNull(answer);
    }

    [Fact]
    public async Task SystemStatus_WhenAttached_SaysSoWithTheSafeFields_AndNoSecret()
    {
        var dir = Path.Combine(_db.Dir, "attached");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "cloud-link.json"),
            """{"url":"https://manage.example.test/","instanceId":"inst-abc123","secret":"SECRET-LINK-KEY-1","instanceName":"DJLHP","org":"DJL Systems","workgroup":"Engineering"}""");
        await using var link = new CloudLink(dir, (_, _, _) => Task.FromResult<JsonNode?>(null), new AppEvents());
        var status = await StatusAsync(link);
        Assert.Contains("Cloud Link: state ", status);
        Assert.DoesNotContain("Cloud Link: state not available", status);
        Assert.Contains("organization DJL Systems", status);
        Assert.Contains("workgroup Engineering", status);
        Assert.Contains("computer ", status);
        Assert.Contains("signed calls ", status);
        Assert.DoesNotContain("SECRET-LINK-KEY-1", status);
        Assert.DoesNotContain("inst-abc123", status);
    }

    [Fact]
    public async Task SystemStatus_WhenNotAttached_SaysItIsOff()
    {
        await using var link = new CloudLink(Path.Combine(_db.Dir, "none"), (_, _, _) => Task.FromResult<JsonNode?>(null), new AppEvents());
        var status = await StatusAsync(link);
        Assert.Contains("Cloud Link: state off", status);
        Assert.DoesNotContain("Cloud Link: state not available", status);
        Assert.DoesNotContain("organization", status);
    }

    [Fact]
    public async Task TheRoute_CutsLinkStatusToTheSafeFields()
    {
        var full = new JsonObject
        {
            ["state"] = "starting", ["org"] = "Acme", ["code"] = "ATTACH-CODE-5", ["pairUrl"] = "https://x.test/attach?code=ATTACH-CODE-5",
            ["instanceId"] = "inst-1", ["instanceName"] = "n", ["viewers"] = new JsonArray("pat"), ["error"] = "boom", ["accessToken"] = "TOKEN-9",
            ["awaiting"] = new JsonObject { ["x"] = 1 }, ["signing"] = "warn", ["allows"] = new JsonObject { ["yawbleAgent"] = true },
        };
        var route = CompanionHost.Route((_, _, _) => throw new InvalidOperationException(), (_, _, _) => throw new InvalidOperationException(), () => full);
        var safe = (await route("link.status", null, Ct))!.AsObject();
        Assert.Equal(["allows", "org", "signing", "state"], safe.Select(kv => kv.Key).Order(StringComparer.Ordinal).ToArray());
        foreach (var bad in new[] { "code", "pairUrl", "instanceId", "instanceName", "viewers", "error", "accessToken", "awaiting" })
            Assert.False(safe.ContainsKey(bad), bad);
        Assert.All(CompanionHost.LinkStatusFields, f => Assert.DoesNotContain("token", f, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ACloudLinkViewerStillCannotReadLinkStatus()
    {
        Assert.Equal(RemoteAccess.LinkLocalOnly, RemoteAccess.Refusal("link.status", null, RemoteAccess.Full));
        Assert.NotNull(RemoteAccess.Refusal("link.status", null, RemoteAccess.Read));
        Assert.False(RemoteAccess.OnAllowList("link.status"));
    }
}
