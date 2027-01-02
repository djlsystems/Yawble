using System.Text.Json.Nodes;
using Xunit;
using Yawble.Core.Bus;
using Yawble.Core.Ipc;
using Yawble.Core.Launch;
using Yawble.Core.Link;
using Yawble.Core.Policy;
using Yawble.Core.Sandboxing;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Launch;
using Yawble.Core.Tests.Tasks;
using Yawble.Core.Ui;

namespace Yawble.Core.Tests.Teams;

/// <summary>What the guided setup needs of an import and of the Ready box: what the file says about setting an entry up, and linking what the person set up at another address and confirmed.</summary>
public partial class TeamImportLinksTests
{
    private const string Mine = "https://mine.test";

    private static RpcDispatcher RpcOf(Pc pc)
    {
        var terminals = new TerminalHub(new AppEvents());
        var home = OperatingSystem.IsWindows() ? @"C:\Users\pat" : "/home/pat";
        var dataDir = OperatingSystem.IsWindows() ? @"C:\Users\pat\AppData\Local\Yawble\data" : "/home/pat/.local/share/yawble/data";
        var install = OperatingSystem.IsWindows() ? @"C:\Program Files\Yawble" : "/opt/yawble";
        var ui = new UiRpc(pc.Engine, new PolicyStore(pc.Db.ConnectionString), new MemberLayouts(dataDir, install, home), new FakeModelCredentials(),
            new FakeHostTerminals(terminals, TimeSpan.FromMilliseconds(5)), new FakeInteractiveSessions(terminals, pc.Engine), terminals, 16_384);
        return new RpcDispatcher(new SandboxPlatformInfo(), () => [], ui: ui);
    }

    private static long AddApi(Pc pc, string name, string address, string kind = "http") =>
        pc.Sql($"INSERT INTO apis (name, base_url, kind, enabled_all, created_at, updated_at) VALUES ('{name}', '{address}', '{kind}', 0, '2026-01-01', '2026-01-01')");

    /// <summary>A file whose team uses the API "api-one" (https://x.test), and another computer that has that service at another address only.</summary>
    private async Task<(Pc Pc, string File, string Key, long Target)> Elsewhere()
    {
        var (_, _, file, ids) = await Original();
        var other = await NewPc("other");
        // other rows first, so that no number here is the file's by chance
        AddApi(other, "pad-one", "https://pad1.test");
        AddApi(other, "pad-two", "https://pad2.test");
        return (other, file, Key("api", ids["api"]), AddApi(other, "My billing", Mine));
    }

    [Fact]
    public async Task AConfirmedTargetAtAnotherAddress_IsLinkedByTheImport_WithTheAuditEntryOfLinkingByHand()
    {
        var (pc, file, key, target) = await Elsewhere();

        var imported = await pc.Engine.ImportTeamAsync(file, null, Ct, goAheadAnyway: true, linking: new ImportLinking([new LinkChoice(key, target, false, Mine)]));

        Assert.True(pc.IsLinked("api", target, imported.TeamId));
        Assert.Equal(1, pc.Audited("integrations.apiEnable"));
        Assert.DoesNotContain(await pc.LinkItems(imported.TeamId), i => i.Link!["key"]!.GetValue<string>() == key);
    }

    [Theory]
    [InlineData("unconfirmed")]
    [InlineData("changed")]
    [InlineData("otherType")]
    [InlineData("gone")]
    [InlineData("withRules")]
    public async Task ATargetThatIsNotWhatWasConfirmed_IsRefused_ByTheImportAndByTheReadyBox(string how)
    {
        var (pc, file, key, target) = await Elsewhere();
        var later = await pc.Engine.ImportTeamAsync(file, "Later", Ct, goAheadAnyway: true, linking: ImportLinking.None);
        if (how == "changed") pc.Sql($"UPDATE apis SET base_url = 'https://elsewhere.test' WHERE id = {target}");
        if (how == "gone") pc.Sql($"DELETE FROM apis WHERE id = {target}");
        if (how == "otherType") target = AddApi(pc, "My site", Mine, "website");
        var (rules, confirmed) = (how == "withRules", how == "unconfirmed" ? null : Mine);

        var import = await Assert.ThrowsAsync<BusRefusal>(() => pc.Engine.ImportTeamAsync(file, "Copy", Ct, goAheadAnyway: true, asCopy: true,
            linking: new ImportLinking([new LinkChoice(key, target, rules, confirmed)])));
        var ready = await Assert.ThrowsAsync<BusRefusal>(() => pc.Engine.ReadyLinkAsync(later.TeamId, key, target, rules, Ct, confirmed));

        Assert.Equal(("bad_link", "bad_link"), (import.Code, ready.Code));
        Assert.Equal(1, pc.Scalar("SELECT count(*) FROM teams")); // nothing was imported
        Assert.Equal(0, pc.Scalar("SELECT count(*) FROM api_teams"));
        Assert.Contains(await pc.LinkItems(later.TeamId), i => i.Link!["key"]!.GetValue<string>() == key);
    }

    [Fact]
    public async Task OverTheWire_ConfirmedService_IsTakenByTheImportAndTheReadyBox_NullIsUnset_AndAWrongTypeIsRefused()
    {
        var (pc, file, key, target) = await Elsewhere();
        var rpc = RpcOf(pc);
        JsonObject Import(JsonNode? confirmed) => new()
        {
            ["path"] = file, ["goAheadAnyway"] = true, ["links"] = new JsonArray(new JsonObject { ["key"] = key, ["targetId"] = target, ["withRules"] = false, ["confirmedService"] = confirmed }),
        };
        Task<JsonNode?> Send(string method, JsonObject p) => rpc.DispatchAsync(method, p, Ct);

        foreach (var method in new[] { "teams.importApply", "teams.importStart" })
        {
            Assert.Equal("bad_params", (await Assert.ThrowsAsync<RpcException>(() => Send(method, Import(5)))).Code);
            Assert.Equal("bad_link", CodeOf(await Assert.ThrowsAnyAsync<Exception>(() => Send(method, Import(null)))));
        }
        await Send("teams.importApply", Import(Mine));
        var team = pc.Scalar("SELECT id FROM teams");
        Assert.True(pc.IsLinked("api", target, team));

        var second = await pc.Engine.ImportTeamAsync(file, "Copy", Ct, goAheadAnyway: true, asCopy: true, linking: ImportLinking.None);
        JsonObject Ready(JsonNode? confirmed) => new() { ["teamId"] = second.TeamId, ["key"] = key, ["targetId"] = target, ["withRules"] = false, ["confirmedService"] = confirmed };
        Assert.Equal("bad_params", (await Assert.ThrowsAsync<RpcException>(() => Send("teams.readyLink", Ready(true)))).Code);
        Assert.Equal("bad_link", CodeOf(await Assert.ThrowsAnyAsync<Exception>(() => Send("teams.readyLink", Ready(null)))));
        await Send("teams.readyLink", Ready(Mine));
        Assert.True(pc.IsLinked("api", target, second.TeamId));
        Assert.DoesNotContain(await pc.LinkItems(second.TeamId), i => i.Link!["key"]!.GetValue<string>() == key);
    }

    [Theory]
    [InlineData("cli", "auth token")]
    [InlineData("mcp", "delete_*")]
    public async Task ReadyLink_AnswersALineForEachAllowedActionThatWasNotAdded(string sort, string refused)
    {
        var (pc, _, file, id) = await WithRule(sort, refused);
        // a server's pattern has no check that a file's pattern can fail: the database refuses this one
        if (sort == "mcp") pc.Sql($"CREATE TRIGGER block_rule BEFORE INSERT ON mcp_rules WHEN NEW.pattern = '{refused}' BEGIN SELECT RAISE(ABORT, 'blocked on purpose'); END");
        var rpc = RpcOf(pc);
        async Task<(long Team, JsonObject Answer)> LinkCopy(string name, bool withRules)
        {
            var copy = await pc.Engine.ImportTeamAsync(file, name, Ct, goAheadAnyway: true, asCopy: true, linking: ImportLinking.None);
            var answer = await rpc.DispatchAsync("teams.readyLink", new JsonObject { ["teamId"] = copy.TeamId, ["key"] = Key(sort, id), ["targetId"] = id, ["withRules"] = withRules }, Ct);
            return (copy.TeamId, answer!.AsObject());
        }

        var (team, said) = await LinkCopy("With rules", true);

        Assert.True(said["ok"]!.GetValue<bool>());
        var note = Assert.Single(said["notes"]!.AsArray())!.GetValue<string>();
        Assert.StartsWith($"The allowed action '{refused}' of {sort}-one was not added: ", note);
        Assert.Equal(1, RuleCount(pc, sort, id, team));
        Assert.Empty((await LinkCopy("Without rules", false)).Answer["notes"]!.AsArray());
    }

    [Fact]
    public async Task LinkTarget_SaysWhatACandidateSays_AndItsServiceSentBackIsAcceptedByTheReadyBox()
    {
        var (pc, file, key, target) = await Elsewhere();
        Task<JsonNode?> Look(JsonNode? type, JsonNode? id) => pc.Engine.Integrations!.DispatchAsync("integrations.linkTarget", new JsonObject { ["type"] = type, ["id"] = id }, Ct);

        var look = (await Look("api", target))!;
        Assert.Equal($$"""{"id":{{target}},"name":"My billing","service":"https://mine.test","account":null,"works":true}""", look.ToJsonString());
        var imported = await pc.Engine.ImportTeamAsync(file, null, Ct, goAheadAnyway: true, linking: ImportLinking.None);
        await pc.Engine.ReadyLinkAsync(imported.TeamId, key, target, false, Ct, look["service"]!.GetValue<string>());
        Assert.True(pc.IsLinked("api", target, imported.TeamId));

        // a mailbox's Connection, with its servers and account; one that must be connected again
        pc.Add("email", "Support");
        var mail = pc.Scalar("SELECT id FROM connections WHERE kind = 'email'");
        pc.Sql($"UPDATE connections SET status = 'needs_reconnect' WHERE id = {mail}");
        var box = (await Look("connection", mail))!;
        Assert.Equal(("imap.x.test:993 \u00b7 smtp.x.test:587", "ann@x.test", false), (box["service"]!.GetValue<string>(), box["account"]!.GetValue<string>(), box["works"]!.GetValue<bool>()));

        foreach (var (type, id) in new (JsonNode?, JsonNode?)[] { ("program", target), (null, target), (5, target), ("website", target), ("api", 999_999), ("api", null), ("api", "x") })
            Assert.Equal("bad_params", (await Assert.ThrowsAsync<RpcException>(() => Look(type?.DeepClone(), id?.DeepClone()))).Code);
    }

    private static string CodeOf(Exception e) => e is BusRefusal b ? b.Code : Assert.IsType<RpcException>(e).Code;

    [Fact]
    public async Task AMissingConnection_WithAConfirmedChoice_DoesNotRefuseTheImport()
    {
        var (_, target, file, sourceConn) = await WithProgram();
        // a mailbox's Connection: never a candidate for a secret one
        target.Add("email", "Support");
        var mail = target.Scalar("SELECT id FROM connections WHERE kind = 'email'");
        const string line = "imap.x.test:993 \u00b7 smtp.x.test:587";
        ImportLinking Pick(string? confirmed) => new([new LinkChoice(Key("connection", sourceConn), mail, false, confirmed)]);

        Assert.Equal("bad_link", (await Assert.ThrowsAsync<BusRefusal>(() => target.Engine.ImportTeamAsync(file, "Alpha", Ct, linking: Pick(null)))).Code);
        Assert.NotEqual(0, (await target.Engine.ImportTeamAsync(file, "Alpha", Ct, linking: Pick(line))).TeamId);
    }

    // ---- what the preview and the Ready box say about setting an entry up

    [Fact]
    public async Task ThePreviewAndAReadyItem_SayTheSameSetup_AndAnItemStoredBeforeHasNoUses()
    {
        var source = await NewPc("source");
        var alpha = await source.Engine.CreateTeamAsync("Alpha", ct: Ct);
        var conn = source.Sql("INSERT INTO connections (name, store_key, kind, fields, setup_note, created_at, updated_at) VALUES ('Search key', 's1', 'secret', '[{\"key\":\"key\",\"label\":\"Key\",\"secret\":true},{\"key\":\"user\",\"label\":\"User\",\"secret\":false,\"value\":\"ann@x.test\"}]', 'Ask Ann for a key', 't', 't')");
        var api = source.Sql($"INSERT INTO apis (name, base_url, docs_url, kind, auth, connection_id, enabled_all, created_at, updated_at) VALUES ('Search', 'https://search.test/v1', 'https://docs.search.test', 'http', '{{\"type\":\"header\",\"name\":\"X-Search-Key\"}}', {conn}, 0, 't', 't')");
        source.Link("api", api, alpha);
        var mcp = source.Sql("INSERT INTO mcp_servers (name, command, url, transport, auth, enabled_all, created_at, updated_at) VALUES ('Remote', '', 'https://mcp.test/mcp', 'http', '{\"type\":\"oauth\",\"header\":null}', 0, 't', 't')");
        source.Link("mcp", mcp, alpha);
        var file = await Export(source, alpha);
        var pc = await NewPc("target");

        var preview = (await RpcOf(pc).DispatchAsync("teams.importPreview", new JsonObject { ["path"] = file }, Ct))!["links"]!.AsArray();
        var link = preview.Single(l => l!["type"]!.GetValue<string>() == "api")!.AsObject();
        Assert.Equal("""{"connectionKind":null,"address":"https://search.test/v1","command":null,"args":[],"imap":null,"smtp":null,"provider":null,"docsUrl":"https://docs.search.test","authType":"header","authName":"X-Search-Key","uses":{"name":"Search key","connectionKind":"secret","account":"ann@x.test","fields":[{"key":"key","label":"Key","secret":true},{"key":"user","label":"User","secret":false}],"note":"Ask Ann for a key","hidden":[],"imap":null,"smtp":null},"hidden":[],"blocked":null}""",
            link["setup"]!.ToJsonString());
        Assert.Equal("secret", preview.Single(l => l!["type"]!.GetValue<string>() == "connection")!["setup"]!["connectionKind"]!.GetValue<string>());
        Assert.Equal("oauth", preview.Single(l => l!["type"]!.GetValue<string>() == "mcp")!["setup"]!["authType"]!.GetValue<string>());

        var imported = await pc.Engine.ImportTeamAsync(file, null, Ct, goAheadAnyway: true, linking: ImportLinking.None);
        async Task<ReadyItem> Item() => (await pc.LinkItems(imported.TeamId)).Single(i => i.Link!["type"]!.GetValue<string>() == "api");
        var item = await Item();
        Assert.Equal(link["setup"]!.ToJsonString(), item.Link!["setup"]!.ToJsonString());
        Assert.Equal("Search key", item.Link["connection"]!.GetValue<string>());
        TestContext.Current.TestOutputHelper?.WriteLine("PREVIEW " + link.ToJsonString());
        TestContext.Current.TestOutputHelper?.WriteLine("READY " + item.ToJson().ToJsonString());

        // as a version before this one stored it
        pc.Sql("UPDATE team_ready_items SET link_entry = json_remove(link_entry, '$.uses', '$.setup') WHERE link_entry <> ''");
        var old = (await Item()).Link!;
        Assert.Null(old["setup"]!["uses"]);
        Assert.Null(old["setup"]!["authType"]);
        Assert.Equal("https://search.test/v1", old["setup"]!["address"]!.GetValue<string>());
        Assert.Equal("Search key", old["connection"]!.GetValue<string>());
    }
}
