using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Yawble.Core.Bus;
using Yawble.Core.Ipc;
using Yawble.Core.Link;
using Yawble.Core.Policy;
using Yawble.Core.Provenance;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Ui;
using Yawble.Core.Uploads;
using Xunit;

namespace Yawble.Core.Tests.Uploads;

/// <summary>
/// The calls that send a file in pieces, through the real dispatcher (bus engine, documents and audit log on a temp
/// folder; fake runners and terminals) and through the Cloud Link's call handler (driven directly: no socket, no
/// network): a call that names an upload does what the same call carrying the content does, with the same refusals
/// and the same audit rows; the pieces write no audit row; an upload is its caller's alone.
/// </summary>
public sealed class UploadRpcTests : IAsyncLifetime
{
    private readonly TempDb _db = new();
    private BusEngine _bus = null!;
    private RpcDispatcher _rpc = null!;
    private UploadStore _store = null!;
    private CloudLink _link = null!;
    private long _team;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        var appRoot = Path.Combine(_db.Dir, "app");
        Directory.CreateDirectory(appRoot);
        var terminals = new TerminalHub(new AppEvents());
        var policies = new PolicyStore(_db.ConnectionString);
        BusEngine? busRef = null;
        var runner = new FakePtyRunner(terminals, id => busRef!.MemberAsync(id).GetAwaiter().GetResult()?.Cli ?? "claude", ticks: 1, tick: TimeSpan.FromMilliseconds(10));
        _bus = await BusHost.StartAsync(_db.ConnectionString, _ => null, null, launcher: null, runner, () => 4, appDataRoot: appRoot);
        busRef = _bus;
        var home = OperatingSystem.IsWindows() ? @"C:\Users\pat" : "/home/pat";
        var ui = new UiRpc(_bus, policies, new MemberLayouts(Path.Combine(appRoot, "data"), _db.Dir, home), new FakeModelCredentials(),
            new FakeHostTerminals(terminals, TimeSpan.FromMilliseconds(5)), new FakeInteractiveSessions(terminals, _bus), terminals, 16_384);
        _store = new UploadStore(Path.Combine(appRoot, "data", "uploads"));
        _rpc = new RpcDispatcher(new Sandboxing.SandboxPlatformInfo(), () => [], ui: ui, audit: new AuditLog(_db.ConnectionString), uploads: new UploadRpc(_store));
        Directory.CreateDirectory(Path.Combine(_db.Dir, "link"));
        _link = new CloudLink(Path.Combine(_db.Dir, "link"), (method, p, ct) => _rpc.DispatchAsAsync(Actor.Current ?? Actor.Window, method, p, ct), new AppEvents());
        _team = await _bus.CreateTeamAsync("web", "Manager", "claude", null, Ct);
    }

    public async ValueTask DisposeAsync()
    {
        await _link.DisposeAsync();
        await _bus.DisposeAsync();
        _db.Dispose();
    }

    private static readonly Actor Viewer = Actor.CloudViewer("pat@example.com", "full", "s1");

    private async Task<JsonObject> As(Actor actor, string method, JsonObject p) => (await _rpc.DispatchAsAsync(actor, method, p, Ct))!.AsObject();

    private async Task<RpcException> Refused(Actor actor, string method, JsonObject p) =>
        await Assert.ThrowsAsync<RpcException>(() => _rpc.DispatchAsAsync(actor, method, p, Ct));

    /// <summary>Sends <paramref name="content"/> in pieces as <paramref name="actor"/>; the upload's id.</summary>
    private async Task<string> Send(Actor actor, byte[] content, int piece = 1000)
    {
        var id = (await As(actor, "uploads.begin", new JsonObject { ["size"] = content.Length }))["id"]!.GetValue<string>();
        for (var (at, index) = (0, 0); at < content.Length; at += piece, index++)
            await As(actor, "uploads.chunk", new JsonObject { ["id"] = id, ["index"] = index, ["base64"] = Convert.ToBase64String(content, at, Math.Min(piece, content.Length - at)) });
        return id;
    }

    private string DocsFile(string relative) => Path.Combine(_bus.Repos!.TeamRoot("web"), Yawble.Core.Teams.TeamDocuments.Folder, relative);

    private List<(string Via, string? User, string Method, string? Target, string Outcome)> AuditRows()
    {
        using var c = new SqliteConnection(_db.ConnectionString);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT via, user_name, method, target, outcome FROM audit_log ORDER BY id;";
        using var r = cmd.ExecuteReader();
        var rows = new List<(string, string?, string, string?, string)>();
        while (r.Read()) rows.Add((r.GetString(0), r.IsDBNull(1) ? null : r.GetString(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3), r.GetString(4)));
        return rows;
    }

    private static byte[] Bytes(int n) => [.. Enumerable.Range(0, n).Select(i => (byte)(i * 7 + 3))];

    [Fact]
    public async Task ADocumentSentInPieces_IsTheSameDocument_WithTheSameAnswerAndAuditRow_AsOneSentWhole()
    {
        var content = Bytes(4321);
        var inline = await As(Viewer, "docs.upload", new JsonObject { ["teamId"] = _team, ["name"] = "whole.bin", ["base64"] = Convert.ToBase64String(content) });

        var id = await Send(Viewer, content);
        var pieces = await As(Viewer, "docs.upload", new JsonObject { ["teamId"] = _team, ["name"] = "pieces.bin", ["uploadId"] = id });

        Assert.Equal("whole.bin", inline["path"]!.GetValue<string>());
        Assert.Equal("pieces.bin", pieces["path"]!.GetValue<string>());
        Assert.Equal(content, await File.ReadAllBytesAsync(DocsFile("whole.bin"), Ct));
        Assert.Equal(content, await File.ReadAllBytesAsync(DocsFile("pieces.bin"), Ct));
        // The upload is used up, and its file gone.
        Assert.Equal(0, _store.Open);

        // One audit row per document, the same but for the name; none for the pieces.
        var rows = AuditRows();
        Assert.Equal(["docs.upload", "docs.upload"], rows.Select(r => r.Method));
        Assert.Equal(rows[0] with { Target = rows[0].Target!.Replace("whole.bin", "pieces.bin") }, rows[1]);
        Assert.Equal(("cloud", "pat@example.com", "done"), (rows[1].Via, rows[1].User, rows[1].Outcome));
    }

    [Fact]
    public async Task ADocumentSentInPieces_IsRefusedAsOneSentWholeIs()
    {
        // A folder that is not there: the same refusal either way, and the upload is used up.
        var whole = await Refused(Viewer, "docs.upload", new JsonObject { ["teamId"] = _team, ["path"] = "missing", ["name"] = "a.bin", ["base64"] = "AQID" });
        var id = await Send(Viewer, [1, 2, 3]);
        var pieces = await Refused(Viewer, "docs.upload", new JsonObject { ["teamId"] = _team, ["path"] = "missing", ["name"] = "a.bin", ["uploadId"] = id });
        Assert.Equal((whole.Code, whole.Message), (pieces.Code, pieces.Message));
        Assert.Equal(0, _store.Open);

        // A name already there gets " (2)" either way.
        await As(Viewer, "docs.upload", new JsonObject { ["teamId"] = _team, ["name"] = "a.bin", ["base64"] = "AQID" });
        var again = await As(Viewer, "docs.upload", new JsonObject { ["teamId"] = _team, ["name"] = "a.bin", ["uploadId"] = await Send(Viewer, [4, 5]) });
        Assert.Equal("a (2).bin", again["path"]!.GetValue<string>());

        var rows = AuditRows();
        Assert.Equal(rows[0], rows[1]);
        Assert.StartsWith("refused: ", rows[0].Outcome);
    }

    [Fact]
    public async Task AnUploadThatIsNotThere_OrNotWhole_RefusesTheCall_AndTheRefusalIsAudited()
    {
        var none = await Refused(Viewer, "docs.upload", new JsonObject { ["teamId"] = _team, ["name"] = "a.bin", ["uploadId"] = "00000000000000000000000000000000" });
        Assert.Equal("bad_params", none.Code);

        var id = (await As(Viewer, "uploads.begin", new JsonObject { ["size"] = 6 }))["id"]!.GetValue<string>();
        await As(Viewer, "uploads.chunk", new JsonObject { ["id"] = id, ["index"] = 0, ["base64"] = "AQID" });
        var partial = await Refused(Viewer, "docs.upload", new JsonObject { ["teamId"] = _team, ["name"] = "a.bin", ["uploadId"] = id });
        Assert.Equal("bad_params", partial.Code);

        Assert.False(File.Exists(DocsFile("a.bin")));
        Assert.Equal(0, _store.Open);
        Assert.All(AuditRows(), r => Assert.Equal(("docs.upload", true), (r.Method, r.Outcome.StartsWith("refused: bad_params"))));
        Assert.Equal(2, AuditRows().Count);
    }

    [Fact]
    public async Task ACallWithBothTheContentAndAnUpload_IsRefused_AndTheUploadEnds()
    {
        var id = await Send(Viewer, [1, 2, 3]);
        var e = await Refused(Viewer, "docs.upload", new JsonObject { ["teamId"] = _team, ["name"] = "a.bin", ["base64"] = "BAUG", ["uploadId"] = id });
        Assert.Equal("bad_params", e.Code);
        Assert.False(File.Exists(DocsFile("a.bin")));
        Assert.Equal(0, _store.Open);
    }

    [Fact]
    public async Task ADocumentsTextSentInPieces_IsWrittenAsTextSentWhole()
    {
        var text = "# Notes\n\n" + string.Concat(Enumerable.Repeat("caf\u00e9 \u2603 \ud83d\ude00 line\n", 300));
        // Pieces cut in the middle of a character's bytes.
        var id = await Send(Viewer, Encoding.UTF8.GetBytes(text), piece: 7);
        var pieces = await As(Viewer, "docs.write", new JsonObject { ["teamId"] = _team, ["path"] = "pieces.md", ["uploadId"] = id });
        var whole = await As(Viewer, "docs.write", new JsonObject { ["teamId"] = _team, ["path"] = "whole.md", ["text"] = text });

        Assert.Equal(text, pieces["text"]!.GetValue<string>());
        Assert.Equal(whole["text"]!.GetValue<string>(), pieces["text"]!.GetValue<string>());
        Assert.Equal(await File.ReadAllBytesAsync(DocsFile("whole.md"), Ct), await File.ReadAllBytesAsync(DocsFile("pieces.md"), Ct));
    }

    [Fact]
    public async Task TextThatIsNotUtf8_IsRefused()
    {
        var id = await Send(Viewer, [0x41, 0xFF, 0xFE, 0x42]);
        var e = await Refused(Viewer, "docs.write", new JsonObject { ["teamId"] = _team, ["path"] = "bad.md", ["uploadId"] = id });
        Assert.Equal("bad_params", e.Code);
        Assert.False(File.Exists(DocsFile("bad.md")));
    }

    [Theory]
    [InlineData("concierge.send")]
    [InlineData("bus.tellManager")]
    [InlineData("bus.answer")]
    public async Task AMessagesImagesSentInPieces_BecomeTheCallThatCarriesThem(string method)
    {
        byte[] png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, .. Bytes(3000)];
        var rpc = new UploadRpc(_store);
        var id = await Send(Viewer, png);
        var p = new JsonObject
        {
            ["teamId"] = _team, ["text"] = "look",
            ["images"] = new JsonArray(new JsonObject { ["name"] = "small.png", ["base64"] = "iVBORw0KGgo=" }, new JsonObject { ["name"] = "large.png", ["uploadId"] = id }),
        };
        rpc.Resolve(Viewer, method, p);

        var whole = new JsonObject
        {
            ["teamId"] = _team, ["text"] = "look",
            ["images"] = new JsonArray(new JsonObject { ["name"] = "small.png", ["base64"] = "iVBORw0KGgo=" }, new JsonObject { ["name"] = "large.png", ["base64"] = Convert.ToBase64String(png) }),
        };
        Assert.Equal(whole.ToJsonString(), p.ToJsonString());
        // ...and it is what the message's own check of its images takes.
        Assert.Equal(png, Attachments.Read(p)[1].Bytes);
        Assert.Equal(0, _store.Open);
    }

    [Theory]
    [InlineData("scripts.write", "text")]
    [InlineData("scripts.import", "file")]
    [InlineData("backlog.add", "body")]
    [InlineData("backlog.edit", "body")]
    public void ALongTextSentInPieces_BecomesTheCallsOwnField(string method, string field)
    {
        var rpc = new UploadRpc(_store);
        var text = "{\"a\": \"\u00e9\"}\n";
        var id = _store.Begin(UploadRpc.Owner(Viewer), Encoding.UTF8.GetByteCount(text));
        _store.Chunk(UploadRpc.Owner(Viewer), id, 0, Convert.ToBase64String(Encoding.UTF8.GetBytes(text)));
        var p = new JsonObject { ["id"] = 5, ["uploadId"] = id };
        rpc.Resolve(Viewer, method, p);
        Assert.Equal(new JsonObject { ["id"] = 5, [field] = text }.ToJsonString(), p.ToJsonString());
    }

    [Fact]
    public async Task ACallThatTakesNoUpload_IsLeftAsItIs_AndTheUploadStaysItsCallers()
    {
        var id = await Send(Viewer, [1, 2, 3]);
        var p = new JsonObject { ["teamId"] = _team, ["uploadId"] = id };
        new UploadRpc(_store).Resolve(Viewer, "docs.list", p);
        Assert.Equal(id, p["uploadId"]!.GetValue<string>());
        Assert.Equal(1, _store.Open);
    }

    [Fact]
    public async Task AnUploadIsItsCallersAlone_AnotherViewAnotherPersonAndTheWindowCannotUseIt()
    {
        var id = await Send(Viewer, [1, 2, 3]);
        foreach (var other in new[]
                 {
                     Actor.CloudViewer("pat@example.com", "full", "s2"),     // the same person's other view
                     Actor.CloudViewer("sam@example.com", "full", "s1"),     // another person
                     Actor.Window,
                 })
        {
            Assert.Equal("bad_params", (await Refused(other, "uploads.chunk", new JsonObject { ["id"] = id, ["index"] = 1, ["base64"] = "BAUG" })).Code);
            Assert.Equal("bad_params", (await Refused(other, "docs.upload", new JsonObject { ["teamId"] = _team, ["name"] = "stolen.bin", ["uploadId"] = id })).Code);
            Assert.False((await As(other, "uploads.cancel", new JsonObject { ["id"] = id }))["cancelled"]!.GetValue<bool>());
        }
        Assert.False(File.Exists(DocsFile("stolen.bin")));

        // Its own caller still has it.
        await As(Viewer, "docs.upload", new JsonObject { ["teamId"] = _team, ["name"] = "mine.bin", ["uploadId"] = id });
        Assert.Equal([1, 2, 3], await File.ReadAllBytesAsync(DocsFile("mine.bin"), Ct));
    }

    [Fact]
    public async Task ACloudCallerWithNoSession_CannotBeginAnUpload()
    {
        var e = await Refused(Actor.CloudViewer("pat@example.com"), "uploads.begin", new JsonObject { ["size"] = 3 });
        Assert.Equal("bad_params", e.Code);
        Assert.Equal(0, _store.Open);
    }

    [Fact]
    public async Task Begin_SaysTheLargestPiece_AndRefusesAFileOverTheLargestDocument()
    {
        var begun = await As(Viewer, "uploads.begin", new JsonObject { ["size"] = 10 });
        Assert.Equal(new UploadLimits().MaxChunkBytes, begun["chunkBytes"]!.GetValue<int>());
        Assert.Equal("too_large", (await Refused(Viewer, "uploads.begin", new JsonObject { ["size"] = Yawble.Core.Teams.TeamDocuments.MaxUploadBytes + 1 })).Code);
        Assert.Equal("bad_params", (await Refused(Viewer, "uploads.begin", new JsonObject { ["size"] = "3" })).Code);
        Assert.Equal("bad_params", (await Refused(Viewer, "uploads.begin", new JsonObject())).Code);
    }

    // ---------- through the Cloud Link ----------

    private async Task<JsonObject> Relayed(string session, string method, JsonObject? p, string access = "full", string user = "pat@example.com")
    {
        JsonObject? sent = null;
        var call = new JsonObject { ["type"] = "call", ["session"] = session, ["id"] = 1, ["method"] = method, ["params"] = p, ["user"] = user, ["access"] = access };
        await _link.AnswerAsync(call, m => { sent = m; return Task.CompletedTask; }, Ct);
        return sent!;
    }

    [Fact]
    public async Task OverTheLink_AFullViewerSendsADocumentInPieces_AndOnlyTheDocumentIsRecorded()
    {
        var content = Bytes(2500);
        var begun = await Relayed("s1", "uploads.begin", new JsonObject { ["size"] = content.Length });
        var id = begun["result"]!["id"]!.GetValue<string>();
        for (var i = 0; i < 3; i++)
        {
            var piece = await Relayed("s1", "uploads.chunk", new JsonObject { ["id"] = id, ["index"] = i, ["base64"] = Convert.ToBase64String(content, i * 1000, Math.Min(1000, content.Length - i * 1000)) });
            Assert.Null(piece["error"]);
        }
        // Another view of the same person, and another person, cannot use it.
        Assert.Equal("bad_params", (await Relayed("s2", "docs.upload", new JsonObject { ["teamId"] = _team, ["name"] = "x.bin", ["uploadId"] = id }))["error"]!["code"]!.GetValue<string>());
        Assert.Equal("bad_params", (await Relayed("s1", "uploads.chunk", new JsonObject { ["id"] = id, ["index"] = 3, ["base64"] = "AA==" }, user: "sam@example.com"))["error"]!["code"]!.GetValue<string>());

        var done = await Relayed("s1", "docs.upload", new JsonObject { ["teamId"] = _team, ["name"] = "doc.bin", ["uploadId"] = id });
        Assert.Equal("doc.bin", done["result"]!["path"]!.GetValue<string>());
        Assert.Equal(content, await File.ReadAllBytesAsync(DocsFile("doc.bin"), Ct));

        // The audit log: the two documents (one refused), nothing for begin or the pieces.
        Assert.All(AuditRows(), r => Assert.Equal("docs.upload", r.Method));
        // The link's own audit file: the calls that ran and changed something, and refusals; no line per piece that ran.
        var lines = await File.ReadAllLinesAsync(_link.AuditFile, Ct);
        Assert.DoesNotContain(lines, l => l.Contains("\tuploads.") && l.EndsWith("\tdone"));
        Assert.Contains(lines, l => l.Contains("\tpat@example.com\tdocs.upload\tdone"));
    }

    [Theory]
    [InlineData("uploads.begin")]
    [InlineData("uploads.chunk")]
    [InlineData("uploads.cancel")]
    public async Task OverTheLink_AReadOnlyViewer_CannotSendPieces(string method)
    {
        var reply = await Relayed("v1", method, new JsonObject { ["size"] = 3, ["id"] = "00000000000000000000000000000000", ["index"] = 0, ["base64"] = "AQID" }, access: "read");
        Assert.Equal("remote_refused", reply["error"]!["code"]!.GetValue<string>());
        Assert.Equal(RemoteAccess.ReadOnlyRefusal, reply["error"]!["message"]!.GetValue<string>());
        Assert.Equal(0, _store.Open);
        Assert.Null(RemoteAccess.Refusal(method, null, Yawble.Core.Link.CloudAllows.None, RemoteAccess.Full));
    }
}
