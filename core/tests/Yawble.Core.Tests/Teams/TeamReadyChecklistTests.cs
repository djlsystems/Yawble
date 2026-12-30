using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Yawble.Core.Bus;
using Yawble.Core.Integrations;
using Yawble.Core.Ipc;
using Yawble.Core.Link;
using Yawble.Core.Policy;
using Yawble.Core.Provenance;
using Yawble.Core.Sandboxing;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Launch;
using Yawble.Core.Tests.Tasks;
using Yawble.Core.Ui;
using Xunit;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// The "Ready on this computer" checklist (<see cref="TeamReadyChecklist"/>, team_ready_items, teams.readyChecklist): each
/// kind appears when it fails and clears itself on the next read once it is done; an empty checklist answers no items; the
/// route is a read for every viewer. The computer is a <see cref="FakeDependencyProbe"/>; nothing real is probed.
/// </summary>
public class TeamReadyChecklistTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Rig : IAsyncDisposable
    {
        public TempDb Db { get; } = new();
        public BusEngine Engine { get; private set; } = null!;
        public RpcDispatcher Rpc { get; private set; } = null!;
        public FakeDependencyProbe Probe { get; } = new();
        public long Alpha { get; private set; }
        public long Beta { get; private set; }
        public TeamReadyChecklist List => Engine.ReadyChecklist;

        public static async Task<Rig> StartAsync()
        {
            var rig = new Rig();
            rig.Engine = new BusEngine(new BusStore(rig.Db.ConnectionString), new ScriptedRunner(),
                new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(100), IdleOffer = false });
            await rig.Engine.CreateTeamAsync("Alpha", ct: Ct);
            await rig.Engine.CreateTeamAsync("Beta", ct: Ct);
            await rig.Engine.StartAsync(Ct);
            var terminals = new TerminalHub(new AppEvents());
            var home = OperatingSystem.IsWindows() ? @"C:\Users\pat" : "/home/pat";
            var dataDir = OperatingSystem.IsWindows() ? @"C:\Users\pat\AppData\Local\Yawble\data" : "/home/pat/.local/share/yawble/data";
            var install = OperatingSystem.IsWindows() ? @"C:\Program Files\Yawble" : "/opt/yawble";
            var ui = new UiRpc(rig.Engine, new PolicyStore(rig.Db.ConnectionString), new MemberLayouts(dataDir, install, home), new FakeModelCredentials(),
                new FakeHostTerminals(terminals, TimeSpan.FromMilliseconds(5)), new FakeInteractiveSessions(terminals, rig.Engine), terminals, 16_384);
            rig.Rpc = new RpcDispatcher(new SandboxPlatformInfo(), () => [], ui: ui, audit: new AuditLog(rig.Db.ConnectionString));
            rig.Engine.ReadyChecklist.Probe = rig.Probe;
            var teams = await rig.Engine.TeamsAsync(Ct);
            rig.Alpha = teams.Single(t => t.Name == "Alpha").Id;
            rig.Beta = teams.Single(t => t.Name == "Beta").Id;
            return rig;
        }

        public async Task<JsonArray> Items(long teamId, Actor? actor = null) =>
            (await Rpc.DispatchAsAsync(actor ?? Actor.Window, "teams.readyChecklist", new JsonObject { ["teamId"] = teamId }, Ct))!["items"]!.AsArray();

        /// <summary>A member of Alpha on this agent: added, or switched to it.</summary>
        public void Member(string name, string cli)
        {
            using var c = new SqliteConnection(Db.ConnectionString);
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = $"UPDATE members SET cli = '{cli}' WHERE team_id = {Alpha} AND name = '{name}';";
            if (cmd.ExecuteNonQuery() > 0) return;
            cmd.CommandText = $"INSERT INTO members (team_id, name, role, cli, created_at) VALUES ({Alpha}, '{name}', 'member', '{cli}', '2026-12-30T00:00:00Z');";
            cmd.ExecuteNonQuery();
        }

        public long Rows(long teamId)
        {
            using var c = new SqliteConnection(Db.ConnectionString);
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = $"SELECT count(*) FROM team_ready_items WHERE team_id = {teamId};";
            return (long)cmd.ExecuteScalar()!;
        }

        public async ValueTask DisposeAsync()
        {
            await Engine.DisposeAsync();
            Db.Dispose();
        }
    }

    private static List<(string Kind, string Name)> KindsAndNames(JsonArray items) =>
        [.. items.Select(i => (i!["kind"]!.GetValue<string>(), i["name"]!.GetValue<string>()))];

    [Fact]
    public async Task ATeamWithNoChecklist_AnswersNoItems()
    {
        await using var rig = await Rig.StartAsync();
        var answer = (await rig.Rpc.DispatchAsAsync(Actor.Window, "teams.readyChecklist", new JsonObject { ["teamId"] = rig.Alpha }, Ct))!.AsObject();
        Assert.Equal(["items", "moveNotes"], answer.Select(p => p.Key));
        Assert.Empty(answer["items"]!.AsArray());
        Assert.Null(answer["moveNotes"]);

        rig.List.Write(rig.Alpha, []);
        Assert.Empty(await rig.Items(rig.Alpha));
    }

    [Fact]
    public async Task MoveNotes_AreFromAndLines_BesideTheItems_UntilDismissed_AndAReadOnlyViewerCannotDismiss()
    {
        await using var rig = await Rig.StartAsync();
        var dir = Directory.CreateDirectory(Path.Combine(TestTemp.Root, "movenotes-" + Guid.NewGuid().ToString("N")[..8])).FullName;
        try
        {
            var uid = (await rig.Engine.TeamKeysAsync(Ct)).Single(k => k.TeamId == rig.Alpha).Uid;
            File.WriteAllText(Path.Combine(dir, "in-move0123456789.json"), new JsonObject
            {
                ["state"] = "active", ["team"] = "Alpha", ["uid"] = uid, ["from"] = "Source PC", ["teamId"] = rig.Alpha,
                ["at"] = "2026-12-01T10:00:00.0000000+00:00", ["lines"] = new JsonArray("one", "two"),
            }.ToJsonString());
            File.WriteAllText(Path.Combine(dir, "in-broken0123456789.json"), "{ not json");
            rig.Engine.MovesIn = new TeamMoveTarget(rig.Engine, null!, dir);

            async Task<JsonObject> Read(JsonNode teamId, Actor? actor = null) =>
                (await rig.Rpc.DispatchAsAsync(actor ?? Actor.Window, "teams.readyChecklist", new JsonObject { ["teamId"] = teamId }, Ct))!.AsObject();
            foreach (var actor in new[] { Actor.Window, Actor.CloudViewer("vera", RemoteAccess.Read) })
                Assert.Equal("""{"items":[],"moveNotes":{"from":"Source PC","lines":["one","two"]}}""", (await Read(uid!, actor)).ToJsonString());
            Assert.Null((await Read(rig.Beta))["moveNotes"]);

            const string dismiss = "teams.moveNotesDismiss";
            Assert.True(RemoteAccess.OnAllowList(dismiss));
            Assert.Equal(RemoteAccess.Kind.Changes, RemoteAccess.Kinds[dismiss]);
            Assert.Equal(RemoteAccess.ReadOnlyRefusal, RemoteAccess.Refusal(dismiss, new JsonObject { ["teamId"] = uid }, RemoteAccess.Read));
            Assert.Null(RemoteAccess.Refusal(dismiss, new JsonObject { ["teamId"] = uid }, RemoteAccess.Full));
            Assert.False(AuditLog.IsReadOnly(dismiss));

            for (var i = 0; i < 2; i++)
                Assert.Equal("""{"ok":true}""", (await rig.Rpc.DispatchAsAsync(Actor.Window, dismiss, new JsonObject { ["teamId"] = uid }, Ct))!.ToJsonString());
            Assert.Null((await Read(rig.Alpha))["moveNotes"]);
        }
        finally { TestFiles.DeleteTree(dir); }
    }

    [Fact]
    public async Task ThePackageCodeOfAMove_IsInTheNotesAndTheTeamsList_AtTheWindowOnly()
    {
        const string code = "FYNCBR6HKHM3LIGTSWLU";
        await using var rig = await Rig.StartAsync();
        var dir = Directory.CreateDirectory(Path.Combine(TestTemp.Root, "movecode-" + Guid.NewGuid().ToString("N")[..8])).FullName;
        try
        {
            var keys = await rig.Engine.TeamKeysAsync(Ct);
            var uid = keys.Single(k => k.TeamId == rig.Alpha).Uid!;
            var beta = keys.Single(k => k.TeamId == rig.Beta).Uid!;
            var file = Path.Combine(dir, "in-move0123456789.json");
            void Record(params string[] lines) => File.WriteAllText(file, new JsonObject
            {
                ["state"] = "active", ["team"] = "Alpha", ["uid"] = uid, ["from"] = "Source PC", ["teamId"] = rig.Alpha,
                ["at"] = "2026-12-01T10:00:00.0000000+00:00", ["lines"] = new JsonArray([.. lines.Select(l => (JsonNode?)l)]), ["checkCode"] = code,
            }.ToJsonString());
            rig.Engine.MovesIn = new TeamMoveTarget(rig.Engine, null!, dir);
            Actor[] others = [Actor.CloudViewer("ann"), Actor.CloudViewer("vera", RemoteAccess.Read), Actor.ExternalClient("cli"), new Actor(Actor.Concierge, "ann")];
            async Task<string> Notes(Actor actor) =>
                (await rig.Rpc.DispatchAsAsync(actor, "teams.readyChecklist", new JsonObject { ["teamId"] = uid }, Ct))!["moveNotes"]?.ToJsonString() ?? "null";
            Task Dismiss(Actor actor) => rig.Rpc.DispatchAsAsync(actor, "teams.moveNotesDismiss", new JsonObject { ["teamId"] = uid }, Ct);

            Record("one");
            Assert.Equal($$"""{"from":"Source PC","lines":["one"],"code":"{{code}}"}""", await Notes(Actor.Window));
            foreach (var actor in others) Assert.Equal("""{"from":"Source PC","lines":["one"]}""", await Notes(actor));

            // A viewer dismisses what they see: the code stays for the person who is to compare it.
            await Dismiss(Actor.CloudViewer("ann"));
            foreach (var actor in others) Assert.Equal("null", await Notes(actor));
            Assert.Equal($$"""{"from":"Source PC","lines":[],"code":"{{code}}"}""", await Notes(Actor.Window));
            await Dismiss(Actor.Window);
            Assert.Equal("null", await Notes(Actor.Window));

            // The old computer: beside the "Moved to" mark of an archived team.
            var moved = new Dictionary<string, MovedTo>(StringComparer.OrdinalIgnoreCase) { [uid] = new("Birch", code), [beta] = new("Birch", null) };
            rig.Engine.MovedAway = () => moved;
            async Task<JsonObject> Row(Actor actor, string team) =>
                (await rig.Rpc.DispatchAsAsync(actor, "teams.list", [], Ct))!.AsArray().Single(t => t!["name"]!.GetValue<string>() == team)!.AsObject();
            Assert.False((await Row(Actor.Window, "Alpha")).ContainsKey("movedCode")); // not archived: not "moved to"
            await rig.Engine.ArchiveTeamAsync("Alpha", Ct);
            await rig.Engine.ArchiveTeamAsync("Beta", Ct);
            Assert.Equal(("Birch", code), ((await Row(Actor.Window, "Alpha"))["movedTo"]!.GetValue<string>(), (await Row(Actor.Window, "Alpha"))["movedCode"]!.GetValue<string>()));
            var none = await Row(Actor.Window, "Beta");
            Assert.Equal("Birch", none["movedTo"]!.GetValue<string>());
            Assert.False(none.ContainsKey("movedCode"));
            foreach (var actor in others)
            {
                var row = await Row(actor, "Alpha");
                Assert.Equal("Birch", row["movedTo"]!.GetValue<string>());
                Assert.DoesNotContain(code, row.ToJsonString());
                Assert.False(row.ContainsKey("movedCode"));
            }
        }
        finally { TestFiles.DeleteTree(dir); }
    }

    [Fact]
    public async Task EachItem_HasKindNameFailsAndFix()
    {
        await using var rig = await Rig.StartAsync();
        rig.Member("Ada", "codex");
        rig.List.Write(rig.Alpha, [new ReadyItem(TeamReadyChecklist.CliMissing, "codex", "Ada cannot run: the codex CLI is not installed", "install the codex CLI")]);
        var item = Assert.Single(await rig.Items(rig.Alpha))!.AsObject();
        Assert.Equal(["kind", "name", "fails", "fix"], item.Select(p => p.Key));
        Assert.Equal("Ada cannot run: the codex CLI is not installed", item["fails"]!.GetValue<string>());
        Assert.Equal("install the codex CLI", item["fix"]!.GetValue<string>());
        Assert.Empty(await rig.Items(rig.Beta)); // another team's checklist is its own
    }

    [Fact]
    public async Task ASecretVariable_AppearsUntilItHasAValue_ThenClears()
    {
        await using var rig = await Rig.StartAsync();
        rig.List.Write(rig.Alpha, TeamReadyChecklist.Items(new TeamNeeds(), rig.Probe, rig.Alpha, envToSet: ["API_TOKEN"]));
        var item = Assert.Single(await rig.Items(rig.Alpha))!;
        Assert.Equal(("secret", "API_TOKEN"), (item["kind"]!.GetValue<string>(), item["name"]!.GetValue<string>()));
        Assert.Equal("set API_TOKEN in Team settings > Environment", item["fix"]!.GetValue<string>());

        await rig.Engine.SetTeamEnvAsync("Alpha", [new("OTHER", "x")], Ct);
        Assert.Single(await rig.Items(rig.Alpha)); // another variable does not count
        await rig.Engine.SetTeamEnvAsync("Alpha", [new("API_TOKEN", "sk-live-123")], Ct);
        Assert.Empty(await rig.Items(rig.Alpha));
        Assert.DoesNotContain("sk-live-123", (await rig.Rpc.DispatchAsAsync(Actor.Window, "teams.readyChecklist", new JsonObject { ["teamId"] = rig.Alpha }, Ct))!.ToJsonString());
    }

    [Fact]
    public async Task ASecretToSetAgain_KeepsItsKind_OneItemPerConnection_AndTheNamedFieldsSurviveTheStore()
    {
        await using var rig = await Rig.StartAsync();
        var needs = new TeamNeeds { Connections = [new() { Id = "u1", Name = "Billing" }] };
        rig.List.Write(rig.Alpha, TeamReadyChecklist.Items(needs, rig.Probe, rig.Alpha,
        [
            new SecretToSet(SecretItem.TeamEnvKind, "Billing", ""), // a variable and a Connection may share a name
            new SecretToSet(SecretItem.ConnectionKind, "Billing", "token"),
            new SecretToSet(SecretItem.ConnectionKind, "Billing", "secret"),
            new SecretToSet(SecretItem.IntegrationTokenKind, "Gmail", "access_token"),
        ]));

        Assert.Equal(["Billing", "Billing", "Gmail"], (await rig.Items(rig.Alpha)).Select(i => i!["name"]!.GetValue<string>()).Order(StringComparer.Ordinal));
        var stored = rig.List.Stored(rig.Alpha);
        Assert.Equal(["token", "secret"], stored.Single(i => i.Subject == TeamReadyChecklist.ConnectionSubject).NamedFields);
        Assert.Equal("sign in to Gmail in Settings > Integrations > Connections", stored.Single(i => i.Subject == TeamReadyChecklist.TokenSubject).Fix);
        Assert.Equal("set Billing in Team settings > Environment", stored.Single(i => i.Subject == TeamReadyChecklist.EnvSubject).Fix);
    }

    private const string NotChecked = "This could not be checked now", OpenLater = "open this page again later: it is checked each time the list is read";

    /// <summary>What a team needs of which nothing is here: a Connection, a sign-in and one a move left unconfirmed, beside a variable, a CLI and a folder.</summary>
    private static IReadOnlyList<ReadyItem> MixedItems(Rig rig) => TeamReadyChecklist.Items(
        new TeamNeeds
        {
            Connections = [new() { Id = "u1", Name = "Billing" }],
            Agents = [new() { Member = "Ada", Cli = "claude" }],
            Folders = [new() { Binding = "work", SourcePath = @"D:\work" }],
        }, rig.Probe, rig.Alpha,
        [
            new SecretToSet(SecretItem.TeamEnvKind, "API_TOKEN", ""),
            new SecretToSet(SecretItem.IntegrationTokenKind, "Gmail", "access_token"),
            new SecretToSet(SecretItem.ConnectionKind, "Twilio", "token") { Why = TeamSecrets.ConfirmReason },
        ]);

    [Theory]
    [InlineData("io")]
    [InlineData("store")]
    [InlineData("access")]
    public async Task Items_WhileTheStoreFails_ListEachConnectionWithoutWords_BesideEveryOtherItem_AndARereadSaysThem(string how)
    {
        await using var rig = await Rig.StartAsync();
        rig.Probe.StoreFails = _ => FakeDependencyProbe.StoreFailure(how);
        rig.List.Write(rig.Alpha, MixedItems(rig));

        var stored = rig.List.Stored(rig.Alpha);
        Assert.Equal(["API_TOKEN", "Billing", "Gmail", "Twilio", "claude", "work"], stored.Select(i => i.Name).Order(StringComparer.Ordinal));
        ReadyItem Stored(string name) => stored.Single(i => i.Name == name);
        Assert.Equal((TeamReadyChecklist.ConnectionSubject, "", ""), (Stored("Billing").Subject, Stored("Billing").Fails, Stored("Billing").Fix));
        Assert.Equal((TeamReadyChecklist.TokenSubject, "", ""), (Stored("Gmail").Subject, Stored("Gmail").Fails, Stored("Gmail").Fix));
        Assert.Equal((TeamReadyChecklist.ConfirmConnectionSubject, "", TeamSecrets.ConfirmReason), (Stored("Twilio").Subject, Stored("Twilio").Fails, Stored("Twilio").Fix));
        Assert.Equal(["access_token"], Stored("Gmail").NamedFields);
        Assert.Equal(["token"], Stored("Twilio").NamedFields);

        var items = await rig.Items(rig.Alpha);
        Assert.Equal(6, items.Count);
        JsonObject Item(string name) => items.Single(i => i!["name"]!.GetValue<string>() == name)!.AsObject();
        foreach (var (name, fix) in new[] { ("Billing", OpenLater), ("Gmail", OpenLater), ("Twilio", TeamSecrets.ConfirmReason) })
        {
            Assert.Equal((NotChecked, fix), (Item(name)["fails"]!.GetValue<string>(), Item(name)["fix"]!.GetValue<string>()));
            Assert.True(Item(name)["unchecked"]!.GetValue<bool>());
        }
        foreach (var name in new[] { "API_TOKEN", "claude", "work" }) Assert.False(Item(name).ContainsKey("unchecked"));
        Assert.DoesNotContain(FakeDependencyProbe.StoreFailureText, items.ToJsonString(), StringComparison.Ordinal);
        Assert.Equal(stored.Select(i => (i.Name, i.Fails, i.Fix)), rig.List.Stored(rig.Alpha).Select(i => (i.Name, i.Fails, i.Fix))); // a read stores nothing

        // The store answers: Billing works and is off the list, Gmail is missing, Twilio has a value but is not confirmed.
        rig.Probe.StoreFails = null;
        rig.Probe.Connections.Add((rig.Alpha, "Billing"));
        rig.Probe.Connections.Add((rig.Alpha, "Twilio"));
        rig.Probe.Unconfirmed.Add("Twilio");
        items = await rig.Items(rig.Alpha);
        Assert.Equal(5, items.Count);
        Assert.Equal("sign in to Gmail in Settings > Integrations > Connections", Item("Gmail")["fix"]!.GetValue<string>());
        Assert.StartsWith("the move did not write the secret of the Connection Twilio", Item("Twilio")["fails"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.StartsWith(TeamSecrets.ConfirmReason, Item("Twilio")["fix"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.True(Item("Twilio")["keepable"]!.GetValue<bool>());
        Assert.DoesNotContain(items, i => i!.AsObject().ContainsKey("unchecked"));
    }

    [Fact]
    public async Task Items_WhenTheStoreFailsForOneConnection_TheOthersHaveTheirWords()
    {
        await using var rig = await Rig.StartAsync();
        rig.Probe.StoreFails = name => name == "Billing" ? FakeDependencyProbe.StoreFailure("io") : null;
        var items = MixedItems(rig);
        Assert.Equal("", items.Single(i => i.Name == "Billing").Fails);
        Assert.Equal("calls through the integration Gmail fail: it is not signed in", items.Single(i => i.Name == "Gmail").Fails);
        Assert.Equal("calls through the Connection Twilio fail", items.Single(i => i.Name == "Twilio").Fails);
    }

    [Theory]
    [InlineData("io")]
    [InlineData("store")]
    [InlineData("access")]
    public async Task ACredentialStoreThatFails_KeepsTheConnectionItemsAsWritten_AndTheListStillAnswers(string how)
    {
        await using var rig = await Rig.StartAsync();
        var written = TeamReadyChecklist.Items(new TeamNeeds { Connections = [new() { Id = "u1", Name = "Billing" }] }, rig.Probe, rig.Alpha,
            [new SecretToSet(SecretItem.IntegrationTokenKind, "Gmail", "access_token"), new SecretToSet(SecretItem.TeamEnvKind, "API_TOKEN", "")]);
        // A Connection's secret as an older version wrote it: as a team variable.
        rig.List.Write(rig.Alpha, [.. written, new ReadyItem(TeamReadyChecklist.Secret, "Old account", "x", "set Old account in Team settings > Variables", TeamReadyChecklist.EnvSubject)]);
        var asked = new List<string>();
        rig.List.Probe = new DependencyProbe(connectionState: (_, name, _) =>
        {
            asked.Add(name);
            throw FakeDependencyProbe.StoreFailure(how);
        });

        var items = await rig.Items(rig.Alpha);

        // The old row is told apart by whether a Connection of its name is here, which needs no secret: the store is not asked.
        Assert.Equal(["Billing", "Gmail"], asked.Order(StringComparer.Ordinal));
        Assert.Equal(4, items.Count);
        foreach (var name in new[] { "Billing", "Gmail" })
        {
            var item = items.Single(i => i!["name"]!.GetValue<string>() == name)!.AsObject();
            Assert.Equal((NotChecked, OpenLater), (item["fails"]!.GetValue<string>(), item["fix"]!.GetValue<string>()));
            Assert.True(item["unchecked"]!.GetValue<bool>());
        }
        var stored = rig.List.Stored(rig.Alpha).Where(i => i.Name is "API_TOKEN" or "Old account").Select(i => (i.Name, i.Fails, i.Fix));
        Assert.Equal(stored, items.Select(i => (i!["name"]!.GetValue<string>(), i["fails"]!.GetValue<string>(), i["fix"]!.GetValue<string>()))
            .Where(i => i.Item1 is "API_TOKEN" or "Old account"));
    }

    private static Exception Failure(string how) => how switch
    {
        "sqlite" => new SqliteException("database is locked", 5),
        "json" => new System.Text.Json.JsonException("bad json"),
        "invalid" => new InvalidOperationException("bad state"),
        _ => FakeDependencyProbe.StoreFailure("store"),
    };

    private static void Sql(Rig rig, string sql)
    {
        using var c = new SqliteConnection(rig.Db.ConnectionString);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    [Theory]
    [InlineData("sqlite")]
    [InlineData("json")]
    [InlineData("invalid")]
    [InlineData("store")]
    public async Task OneItemThatFails_ForAnySortOfItem_SaysItCouldNotBeChecked_AndTheOthersAreStillListed(string how)
    {
        await using var rig = await Rig.StartAsync();
        rig.Member("Ada", "codex");
        const string entry = """{"key":"k1","type":"cli","name":"Shared tool"}""";
        rig.List.Write(rig.Alpha,
        [
            new ReadyItem(TeamReadyChecklist.Secret, "Billing", "calls through the Connection Billing fail", "enter the secret of the Connection Billing", TeamReadyChecklist.ConnectionSubject),
            new ReadyItem(TeamReadyChecklist.Secret, "Twilio", "", TeamSecrets.ConfirmReason, TeamReadyChecklist.ConfirmConnectionSubject),
            new ReadyItem(TeamReadyChecklist.NotLinked, "files", "the old words", "the old fix", TeamReadyChecklist.McpSort, ["7"]),
            new ReadyItem(TeamReadyChecklist.NotLinked, "k1", "", "", TeamReadyChecklist.LinkSubject, null, entry),
            new ReadyItem(TeamReadyChecklist.Secret, "API_TOKEN", "no value", "set API_TOKEN", TeamReadyChecklist.EnvSubject),
            new ReadyItem(TeamReadyChecklist.CliMissing, "codex", "Ada cannot run: the codex CLI is not installed", "install the codex CLI"),
        ]);
        Sql(rig, "ALTER TABLE mcp_servers RENAME TO mcp_away");
        Sql(rig, "ALTER TABLE connections RENAME COLUMN setup_note TO note_away");
        rig.Probe.StoreFails = name => name is "Billing" or "Twilio" ? Failure(how) : null;

        var items = await rig.Items(rig.Alpha);

        Assert.Equal(6, items.Count);
        JsonObject Item(string name) => items.Single(i => i!["name"]!.GetValue<string>() == name)!.AsObject();
        Assert.Equal((NotChecked, OpenLater), (Item("Billing")["fails"]!.GetValue<string>(), Item("Billing")["fix"]!.GetValue<string>()));
        Assert.Equal((NotChecked, TeamSecrets.ConfirmReason), (Item("Twilio")["fails"]!.GetValue<string>(), Item("Twilio")["fix"]!.GetValue<string>()));
        var mcp = Item("files");
        Assert.Equal((NotChecked, OpenLater), (mcp["fails"]!.GetValue<string>(), mcp["fix"]!.GetValue<string>()));
        Assert.Equal(("mcp", 7L), (mcp["sort"]!.GetValue<string>(), mcp["id"]!.GetValue<long>()));
        Assert.False(mcp.ContainsKey("what"));
        // A link item's stored name is the file's entry key: the entry's own name is shown.
        Assert.DoesNotContain(items, i => i!["name"]!.GetValue<string>() == "k1");
        Assert.Equal((NotChecked, OpenLater), (Item("Shared tool")["fails"]!.GetValue<string>(), Item("Shared tool")["fix"]!.GetValue<string>()));
        foreach (var name in new[] { "Billing", "Twilio", "files", "Shared tool" }) Assert.True(Item(name)["unchecked"]!.GetValue<bool>());
        Assert.Equal("no value", Item("API_TOKEN")["fails"]!.GetValue<string>());
        Assert.Equal("Ada cannot run: the codex CLI is not installed", Item("codex")["fails"]!.GetValue<string>());
        // Nothing of the sentence is stored.
        Assert.Equal("the old words", rig.List.Stored(rig.Alpha).Single(i => i.Name == "files").Fails);
        Assert.Equal("", rig.List.Stored(rig.Alpha).Single(i => i.Name == "k1").Fails);
    }

    [Fact]
    public async Task ASentenceForAnItemTiedToAProgramRow_CarriesItsIdWithoutWhat()
    {
        await using var rig = await Rig.StartAsync();
        rig.List.Write(rig.Alpha, [new ReadyItem(TeamReadyChecklist.ProgramWaitingKind, "build", "", "", TeamReadyChecklist.AsksEachRun, ["5"], "{\"move\":true}")]);
        Sql(rig, "ALTER TABLE host_tasks RENAME TO tasks_away");
        var item = Assert.Single(await rig.Items(rig.Alpha))!.AsObject();
        Assert.Equal((NotChecked, OpenLater, 5L), (item["fails"]!.GetValue<string>(), item["fix"]!.GetValue<string>(), item["id"]!.GetValue<long>()));
        Assert.False(item.ContainsKey("what"));
        Assert.False(item.ContainsKey("sort"));
    }

    [Fact]
    public async Task ASecretConnection_AppearsWhenNotHereAndNotCarriedSealed_ThenClearsWhenAdded()
    {
        await using var rig = await Rig.StartAsync();
        var needs = new TeamNeeds { Connections = [new() { Id = "u1", Name = "Billing" }, new() { Id = "u2", Name = "Mail", CarriedSealed = true }] };
        rig.List.Write(rig.Alpha, TeamReadyChecklist.Items(needs, rig.Probe, rig.Alpha));
        var item = Assert.Single(await rig.Items(rig.Alpha))!;
        Assert.Equal(("secret", "Billing"), (item["kind"]!.GetValue<string>(), item["name"]!.GetValue<string>()));
        Assert.Equal("calls through the Connection Billing fail", item["fails"]!.GetValue<string>());
        Assert.Equal("add the Connection Billing in Settings > Integrations > Connections", item["fix"]!.GetValue<string>());

        rig.Probe.Connections.Add((rig.Alpha, "Billing"));
        Assert.Empty(await rig.Items(rig.Alpha));
    }

    [Fact]
    public async Task ACliMissing_ThenASignIn_ThenNothing_AsThePersonInstallsAndSignsIn()
    {
        await using var rig = await Rig.StartAsync();
        rig.Member("Ada", "codex");
        rig.Member("Bo", "grok");
        var needs = new TeamNeeds { Agents = [new() { Member = "Ada", Cli = "codex" }, new() { Member = "Bo", Cli = "grok" }] };
        rig.Probe.InstalledClis.Add("grok");
        rig.List.Write(rig.Alpha, TeamReadyChecklist.Items(needs, rig.Probe, rig.Alpha));
        Assert.Equal([("cliMissing", "codex"), ("signIn", "grok")], KindsAndNames(await rig.Items(rig.Alpha)));
        Assert.Equal("Ada cannot run: the codex CLI is not installed", (await rig.Items(rig.Alpha))[0]!["fails"]!.GetValue<string>());

        rig.Probe.InstalledClis.Add("codex");
        Assert.Equal([("signIn", "grok")], KindsAndNames(await rig.Items(rig.Alpha)));
        rig.Probe.SignedInClis.Add("grok");
        Assert.Empty(await rig.Items(rig.Alpha));
        Assert.Equal(2, rig.Rows(rig.Alpha)); // done items are not shown; the rows stay until the next import writes the list again
    }

    [Fact]
    public async Task ACliNobodyUsesAnyMore_IsNotListed_AndOneStillUsedNamesWhoUsesItNow()
    {
        await using var rig = await Rig.StartAsync();
        rig.Member("Ada", "codex");
        rig.Member("Bo", "codex");
        var needs = new TeamNeeds { Agents = [new() { Member = "Ada", Cli = "codex" }, new() { Member = "Bo", Cli = "codex" }] };
        rig.List.Write(rig.Alpha, TeamReadyChecklist.Items(needs, rig.Probe, rig.Alpha));
        Assert.Equal("Ada, Bo cannot run: the codex CLI is not installed", (await rig.Items(rig.Alpha))[0]!["fails"]!.GetValue<string>());

        rig.Member("Ada", "claude");
        Assert.Equal("Bo cannot run: the codex CLI is not installed", (await rig.Items(rig.Alpha))[0]!["fails"]!.GetValue<string>());
        rig.Member("Bo", "claude");
        Assert.Empty(await rig.Items(rig.Alpha));
        rig.Member("Bo", "codex"); // switched back: it is needed again
        rig.Probe.InstalledClis.Add("codex");
        rig.List.Write(rig.Alpha, TeamReadyChecklist.Items(needs, rig.Probe, rig.Alpha));
        Assert.Equal("Bo cannot run: the codex CLI is not signed in", (await rig.Items(rig.Alpha))[0]!["fails"]!.GetValue<string>());
    }

    [Fact]
    public async Task APathToMap_AppearsUntilTheBindingCanBeMapped()
    {
        await using var rig = await Rig.StartAsync();
        var needs = new TeamNeeds { Folders = [new() { Binding = "work", SourcePath = @"D:\work" }] };
        rig.List.Write(rig.Alpha, TeamReadyChecklist.Items(needs, rig.Probe, rig.Alpha));
        var item = Assert.Single(await rig.Items(rig.Alpha))!;
        Assert.Equal(("path", "work"), (item["kind"]!.GetValue<string>(), item["name"]!.GetValue<string>()));
        Assert.Equal(@"map the folder work (it was D:\work) to a folder on this computer", item["fix"]!.GetValue<string>());

        rig.Probe.MappableFolders.Add("work");
        Assert.Empty(await rig.Items(rig.Alpha));
    }

    [Fact]
    public async Task AProgramWaiting_ShowsWhatItWaitsFor_FromTheHostPrograms_AndClearsWhenItWaitsForNothing()
    {
        await using var rig = await Rig.StartAsync();
        var needs = new TeamNeeds { Programs = [new() { Name = "build", Program = "scripts/b.ps1", Toolchains = [new() { Name = "dotnet", MinVersion = "10" }] }] };
        rig.List.Write(rig.Alpha, TeamReadyChecklist.Items(needs, rig.Probe, rig.Alpha));
        Assert.Equal("Waiting: dotnet is not installed (install the .NET SDK 10 or newer)", Assert.Single(rig.List.Stored(rig.Alpha)).Fails);

        // Unwired, the item stays as written; wired, it says what the program waits for now.
        Assert.Single(await rig.Items(rig.Alpha));
        string? waiting = "waiting: dotnet 9.0.1 is older than 10";
        rig.List.WaitingOf = (team, name) => team == rig.Alpha && name == "build" ? waiting : null;
        var item = Assert.Single(await rig.Items(rig.Alpha))!;
        Assert.Equal(("programWaiting", "build"), (item["kind"]!.GetValue<string>(), item["name"]!.GetValue<string>()));
        Assert.Equal("Waiting: dotnet 9.0.1 is older than 10", item["fails"]!.GetValue<string>());

        waiting = null;
        Assert.Empty(await rig.Items(rig.Alpha));
    }

    [Fact]
    [Trait("Speed", "Slow")]
    public async Task AProgramWaiting_ReadsTheWaitingStateOfTheHostProgram()
    {
        using var f = new TaskFixture();
        var probe = new FakeDependencyProbe().WithProgram(StandInTask.ProgramName, "stand-in");
        f.Svc.Probe = probe;
        using (Actor.Use(Actor.Window)) await f.SaveAsync(f.Def());
        var task = f.Svc.Store.Task(f.TeamId, "build")!;
        var need = new TeamProgramNeed { Name = "build", Program = StandInTask.ProgramName, Repo = "main", Toolchains = [new() { Name = "git" }] };
        f.Svc.Store.SetNeeds(task.Id, need);

        var list = new TeamReadyChecklist(f.Db.ConnectionString)
        {
            Probe = probe,
            WaitingOf = (team, name) => f.Svc.Store.Task(team, name) is { } t ? f.Svc.WaitingFor(t) : null,
        };
        list.Write(f.TeamId, TeamReadyChecklist.Items(new TeamNeeds { Programs = [need] }, probe, f.TeamId));
        var item = Assert.Single(list.Read(f.TeamId));
        Assert.Equal(TeamReadyChecklist.ProgramWaitingKind, item.Kind);
        Assert.Equal("Waiting: git is not installed (install Git)", item.Fails);
        Assert.StartsWith("waiting: git is not installed", f.Svc.Store.Waiting(task.Id));

        probe.WithToolchain("git", "2.45.1");
        Assert.Empty(list.Read(f.TeamId));
        Assert.Null(f.Svc.Store.Waiting(task.Id));
    }

    [Fact]
    public void AReadyTeam_GetsNoItems()
    {
        var probe = new FakeDependencyProbe().WithToolchain("node", "20.0.0");
        probe.InstalledClis.Add("claude");
        probe.SignedInClis.Add("claude");
        probe.MappableFolders.Add("work");
        probe.Connections.Add((1, "Billing"));
        var needs = new TeamNeeds
        {
            Programs = [new() { Name = "web", Program = "scripts/w", Toolchains = [new() { Name = "node", MinVersion = "20" }] }],
            Agents = [new() { Member = "Ada", Cli = "claude" }],
            Connections = [new() { Id = "u", Name = "Billing" }],
            Folders = [new() { Binding = "work" }],
        };
        Assert.Empty(TeamReadyChecklist.Items(needs, probe, 1));
    }

    [Fact]
    public async Task WritingAgain_ReplacesTheChecklist()
    {
        await using var rig = await Rig.StartAsync();
        rig.Member("Bo", "grok");
        rig.List.Write(rig.Alpha, [new ReadyItem(TeamReadyChecklist.PathToMap, "a", "f", "x"), new ReadyItem(TeamReadyChecklist.PathToMap, "b", "f", "x")]);
        rig.List.Write(rig.Alpha, [new ReadyItem(TeamReadyChecklist.CliMissing, "grok", "f", "x")]);
        Assert.Equal([("cliMissing", "grok")], KindsAndNames(await rig.Items(rig.Alpha)));
    }

    [Fact]
    public async Task TheTeamsCleanUp_RemovesItsChecklist()
    {
        await using var rig = await Rig.StartAsync();
        rig.List.Write(rig.Alpha, [new ReadyItem(TeamReadyChecklist.CliMissing, "claude", "f", "x")]);
        rig.List.Write(rig.Beta, [new ReadyItem(TeamReadyChecklist.CliMissing, "claude", "f", "x")]);
        new IntegrationService(rig.Db.ConnectionString, rig.Engine).ForgetTeam(rig.Alpha, "Alpha");
        Assert.Equal(0, rig.Rows(rig.Alpha));
        Assert.Equal(1, rig.Rows(rig.Beta));
    }

    [Fact]
    public async Task EveryViewer_ReadsIt()
    {
        await using var rig = await Rig.StartAsync();
        rig.List.Write(rig.Alpha, [new ReadyItem(TeamReadyChecklist.PathToMap, "work", "f", "x")]);
        foreach (var actor in new[] { Actor.Window, Actor.CloudViewer("vera", RemoteAccess.Read), Actor.CloudViewer("ines") })
            Assert.Single(await rig.Items(rig.Alpha, actor));
    }

    [Fact]
    public void TheRouteIsARead_ForEveryViewer_AndAudited_AsAReadOnlyCall()
    {
        Assert.Equal(RemoteAccess.Kind.Reads, RemoteAccess.Kinds["teams.readyChecklist"]);
        Assert.Null(RemoteAccess.Refusal("teams.readyChecklist", new JsonObject { ["teamId"] = 1 }, RemoteAccess.Read));
        Assert.True(AuditLog.IsReadOnly("teams.readyChecklist"));
        Assert.Equal(["secret", "signIn", "path", "programWaiting", "cliMissing", "notLinked", "notTested"], TeamReadyChecklist.Kinds);
    }
}
