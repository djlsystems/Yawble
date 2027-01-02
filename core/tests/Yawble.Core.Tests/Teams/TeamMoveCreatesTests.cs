using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Xunit;
using Yawble.Core.Bus;
using Yawble.Core.Connections;
using Yawble.Core.Integrations;
using Yawble.Core.Link;
using Yawble.Core.Provenance;
using Yawble.Core.Storage;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Connections;
using Yawble.Core.Tests.Integrations;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// A cloud move that creates the team's Connections and integrations, through the messages the cloud sends (<c>links: true</c>): two real engines and
/// databases and a fake cloud between them. No network, no git.
/// </summary>
public partial class TeamMoveCreatesTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string MoveId = "move0123456789abcdef0123456789ab";
    private const string TwilioToken = "twilio-token-distinct-1";
    private const string MailPassword = "mail-password-distinct-2";
    private const string SignInToken = "sign-in-token-distinct-3";
    private const string VariableValue = "variable-value-distinct-4";
    private const string TokenHere = "token-that-was-here-5";
    private static readonly string[] Values = [TwilioToken, MailPassword, SignInToken, VariableValue, TokenHere];

    private readonly string _dir = Directory.CreateDirectory(Path.Combine(TestTemp.Root, "yawble-move-creates-" + Guid.NewGuid().ToString("N")[..8])).FullName;
    private readonly List<Func<Task>> _later = [];

    /// <summary>The clock of the new computer's database (the time of a pause); null: the real one. Set before the move is made.</summary>
    private FixedClock? _targetClock;

    /// <summary>The new computer's engine has the teams' folders, so its delete of a team removes the folder too. Set before the move is made.</summary>
    private bool _targetFolders;

    public void Dispose()
    {
        for (var i = _later.Count - 1; i >= 0; i--) _later[i]().GetAwaiter().GetResult();
        try { TestFiles.DeleteTree(_dir); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private sealed class Pc
    {
        public required string Root { get; init; }
        public required TempDb Db { get; init; }
        public required TeamEnvVault Vault { get; init; }
        public required ConnectionService Connections { get; init; }
        public required IntegrationService Integrations { get; init; }
        public required BusEngine Engine { get; init; }
        public required FakeMail Mail { get; init; }
        public required FakeHttp Http { get; init; }
        public required ScriptedRunner Runner { get; init; }
        public required System.Collections.Concurrent.ConcurrentQueue<string> Log { get; init; }

        public TeamMoveCreated Created => field ??= new TeamMoveCreated(Db.ConnectionString, Connections, cleanup: Integrations, log: Log.Enqueue);

        /// <summary>The sign-ins that were test-called, by Connection name.</summary>
        public List<string> Tested { get; } = [];

        /// <summary>What such a test call does; null: it works.</summary>
        public Func<CancellationToken, Task>? OnTest { get; set; }

        public long Sql(string sql, params (string, object?)[] args) => MoveRig.Sql(Db, sql, args);
        public long Count(string sql, params (string, object?)[] args) => MoveRig.Scalar(Db, sql, args);

        public long Connection(string name, string kind, IReadOnlyList<ConnectionField> fields, params (string Key, string Value)[] secrets)
        {
            // the person made it here, at the window: only such a Connection takes a secret by name from a move
            using var window = Yawble.Core.Provenance.Actor.Use(Yawble.Core.Provenance.Actor.Window);
            return Connections.Save(null, name, fields, secrets.ToDictionary(s => s.Key, s => s.Value), kind).Id;
        }

        public string? SecretOf(string connection, string field) =>
            Connections.List().SingleOrDefault(c => c.Name == connection) is { } c ? Connections.Secrets(c.Id).GetValueOrDefault(field) : null;

        public string AllLog => string.Join("\n", Log) + "\n" + string.Join("\n", Engine.Audit!.Recent(500).Select(r => $"{r.Method} {r.Target} {r.Outcome}"));
    }

    private async Task<Pc> NewPc(string name)
    {
        var root = Directory.CreateDirectory(Path.Combine(_dir, name)).FullName;
        var db = new TempDb(pooled: true);
        var log = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var store = new MemoryCredentialStore();
        var vault = new TeamEnvVault(store);
        var connections = new ConnectionService(store, db.ConnectionString);
        var runner = new ScriptedRunner();
        var engine = new BusEngine(new BusStore(db.ConnectionString, name == "target" ? _targetClock : null) { AppDataRoot = root }, runner,
            new BusOptions
            {
                SafetyPoll = TimeSpan.FromMilliseconds(100), IdleOffer = false, EnvVault = vault, Log = log.Enqueue,
                Repos = name == "target" && _targetFolders ? new TeamRepos(root, db.ConnectionString) : null,
            })
        { DrainPoll = TimeSpan.FromMilliseconds(10) };
        engine.Audit = new AuditLog(db.ConnectionString);
        FakeMail mail = new();
        FakeHttp http = new();
        var integrations = new IntegrationService(db.ConnectionString, engine, connections: connections, httpHandler: () => http, apiCallHandler: () => http, mail: mail);
        engine.Integrations = integrations;
        var pc = new Pc { Root = root, Db = db, Vault = vault, Connections = connections, Integrations = integrations, Engine = engine, Runner = runner, Log = log, Mail = mail, Http = http };
        engine.UseSecretStores(vault, connections, (id, ct) =>
        {
            pc.Tested.Add(connections.List().Single(c => c.Id == id).Name);
            return pc.OnTest?.Invoke(ct) ?? Task.CompletedTask;
        });
        await engine.StartAsync(Ct);
        _later.Add(() => { db.Dispose(); return Task.CompletedTask; });
        _later.Add(async () => { await integrations.DisposeAsync(); await engine.DisposeAsync(); });
        return pc;
    }

    private static List<ConnectionField> MailFields(string address = "team@example.com") =>
    [
        new("address", "Address", false, address), new("imapHost", "IMAP", false, "imap.example.com"), new("imapPort", "IMAP port", false, "993"),
        new("smtpHost", "SMTP", false, "smtp.example.com"), new("smtpPort", "SMTP port", false, "465"), new("user", "User", false, address),
        new("password", "Password", true, null),
    ];

    /// <summary>Team Alpha with a variable, a mailbox "Gmail", an API "Twilio" with its actions and an allowed one, and an API "Calendar" with a sign-in.</summary>
    private async Task<(Pc Pc, long TeamId, string Uid)> Source(string pcName = "source", string valueSuffix = "", string teamName = "Alpha")
    {
        var pc = await NewPc(pcName);
        var team = await pc.Engine.CreateTeamAsync(teamName, ct: Ct);
        await pc.Engine.AddMemberAsync(teamName, "Ada", ct: Ct);
        await pc.Engine.SetTeamEnvAsync(teamName, [new("DB_PASSWORD", VariableValue)], Ct);
        var mail = pc.Connection("Gmail", "email", MailFields(), ("password", MailPassword + valueSuffix));
        var twilio = pc.Connection("Twilio account", "secret", [new("region", "Region", false, "us"), new("token", "Token", true, null)], ("token", TwilioToken + valueSuffix));
        var calendar = pc.Connection("Calendar account", "oauth", [new("access_token", "Token", true, null)], ("access_token", SignInToken + valueSuffix));
        pc.Sql($"INSERT INTO email_integrations (name, connection_id, created_at, updated_at) VALUES ('Gmail', {mail}, {MoveRig.At})");
        pc.Sql("INSERT INTO email_integration_teams (email_id, team_id) SELECT id, $t FROM email_integrations", ("$t", team));
        pc.Sql($"INSERT INTO apis (name, base_url, kind, connection_id, created_at, updated_at) VALUES ('Twilio', 'https://api.twilio.example', 'http', {twilio}, {MoveRig.At})");
        pc.Sql($"INSERT INTO apis (name, base_url, kind, connection_id, created_at, updated_at) VALUES ('Calendar', 'https://calendar.example', 'http', {calendar}, {MoveRig.At})");
        pc.Sql("INSERT INTO api_teams (api_id, team_id) SELECT id, $t FROM apis", ("$t", team));
        using var c = Db.Open(pc.Db.ConnectionString);
        return (pc, team, TeamKeys.UidOf((byte[])c.Scalar("SELECT uid FROM teams WHERE id = $id;", ("$id", team))!).ToString("D"));
    }

    /// <summary>The cloud between the two: it keeps the parts and what each side told it.</summary>
    private sealed class Cloud : ITeamMoveCloud, ITeamMoveTargetCloud
    {
        public Dictionary<int, byte[]> Parts { get; } = [];
        public MoveUploaded? Told { get; set; }
        public List<MoveReady> Readies { get; } = [];
        public List<string> Notes { get; } = [];
        public Action<string, long>? OnProgress { get; set; }

        public Task<IReadOnlyList<int>> BeginTransferAsync(string moveId, long storedBytes, int parts, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<int>>(Enumerable.Range(1, parts).ToList());
        public Task PutPartAsync(string moveId, int n, byte[] stored, CancellationToken ct) { Parts[n] = stored; return Task.CompletedTask; }
        public Task<IReadOnlyList<int>> SealAsync(string moveId, CancellationToken ct) => Task.FromResult<IReadOnlyList<int>>([]);
        public void Uploaded(MoveUploaded uploaded) => Told = uploaded;
        public void KeyAnswered(string moveId, bool same) { }
        public void PairAnswered(string moveId, bool confirmed) { }
        public Task<byte[]> GetPartAsync(string moveId, int n, CancellationToken ct) => Task.FromResult(Parts[n]);
        public void Ready(MoveReady ready) => Readies.Add(ready);

        public void Progress(string moveId, string state, long done, long total, string? note)
        {
            if (note is not null) Notes.Add(note);
            OnProgress?.Invoke(state, done);
        }
    }

    private sealed class Move
    {
        public required Pc Source { get; init; }
        public required Pc Target { get; init; }
        public required long TeamId { get; init; }
        public required string Uid { get; init; }
        public required Cloud Cloud { get; init; }
        public string Id { get; init; } = MoveId;
        public string TargetName { get; init; } = "Birch";

        /// <summary>The name the person chose for the new team in the import; null: the package's own.</summary>
        public string? ImportName { get; init; }
        public required TeamMoveSource Out { get; init; }
        public required TeamMoveTarget In { get; set; }
        public required TeamMoveLink SourceLink { get; init; }
        public required TeamMoveLink TargetLink { get; set; }
        public bool SourceConfirmed { get; set; } = true;
        public bool TargetConfirmed { get; set; } = true;
        public List<string> LinkLog { get; } = [];

        public Task<JsonObject> ToSource(string type, params (string, JsonNode?)[] more) => SourceLink.HandleAsync(Message(type, more), Ct);
        public Task<JsonObject> ToTarget(string type, params (string, JsonNode?)[] more) => TargetLink.HandleAsync(Message(type, more), Ct);

        public JsonObject Message(string type, params (string, JsonNode?)[] more)
        {
            var m = new JsonObject { ["type"] = type, ["id"] = "r1", ["moveId"] = Id, ["teamUid"] = Uid, ["targetName"] = TargetName, ["sourceName"] = "Maple" };
            foreach (var (k, v) in more) m[k] = v;
            return m;
        }
    }

    private static TeamMoveTarget NewTargetMove(Pc target, Cloud cloud) =>
        new(target.Engine, cloud, Path.Combine(target.Root, "data", "moves-in"), target.Created, target.Log.Enqueue) { ProgressInterval = TimeSpan.Zero };

    private async Task<Move> NewMove(Action<Pc>? here = null)
    {
        var (source, team, uid) = await Source();
        var target = await NewPc("target");
        here?.Invoke(target);
        var cloud = new Cloud();
        var moveOut = new TeamMoveSource(source.Engine, cloud, Path.Combine(source.Root, "data", "moves")) { ProgressInterval = TimeSpan.Zero };
        var moveIn = NewTargetMove(target, cloud);
        Move m = null!;
        m = new Move
        {
            Source = source, Target = target, TeamId = team, Uid = uid, Cloud = cloud, Out = moveOut, In = moveIn,
            SourceLink = new TeamMoveLink(moveOut, () => true, l => m.LinkLog.Add(l), null, () => m.SourceConfirmed),
            TargetLink = TargetLinkOf(target, cloud, moveIn, () => m),
        };
        return m;
    }

    private static TeamMoveLink TargetLinkOf(Pc target, Cloud cloud, TeamMoveTarget moveIn, Func<Move> m) =>
        new(new TeamMoveSource(target.Engine, cloud, Path.Combine(target.Root, "data", "moves")), () => true, l => m().LinkLog.Add(l), moveIn, () => m().TargetConfirmed)
        { AskWait = TimeSpan.FromMilliseconds(10) };

    private static void AssertNoValue(params string[] texts)
    {
        foreach (var text in texts)
            foreach (var v in Values) Assert.DoesNotContain(v, text);
    }

    private static List<string> Names(JsonNode? list, string field = "name") => [.. list!.AsArray().Select(i => i![field]!.GetValue<string>())];

    // ------------------------------------------------------------------ the gate

    [Theory]
    [InlineData("teams.movePreview", "source")]
    [InlineData("teams.movePreview", "target")]
    [InlineData("teams.moveExport", null)]
    [InlineData("teams.moveImport", null)]
    public async Task LinksWithoutTheConfirmedWords_IsNotAllowed_AndNothingIsReadOrChanged(string type, string? role)
    {
        var m = await NewMove();
        m.SourceConfirmed = m.TargetConfirmed = false;
        var toSource = role == "source" || type == "teams.moveExport";
        if (type == "teams.moveExport") await Freeze(m);
        var before = m.Out.StateOf(MoveId);

        var answer = await (toSource ? m.SourceLink : m.TargetLink).HandleAsync(m.Message(type, ("role", role), ("links", true), ("includeSecrets", true),
            ("contentKey", Convert.ToBase64String(new byte[32])), ("bytes", 10L), ("parts", 1), ("manifestHash", "x")), Ct);

        Assert.False(answer["ok"]!.GetValue<bool>());
        Assert.Equal("not_allowed", answer["reason"]!.GetValue<string>());
        Assert.Equal(["id", "ok", "reason", "type"], answer.Select(p => p.Key).Order(StringComparer.Ordinal));
        Assert.Equal(before, m.Out.StateOf(MoveId));
        Assert.Equal("none", m.In.StateOf(MoveId));
        Assert.False(m.In.HoldsSecretsKey(MoveId));
        Assert.Null(m.Cloud.Told);

        // A link that was given no answer about the words never creates.
        var unasked = new TeamMoveLink(m.Out, () => true, null, m.In);
        Assert.Equal("not_allowed", (await unasked.HandleAsync(m.Message(type, ("role", role), ("links", true)), Ct))["reason"]!.GetValue<string>());
    }

    // New words confirmed at ONE end only: the end that did not confirm is not allowed, whatever the other said.
    [Theory]
    [InlineData("teams.movePreview", "source", false)]
    [InlineData("teams.moveExport", null, false)]
    [InlineData("teams.movePreview", "target", true)]
    [InlineData("teams.moveImport", null, true)]
    public async Task LinksWithoutTheConfirmedWordsAtOneEnd_IsNotAllowed_AndNothingIsReadOrChanged(string type, string? role, bool oldComputerConfirmed)
    {
        var m = await NewMove();
        m.SourceConfirmed = oldComputerConfirmed;
        m.TargetConfirmed = !oldComputerConfirmed;
        var toSource = role == "source" || type == "teams.moveExport";
        if (type == "teams.moveExport") await Freeze(m);
        var before = m.Out.StateOf(MoveId);

        var answer = await (toSource ? m.SourceLink : m.TargetLink).HandleAsync(m.Message(type, ("role", role), ("links", true), ("includeSecrets", true),
            ("contentKey", Convert.ToBase64String(new byte[32])), ("bytes", 10L), ("parts", 1), ("manifestHash", "x")), Ct);

        Assert.False(answer["ok"]!.GetValue<bool>());
        Assert.Equal("not_allowed", answer["reason"]!.GetValue<string>());
        Assert.Equal(["id", "ok", "reason", "type"], answer.Select(p => p.Key).Order(StringComparer.Ordinal));
        Assert.Equal(before, m.Out.StateOf(MoveId));
        Assert.Equal("none", m.In.StateOf(MoveId));
        Assert.False(m.In.HoldsSecretsKey(MoveId));
        Assert.Null(m.Cloud.Told);
    }

    [Fact]
    public async Task LinksThatIsAbsentOrNotABool_IsFalse_AndThePreviewIsAsToday()
    {
        var m = await NewMove();
        m.SourceConfirmed = m.TargetConfirmed = false;
        foreach (var links in new JsonNode?[] { null, "true", 1, new JsonObject() })
        {
            var source = await m.ToSource("teams.movePreview", ("role", "source"), ("links", links?.DeepClone()));
            Assert.True(source["ok"]!.GetValue<bool>());
            Assert.Equal(["app", "bytesEstimate", "found", "id", "needs", "ok", "repoNames", "repos", "runsNow", "tables", "teamName", "type"], source.Select(p => p.Key).Order(StringComparer.Ordinal));
            var dialog = await AskSource(m, ("links", links?.DeepClone()));
            Assert.True(dialog["ok"]!.GetValue<bool>());
            Assert.Equal(["app", "found", "id", "members", "membersTotal", "needs", "ok", "repoNames", "repos", "repositories", "repositoriesTotal", "runsNow", "scripts", "scriptsTotal",
                "size", "tables", "teamName", "type", "work"], dialog.Select(p => p.Key).Order(StringComparer.Ordinal));
            var target = await m.ToTarget("teams.movePreview", ("role", "target"), ("links", links?.DeepClone()), ("linkPlan", new JsonArray()));
            Assert.True(target["ok"]!.GetValue<bool>());
            Assert.Equal(["agents", "app", "dependencies", "disk", "freeBytes", "id", "keyFree", "ok", "type", "uidPresent"], target.Select(p => p.Key).Order(StringComparer.Ordinal));
        }
    }

    private static async Task Freeze(Move m)
    {
        var state = "";
        for (var i = 0; i < 300 && state != "frozen"; i++)
        {
            state = (await m.Out.BeginAsync(m.Id, m.Uid, m.TargetName, Ct)).State;
            if (state != "frozen") await Task.Delay(20, Ct);
        }
        Assert.Equal("frozen", state);
    }

    // ------------------------------------------------------------------ the two previews

    [Fact]
    public async Task ThePreviews_ListWhatWouldBeCreated_ByName_AndHoldNoValue()
    {
        var m = await NewMove(target =>
        {
            // The name Twilio is taken here by an API at another address.
            target.Sql($"INSERT INTO apis (name, base_url, kind, enabled_all, created_at, updated_at) VALUES ('Twilio', 'https://other.example', 'http', 0, {MoveRig.At})");
        });

        var source = await m.ToSource("teams.movePreview", ("role", "source"), ("links", true));
        Assert.True(source["ok"]!.GetValue<bool>());
        Assert.Equal(["Calendar", "Gmail", "Twilio"], Names(source["linkEntries"]).Order(StringComparer.Ordinal));
        var twilio = source["linkEntries"]!.AsArray().Single(e => e!["name"]!.GetValue<string>() == "Twilio")!;
        Assert.Equal(("api", "password", "https://api.twilio.example"), (twilio["kind"]!.GetValue<string>(), twilio["auth"]!.GetValue<string>(), twilio["where"]!.GetValue<string>().TrimEnd('/')));
        Assert.IsType<JsonArray>(source["linkPlan"]);

        // Over the wire and back, as the cloud passes it on.
        var plan = JsonNode.Parse(source["linkPlan"]!.ToJsonString());
        var rows = m.Target.Count("SELECT count(*) FROM apis");
        var target = await m.ToTarget("teams.movePreview", ("role", "target"), ("links", true), ("linkPlan", plan));
        Assert.True(target["ok"]!.GetValue<bool>());
        var links = target["links"]!;
        Assert.Equal(["Calendar", "Gmail", "Twilio"], Names(links["create"]).Order(StringComparer.Ordinal));
        Assert.Empty(links["reuse"]!.AsArray());
        Assert.Equal(["Twilio 2"], Names(links["renamed"], "as"));
        Assert.Equal(["Calendar", "Gmail", "Twilio"], Names(links["needSecret"]).Order(StringComparer.Ordinal));
        Assert.Equal(rows, m.Target.Count("SELECT count(*) FROM apis"));
        Assert.Equal(0, m.Target.Count("SELECT count(*) FROM move_created"));

        AssertNoValue(source.ToJsonString(), target.ToJsonString(), string.Join("\n", m.LinkLog), m.Source.AllLog, m.Target.AllLog);
        Assert.False((await m.Source.Engine.TeamsAsync(Ct)).Single().Paused);
    }

    [Fact]
    public async Task TheSourcesPlan_IsTheOneAnExportWouldCarry()
    {
        var m = await NewMove();
        var preview = await m.Out.PreviewAsync(m.Uid, Ct, links: true);

        var file = Path.Combine(_dir, "same.yawble-team");
        await m.Source.Engine.ExportTeamAsync(m.TeamId, file, Ct, ExportOptions.Essentials with { WithSetup = true });
        var half = TeamLinkCreate.SourceHalf(TeamPackageImport.SetupOfFile(file)!, TeamPackageImport.LinksOfFile(file).Entries);

        Assert.Equal(half.Plan!.ToJsonString(), preview["linkPlan"]!.ToJsonString());
        Assert.Equal(half.EntriesJson().ToJsonString(), preview["linkEntries"]!.ToJsonString());
    }

    [Fact]
    public async Task APlanOverItsLimits_IsLeftOut_AndTheEntriesStay()
    {
        var m = await NewMove();
        // 80 servers with 50 arguments of 200 characters each: about 800 KB of plan, and 512 KiB is the most.
        var args = new JsonArray([.. Enumerable.Repeat(string.Join(' ', Enumerable.Repeat("documents", 20)), 50).Select(a => (JsonNode?)a)]).ToJsonString();
        for (var i = 0; i < 80; i++)
            m.Source.Sql($"INSERT INTO mcp_servers (name, command, args, enabled_all, created_at, updated_at) VALUES ($n, 'npx', $a, 1, {MoveRig.At})", ("$n", "big-" + i), ("$a", args));

        var preview = await m.ToSource("teams.movePreview", ("role", "source"), ("links", true));

        Assert.True(preview["ok"]!.GetValue<bool>());
        Assert.False(preview.ContainsKey("linkPlan"));
        Assert.NotEmpty(preview["linkEntries"]!.AsArray());
    }

    [Fact]
    public async Task NoPlanOrNoneThatCanBeUsed_LeavesLinksOut_AnEmptyOneIsAPlan()
    {
        var m = await NewMove();
        foreach (var plan in new JsonNode?[] { null, "[]", 5, new JsonObject { ["a"] = 1 }, new JsonArray((JsonNode?)new string('x', TeamLinkCreate.MaxPlanBytes)) })
        {
            var answer = await m.ToTarget("teams.movePreview", ("role", "target"), ("links", true), ("linkPlan", plan?.DeepClone()));
            Assert.True(answer["ok"]!.GetValue<bool>());
            Assert.False(answer.ContainsKey("links"));
            Assert.True(answer.ContainsKey("freeBytes"));
        }
        var absent = m.Message("teams.movePreview", ("role", "target"), ("links", true));
        Assert.False((await m.TargetLink.HandleAsync(absent, Ct)).ContainsKey("links"));

        var empty = await m.ToTarget("teams.movePreview", ("role", "target"), ("links", true), ("linkPlan", new JsonArray()));
        Assert.Equal(["create", "needSecret", "notCreated", "off", "renamed", "reuse"], empty["links"]!.AsObject().Select(p => p.Key).Order(StringComparer.Ordinal));
        Assert.All(empty["links"]!.AsObject(), p => Assert.Empty(p.Value!.AsArray()));
    }

    [Theory]
    [InlineData("""{"key":"api:9","type":"api","name":"Bad \ud800 name","auth":"none","where":""}""")]
    [InlineData("""{"key":"api:9","type":"api","name":"Bad","auth":"none","where":"https://x.example/\udc00"}""")]
    [InlineData("""{"key":"api:9","type":"api","name":"Bad","auth":"none","where":"","\ud800":1}""")]
    [InlineData("""{"key":"api:9","key":"api:9","type":"nothing","name":"Bad"}""")]
    [InlineData("5")]
    public async Task AnItemThatCannotBeRead_IsLeftOut_TheOthersAreListed_AndThePreviewIsAnswered(string bad)
    {
        var m = await NewMove();
        // The message as it comes off the wire, the bad item between two good ones.
        var good = """{"key":"api:1","type":"api","name":"Orders","auth":"none","where":"https://orders.example"}""";
        var also = """{"key":"api:2","type":"api","name":"Stock","auth":"none","where":"https://stock.example"}""";
        var text = $$"""{"type":"teams.movePreview","id":"r1","role":"target","teamUid":"{{m.Uid}}","links":true,"linkPlan":[{{good}},{{bad}},{{also}}]}""";

        var answer = await m.TargetLink.HandleAsync(JsonNode.Parse(Encoding.UTF8.GetBytes(text))!.AsObject(), Ct);

        Assert.True(answer["ok"]!.GetValue<bool>());
        Assert.False(answer["uidPresent"]!.GetValue<bool>());
        Assert.Equal(["Orders", "Stock"], Names(answer["links"]!["create"]));
        using var _ = JsonDocument.Parse(answer.ToJsonString());
    }

    // ------------------------------------------------------------------ the export

    /// <summary>The target makes its key (or the test gives one of its own, to open the package) and the person confirms it on the source; the key.</summary>
    private static async Task<string> ConfirmedKey(Move m, string? own = null, bool links = true)
    {
        var key = own ?? (await m.In.PreviewAsync(m.Uid, null, Ct, m.Id, includeSecrets: true, creates: links))["secretsKey"]!.GetValue<string>();
        await m.Out.KeyCheckAsync(m.Id, key, m.Uid, m.TargetName, Ct, links);
        m.Out.AnswerKeyCheck(m.Id, true, Assert.Single(await m.Out.PendingKeyChecksAsync(Ct))["code"]!.GetValue<string>());
        return key;
    }

    /// <summary>The source's half, through the message the cloud sends, up to the upload.</summary>
    private static async Task Send(Move m, bool secrets, bool links = true, string? ownKey = null)
    {
        var key = secrets ? await ConfirmedKey(m, ownKey, links) : null;
        await Freeze(m);
        var answer = await m.ToSource("teams.moveExport", ("secretsKey", key), ("links", links));
        Assert.True(answer["ok"]!.GetValue<bool>(), answer.ToJsonString());
        await m.Out.WaitAsync(m.Id);
        Assert.Equal("uploaded", m.Out.StateOf(m.Id));
    }

    private static byte[] PackageBytes(Move m)
    {
        using var all = new MemoryStream();
        var told = m.Cloud.Told!;
        for (var n = 1; n <= told.Parts; n++) all.Write(TeamMoveParts.Open(Convert.FromBase64String(told.ContentKey), MoveId, n, told.Parts, m.Cloud.Parts[n]));
        return all.ToArray();
    }

    private static (List<string> Entries, JsonObject Manifest) Read(byte[] package)
    {
        using var zip = new System.IO.Compression.ZipArchive(new MemoryStream(package));
        using var s = zip.GetEntry("manifest.json")!.Open();
        return ([.. zip.Entries.Select(e => e.FullName)], JsonNode.Parse(s)!.AsObject());
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task TheExport_CarriesTheSettingsOnlyWithLinks_AndTiesTheSecretsToThemAlways(bool links, bool secrets)
    {
        var m = await NewMove();
        var own = SecretSeal.NewRecipient();
        await Send(m, secrets, links, own.PublicKey);

        var bytes = PackageBytes(m);
        var (entries, manifest) = Read(bytes);
        Assert.Equal(links, entries.Contains("setup.json"));
        Assert.Equal(links, manifest.ContainsKey("setup"));
        Assert.Equal(secrets, entries.Contains("secrets.sealed"));
        var carried = manifest["secrets"]!.AsArray().Where(s => s!["carried"]!.GetValue<bool>()).Select(s => s!["name"]!.GetValue<string>()).Order(StringComparer.Ordinal).ToList();
        // A sign-in goes along as it always did, and never when the new computer makes the Connection.
        Assert.Equal(!secrets ? [] : links ? ["DB_PASSWORD", "Gmail", "Twilio account"] : new[] { "Calendar account", "DB_PASSWORD", "Gmail", "Twilio account" }, carried);
        if (secrets)
        {
            var file = Path.Combine(_dir, "sent.zip");
            File.WriteAllBytes(file, bytes);
            Assert.Equal(HashCheck.Equal, TeamPackageImport.CheckBinding(file, new ImportSecrets(null, false, own.PrivateKey, MoveId)));
        }

        // The recorded options are the person's choices only.
        var record = JsonNode.Parse(File.ReadAllText(Path.Combine(m.Source.Root, "data", "moves", MoveId + ".json")))!.AsObject();
        Assert.Equal("essentials", record["profile"]!.GetValue<string>());
        Assert.Empty(record["parts"]!.AsArray());
        Assert.False(m.Out.OptionsOfMove(MoveId)!.WithSetup);
        AssertNoValue(Encoding.UTF8.GetString(bytes), manifest.ToJsonString(), m.Source.AllLog, string.Join("\n", m.LinkLog));
    }

    [Fact]
    public async Task WithLinks_AKeyThePersonDidNotConfirm_IsRefused_AndNothingIsSealed()
    {
        var m = await NewMove();
        await ConfirmedKey(m);
        await Freeze(m);
        var answer = await m.ToSource("teams.moveExport", ("secretsKey", SecretSeal.NewRecipient().PublicKey), ("links", true));
        Assert.Equal("key_not_confirmed", answer["reason"]!.GetValue<string>());
        Assert.Equal("moving:frozen", m.Out.StateOf(MoveId));
        Assert.Empty(m.Cloud.Parts);
        Assert.Null(m.Cloud.Told);
    }

    [Fact]
    public async Task APreviewThatCannotReadTheRowsHere_LeavesLinksOut_AndAnswersTheRest()
    {
        var m = await NewMove();
        m.Target.Engine.LinkCreator = new TeamLinkCreate("Data Source=" + Path.Combine(_dir, "no-such-folder", "x.db"), m.Target.Connections);
        var answer = await m.ToTarget("teams.movePreview", ("role", "target"), ("links", true), ("linkPlan", new JsonArray()));
        Assert.True(answer["ok"]!.GetValue<bool>());
        Assert.False(answer.ContainsKey("links"));
        Assert.Contains(m.Target.Log, l => l.Contains("could not be worked out", StringComparison.Ordinal));
    }
}
