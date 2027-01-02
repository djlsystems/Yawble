using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Xunit;
using Yawble.Core.Bus;
using Yawble.Core.Connections;
using Yawble.Core.Integrations;
using Yawble.Core.Ipc;
using Yawble.Core.Provenance;
using Yawble.Core.Storage;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Connections;
using Yawble.Core.Tests.Integrations;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// The guided setup's forms against the real service: the exact parameters the window builds for an MCP server on this computer and at an
/// address, an API and a website are saved, and the result is linked through teams.readyLink with the service integrations.linkTarget
/// answers. Temp databases, a program name nothing here has, and HTTP answered in memory: nothing starts and nothing leaves the computer.
/// </summary>
public sealed class TeamSetupFormParamsTests : IAsyncDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Program = "yawble-nosuch-setup-server";
    private const string McpUrl = "https://mcp.tickets.test/mcp";
    private const string ApiUrl = "https://api.billing.test/v1";
    private const string DocsUrl = "https://docs.billing.test/openapi.json";
    private const string SiteUrl = "https://intranet.billing.test";
    private const string Secret = "setup-form-secret-value-0123456789";

    private readonly string _dir = Directory.CreateTempSubdirectory("yawble-setupforms-").FullName;
    private readonly List<Func<ValueTask>> _later = [];

    public async ValueTask DisposeAsync()
    {
        for (var i = _later.Count - 1; i >= 0; i--) await _later[i]();
        try { TestFiles.DeleteTree(_dir); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private sealed record Pc(TempDb Db, BusEngine Engine, IntegrationService Service)
    {
        public async Task<JsonNode> Call(string method, JsonObject p)
        {
            using (Actor.Use(Actor.Window)) return (await Service.DispatchAsync(method, p, Ct))!;
        }

        public long Sql(string sql)
        {
            using var c = new SqliteConnection(Db.ConnectionString);
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = sql + "; SELECT last_insert_rowid();";
            return (long)cmd.ExecuteScalar()!;
        }

        public string? Text(string sql)
        {
            using var c = new SqliteConnection(Db.ConnectionString);
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = sql;
            return cmd.ExecuteScalar() as string;
        }
    }

    /// <summary>A remote MCP server with one tool, answered in memory.</summary>
    private sealed class McpServer : HttpMessageHandler
    {
        public List<string> Authorization { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var response = await Answer(request, ct);
            response.RequestMessage = request; // else it looks redirected
            return response;
        }

        private async Task<HttpResponseMessage> Answer(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Headers.TryGetValues("X-API-Key", out var key)) Authorization.AddRange(key);
            if (request.Content is null) return new HttpResponseMessage(HttpStatusCode.MethodNotAllowed);
            var m = JsonNode.Parse(await request.Content.ReadAsStringAsync(ct))!;
            if (m["id"] is not { } id) return new HttpResponseMessage(HttpStatusCode.Accepted);
            var result = m["method"]!.GetValue<string>() == "initialize"
                ? """{"protocolVersion":"2025-06-18","capabilities":{"tools":{}},"serverInfo":{"name":"fake","version":"1"}}"""
                : """{"tools":[{"name":"find_ticket","description":"Finds a ticket.","inputSchema":{"type":"object"}}]}""";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($$"""{"jsonrpc":"2.0","id":{{id.ToJsonString()}},"result":{{result}}}""", Encoding.UTF8, "application/json"),
            };
        }
    }

    private readonly McpServer _mcp = new();

    // the description names another service address than the confirmed one
    private readonly FakeHttp _web = new FakeHttp().Add(DocsUrl,
        """{"openapi":"3.0.0","info":{"title":"Billing","version":"1"},"servers":[{"url":"https://other.billing.test"}],"paths":{"/invoices":{"get":{"operationId":"listInvoices","responses":{"200":{"description":"ok"}}}}}}""");

    private async Task<Pc> NewPc(string name)
    {
        var root = Path.Combine(_dir, name);
        Directory.CreateDirectory(root);
        var db = new TempDb(pooled: true);
        var engine = new BusEngine(new BusStore(db.ConnectionString) { AppDataRoot = root }, new ScriptedRunner(), new BusOptions { IdleOffer = false });
        engine.Audit = new AuditLog(db.ConnectionString);
        engine.DependencyProbe = new FakeDependencyProbe();
        var connections = new ConnectionService(new MemoryCredentialStore(), db.ConnectionString, log: _ => { });
        var service = new IntegrationService(db.ConnectionString, engine, connections: connections, httpHandler: () => _web, apiCallHandler: () => _web, mcpHandler: () => _mcp);
        engine.Integrations = service;
        await engine.StartAsync(Ct);
        _later.Add(() => { db.Dispose(); return ValueTask.CompletedTask; });
        _later.Add(engine.DisposeAsync);
        _later.Add(service.DisposeAsync);
        return new Pc(db, engine, service);
    }

    /// <summary>A team brought to a computer that has none of its integrations, with the Ready box's entry of each by its name.</summary>
    private async Task<(Pc Pc, long Team, Dictionary<string, string> Keys)> Imported()
    {
        var source = await NewPc("source");
        var team = await source.Engine.CreateTeamAsync("Alpha", ct: Ct);
        const string at = "'t', 't'";
        var local = source.Sql($"INSERT INTO mcp_servers (name, command, args, enabled_all, created_at, updated_at) VALUES ('tickets', '{Program}', '[\"--stdio\"]', 0, {at})");
        var remote = source.Sql($"INSERT INTO mcp_servers (name, command, url, transport, auth, enabled_all, created_at, updated_at) VALUES ('remote', '', '{McpUrl}', 'http', '{{\"type\":\"header\",\"header\":\"X-API-Key\"}}', 0, {at})");
        var api = source.Sql($"INSERT INTO apis (name, base_url, docs_url, kind, enabled_all, created_at, updated_at) VALUES ('billing', '{ApiUrl}', '{DocsUrl}', 'http', 0, {at})");
        var site = source.Sql($"INSERT INTO apis (name, base_url, kind, enabled_all, created_at, updated_at) VALUES ('intranet', '{SiteUrl}/', 'website', 0, {at})");
        source.Sql($"INSERT INTO mcp_server_teams (server_id, team_id) VALUES ({local}, {team}), ({remote}, {team})");
        source.Sql($"INSERT INTO api_teams (api_id, team_id) VALUES ({api}, {team}), ({site}, {team})");
        source.Sql($"INSERT INTO api_rules (api_id, team_id, pattern, decision, created_at) VALUES ({api}, {team}, 'listInvoices', 'allow', 't')");
        var file = Path.Combine(_dir, "alpha.yawble-team");
        await source.Engine.ExportTeamAsync(team, file, Ct, ExportOptions.Essentials);

        var pc = await NewPc("target");
        var imported = await pc.Engine.ImportTeamAsync(file, null, Ct, goAheadAnyway: true, linking: ImportLinking.None);
        var keys = new Dictionary<string, string> { ["tickets"] = $"mcp:{local}", ["remote"] = $"mcp:{remote}", ["billing"] = $"api:{api}", ["intranet"] = $"website:{site}" };
        return (pc, imported.TeamId, keys);
    }

    /// <summary>What the window does once a step is done: linkTarget's service goes back as the confirmed one.</summary>
    private static async Task<IReadOnlyList<string>> Link(Pc pc, long team, string key, string type, long id, bool withRules = false)
    {
        var target = await pc.Call("integrations.linkTarget", new JsonObject { ["type"] = type, ["id"] = id });
        var notes = await pc.Engine.ReadyLinkAsync(team, key, id, withRules, Ct, withRules ? null : target["service"]!.GetValue<string>());
        Assert.DoesNotContain(await pc.Engine.ReadyChecklistAsync(team, Ct), i => i.Link?["key"]?.GetValue<string>() == key);
        return notes;
    }

    private static async Task<long> McpId(Pc pc, string name) =>
        (await pc.Call("integrations.mcpList", [])).AsArray().Single(s => s!["name"]!.GetValue<string>() == name)!["id"]!.GetValue<long>();

    private static async Task<JsonNode> ApiRow(Pc pc, string name) =>
        (await pc.Call("integrations.apiList", [])).AsArray().Single(a => a!["name"]!.GetValue<string>() == name)!;

    private static async Task Discover(Pc pc, string name)
    {
        var p = new JsonObject { ["kind"] = "api", ["name"] = name };
        var job = await pc.Call("integrations.discover", p.DeepClone().AsObject());
        while (job["state"]!.GetValue<string>() == "running")
        {
            await Task.Delay(20, Ct);
            job = await pc.Call("integrations.discoverStatus", p.DeepClone().AsObject());
        }
        Assert.Equal("done", job["state"]!.GetValue<string>());
    }

    /// <summary>A Connection as the forms make one: the fields without values, the secrets beside them.</summary>
    private static JsonObject NewConnection(string name, string field) => new()
    {
        ["name"] = name, ["fields"] = new JsonArray(new JsonObject { ["key"] = field, ["label"] = field, ["secret"] = true }),
        ["secrets"] = new JsonObject { [field] = Secret }, ["reuseIdentical"] = true,
    };

    [Fact]
    public async Task AnMcpServerOnThisComputer_IsSavedAsTheFormSendsIt_AndLinked()
    {
        var (pc, team, keys) = await Imported();
        var look = await pc.Call("integrations.setupLook", new JsonObject { ["kind"] = "mcp", ["command"] = Program });
        Assert.Null(look["path"]);

        await pc.Call("integrations.mcpSave", new JsonObject
        {
            ["name"] = "tickets", ["command"] = Program, ["args"] = new JsonArray("--stdio"),
            ["env"] = new JsonArray(new JsonObject { ["name"] = "TICKETS_TOKEN", ["secret"] = true }), ["secrets"] = new JsonObject { ["TICKETS_TOKEN"] = Secret },
        });
        await Link(pc, team, keys["tickets"], "mcp", await McpId(pc, "tickets"));
    }

    [Fact]
    public async Task AnMcpServerAtAnAddressWithAToken_IsSavedChecked_AndLinked()
    {
        var (pc, team, keys) = await Imported();

        await pc.Call("integrations.mcpSave", new JsonObject
        {
            ["name"] = "remote", ["transport"] = "http", ["url"] = McpUrl,
            ["auth"] = new JsonObject { ["type"] = "header", ["header"] = "X-API-Key" }, ["secrets"] = new JsonObject { ["token"] = Secret },
        });
        var check = await pc.Call("integrations.mcpCheck", new JsonObject { ["name"] = "remote" });

        Assert.Equal(1, check["tools"]!.GetValue<int>());
        Assert.Contains(Secret, _mcp.Authorization);
        await Link(pc, team, keys["remote"], "mcp", await McpId(pc, "remote"));
    }

    // ---- a file written on Windows: the program's name has its ending

    private const string WinTool = "yawble-nosuch-setup-tool";

    /// <summary>The preview's link of the entry, as the import's page gets it.</summary>
    private static async Task<JsonObject> PreviewLink(Pc pc, string file, string key)
    {
        var preview = await pc.Engine.ImportPreviewAsync(file, null, Ct);
        var matches = await pc.Engine.ImportLinkMatchesAsync(preview, Ct);
        return TeamLinkMatch.ToJson(matches.Single(r => r.Entry.Key == key), preview.Links);
    }

    [Fact]
    public async Task ACliFromAWindowsFile_IsLookedUpChosenAndLinked_WithItsRule()
    {
        var source = await NewPc("source");
        var team = await source.Engine.CreateTeamAsync("Alpha", ct: Ct);
        var cli = source.Sql($"INSERT INTO integrations (kind, name, path, enabled_all, created_at, updated_at) VALUES ('cli', '{WinTool}', 'C:\\tools\\{WinTool}.cmd', 0, 't', 't')");
        source.Sql($"INSERT INTO integration_teams (integration_id, team_id) VALUES ({cli}, {team})");
        source.Sql($"INSERT INTO integration_rules (integration_id, team_id, pattern, decision, created_at) VALUES ({cli}, {team}, 'report *', 'allow', 't')");
        var file = Path.Combine(_dir, "windows.yawble-team");
        await source.Engine.ExportTeamAsync(team, file, Ct, ExportOptions.Essentials);
        var pc = await NewPc("target");
        var key = $"cli:{cli}";

        var link = await PreviewLink(pc, file, key);
        var command = link["setup"]!["command"]!.GetValue<string>();
        Assert.Equal((WinTool + ".cmd", WinTool), (link["service"]!.GetValue<string>(), command));

        // the item the import stores keeps the file's own name, and reads the same setup from it
        var imported = await pc.Engine.ImportTeamAsync(file, null, Ct, goAheadAnyway: true, linking: ImportLinking.None);
        var stored = (await pc.Engine.ReadyChecklistAsync(imported.TeamId, Ct)).Single(i => i.Link?["key"]?.GetValue<string>() == key);
        Assert.Equal(command, stored.Link!["setup"]!["command"]!.GetValue<string>());

        var look = await pc.Call("integrations.setupLook", new JsonObject { ["kind"] = "cli", ["command"] = command });
        Assert.Null(look["path"]);
        var windows = OperatingSystem.IsWindows();
        var path = Path.Combine(_dir, windows ? WinTool + ".cmd" : WinTool);
        File.WriteAllText(path, windows ? "@echo off\r\necho 1.0\r\n" : "#!/bin/sh\necho 1.0\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        await pc.Call("integrations.choosePath", new JsonObject { ["name"] = command, ["path"] = path });
        var id = (await pc.Call("integrations.list", []))["integrations"]!.AsArray().Single(i => i!["name"]!.GetValue<string>() == WinTool)!["id"]!.GetValue<long>();

        await Link(pc, imported.TeamId, key, "cli", id, withRules: true);

        Assert.Equal("report *", pc.Text($"SELECT pattern FROM integration_rules WHERE integration_id = {id} AND team_id = {imported.TeamId} AND decision = 'allow'"));
    }

    [Fact]
    public async Task AnMcpServerFromAWindowsFile_IsLookedUpByItsNameWithoutTheEnding()
    {
        var source = await NewPc("source");
        var team = await source.Engine.CreateTeamAsync("Alpha", ct: Ct);
        var server = source.Sql($"INSERT INTO mcp_servers (name, command, args, enabled_all, created_at, updated_at) VALUES ('tickets', '{Program}.CMD', '[\"--stdio\"]', 0, 't', 't')");
        source.Sql($"INSERT INTO mcp_server_teams (server_id, team_id) VALUES ({server}, {team})");
        var file = Path.Combine(_dir, "windows-mcp.yawble-team");
        await source.Engine.ExportTeamAsync(team, file, Ct, ExportOptions.Essentials);
        var pc = await NewPc("target");

        var command = (await PreviewLink(pc, file, $"mcp:{server}"))["setup"]!["command"]!.GetValue<string>();

        Assert.Equal(Program, command);
        var look = await pc.Call("integrations.setupLook", new JsonObject { ["kind"] = "mcp", ["command"] = command });
        Assert.Null(look["path"]);
    }

    [Theory]
    [InlineData("gh.exe")]
    [InlineData("az.cmd")]
    public async Task AKnownCliFromAWindowsFile_HasItsInstallText(string inFile)
    {
        var pc = await NewPc("target");
        var entry = TeamLinkMatch.Parse(new JsonArray(new JsonObject
        {
            ["key"] = "cli:1", ["type"] = "cli", ["name"] = "tool", ["service"] = new JsonObject { ["command"] = inFile },
        }), out _).Single();
        var command = TeamLinkMatch.ToJson(new LinkMatchResult(entry, TeamLinkMatch.Missing, [], null, null), [entry])["setup"]!["command"]!.GetValue<string>();

        var look = await pc.Call("integrations.setupLook", new JsonObject { ["kind"] = "cli", ["command"] = command });

        Assert.NotNull(look["install"]);
    }

    [Theory]
    [InlineData("powershell.exe")]
    [InlineData("format.com")]
    public async Task ASystemProgramWithAnEnding_IsRefused(string name)
    {
        var pc = await NewPc("target");
        var e = await Assert.ThrowsAnyAsync<Exception>(() => pc.Call("integrations.setupLook", new JsonObject { ["kind"] = "cli", ["command"] = name }));
        Assert.Contains("system program", e.Message);
    }

    [Theory]
    [InlineData("otherField")]
    [InlineData("noValue")]
    public async Task APickedConnectionWithoutTheValue_IsRefusedWithTheSentenceTheFormShows(string how)
    {
        var (pc, _, _) = await Imported();
        // a Connection with the field and no value is what an import leaves; connectionSave makes none
        var id = how == "otherField"
            ? (await pc.Call("integrations.connectionSave", NewConnection("Tickets login", "other")))["id"]!.GetValue<long>()
            : pc.Sql("INSERT INTO connections (name, store_key, kind, fields, created_at, updated_at) VALUES ('Tickets login', 'empty', 'secret', '[{\"key\":\"token\",\"label\":\"Token\",\"secret\":true}]', 't', 't')");

        var e = await Assert.ThrowsAsync<RpcException>(() => pc.Call("integrations.mcpSave", new JsonObject
        {
            ["name"] = "remote", ["transport"] = "http", ["url"] = McpUrl, ["auth"] = new JsonObject { ["type"] = "bearer" }, ["connectionId"] = id,
        }));

        Assert.Equal("that connection has no 'token' value; choose another or enter it here", e.Message);
        Assert.Empty((await pc.Call("integrations.mcpList", [])).AsArray());
    }

    [Fact]
    public async Task AnApiWithAKey_KeepsTheConfirmedAddress_HasNothingToTestAgainst_AndTakesTheAllowedActions()
    {
        var (pc, team, keys) = await Imported();

        await pc.Call("integrations.apiSave", new JsonObject { ["name"] = "billing", ["baseUrl"] = ApiUrl, ["docsUrl"] = DocsUrl, ["create"] = true });
        await Discover(pc, "billing");
        await pc.Call("integrations.apiSave", new JsonObject { ["name"] = "billing", ["auth"] = new JsonObject { ["type"] = "bearer" } });
        var connection = (await pc.Call("integrations.connectionSave", NewConnection("billing key", "token")))["id"]!.GetValue<long>();
        await pc.Call("integrations.apiSave", new JsonObject { ["name"] = "billing", ["baseUrl"] = ApiUrl, ["connectionId"] = connection });
        var test = await pc.Call("integrations.connectionTest", new JsonObject { ["id"] = connection });

        var row = await ApiRow(pc, "billing");
        Assert.Equal((ApiUrl, DocsUrl), (row["baseUrl"]!.GetValue<string>(), row["docsUrl"]!.GetValue<string>()));
        // the window reads "no test" from these words
        Assert.False(test["changed"]!.GetValue<bool>());
        Assert.StartsWith("nothing to test against", test["reason"]!.GetValue<string>());

        await Link(pc, team, keys["billing"], "api", row["id"]!.GetValue<long>(), withRules: true);
        var list = await pc.Call("integrations.checklist", new JsonObject { ["kind"] = "api", ["name"] = "billing", ["teamId"] = team });
        Assert.Equal("allow", list["nodes"]!.AsArray().Single(n => n!["path"]!.GetValue<string>() == "listInvoices")!["teamDecision"]!.GetValue<string>());
    }

    [Fact]
    public async Task AnApiWhoseActionsWereNeverRead_IsLinked_ButItsAllowedActionsAreLeftOut()
    {
        var (pc, team, keys) = await Imported();
        await pc.Call("integrations.apiSave", new JsonObject { ["name"] = "billing", ["baseUrl"] = ApiUrl, ["create"] = true });

        // linked all the same, and the answer names the action that was left out
        var notes = await Link(pc, team, keys["billing"], "api", (await ApiRow(pc, "billing"))["id"]!.GetValue<long>(), withRules: true);

        Assert.Contains("'listInvoices'", Assert.Single(notes));
        Assert.Null(pc.Text("SELECT pattern FROM api_rules"));
    }

    // ---- a website at an address that is no web address

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("file:///c:/windows/win.ini")]
    [InlineData("data:text/html,x")]
    public async Task AWebsiteAtAnAddressThatIsNoWebAddress_IsNotSaved(string address)
    {
        var pc = await NewPc("target");

        await Assert.ThrowsAnyAsync<Exception>(() => pc.Call("integrations.apiSave",
            new JsonObject { ["name"] = "intranet", ["kind"] = "website", ["url"] = address, ["connectionId"] = null, ["create"] = true }));

        Assert.Empty((await pc.Call("integrations.apiList", [])).AsArray());
    }

    [Fact]
    public async Task AWebsite_IsSavedAsTheFormSendsIt_AndLinked()
    {
        var (pc, team, keys) = await Imported();

        await pc.Call("integrations.apiSave", new JsonObject { ["name"] = "intranet", ["kind"] = "website", ["url"] = SiteUrl, ["connectionId"] = null, ["create"] = true });
        await Discover(pc, "intranet");

        var row = await ApiRow(pc, "intranet");
        Assert.Equal(SiteUrl + "/", row["baseUrl"]!.GetValue<string>());
        await Link(pc, team, keys["intranet"], "website", row["id"]!.GetValue<long>());
    }
}
