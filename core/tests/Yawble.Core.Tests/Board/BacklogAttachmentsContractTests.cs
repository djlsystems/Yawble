using System.Text.Json;
using System.Text.Json.Nodes;
using Yawble.Core.Board;
using Yawble.Core.Bus;
using Yawble.Core.Ipc;
using Yawble.Core.Link;
using Yawble.Core.Provenance;
using Yawble.Core.Tests.Bus;
using Xunit;

namespace Yawble.Core.Tests.Board;

/// <summary>
/// The parts of a backlog item's attachments contract the feature's own tests leave out: unreadable data is refused in
/// plain words, an unknown name is not_found on detach and read, a third clash is "-3", and a cloud viewer may read an
/// item's file but not attach or remove one (both count as changes for the audit log too).
/// </summary>
public class BacklogAttachmentsContractTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly byte[] Text = "steps to reproduce"u8.ToArray();

    private sealed class Rig : IAsyncDisposable
    {
        public TempDb Db { get; } = new();
        public string Temp { get; } = Directory.CreateTempSubdirectory("yawble-backlog-contract-").FullName;
        public BusEngine Bus { get; private set; } = null!;
        public BoardService Service { get; private set; } = null!;

        public static async Task<Rig> StartAsync()
        {
            var rig = new Rig();
            rig.Bus = new BusEngine(rig.Db.OpenStore(), new UnavailableRunner());
            await rig.Bus.StartAsync(Ct);
            rig.Service = new BoardService(new BoardStore(rig.Db.ConnectionString), rig.Bus)
            {
                DataDir = Path.Combine(rig.Temp, "data"),
                DocumentsOf = _ => Directory.CreateDirectory(Path.Combine(rig.Temp, "documents")).FullName,
            };
            return rig;
        }

        public async Task<JsonObject> Call(string method, object p) =>
            (await Service.DispatchAsync(method, JsonSerializer.SerializeToNode(p)!.AsObject(), Ct))!.AsObject();

        public async Task<long> Item() => (await Call("backlog.add", new { title = "Fix the login form", body = "It fails", type = "Fix" }))["id"]!.GetValue<long>();

        public async ValueTask DisposeAsync()
        {
            await Bus.DisposeAsync();
            Db.Dispose();
            try { Directory.Delete(Temp, recursive: true); } catch (IOException) { }
        }
    }

    private static List<string> Names(JsonObject item) => [.. item["attachments"]!.AsArray().Select(a => a!["name"]!.GetValue<string>())];

    [Fact]
    public async Task DataThatIsNotBase64_IsRefusedInPlainWords()
    {
        await using var rig = await Rig.StartAsync();
        var id = await rig.Item();
        var e = await Assert.ThrowsAsync<RpcException>(() => rig.Call("backlog.attach", new { id, name = "log.txt", base64 = "not base64!" }));
        Assert.Equal(("bad_params", "log.txt is not readable file data"), (e.Code, e.Message));
        Assert.Empty(Names(await rig.Call("backlog.item", new { id })));
    }

    [Fact]
    public async Task AnUnknownName_IsNotFound_OnDetachAndRead()
    {
        await using var rig = await Rig.StartAsync();
        var id = await rig.Item();
        // No files at all yet, then one file and another name asked for.
        Assert.Equal("not_found", (await Assert.ThrowsAsync<RpcException>(() => rig.Call("backlog.detach", new { id, name = "a.txt" }))).Code);
        await rig.Call("backlog.attach", new { id, name = "a.txt", base64 = Convert.ToBase64String(Text) });
        Assert.Equal("not_found", (await Assert.ThrowsAsync<RpcException>(() => rig.Call("backlog.detach", new { id, name = "b.txt" }))).Code);
        Assert.Equal("not_found", (await Assert.ThrowsAsync<RpcException>(() => rig.Call("backlog.attachment", new { id, name = "b.txt" }))).Code);
        Assert.Equal(["a.txt"], Names(await rig.Call("backlog.item", new { id })));
    }

    [Fact]
    public async Task ThreeFilesOfOneName_AreNameName2Name3_InTheOrderAdded()
    {
        await using var rig = await Rig.StartAsync();
        var id = await rig.Item();
        JsonObject item = null!;
        foreach (var name in new[] { "shot.png", "z.txt", "shot.png", "shot.png" })
            item = await rig.Call("backlog.attach", new { id, name, base64 = Convert.ToBase64String(Text) });
        Assert.Equal(["shot.png", "z.txt", "shot-2.png", "shot-3.png"], Names(item));
    }

    [Fact]
    public void AViewer_ReadsAnItemsFile_ButCannotAttachOrRemoveOne()
    {
        var p = new JsonObject { ["id"] = 1, ["name"] = "a.txt" };
        Assert.Null(RemoteAccess.Refusal("backlog.attachment", p, CloudAllows.None, RemoteAccess.Read));
        Assert.Null(RemoteAccess.Refusal("backlog.attachment", p, CloudAllows.None, RemoteAccess.Full));
        Assert.Equal(RemoteAccess.ReadOnlyRefusal, RemoteAccess.Refusal("backlog.attach", p, CloudAllows.None, RemoteAccess.Read));
        Assert.Equal(RemoteAccess.ReadOnlyRefusal, RemoteAccess.Refusal("backlog.detach", p, CloudAllows.None, RemoteAccess.Read));
        Assert.Null(RemoteAccess.Refusal("backlog.attach", p, CloudAllows.None, RemoteAccess.Full));
        Assert.Null(RemoteAccess.Refusal("backlog.detach", p, CloudAllows.None, RemoteAccess.Full));
        Assert.True(AuditLog.IsReadOnly("backlog.attachment"));
        Assert.False(AuditLog.IsReadOnly("backlog.attach"));
        Assert.False(AuditLog.IsReadOnly("backlog.detach"));
    }
}
