using System.Text.Json;
using System.Text.Json.Nodes;
using Yawble.Core.Board;
using Yawble.Core.Bus;
using Yawble.Core.Ipc;
using Yawble.Core.Tests.Bus;
using Xunit;

namespace Yawble.Core.Tests.Board;

/// <summary>
/// A backlog item's attached files: kept in the data folder's backlog/&lt;label&gt;/ under safe names, at most 10 MB each
/// and 10 an item, gone with the item, and put in the team's documents when it is dispatched, where the Manager's text
/// and its backlog show name them.
/// </summary>
public class BacklogAttachmentsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13];
    private static readonly byte[] Text = "steps to reproduce"u8.ToArray();

    private sealed class Rig : IAsyncDisposable
    {
        public TempDb Db { get; } = new();
        public string Temp { get; } = Directory.CreateTempSubdirectory("yawble-backlog-").FullName;
        public string DataDir => Path.Combine(Temp, "data");
        public string Docs => Path.Combine(Temp, "documents");
        public BusEngine Bus { get; private set; } = null!;
        public BoardStore Store { get; private set; } = null!;
        public BoardService Service { get; private set; } = null!;
        public long TeamId { get; private set; }

        public static async Task<Rig> StartAsync()
        {
            var rig = new Rig();
            rig.Bus = new BusEngine(rig.Db.OpenStore(), new UnavailableRunner());
            await rig.Bus.StartAsync(Ct);
            await rig.Bus.CreateTeamAsync("payments", "Manager", "claude", null, Ct);
            rig.TeamId = (await rig.Bus.TeamsAsync(Ct)).Single().Id;
            rig.Store = new BoardStore(rig.Db.ConnectionString);
            rig.Service = new BoardService(rig.Store, rig.Bus) { DataDir = rig.DataDir, DocumentsOf = _ => Directory.CreateDirectory(rig.Docs).FullName };
            return rig;
        }

        public async Task<JsonObject> Call(string method, object p) =>
            (await Service.DispatchAsync(method, JsonSerializer.SerializeToNode(p)!.AsObject(), Ct))!.AsObject();

        public async Task<long> ReadyItem(string title = "Fix the login form", string body = "It fails on Safari")
        {
            var id = (await Call("backlog.add", new { title, body, type = "Fix" }))["id"]!.GetValue<long>();
            await Call("backlog.edit", new { id, state = "ready" });
            return id;
        }

        public Task<JsonObject> Attach(long id, string name, byte[] bytes) => Call("backlog.attach", new { id, name, base64 = Convert.ToBase64String(bytes) });

        /// <summary>The text of the newest instruction to the Manager.</summary>
        public async Task<string> ToldManager() =>
            JsonNode.Parse((await Bus.MessagesFromAsync(0, 200, Ct)).Last(m => m.Type == "agent.instruction.payments/Manager").Payload)!["text"]!.GetValue<string>();

        public async Task<string> Show(string label)
        {
            var manager = new MemberRef(1, TeamId, "payments", "Manager", MemberRole.Manager);
            return Service.BacklogTool(new RunContext(Bus, 1, manager, []), new JsonObject { ["action"] = "show", ["item"] = label });
        }

        public async ValueTask DisposeAsync()
        {
            await Bus.DisposeAsync();
            Db.Dispose();
            try { Directory.Delete(Temp, recursive: true); } catch (IOException) { }
        }
    }

    private static List<(string Name, long Size, bool Image)> Listed(JsonObject item) =>
        [.. item["attachments"]!.AsArray().Select(a => (a!["name"]!.GetValue<string>(), a["size"]!.GetValue<long>(), a["image"]!.GetValue<bool>()))];

    [Fact]
    public async Task AFileIsAttached_ListedInOrder_ReadBack_AndDetached()
    {
        await using var rig = await Rig.StartAsync();
        var id = await rig.ReadyItem();
        Assert.Empty(Listed(await rig.Call("backlog.item", new { id })));

        await rig.Attach(id, "Screen shot 1.png", Png);
        await rig.Attach(id, "notes.txt", Text);
        var item = await rig.Attach(id, "Screen shot 1.png", Text); // the same name again: "-2", the bytes decide nothing about the name
        Assert.Equal("B001", item["label"]!.GetValue<string>());
        Assert.Equal([("Screen-shot-1.png", Png.Length, true), ("notes.txt", Text.Length, false), ("Screen-shot-1-2.png", Text.Length, false)], Listed(item));
        Assert.True(File.Exists(Path.Combine(rig.DataDir, "backlog", "B001", "Screen-shot-1.png")));
        Assert.Equal(Listed(item), Listed((await rig.Service.DispatchAsync("backlog.list", new JsonObject(), Ct))!.AsArray()[0]!.AsObject()));

        var read = await rig.Call("backlog.attachment", new { id, name = "notes.txt" });
        Assert.Equal("notes.txt", read["name"]!.GetValue<string>());
        Assert.Equal(Text.Length, read["size"]!.GetValue<long>());
        Assert.Equal(Text, Convert.FromBase64String(read["base64"]!.GetValue<string>()));

        var detached = await rig.Call("backlog.detach", new { id, name = "Screen-shot-1.png" });
        Assert.Equal([("notes.txt", Text.Length, false), ("Screen-shot-1-2.png", Text.Length, false)], Listed(detached));
        var missing = await Assert.ThrowsAsync<RpcException>(() => rig.Call("backlog.attachment", new { id, name = "Screen-shot-1.png" }));
        Assert.Equal("not_found", missing.Code);
        // Only a listed name is read: never a path out of the item's folder.
        await Assert.ThrowsAsync<RpcException>(() => rig.Call("backlog.attachment", new { id, name = "..\\..\\yawble.db" }));
    }

    [Fact]
    public void ALargeFile_ComesInPieces() => Assert.Equal("base64", Yawble.Core.Uploads.UploadRpc.FileFields["backlog.attach"]);

    [Fact]
    public async Task ADataPrefix_IsStripped()
    {
        await using var rig = await Rig.StartAsync();
        var id = await rig.ReadyItem();
        var item = await rig.Call("backlog.attach", new { id, name = "paste.png", base64 = "data:image/png;base64," + Convert.ToBase64String(Png) });
        Assert.Equal([("paste.png", Png.Length, true)], Listed(item));
        Assert.Equal(Png, File.ReadAllBytes(Path.Combine(rig.DataDir, "backlog", "B001", "paste.png")));
    }

    [Fact]
    public async Task TooLarge_TooMany_AndEmpty_AreRefusedInPlainWords()
    {
        await using var rig = await Rig.StartAsync();
        var id = await rig.ReadyItem();
        var big = await Assert.ThrowsAsync<RpcException>(() => rig.Attach(id, "video.mp4", new byte[BacklogFiles.MaxBytes + 1]));
        Assert.Equal(("bad_params", "video.mp4 is larger than 10 MB"), (big.Code, big.Message));
        var empty = await Assert.ThrowsAsync<RpcException>(() => rig.Call("backlog.attach", new { id, name = "empty.txt", base64 = "" }));
        Assert.Equal(("bad_params", "empty.txt has no data"), (empty.Code, empty.Message));
        await rig.Attach(id, "exactly.bin", new byte[BacklogFiles.MaxBytes]); // 10 MB itself is allowed

        for (var i = 2; i <= 10; i++) await rig.Attach(id, $"f{i}.txt", Text);
        var many = await Assert.ThrowsAsync<RpcException>(() => rig.Attach(id, "eleventh.txt", Text));
        Assert.Equal(("bad_params", "an item holds at most 10 attachments"), (many.Code, many.Message));
        Assert.Equal(10, Listed(await rig.Call("backlog.item", new { id })).Count);
    }

    [Fact]
    public async Task AFolderOnALink_IsRefused()
    {
        await using var rig = await Rig.StartAsync();
        var id = await rig.ReadyItem();
        var linked = Path.Combine(rig.DataDir, "backlog");
        Yawble.Core.Ops.PathLinks.SeenAsLink.Value = p => string.Equals(p, linked, StringComparison.OrdinalIgnoreCase);
        try
        {
            var e = await Assert.ThrowsAsync<RpcException>(() => rig.Attach(id, "a.txt", Text));
            Assert.Contains("link", e.Message);
            Assert.False(Directory.Exists(linked));
        }
        finally { Yawble.Core.Ops.PathLinks.SeenAsLink.Value = null; }
    }

    [Fact]
    public async Task ArchiveAndRestoreKeepTheFiles_DeleteRemovesThem()
    {
        await using var rig = await Rig.StartAsync();
        var id = await rig.ReadyItem();
        await rig.Attach(id, "a.txt", Text);
        var folder = Path.Combine(rig.DataDir, "backlog", "B001");
        await rig.Call("backlog.archive", new { id });
        await rig.Call("backlog.restore", new { id });
        Assert.True(File.Exists(Path.Combine(folder, "a.txt")));
        await rig.Call("backlog.archive", new { id });
        Assert.True((await rig.Call("backlog.delete", new { id }))["deleted"]!.GetValue<bool>());
        Assert.False(Directory.Exists(folder));
    }

    [Fact]
    public async Task ADispatch_CopiesTheFilesToTheTeamsDocuments_AndTheManagerReadsTheirPaths()
    {
        await using var rig = await Rig.StartAsync();
        var id = await rig.ReadyItem();
        await rig.Attach(id, "shot.png", Png);
        await rig.Attach(id, "log.txt", Text);
        var target = Path.Combine(rig.Docs, "attachments", "B001");
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "stale.txt"), "from before"); // what was there goes first

        await rig.Call("backlog.dispatch", new { id, teamId = rig.TeamId });
        var paths = new[] { Path.Combine(target, "shot.png"), Path.Combine(target, "log.txt") };
        Assert.Equal(paths.Order(), Directory.GetFiles(target).Order());
        Assert.Equal(Png, File.ReadAllBytes(paths[0]));
        var list = "\n\nThe person attached 2 files to this item. Open each with your file-reading tool to read it:\n- " + paths[0] + "\n- " + paths[1];
        Assert.EndsWith(list, await rig.ToldManager());
        Assert.Equal("B001 [ready] [Fix]: Fix the login form\n\nIt fails on Safari" + list, await rig.Show("B001"));

        // Again with one file: the folder is replaced, and one file reads in the singular.
        await rig.Call("backlog.detach", new { id, name = "log.txt" });
        await rig.Call("backlog.dispatch", new { id, teamId = rig.TeamId, again = true });
        Assert.Equal([paths[0]], Directory.GetFiles(target));
        Assert.EndsWith("\n\nThe person attached a file to this item. Open each with your file-reading tool to read it:\n- " + paths[0], await rig.ToldManager());
    }

    [Fact]
    public async Task NoFiles_TheTextsAreAsBefore()
    {
        await using var rig = await Rig.StartAsync();
        var id = await rig.ReadyItem();
        await rig.Call("backlog.dispatch", new { id, teamId = rig.TeamId });
        Assert.EndsWith("Declare the work complete with deliverable_complete when every card is done.", await rig.ToldManager());
        Assert.Equal("B001 [ready] [Fix]: Fix the login form\n\nIt fails on Safari", await rig.Show("B001"));
        Assert.False(Directory.Exists(Path.Combine(rig.Docs, "attachments", "B001")));
    }
}
