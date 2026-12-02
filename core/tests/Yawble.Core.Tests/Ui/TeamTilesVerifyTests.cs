using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Ipc;
using Yawble.Core.Link;
using Yawble.Core.Policy;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Ui;
using Xunit;

namespace Yawble.Core.Tests.Ui;

/// <summary>
/// The Teams list's tile size, bypass inputs for app.setTeamTiles beyond TeamTilesTests: negatives, null, numeric text,
/// booleans, huge numbers, a reset given as text, no arguments, and stored text in other number forms. Nothing raw is
/// stored: what is kept is always "w,h" of whole numbers within the limits.
/// </summary>
public sealed class TeamTilesVerifyTests : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly TempDb _db = new();
    private BusEngine _bus = null!;
    private RpcDispatcher _rpc = null!;

    public async ValueTask InitializeAsync()
    {
        _bus = new BusEngine(new BusStore(_db.ConnectionString), new ScriptedRunner(),
            new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(100), IdleOffer = false });
        await _bus.StartAsync(Ct);
        var terminals = new TerminalHub(new AppEvents());
        var home = OperatingSystem.IsWindows() ? @"C:\Users\pat" : "/home/pat";
        var dataDir = OperatingSystem.IsWindows() ? @"C:\Users\pat\AppData\Local\Yawble\data" : "/home/pat/.local/share/yawble/data";
        var install = OperatingSystem.IsWindows() ? @"C:\Program Files\Yawble" : "/opt/yawble";
        var ui = new UiRpc(_bus, new PolicyStore(_db.ConnectionString), new MemberLayouts(dataDir, install, home), new FakeModelCredentials(),
            new FakeHostTerminals(terminals, TimeSpan.FromMilliseconds(5)), new FakeInteractiveSessions(terminals, _bus), terminals, 16_384);
        _rpc = new RpcDispatcher(new Yawble.Core.Sandboxing.SandboxPlatformInfo(), () => [], ui: ui);
    }

    public async ValueTask DisposeAsync()
    {
        await _bus.DisposeAsync();
        _db.Dispose();
    }

    private async Task<JsonNode?> Call(string method, JsonObject? args) => await _rpc.DispatchAsync(method, args, Ct);

    private string? RawStored()
    {
        using var c = Yawble.Core.Storage.Db.Open(_db.ConnectionString);
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT value FROM app_meta WHERE key = @k;";
        cmd.Parameters.AddWithValue("@k", BusStore.TeamTilesKey);
        return cmd.ExecuteScalar() as string;
    }

    [Fact]
    public async Task BypassInputs_AreRefused_AndTheKeptTextStaysExact()
    {
        await Call("app.setTeamTiles", new JsonObject { ["w"] = 500, ["h"] = 300 });
        Assert.Equal("500,300", RawStored());
        var bad = new[]
        {
            "{\"w\":-1,\"h\":300}", "{\"w\":500,\"h\":-300}", "{\"w\":-500,\"h\":-300}", "{\"w\":0,\"h\":0}",
            "{\"w\":null,\"h\":300}", "{\"w\":500,\"h\":null}", "{\"w\":\"400\",\"h\":300}", "{\"w\":400,\"h\":\"300\"}",
            "{\"w\":true,\"h\":300}", "{\"w\":[400],\"h\":300}", "{\"w\":{\"v\":400},\"h\":300}",
            "{\"w\":1e20,\"h\":300}", "{\"w\":2147483648,\"h\":300}", "{\"w\":-2147483649,\"h\":300}", "{\"w\":400,\"h\":4294967596}",
            "{\"w\":\"NaN\",\"h\":300}", "{\"w\":\"Infinity\",\"h\":300}", "{\"w\":\"400,350\",\"h\":300}",
            "{\"reset\":\"true\"}", "{\"reset\":1}", "{\"h\":300}", "{}",
        };
        foreach (var text in bad)
        {
            var args = JsonNode.Parse(text)!.AsObject();
            await Assert.ThrowsAsync<RpcException>(() => Call("app.setTeamTiles", args));
            Assert.Equal("500,300", RawStored());
        }
        await Assert.ThrowsAsync<RpcException>(() => Call("app.setTeamTiles", null));
        Assert.Equal("500,300", RawStored());
    }

    [Fact]
    public async Task AWholeNumberWrittenWithZeroFraction_IsKeptAsAWholeNumber_AndResetWinsOverASize()
    {
        await Call("app.setTeamTiles", JsonNode.Parse("{\"w\":400.0,\"h\":350.0}")!.AsObject());
        Assert.Equal("400,350", RawStored());
        // reset:false with a size keeps the size; reset:true forgets whatever else is sent.
        await Call("app.setTeamTiles", new JsonObject { ["reset"] = false, ["w"] = 600, ["h"] = 400 });
        Assert.Equal("600,400", RawStored());
        var answer = await Call("app.setTeamTiles", new JsonObject { ["reset"] = true, ["w"] = 99999, ["h"] = -1 });
        Assert.Null(answer!["size"]);
        Assert.Null(RawStored());
    }

    [Fact]
    public void StoredTextInOtherNumberForms_ReadsAsNone()
    {
        using var store = new BusStore(_db.ConnectionString);
        foreach (var text in new[] { "+400,350", " 400,350", "400,350 ", "400,350\n", "0x190,350", "400.0,350", "4e2,350",
                     "\u0664\u0660\u0660,350", "400;350", "400,", ",350", "279,350", "4097,350", "400,199", "400,641", "99999999999,350" })
        {
            using (var c = Yawble.Core.Storage.Db.Open(_db.ConnectionString))
            using (var cmd = c.CreateCommand())
            {
                cmd.CommandText = "INSERT INTO app_meta (key, value) VALUES (@k, @v) ON CONFLICT(key) DO UPDATE SET value = @v;";
                cmd.Parameters.AddWithValue("@k", BusStore.TeamTilesKey);
                cmd.Parameters.AddWithValue("@v", text);
                cmd.ExecuteNonQuery();
            }
            Assert.Null(store.TeamTiles());
        }
    }

    [Fact]
    public void AVisitor_MayNotKeepOrResetTheSize_WhateverItSends()
    {
        foreach (var args in new[] { new JsonObject { ["w"] = 400, ["h"] = 350 }, new JsonObject { ["reset"] = true }, new JsonObject(), null })
            Assert.Equal(RemoteAccess.ReadOnlyRefusal, RemoteAccess.Refusal("app.setTeamTiles", args, CloudAllows.None, RemoteAccess.Read));
        // An unknown access is refused before anything runs (CloudLink.AnswerAsync), and the method is not a read.
        Assert.False(Yawble.Core.Provenance.AuditLog.IsReadOnly("app.setTeamTiles", new JsonObject { ["reset"] = true }));
    }
}
