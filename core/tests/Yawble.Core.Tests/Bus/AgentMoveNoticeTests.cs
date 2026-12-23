using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;
using Yawble.Core.Bus;
using Yawble.Core.Concierge;
using Yawble.Core.Hosting;
using Yawble.Core.Ipc;
using Yawble.Core.Policy;
using Yawble.Core.Tests.Launch;
using Yawble.Core.Ui;
using Yawble.Core.Ui.Routes;

namespace Yawble.Core.Tests.Bus;

/// <summary>
/// The notice of what the move to the one Grok agent changed: shown in the bell from its app_defaults entry with every
/// team, member and setting named, information only, there until it is closed and gone for good then. Broken text shows
/// nothing, is logged once and never breaks the overview. A temp database; the tests write the entry themselves.
/// </summary>
public sealed class AgentMoveNoticeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly DateTimeOffset At = new(2031, 3, 4, 21, 45, 0, TimeSpan.Zero);

    /// <summary>The stored text as the contract gives it, written by hand so a change of a field name fails here.</summary>
    private const string Stored = """
        { "id": "move-1", "at": "2031-03-04T21:45:00Z", "items": [
          { "kind": "appDefault", "team": null, "name": "Concierge", "fromAgent": "grok-unified", "toAgent": "grok", "fromModel": null, "toModel": null, "removedArgs": [], "credentialReset": false },
          { "kind": "member", "team": "Beta", "name": "Bo", "fromAgent": "grok", "toAgent": "grok", "fromModel": "grok-4-fast", "toModel": "grok-4.7", "removedArgs": [], "credentialReset": true },
          { "kind": "member", "team": "Alpha", "name": "Ada", "fromAgent": "grok-unified", "toAgent": "grok", "fromModel": "grok-4.6", "toModel": "grok-4.6", "removedArgs": [], "credentialReset": false },
          { "kind": "customAgent", "team": null, "name": "my-grok", "fromAgent": "grok", "toAgent": "grok", "fromModel": "", "toModel": "", "removedArgs": ["--cwd", "C:\\x", "--yolo"], "credentialReset": false }
        ] }
        """;

    [Fact]
    public async Task TheNotice_NamesEachTeamMemberAndSetting_WithWhatChanged()
    {
        await using var rig = new Rig();
        rig.Store(Stored);

        var row = Assert.Single(await rig.Rows());

        Assert.Equal("agentMove", row["kind"]!.GetValue<string>());
        Assert.Equal("move-1", row["id"]!.GetValue<string>());
        Assert.Equal("Grok is one agent now: 2 members and 2 settings were moved", row["title"]!.GetValue<string>());
        Assert.Equal(At, DateTimeOffset.Parse(row["at"]!.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture));
        var details = row["details"]!;
        Assert.Equal(AgentMoveNotice.NeedsText, details["needs"]!.GetValue<string>());
        var groups = details["groups"]!.AsArray();
        Assert.Equal(["Alpha", "Beta", null], groups.Select(g => g!["team"]?.GetValue<string>()));
        Assert.Equal(["Agent: Grok (unified) → Grok (2.x)", "Model: grok-4.6 (not changed)"], Changes(groups, "Member: Ada"));
        Assert.Equal(["Agent: Grok (1.0.x) → Grok (2.x)", "Model: grok-4-fast → grok-4.7", "Sign-in choice: reset to the default"], Changes(groups, "Member: Bo"));
        Assert.Equal(["Agent: Grok (unified) → Grok (2.x)"], Changes(groups, "App default: Concierge"));
        Assert.Equal(["Based on: Grok (1.0.x) → Grok (2.x)", "Model: the agent's default", @"Arguments taken out: --cwd C:\x --yolo"], Changes(groups, "Custom agent: my-grok"));
    }

    [Fact]
    public void TheNeedsText_SaysGrok2AndASignInYawbleCanUse_AndSendsNobodyTo1()
    {
        Assert.Contains("Grok 2.x", AgentMoveNotice.NeedsText);
        Assert.Contains("sign-in that Yawble can use", AgentMoveNotice.NeedsText);
        Assert.DoesNotContain("1.0", AgentMoveNotice.NeedsText);
    }

    [Theory]
    [InlineData(1, 0, "Grok is one agent now: 1 member was moved")]
    [InlineData(0, 1, "Grok is one agent now: 1 setting was moved")]
    [InlineData(1, 1, "Grok is one agent now: 1 member and 1 setting were moved")]
    [InlineData(6, 3, "Grok is one agent now: 6 members and 3 settings were moved")]
    public void TheTitle_CountsMembersAndSettings(int members, int settings, string title) =>
        Assert.Equal(title, Notice([.. Enumerable.Repeat(Item("member"), members), .. Enumerable.Repeat(Item("script"), settings)]).Title);

    [Fact]
    public void WhatIsWritten_ReadsBack_WithTheContractsFieldsOnly()
    {
        var notice = Notice([Item("member") with { RemovedArgs = ["--yolo"], CredentialReset = true }]);

        var json = JsonNode.Parse(notice.ToJson())!.AsObject();

        Assert.Equal(["id", "at", "items"], json.Select(p => p.Key));
        Assert.Equal(["kind", "team", "name", "fromAgent", "toAgent", "fromModel", "toModel", "removedArgs", "credentialReset"], json["items"]![0]!.AsObject().Select(p => p.Key));
        var back = AgentMoveNotice.Read(notice.ToJson(), out var problem);
        Assert.Null(problem);
        Assert.Equal(notice.Details().ToJsonString(), back!.Details().ToJsonString());
    }

    [Fact]
    public async Task ItIsInformation_NotCountedAsNeedingThePerson()
    {
        await using var rig = new Rig();
        rig.Store(Stored);

        var overview = await rig.Overview();

        Assert.Equal(0, overview["needsYou"]!.GetValue<int>());
        Assert.Equal(1, overview["notifications"]!.GetValue<int>());
        Assert.Null(overview["newest"]);
        var row = Assert.Single(overview["alerts"]!.AsArray())!;
        Assert.True(row["info"]!.GetValue<bool>());
        Assert.Null(row["outcome"]);
    }

    [Fact]
    public async Task Opening_LeavesIt_AndOnlyCloseRemovesIt_AlsoAfterARestart()
    {
        await using var rig = new Rig();
        rig.Store(Stored);

        await rig.Dismiss("move-1", opened: true);
        Assert.Single(await rig.Rows());
        await rig.Restart();
        Assert.Single(await rig.Rows());

        await rig.Dismiss("move-1");
        Assert.Empty(await rig.Rows());
        Assert.Null(rig.Bus.MoveNoticeNow());
        await rig.Restart();
        Assert.Empty(await rig.Rows());
        Assert.Empty((await rig.Rpc("alerts.dismissed"))!.AsArray());

        await rig.Dismiss("move-1"); // already closed: nothing to do, no error
    }

    [Fact]
    public async Task ClosingAnotherId_LeavesTheNotice()
    {
        await using var rig = new Rig();
        rig.Store(Stored);

        await rig.Dismiss("move-0");

        Assert.Single(await rig.Rows());
    }

    [Fact]
    public async Task WithNoEntry_ThereIsNoNotice()
    {
        await using var rig = new Rig();

        var overview = await rig.Overview();

        Assert.Empty(overview["alerts"]!.AsArray());
        Assert.Equal(0, overview["notifications"]!.GetValue<int>());
        Assert.Empty(rig.Log);
    }

    [Fact]
    public async Task TheOneTheMigrationWrites_IsShown_Closed_AndStaysGoneAfterARestart()
    {
        await using var rig = new Rig("""
            INSERT INTO teams (id, name, created_at) VALUES (1, 'Alpha', 'then');
            INSERT INTO members (id, team_id, name, role, cli, created_at) VALUES (1, 1, 'Ada', 'member', 'grok-unified', 'then');
            INSERT INTO member_settings (member_id, model, updated_at) VALUES (1, 'grok-4-fast', 'then');
            """);

        var row = Assert.Single(await rig.Rows());
        Assert.Equal("Grok is one agent now: 1 member was moved", row["title"]!.GetValue<string>());
        Assert.Equal(["Agent: Grok (unified) → Grok (2.x)", "Model: grok-4-fast → grok-4.7"], Changes(row["details"]!["groups"]!.AsArray(), "Member: Ada"));

        await rig.Dismiss(row["id"]!.GetValue<string>());
        Assert.Empty(await rig.Rows());
        await rig.Restart();
        Assert.Empty(await rig.Rows());
    }

    [Fact]
    public async Task ANewDatabase_HasNone()
    {
        await using var rig = new Rig("");

        Assert.Empty(await rig.Rows());
        Assert.Empty(rig.Log);
    }

    [Theory]
    [InlineData("{ not json")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("\"text\"")]
    [InlineData("""{ "id": "move-1", "at": "2031-03-04T21:45:00Z" }""")]
    [InlineData("""{ "id": "move-1", "at": "2031-03-04T21:45:00Z", "items": [] }""")]
    [InlineData("""{ "id": "move-1", "at": "2031-03-04T21:45:00Z", "items": [null] }""")]
    [InlineData("""{ "id": "move-1", "at": "no time", "items": [{ "kind": "member" }] }""")]
    [InlineData("""{ "at": "2031-03-04T21:45:00Z", "items": [{ "kind": "member" }] }""")]
    [InlineData("""{ "id": "move-1", "at": "2031-03-04T21:45:00Z", "items": [{ "kind": "member", "removedArgs": 5 }] }""")]
    public async Task BrokenText_ShowsNothing_IsLoggedOnce_AndTheOverviewStillAnswers(string text)
    {
        await using var rig = new Rig();
        rig.Store(text);

        Assert.Empty((await rig.Overview())["alerts"]!.AsArray());
        Assert.Empty((await rig.Overview())["alerts"]!.AsArray());

        Assert.Contains(AgentMoveNotice.Key, Assert.Single(rig.Log));
    }

    [Fact]
    public void EveryListOfKinds_HasIt()
    {
        Assert.Contains(OverviewRoutes.AgentMoveKind, OverviewRoutes.InfoKinds);
        Assert.Contains(OverviewRoutes.AgentMoveKind, OverviewRoutes.AlertKinds);
        Assert.Contains(OverviewRoutes.AgentMoveKind, BusStore.DismissableKinds);
        Assert.Contains(OverviewRoutes.AgentMoveKind, NeedsYouGuide.Kinds.Keys);
    }

    private static AgentMoveItem Item(string kind) => new(kind, "Alpha", "Ada", "grok", "grok", null, null, [], false);

    private static AgentMoveNotice Notice(IReadOnlyList<AgentMoveItem> items) => new("move-1", At, items);

    private static string[] Changes(JsonArray groups, string what) =>
        [.. Assert.Single(groups.SelectMany(g => g!["items"]!.AsArray()), i => i!["what"]!.GetValue<string>() == what)!["changes"]!.AsArray().Select(c => c!.GetValue<string>())];

    private sealed class Rig : IAsyncDisposable
    {
        private readonly TempDb _db = new();
        private RpcDispatcher _rpc = null!;
        public BusEngine Bus = null!;
        public List<string> Log { get; } = [];

        public Rig() => Start();

        /// <summary>
        /// A database the app's own migrations bring up to date at this start: one from before the move with
        /// <paramref name="seed"/> in it, or, when that is empty, a new one.
        /// </summary>
        public Rig(string seed)
        {
            File.Delete(_db.Path);
            if (seed.Length > 0)
            {
                Agents.Profiles.BeforeOneGrok.CopyTo(_db.Path);
                using var c = new Microsoft.Data.Sqlite.SqliteConnection(_db.ConnectionString);
                c.Open();
                Tests.Storage.TeamLinkTests.Exec(c, seed);
            }
            Start();
        }

        private void Start()
        {
            // As the app does at every start; a database that is up to date is left alone.
            Yawble.Core.Storage.SchemaMigrator.Migrate(_db.ConnectionString);
            Bus = new BusEngine(_db.OpenStore(), new UnavailableRunner(), new BusOptions { IdleOffer = false, Log = l => { lock (Log) if (l.Contains(AgentMoveNotice.Key, StringComparison.Ordinal)) Log.Add(l); } });
            var terminals = new TerminalHub(new AppEvents());
            var windows = OperatingSystem.IsWindows();
            var layouts = windows
                ? new MemberLayouts(@"C:\Users\pat\AppData\Local\Yawble\data", @"C:\Program Files\Yawble", @"C:\Users\pat")
                : new MemberLayouts("/home/pat/.local/share/yawble/data", "/opt/yawble", "/home/pat");
            var ui = new UiRpc(Bus, new PolicyStore(_db.ConnectionString), layouts, new FakeModelCredentials(),
                new FakeHostTerminals(terminals, TimeSpan.FromMilliseconds(5)), new FakeInteractiveSessions(terminals, Bus), terminals, 16_384);
            ui.ExtraNotices = () => CoreServices.BellNotices(Bus);
            _rpc = new RpcDispatcher(new Yawble.Core.Sandboxing.SandboxPlatformInfo(), () => [], ui: ui);
        }

        /// <summary>The app stopped and started again on the same database.</summary>
        public async Task Restart()
        {
            await Bus.DisposeAsync();
            Start();
        }

        public void Store(string json)
        {
            using var store = _db.OpenStore();
            store.SetAppDefault("agents.moveNotice", json);
        }

        public Task<JsonNode?> Rpc(string method, JsonObject? p = null) => _rpc.DispatchAsync(method, p, Ct);

        public async Task<JsonObject> Overview() => (await Rpc("app.overview"))!.AsObject();

        public async Task<JsonObject[]> Rows() => [.. (await Overview())["alerts"]!.AsArray().OfType<JsonObject>()];

        public Task Dismiss(string id, bool opened = false)
        {
            var p = new JsonObject { ["kind"] = "agentMove", ["id"] = id, ["fingerprint"] = id };
            if (opened) p["opened"] = true;
            return Rpc("alerts.dismiss", p);
        }

        public async ValueTask DisposeAsync()
        {
            await Bus.DisposeAsync();
            _db.Dispose();
        }
    }
}
