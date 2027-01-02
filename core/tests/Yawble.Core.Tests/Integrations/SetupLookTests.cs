using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Xunit;
using Yawble.Core.Bus;
using Yawble.Core.Integrations;
using Yawble.Core.Ipc;
using Yawble.Core.Link;
using Yawble.Core.Provenance;
using Yawble.Core.Tests.Bus;

namespace Yawble.Core.Tests.Integrations;

/// <summary>
/// What the guided setup relies on before a program named in a team file runs: looking it up starts nothing, and detect and mcpCheck start the
/// approved program or none. Every program here is a fake in the test's own folder that writes a line when it runs.
/// </summary>
public sealed class SetupLookTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private const string Cli = "yawblefakesetup";
    private const string Nosuch = "yawble-nosuch-cli";

    private sealed class Rig : IAsyncDisposable
    {
        public readonly TempDb Db = new();
        public readonly IntegrationService Service;
        private readonly BusEngine _engine;
        public int HttpAsked;

        public Rig()
        {
            _engine = new BusEngine(Db.OpenStore(), new ScriptedRunner(), new BusOptions { IdleOffer = false });
            Service = new IntegrationService(Db.ConnectionString, _engine, mcpHandler: () => { HttpAsked++; return new FakeHttp(); });
        }

        private string Log => Path.Combine(Db.Dir, "runs.txt");

        /// <summary>How often a fake program ran.</summary>
        public int Runs => File.Exists(Log) ? File.ReadAllLines(Log).Length : 0;

        public string FakeCli(string name)
        {
            var windows = OperatingSystem.IsWindows();
            var path = Path.Combine(Db.Dir, windows ? name + ".cmd" : name);
            File.WriteAllText(path, windows ? $"@echo off\r\necho ran>> \"{Log}\"\r\necho 1.0\r\n" : $"#!/bin/sh\necho ran >> '{Log}'\necho 1.0\n");
            if (!windows) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            return path;
        }

        public string FakeServer()
        {
            var path = Path.Combine(Db.Dir, "server.js");
            File.WriteAllText(path, $$"""
                require('fs').appendFileSync({{JsonValue.Create(Log)!.ToJsonString()}}, 'ran\n');
                require('readline').createInterface({ input: process.stdin }).on('line', (line) => {
                  const m = JSON.parse(line);
                  const result = m.method === 'initialize' ? { protocolVersion: m.params.protocolVersion, capabilities: { tools: {} }, serverInfo: { name: 'fake', version: '1' } }
                    : { tools: [{ name: 'echo', description: 'Says it back.', inputSchema: { type: 'object' } }] };
                  if (m.id !== undefined) process.stdout.write(JSON.stringify({ jsonrpc: '2.0', id: m.id, result }) + '\n');
                });
                """);
            return path;
        }

        public async Task<JsonObject> Call(string method, JsonObject p)
        {
            using (Actor.Use(Actor.Window)) return (await Service.DispatchAsync(method, p, Ct))!.AsObject();
        }

        public async Task<string> Refused(string method, JsonObject p) => (await Assert.ThrowsAsync<RpcException>(() => Call(method, p))).Code;

        public Task<JsonObject> SaveServer(string command, params string[] args) =>
            Call("integrations.mcpSave", new JsonObject { ["name"] = "srv", ["command"] = command, ["args"] = List(args) });

        public object? Sql(string sql)
        {
            using var c = new SqliteConnection(Db.ConnectionString);
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = sql;
            return cmd.ExecuteScalar();
        }

        public void Store(string name, string path) =>
            Sql($"INSERT INTO integrations (kind, name, path, created_at, updated_at) VALUES ('cli', '{name}', '{path}', 't', 't')");

        public async ValueTask DisposeAsync()
        {
            await Service.DisposeAsync();
            await _engine.DisposeAsync();
            Db.Dispose();
        }
    }

    private static JsonArray List(params string[] args) => new(args.Select(a => (JsonNode?)a).ToArray());

    private static JsonObject Look(JsonNode? kind, JsonNode? command) => new() { ["kind"] = kind, ["command"] = command };

    private static JsonObject Check(JsonNode? expect) => new() { ["name"] = "srv", ["expect"] = expect };

    private static JsonObject Expect(string path, string command, params string[] args) => new() { ["path"] = path, ["command"] = command, ["args"] = List(args) };

    private static string Node()
    {
        var node = CliRunner.Find("node");
        if (node is null) Assert.Skip("node is not installed here");
        return node!;
    }

    // ---- setupLook

    [Fact]
    public async Task ForACli_ItIsTheFileDetectRuns_AndNothingRunsOrIsWritten()
    {
        await using var rig = new Rig();
        var file = rig.FakeCli(Cli);
        rig.Store(Cli, file);

        var look = await rig.Call("integrations.setupLook", Look("cli", Cli));

        Assert.Equal(["path", "folder", "install"], look.Select(kv => kv.Key));
        Assert.Equal((file, Environment.CurrentDirectory), (look["path"]!.GetValue<string>(), look["folder"]!.GetValue<string>()));
        Assert.Null(look["install"]);
        Assert.Equal(0, rig.Runs);
        Assert.Equal(DBNull.Value, rig.Sql($"SELECT version FROM integrations WHERE name = '{Cli}'"));
        Assert.Equal(file, (await rig.Call("integrations.detect", new JsonObject { ["name"] = Cli }))["path"]!.GetValue<string>());
        Assert.NotEqual(0, rig.Runs);

        // the stored file is gone: the lookup decides, for both
        File.Delete(file);
        Assert.Null((await rig.Call("integrations.setupLook", Look("cli", Cli)))["path"]);
        Assert.Equal("cli_not_found", await rig.Refused("integrations.detect", new JsonObject { ["name"] = Cli }));
    }

    [Fact]
    public async Task AnUnknownName_HasNoFileAndNoInstallText_AndAKnownOneHasTheAppsOwn()
    {
        await using var rig = new Rig();
        foreach (var kind in new[] { "cli", "mcp" })
        {
            var none = await rig.Call("integrations.setupLook", Look(kind, Nosuch));
            Assert.Null(none["path"]);
            Assert.Null(none["install"]);
        }
        var gh = await rig.Call("integrations.setupLook", Look("cli", "gh"));
        var own = CliCatalog.InstallOf("gh", CliLookupHost.ForThisComputer.Os)!;
        Assert.Equal((own.Page, own.Command), (gh["install"]!["page"]!.GetValue<string>(), gh["install"]!["command"]?.GetValue<string>()));
        Assert.Equal(CliRunner.Find("gh"), gh["path"]?.GetValue<string>());
        Assert.Equal(0L, rig.Sql("SELECT count(*) FROM integrations"));
        TestContext.Current.TestOutputHelper?.WriteLine("CLI " + gh.ToJsonString());
    }

    [Fact]
    public async Task ForAnMcpServer_ItIsTheLookupsFile_AndNothingRuns()
    {
        await using var rig = new Rig();
        var file = rig.FakeCli("server");
        var look = await rig.Call("integrations.setupLook", Look("mcp", file));
        Assert.Equal(file, look["path"]!.GetValue<string>());
        Assert.Equal(CliRunner.Find("node"), (await rig.Call("integrations.setupLook", Look("mcp", "node")))["path"]?.GetValue<string>());
        Assert.Equal(0, rig.Runs);
        Assert.Equal(0L, rig.Sql("SELECT count(*) FROM mcp_servers"));
        TestContext.Current.TestOutputHelper?.WriteLine("MCP " + look.ToJsonString());
    }

    [Fact]
    public async Task AWrongKind_NoCommand_AndASystemProgram_AreRefused()
    {
        await using var rig = new Rig();
        foreach (var (kind, command) in new (JsonNode?, JsonNode?)[] { ("api", "gh"), (null, "gh"), (1, "gh"), ("cli", null), ("cli", ""), ("mcp", "  "), ("mcp", 5), ("cli", "bad name!") })
            Assert.Equal("bad_params", await rig.Refused("integrations.setupLook", Look(kind, command)));
        // a cmd.exe built-in: no program that could run if the guard broke
        var look = await Assert.ThrowsAsync<RpcException>(() => rig.Call("integrations.setupLook", Look("cli", "rmdir")));
        var detect = await Assert.ThrowsAsync<RpcException>(() => rig.Call("integrations.detect", new JsonObject { ["name"] = "rmdir" }));
        Assert.Equal((detect.Code, detect.Message), (look.Code, look.Message));
        Assert.Contains("cannot be added as an integration", look.Message);
    }

    [Fact]
    public async Task OnlyTheWindowAndAFullViewer_MayLook()
    {
        await using var rig = new Rig();
        Actor?[] others = [null, Actor.CloudViewer("v", "read"), Actor.ExternalClient("c"), new Actor(Actor.Concierge, "u"), new Actor(Actor.Trigger, "u")];
        foreach (var actor in others)
        {
            using var _ = actor is null ? null : Actor.Use(actor);
            var e = await Assert.ThrowsAsync<RpcException>(() => rig.Service.DispatchAsync("integrations.setupLook", Look("cli", Nosuch), Ct));
            Assert.Equal(("forbidden", actor is { Via: Actor.Cloud } ? RemoteAccess.ReadOnlyRefusal : IntegrationService.SetupLookRefusal), (e.Code, e.Message));
        }
        using (Actor.Use(Actor.CloudViewer("v", "full")))
            Assert.NotNull(await rig.Service.DispatchAsync("integrations.setupLook", Look("cli", Nosuch), Ct));
    }

    [Fact]
    public void EveryKnownCli_HasItsMakersPageOnEverySystem_AndNoOtherNameHas()
    {
        foreach (var os in Enum.GetValues<CliLookupOs>())
        {
            Assert.All(CliCatalog.Known, k => Assert.StartsWith("https://", CliCatalog.InstallOf(k.Name, os)!.Page));
            Assert.All(CliCatalog.Known, k => Assert.Equal(os == CliLookupOs.Linux, CliCatalog.InstallOf(k.Name, os)!.Command is null));
            Assert.Null(CliCatalog.InstallOf(Nosuch, os));
        }
        Assert.StartsWith("winget ", CliCatalog.InstallOf("GH", CliLookupOs.Windows)!.Command);
        Assert.StartsWith("brew ", CliCatalog.InstallOf("gh", CliLookupOs.Mac)!.Command);
    }

    // ---- detect with the approved file

    [Fact]
    public async Task Detect_StartsTheApprovedFileOnly()
    {
        await using var rig = new Rig();
        var file = rig.FakeCli(Cli);
        rig.Store(Cli, file);
        JsonObject P(JsonNode? expected) => new() { ["name"] = Cli, ["expectPath"] = expected };

        foreach (var other in new[] { file + "x", file.ToUpperInvariant(), "" })
            Assert.Equal("program_changed", await rig.Refused("integrations.detect", P(other)));
        Assert.Equal("bad_params", await rig.Refused("integrations.detect", P(5)));
        Assert.Equal("program_changed", await rig.Refused("integrations.detect", new JsonObject { ["name"] = Nosuch, ["expectPath"] = file }));
        Assert.Equal(0, rig.Runs);
        Assert.Equal(1L, rig.Sql("SELECT count(*) FROM integrations")); // no row for the name that was not found

        Assert.Equal(file, (await rig.Call("integrations.detect", P(file)))["path"]!.GetValue<string>());
        var once = rig.Runs;
        Assert.NotEqual(0, once);
        await rig.Call("integrations.detect", P(null));
        Assert.Equal(2 * once, rig.Runs);
    }

    // ---- mcpCheck with the approved program

    [Fact]
    public async Task McpCheck_RefusesAnythingButTheApprovedProgram_BeforeItStarts_AndStartsTheApprovedOne()
    {
        var node = Node();
        await using var rig = new Rig();
        var script = rig.FakeServer();
        await rig.SaveServer("node", script, "--a", "--b");

        foreach (var expect in new[]
        {
            Expect(node + "x", "node", script, "--a", "--b"), Expect(node, "Node", script, "--a", "--b"), Expect(node, node, script, "--a", "--b"),
            Expect(node, "node", script, "--b", "--a"), Expect(node, "node", script, "--a"), Expect(node, "node", script, "--a", "--b", ""), Expect(node, "node", script, "--A", "--b"),
        })
            Assert.Equal("program_changed", await rig.Refused("integrations.mcpCheck", Check(expect)));
        Assert.Equal(0, rig.Runs);
        Assert.Equal(DBNull.Value, rig.Sql("SELECT status FROM mcp_servers"));

        Assert.Equal(1, (await rig.Call("integrations.mcpCheck", Check(Expect(node, "node", script, "--a", "--b"))))["tools"]!.GetValue<int>());
        Assert.Equal(1, rig.Runs);
        // the same program still running is the approved one; unset is as before
        await rig.Call("integrations.mcpCheck", Check(Expect(node, "node", script, "--a", "--b")));
        await rig.Call("integrations.mcpCheck", Check(null));
        Assert.Equal(1, rig.Runs);
    }

    [Fact]
    public async Task McpCheck_AProgramNotFound_IsRefusedWhenApproved_AndTriedByItsNameWithout()
    {
        await using var rig = new Rig();
        await rig.SaveServer(Nosuch);
        Assert.Equal("program_changed", await rig.Refused("integrations.mcpCheck", Check(Expect(Nosuch, Nosuch))));
        var e = await Assert.ThrowsAsync<RpcException>(() => rig.Call("integrations.mcpCheck", new JsonObject { ["name"] = "srv" }));
        Assert.Equal("bad_params", e.Code);
        Assert.Contains("could not start", e.Message);
    }

    [Fact]
    public async Task McpCheck_AnExpectOfAWrongShape_IsRefused()
    {
        await using var rig = new Rig();
        await rig.SaveServer(rig.FakeCli("server"));
        foreach (var bad in new[] { "5", "\"x\"", "[]", "{}", """{"path":"p","command":"c"}""", """{"path":"p","command":"c","args":null}""", """{"path":"p","command":"c","args":"a"}""",
            """{"path":"p","command":"c","args":[1]}""", """{"path":"p","command":"c","args":[null]}""", """{"path":5,"command":"c","args":[]}""", """{"path":"p","command":null,"args":[]}""" })
            Assert.Equal("bad_params", await rig.Refused("integrations.mcpCheck", Check(JsonNode.Parse(bad))));
        Assert.Equal(0, rig.Runs);
    }

    [Fact]
    public async Task McpCheck_OfARemoteServer_IsNeverTheApprovedProgram_AndNothingIsSent()
    {
        await using var rig = new Rig();
        await rig.Call("integrations.mcpSave", new JsonObject { ["name"] = "srv", ["transport"] = "http", ["url"] = "https://mcp.test/mcp" });
        Assert.Equal("program_changed", await rig.Refused("integrations.mcpCheck", Check(Expect("", ""))));
        Assert.Equal(0, rig.HttpAsked);
    }

    private sealed class OtherClient : IMcpClient
    {
        public int Asked, Disposed;
        public Task<JsonArray> ListToolsAsync(CancellationToken ct) { Asked++; return Task.FromResult(new JsonArray()); }
        public Task<(string Text, bool IsError)> CallToolAsync(string tool, JsonObject arguments, CancellationToken ct) => Task.FromResult(("", false));
        public string LastError() => "";
        public ValueTask DisposeAsync() { Disposed++; return ValueTask.CompletedTask; }
    }

    [Fact]
    public async Task McpCheck_AClientStartedFromSomethingElse_IsStopped_AndTheApprovedProgramStarts()
    {
        var node = Node();
        await using var rig = new Rig();
        var script = rig.FakeServer();
        await rig.SaveServer("node", script);
        var other = new OtherClient();
        rig.Service.AdoptMcpClient("srv", other);

        await rig.Call("integrations.mcpCheck", Check(null));
        Assert.Equal((1, 0), (other.Asked, rig.Runs)); // without expect: reused, as before

        Assert.Equal(1, (await rig.Call("integrations.mcpCheck", Check(Expect(node, "node", script))))["tools"]!.GetValue<int>());
        Assert.Equal((1, 1, 1), (other.Asked, other.Disposed, rig.Runs));
    }

    [Fact]
    public async Task TheClient_StartsTheApprovedFileWithoutLookingAgain_AndRefusesWhenItRunsAnother()
    {
        var node = Node();
        await using var rig = new Rig();
        var script = rig.FakeServer();
        var approved = Path.Combine(rig.Db.Dir, "approved-but-gone.exe");

        await using (var fresh = new McpClient("node", [script]))
            await Assert.ThrowsAsync<McpException>(() => fresh.ListToolsAsync(approved, Ct)); // "node" would have started
        Assert.Equal(0, rig.Runs);

        await using var client = new McpClient("node", [script]);
        Assert.Single(await client.ListToolsAsync(Ct));
        Assert.True(client.IsFor(node, "node", [script]));
        Assert.False(client.IsFor(approved, "node", [script]));
        Assert.Equal("program_changed", (await Assert.ThrowsAsync<RpcException>(() => client.ListToolsAsync(approved, Ct))).Code);
        Assert.Equal(1, rig.Runs);
    }
}
