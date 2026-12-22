using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Xunit;
using Yawble.Core.Bus;
using Yawble.Core.Connections;
using Yawble.Core.Integrations;
using Yawble.Core.Ipc;
using Yawble.Core.Link;
using Yawble.Core.Provenance;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Connections;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// What an export says about the Connections and integrations a team uses (manifest links, teams.exportLinks) and the setup note
/// (0120, integrations.setupNote): who is in it, what is written about each, and that no secret value is. Temp databases; no command
/// is started, no address called and no credential store read.
/// </summary>
public class TeamLinksTests : IAsyncDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly TempDb _db = new();
    private readonly string _dir = Directory.CreateTempSubdirectory("yawble-links-").FullName;
    private BusEngine _engine = null!;
    private IntegrationService _svc = null!;
    private long _alpha, _beta;

    private async Task<TeamLinksTests> Start()
    {
        _engine = new BusEngine(new BusStore(_db.ConnectionString) { AppDataRoot = _dir }, new ScriptedRunner(), new BusOptions { IdleOffer = false });
        _svc = new IntegrationService(_db.ConnectionString, _engine, connections: new ConnectionService(new MemoryCredentialStore(), _db.ConnectionString));
        _engine.Integrations = _svc;
        _alpha = await _engine.CreateTeamAsync("Alpha", ct: Ct);
        _beta = await _engine.CreateTeamAsync("Beta", ct: Ct);
        return this;
    }

    public async ValueTask DisposeAsync()
    {
        if (_svc is not null) await _svc.DisposeAsync();
        if (_engine is not null) await _engine.DisposeAsync();
        _db.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private long Sql(string sql, params (string, object?)[] args)
    {
        using var c = new SqliteConnection(_db.ConnectionString);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql + "; SELECT last_insert_rowid();";
        foreach (var (n, v) in args) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
        return (long)cmd.ExecuteScalar()!;
    }

    private const string At = "'2026-01-01', '2026-01-01'";

    private long Cli(string name, string? path = null, bool all = false) =>
        Sql($"INSERT INTO integrations (kind, name, path, enabled_all, created_at, updated_at) VALUES ('cli', $n, $p, {(all ? 1 : 0)}, {At})", ("$n", name), ("$p", path));

    private long Mcp(string name, string command = "npx", string args = "[]", string? url = null, string env = "[]", long? connection = null, bool all = false) =>
        Sql($"INSERT INTO mcp_servers (name, command, args, url, env, connection_id, transport, enabled_all, created_at, updated_at) VALUES ($n, $c, $a, $u, $e, $k, '{(url is null ? "stdio" : "http")}', {(all ? 1 : 0)}, {At})",
            ("$n", name), ("$c", command), ("$a", args), ("$u", url), ("$e", env), ("$k", connection));

    private long Api(string name, string baseUrl, string kind = "http", long? connection = null, bool all = false, string? auth = null) =>
        Sql($"INSERT INTO apis (name, base_url, kind, connection_id, auth, enabled_all, created_at, updated_at) VALUES ($n, $b, $k, $c, $a, {(all ? 1 : 0)}, {At})",
            ("$n", name), ("$b", baseUrl), ("$k", kind), ("$c", connection), ("$a", auth));

    private long Email(string name, long? connection = null, bool all = false) =>
        Sql($"INSERT INTO email_integrations (name, connection_id, enabled_all, created_at, updated_at) VALUES ($n, $c, {(all ? 1 : 0)}, {At})", ("$n", name), ("$c", connection));

    private long Conn(string name, string kind = "secret", string fields = "[]") =>
        Sql($"INSERT INTO connections (name, store_key, kind, fields, created_at, updated_at) VALUES ($n, $s, $k, $f, {At})",
            ("$n", name), ("$s", Guid.NewGuid().ToString("N")), ("$k", kind), ("$f", fields));

    private void Offer(string sort, long id, long team) => Sql(sort switch
    {
        "cli" => $"INSERT INTO integration_teams (integration_id, team_id) VALUES ({id}, {team})",
        "mcp" => $"INSERT INTO mcp_server_teams (server_id, team_id) VALUES ({id}, {team})",
        "api" or "website" => $"INSERT INTO api_teams (api_id, team_id) VALUES ({id}, {team})",
        _ => $"INSERT INTO email_integration_teams (email_id, team_id) VALUES ({id}, {team})",
    });

    private IReadOnlyList<LinkEntryData> Collect(long team)
    {
        using var c = new SqliteConnection(_db.ConnectionString);
        c.Open();
        return TeamLinks.Collect(c, team);
    }

    private static string Everything(IReadOnlyList<LinkEntryData> entries) => TeamLinks.ToFileJson(entries).ToJsonString() + TeamLinks.ToExportJson(entries).ToJsonString();

    // ---- who is in the file

    [Fact]
    public async Task OneEntryPerSort_WhenLinkedToTheTeam_OnForEveryTeam_OrUsedByAProgram_AndAnotherTeamsIsNotInTheFile()
    {
        await Start();
        Offer("cli", Cli("gh", @"C:\Tools\gh.exe"), _alpha);
        Offer("mcp", Mcp("files"), _alpha);
        Offer("api", Api("Billing", "https://api.example.com/v1"), _alpha);
        Offer("website", Api("Portal", "https://portal.example.com", "website"), _alpha);
        Offer("email", Email("Support"), _alpha);
        Cli("everyone", all: true);
        Offer("cli", Cli("betaonly"), _beta);
        Mcp("betamcp");
        Api("betaapi", "https://beta.example.com");
        Email("betamail");
        var used = Conn("Deploy key", fields: """[{"key":"token","label":"Token","secret":true}]""");
        Conn("Nobody uses me");
        Sql("INSERT INTO host_tasks (team_id, name, program, args, workdir, timeout_s, env_names, watch, pin_mode, repo, env_from_connections, created_at, updated_at) VALUES ($t, 'build', 'x.exe', '[]', '.', 600, '[]', '[]', 'files', '', $e, '2026-01-01', '2026-01-01')",
            ("$t", _alpha), ("$e", $$"""[{"name":"DEPLOY","connectionId":"{{used}}","field":"token","connectionName":"Deploy key"}]"""));

        var entries = Collect(_alpha);

        Assert.Equal(new[] { "cli:gh", "cli:everyone", "mcp:files", "api:Billing", "website:Portal", "email:Support", "connection:Deploy key" }.Order(),
            entries.Select(e => e.Type + ":" + e.Name).Order());
        Assert.DoesNotContain(entries, e => e.Name is "betaonly" or "betamcp" or "betaapi" or "betamail" or "Nobody uses me");
        Assert.Equal(entries.Count, entries.Select(e => e.Key).Distinct().Count());
        Assert.Equal(["program build"], entries.Single(e => e.Type == "connection").NeededBy);
        Assert.Equal(["the team"], entries.Single(e => e.Name == "gh").NeededBy);
        Assert.Equal(["every team"], entries.Single(e => e.Name == "everyone").NeededBy);
        // the same computer, the other team: its own entries only
        Assert.Contains(Collect(_beta), e => e.Name == "betaonly");
        Assert.DoesNotContain(Collect(_beta), e => e.Name == "gh");
    }

    [Fact]
    public async Task AConnectionOnlyAnIntegrationUses_HasItsOwnEntry_AndTheIntegrationNamesItByKey()
    {
        await Start();
        var mailbox = Conn("Support mailbox", "email", """
            [{"key":"address","label":"Address","secret":false,"value":"help@example.com"},{"key":"imapHost","label":"IMAP","secret":false,"value":"imap.example.com"},
             {"key":"imapPort","label":"IMAP port","secret":false,"value":"993"},{"key":"smtpHost","label":"SMTP","secret":false,"value":"smtp.example.com"},
             {"key":"smtpPort","label":"SMTP port","secret":false,"value":"465"},{"key":"user","label":"User","secret":false,"value":"help"},
             {"key":"password","label":"Password","secret":true}]
            """);
        Offer("email", Email("Support", mailbox), _alpha);

        var entries = Collect(_alpha);
        var conn = entries.Single(e => e.Type == "connection");
        var email = entries.Single(e => e.Type == "email");

        Assert.Equal(conn.Key, email.Connection);
        Assert.Equal(["email Support"], conn.NeededBy);
        Assert.Equal("help@example.com", email.Account);
        Assert.Equal("help@example.com", conn.Account);
        Assert.Equal("imap.example.com:993", email.Service.Imap);
        Assert.Equal("smtp.example.com:465", email.Service.Smtp);
        Assert.Equal(["address", "imapHost", "imapPort", "smtpHost", "smtpPort", "user", "password"], conn.Fields.Select(f => f.Key));
        Assert.Equal([false, false, false, false, false, false, true], conn.Fields.Select(f => f.Secret));
        var shown = TeamLinks.ToExportJson(entries)["links"]!.AsArray();
        Assert.Equal("Support mailbox", shown.Single(l => l!["type"]!.GetValue<string>() == "email")!["connection"]!.GetValue<string>()); // by name in the RPC's shape
    }

    [Fact]
    public async Task AnApiAndAMcpServerThatShareAConnection_GiveOneConnectionEntryWithBothInNeededBy()
    {
        await Start();
        var k = Conn("Shared key", fields: """[{"key":"token","label":"Token","secret":true},{"key":"user","label":"User","secret":false,"value":"ann@example.com"}]""");
        Offer("api", Api("Billing", "https://api.example.com/v1", connection: k), _alpha);
        Offer("mcp", Mcp("files", connection: k), _alpha);

        var entries = Collect(_alpha);

        Assert.Single(entries, e => e.Type == "connection");
        Assert.Equal(["API Billing", "integration files"], entries.Single(e => e.Type == "connection").NeededBy.Order());
        Assert.All(entries.Where(e => e.Type != "connection"), e => Assert.Equal("ann@example.com", e.Account));
    }

    [Fact]
    public async Task TheRulesAreTheTeamsOwnAllowPatterns_NeverAnotherTeamsOrADeny()
    {
        await Start();
        var gh = Cli("gh"); Offer("cli", gh, _alpha);
        Sql($"INSERT INTO integration_rules (integration_id, team_id, pattern, decision, created_at) VALUES ({gh}, {_alpha}, 'pr list*', 'allow', '2026-01-01')");
        Sql($"INSERT INTO integration_rules (integration_id, team_id, pattern, decision, created_at) VALUES ({gh}, {_alpha}, 'repo delete*', 'deny', '2026-01-01')");
        Sql($"INSERT INTO integration_rules (integration_id, team_id, pattern, decision, created_at) VALUES ({gh}, {_beta}, 'beta only*', 'allow', '2026-01-01')");

        Assert.Equal(["pr list*"], Collect(_alpha).Single().Rules);
    }

    [Fact]
    public async Task ATeamWithNothing_HasNoEntries_AndTheManifestHoldsAnEmptyArray()
    {
        await Start();
        Assert.Empty(Collect(_alpha));
        var links = await ExportManifestLinks(_alpha, ExportOptions.Essentials);
        Assert.NotNull(links);
        Assert.Empty(links!);
    }

    // ---- no secret

    [Fact]
    public async Task NoSecretValue_GetsOut_OfAnyEntryTheFileOrTheRpc_WhateverWayItWasPutInTheRow()
    {
        await Start();
        string[] secrets =
        [
            "pw-userinfo-111", "q-secret-222", "frag-secret-333", "hook-secret-444abcdef", "arg-secret-555", "eq-secret-666", "env-secret-777", "hdr-secret-888", "conn-secret-999",
            "label-secret-1010", "acct-secret-1111", "note-secret-1212", "bot-secret-1313ABCDEFGHIJKLMNOP", "rule-secret-1414",
        ];
        var homeUser = "ann.smith";
        Offer("mcp", Mcp("remote", url: "https://ann:pw-userinfo-111@mcp.example.com/webhooks/12345/hook-secret-444abcdef/run?api_key=q-secret-222&x=1#access_token=frag-secret-333"), _alpha);
        Offer("mcp", Mcp("local", $@"C:\Users\{homeUser}\AppData\npm\tool.cmd", """
            ["--api-key","arg-secret-555","--token=eq-secret-666","API_TOKEN=env-secret-777","-H","Authorization: Bearer hdr-secret-888","Server=db;Password=conn-secret-999;"]
            """, env: """[{"name":"API_TOKEN","secret":true},{"name":"MODE","value":"fast-env-value-xyz","secret":false}]"""), _alpha);
        Offer("api", Api("Telegram", "https://api.tele" + "gram.org/bot123456789:" + "bot-secret-1313" + "ABCDEFGHIJKLMNOP/sendMessage"), _alpha);
        Offer("cli", Cli("tool", $@"C:\Users\{homeUser}\bin\tool.exe"), _alpha);
        var cli = Cli("label password=label-secret-1010"); Offer("cli", cli, _alpha);
        Sql($"UPDATE integrations SET setup_note = 'use token=note-secret-1212 please' WHERE id = {cli}");
        Sql($"INSERT INTO integration_rules (integration_id, team_id, pattern, decision, created_at) VALUES ({cli}, {_alpha}, 'run --key=rule-secret-1414', 'allow', '2026-01-01')");
        var k = Conn("Typed", fields: """[{"key":"user","label":"User password=label-secret-1010","secret":false,"value":"acct-secret-1111-AbC123xyzAbC123xyz"},{"key":"token","label":"Token","secret":true}]""");
        Offer("api", Api("Typed api", "https://typed.example.com", connection: k), _alpha);

        var entries = Collect(_alpha);
        var all = Everything(entries);

        foreach (var s in secrets) Assert.DoesNotContain(s, all);
        Assert.DoesNotContain("fast-env-value-xyz", all);
        Assert.DoesNotContain(homeUser, all);

        var remote = entries.Single(e => e.Name == "remote");
        Assert.Contains("address", remote.Hidden);
        Assert.Contains("https://mcp.example.com/webhooks", remote.Service.Address);
        var local = entries.Single(e => e.Name == "local");
        Assert.Contains("args", local.Hidden);
        Assert.Equal(["API_TOKEN", "MODE"], local.Fields.Select(f => f.Key)); // env: names only
        Assert.Equal([true, false], local.Fields.Select(f => f.Secret));
        Assert.Equal("tool.cmd", local.Service.Command);
        Assert.Contains("address", entries.Single(e => e.Name == "Telegram").Hidden);
        var labeled = entries.Single(e => e.Name.StartsWith("label"));
        Assert.Contains("label", labeled.Hidden);
        Assert.Contains("note", labeled.Hidden);
        Assert.Equal("use token=[hidden] please", labeled.Note);
        Assert.Empty(labeled.Rules);
        Assert.Contains("tool.exe", entries.Select(e => e.Service.Command));
        var typed = entries.Single(e => e.Name == "Typed api");
        Assert.Null(typed.Account); // a secret typed as an account: no account at all
        Assert.Contains("account", typed.Hidden);
    }

    [Fact]
    public async Task ALongNameANoteAndManyEntries_AreCapped_AfterTheyAreCleaned()
    {
        await Start();
        var id = Cli(new string('n', 400) + " password=hunter2pass99");
        Offer("cli", id, _alpha);
        Sql($"UPDATE integrations SET setup_note = $n WHERE id = {id}", ("$n", new string('z', 450) + " token=hunter2pass99 and the rest"));
        for (var i = 0; i < 520; i++) Offer("mcp", Mcp("m" + i.ToString("D4")), _alpha);

        var entries = Collect(_alpha);

        Assert.Equal(TeamLinks.MaxEntries, entries.Count);
        var cli = entries.Single(e => e.Type == "cli");
        Assert.True(cli.Name.Length <= TeamLinks.MaxName);
        Assert.True(cli.Note.Length <= TeamLinks.MaxNote);
        Assert.DoesNotContain("hunter2", Everything(entries));
    }

    [Fact]
    public async Task AnExportAndThePreview_StartNoCommand_AndCallNoAddress()
    {
        await Start();
        var marker = Path.Combine(_dir, "ran.txt");
        var script = Path.Combine(_dir, OperatingSystem.IsWindows() ? "tool.cmd" : "tool.sh");
        File.WriteAllText(script, OperatingSystem.IsWindows() ? $"@echo ran> \"{marker}\"" : $"#!/bin/sh\necho ran > '{marker}'\n");
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        Offer("cli", Cli("tool", script), _alpha);
        Offer("mcp", Mcp("local", script), _alpha);
        Offer("mcp", Mcp("remote", url: $"http://127.0.0.1:{port}/mcp"), _alpha);
        Offer("api", Api("svc", $"http://127.0.0.1:{port}/v1"), _alpha);

        _ = Collect(_alpha);
        await _engine.ExportLinksAsync(_alpha, Ct);
        _ = await ExportManifestLinks(_alpha, ExportOptions.Essentials);
        await Task.Delay(200, Ct);

        Assert.False(File.Exists(marker));
        Assert.False(listener.Pending());
    }

    // ---- the export

    private async Task<JsonArray?> ExportManifestLinks(long team, ExportOptions options)
    {
        var file = Path.Combine(_dir, $"{Guid.NewGuid():N}.yawble-team");
        await _engine.ExportTeamAsync(team, file, Ct, options);
        using var zip = ZipFile.OpenRead(file);
        using var reader = new StreamReader(zip.GetEntry("manifest.json")!.Open());
        return JsonNode.Parse(await reader.ReadToEndAsync(Ct))!["links"] as JsonArray;
    }

    [Theory]
    [InlineData("essentials")]
    [InlineData("everything")]
    public async Task TheManifestHoldsTheLinks_InEssentialsAndInAFullExport_WithTheContractsShape(string profile)
    {
        await Start();
        var k = Conn("Key", fields: """[{"key":"token","label":"API token","secret":true}]""");
        Offer("api", Api("Billing", "https://api.example.com/v1", connection: k), _alpha);
        Sql("UPDATE apis SET setup_note = 'Get the key under Account > API'");

        var links = await ExportManifestLinks(_alpha, profile == "essentials" ? ExportOptions.Essentials : ExportOptions.Everything);

        Assert.NotNull(links);
        var api = links!.Single(l => l!["type"]!.GetValue<string>() == "api")!.AsObject();
        Assert.Equal("https://api.example.com/v1", api["service"]!["address"]!.GetValue<string>());
        Assert.Equal(["the team"], api["neededBy"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Equal("Get the key under Account > API", api["note"]!.GetValue<string>());
        Assert.Equal(links.Single(l => l!["type"]!.GetValue<string>() == "connection")!["key"]!.GetValue<string>(), api["connection"]!.GetValue<string>());
        foreach (var name in new[] { "key", "type", "name", "service", "account", "fields", "scopes", "connection", "neededBy", "note", "hidden", "rules" })
            Assert.True(api.ContainsKey(name), name);
        var field = links.Single(l => l!["type"]!.GetValue<string>() == "connection")!["fields"]![0]!.AsObject();
        Assert.Equal(["key", "label", "secret"], field.Select(p => p.Key));
    }

    [Fact]
    public async Task TheRpcAnswersTheSameEntriesTheExportWrites_InTheLinkEntryShape()
    {
        await Start();
        Offer("api", Api("Billing", "https://api.example.com/v1"), _alpha);
        Offer("cli", Cli("gh", @"C:\Users\ann\gh.exe"), _alpha);

        var answer = TeamLinks.ToExportJson(await _engine.ExportLinksAsync(_alpha, Ct));
        var file = (await ExportManifestLinks(_alpha, ExportOptions.Essentials))!;

        Assert.Equal(["links"], answer.Select(p => p.Key));
        var links = answer["links"]!.AsArray();
        Assert.Equal(file.Select(l => l!["key"]!.GetValue<string>()), links.Select(l => l!["key"]!.GetValue<string>()));
        var api = links.Single(l => l!["type"]!.GetValue<string>() == "api")!;
        Assert.Equal("https://api.example.com/v1", api["service"]!.GetValue<string>()); // one display line, not the file's object
        Assert.Equal("gh.exe", links.Single(l => l!["type"]!.GetValue<string>() == "cli")!["service"]!.GetValue<string>());
    }

    [Fact]
    public void TheMethodsAreInTheWordForWordLists_TheReadAsAReadAndTheChangeAsAChange()
    {
        Assert.Equal(RemoteAccess.Kind.Reads, RemoteAccess.Kinds["teams.exportLinks"]);
        Assert.Null(RemoteAccess.Refusal("teams.exportLinks", new JsonObject { ["teamId"] = 1 }, RemoteAccess.Read));
        Assert.True(AuditLog.IsReadOnly("teams.exportLinks"));
        Assert.NotEqual(RemoteAccess.Kind.Reads, RemoteAccess.Kinds["integrations.setupNote"]);
        Assert.False(AuditLog.IsReadOnly("integrations.setupNote"));
    }

    // ---- the setup note

    [Fact]
    public async Task TheSetupNote_IsSetAndCleared_ForEachSort_AndEachListCarriesIt()
    {
        await Start();
        var ids = new Dictionary<string, long>
        {
            ["connection"] = Conn("Key"), ["cli"] = Cli("gh"), ["mcp"] = Mcp("files"), ["api"] = Api("Billing", "https://api.example.com"),
            ["website"] = Api("Portal", "https://portal.example.com", "website"), ["email"] = Email("Mail"),
        };
        foreach (var (type, id) in ids)
        {
            var ok = await _svc.DispatchAsync("integrations.setupNote", new JsonObject { ["type"] = type, ["id"] = id, ["note"] = "Get it under " + type }, Ct);
            Assert.True(ok!["ok"]!.GetValue<bool>());
        }

        JsonNode? Row(string method, string name) => ((JsonArray)(_svc.DispatchAsync(method, null, Ct).GetAwaiter().GetResult())!).Single(x => x!["name"]!.GetValue<string>() == name);
        Assert.Equal("Get it under connection", Row("integrations.connections", "Key")!["setupNote"]!.GetValue<string>());
        Assert.Equal("Get it under mcp", Row("integrations.mcpList", "files")!["setupNote"]!.GetValue<string>());
        Assert.Equal("Get it under api", Row("integrations.apiList", "Billing")!["setupNote"]!.GetValue<string>());
        Assert.Equal("Get it under website", Row("integrations.apiList", "Portal")!["setupNote"]!.GetValue<string>());
        Assert.Equal("Get it under email", Row("integrations.emailList", "Mail")!["setupNote"]!.GetValue<string>());
        var cli = ((JsonArray)(await _svc.DispatchAsync("integrations.list", null, Ct))!["integrations"]!).Single(x => x!["name"]!.GetValue<string>() == "gh")!;
        Assert.Equal("Get it under cli", cli["setupNote"]!.GetValue<string>());
        Assert.Equal(ids["cli"], cli["id"]!.GetValue<long>());

        await _svc.DispatchAsync("integrations.setupNote", new JsonObject { ["type"] = "mcp", ["id"] = ids["mcp"], ["note"] = "" }, Ct);
        Assert.Equal("", Row("integrations.mcpList", "files")!["setupNote"]!.GetValue<string>());
        // an integration that is not set up has the empty note
        Assert.Equal("", ((JsonArray)(await _svc.DispatchAsync("integrations.list", null, Ct))!["integrations"]!).First(x => !x!["configured"]!.GetValue<bool>())!["setupNote"]!.GetValue<string>());
    }

    [Fact]
    public async Task TheSetupNote_RefusesATooLongNote_AnUnknownType_ANonExistingRow_AndATypeThatIsNotTheRowsKind()
    {
        await Start();
        var api = Api("Billing", "https://api.example.com");
        async Task<RpcException> Refused(JsonObject p) => await Assert.ThrowsAsync<RpcException>(() => _svc.DispatchAsync("integrations.setupNote", p, Ct));

        Assert.Equal("bad_params", (await Refused(new JsonObject { ["type"] = "api", ["id"] = api, ["note"] = new string('x', 501) })).Code);
        await _svc.DispatchAsync("integrations.setupNote", new JsonObject { ["type"] = "api", ["id"] = api, ["note"] = new string('x', 500) }, Ct);
        Assert.Equal("bad_params", (await Refused(new JsonObject { ["type"] = "folder", ["id"] = api, ["note"] = "x" })).Code);
        Assert.Equal("bad_params", (await Refused(new JsonObject { ["type"] = "api", ["id"] = 99999, ["note"] = "x" })).Code);
        Assert.Equal("bad_params", (await Refused(new JsonObject { ["type"] = "website", ["id"] = api, ["note"] = "x" })).Code);
        Assert.Equal("bad_params", (await Refused(new JsonObject { ["type"] = "api", ["note"] = "x" })).Code);
        Assert.Equal("bad_params", (await Refused(new JsonObject { ["type"] = "api", ["id"] = api, ["note"] = 5 })).Code);
    }

    [Fact]
    public async Task TheNote_GoesIntoTheFile_ButNeverASecretTypedInIt()
    {
        await Start();
        var id = Mcp("files"); Offer("mcp", id, _alpha);
        await _svc.DispatchAsync("integrations.setupNote", new JsonObject { ["type"] = "mcp", ["id"] = id, ["note"] = "Key is api_key=hunter2pass99, ask Ben" }, Ct);

        var entry = Collect(_alpha).Single();

        Assert.Equal("Key is api_key=[hidden], ask Ben", entry.Note);
        Assert.Contains("note", entry.Hidden);
    }

    [Fact]
    public void TheNotCarriedText_SaysTheDescriptionsAreInTheFileAndASecretOnlyWithIncludeSecrets()
    {
        var group = TeamNotCarried.GroupOf("connections")!;
        Assert.Equal("Connections and integrations", group.Label);
        Assert.Contains("descriptions are in the file", group.Why);
        Assert.Contains("only when Include secrets is on, and then it is sealed", group.Why);
        Assert.Contains("without it nothing secret leaves this computer", group.Why);
        Assert.DoesNotContain("sign-ins are not", group.Why);
    }
}

