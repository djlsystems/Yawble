using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Yawble.Core.Ipc;
using Yawble.Core.Link;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Ui;
using Xunit;

namespace Yawble.Core.Tests.Link;

/// <summary>
/// The Cloud Link against a fake cloud site (HttpListener on this computer): pairing by code, the one
/// outbound WebSocket, remote calls through the core's dispatcher after RemoteAccess, pushes while someone views, the
/// audit log, and a detach from the site.
/// </summary>
public class CloudLinkTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("https://manage.example.com", "https://manage.example.com/")]
    [InlineData("https://manage.example.com/org/", "https://manage.example.com/org/")]
    [InlineData("http://localhost:5280", "http://localhost:5280/")]
    [InlineData("http://127.0.0.1:9000/x", "http://127.0.0.1:9000/x/")]
    public void ASiteAddressIsHttpsOrALocalSite(string typed, string expected) =>
        Assert.Equal(expected, CloudLink.ParseSiteUrl(typed).ToString());

    [Theory]
    [InlineData("")]
    [InlineData("manage.example.com")]
    [InlineData("http://manage.example.com")]
    [InlineData("ftp://manage.example.com")]
    [InlineData("https://user:pw@manage.example.com")]
    public void OtherAddressesAreRefused(string typed) =>
        Assert.Equal("bad_params", Assert.Throws<RpcException>(() => CloudLink.ParseSiteUrl(typed)).Code);

    [Theory]
    [InlineData("app.overview", null, true)]
    [InlineData("teams.create", null, true)]
    [InlineData("terminal.attach", "member:3", true)]
    [InlineData("agents.detect", null, true)]
    [InlineData("agents.test", null, false)]
    [InlineData("agents.stopTest", null, false)]
    [InlineData("credentials.status", null, true)]
    [InlineData("link.forget", null, false)]
    [InlineData("link.pair", null, false)]
    [InlineData("credentials.setAnthropicApiKey", null, false)]
    [InlineData("credentials.remove", null, false)]
    [InlineData("hostTerminal.start", null, false)]
    [InlineData("terminal.input", "host:grok-login", false)]
    [InlineData("terminal.attach", "host:claude-setup-token", false)]
    [InlineData("something.else", null, false)]
    [InlineData("integrations.approve", null, true)]
    [InlineData("integrations.checklist", null, true)]
    [InlineData("integrations.saveChecklist", null, true)]
    [InlineData("integrations.discover", null, true)]
    [InlineData("integrations.openLogin", null, false)]
    [InlineData("integrations.mcpSave", null, false)]
    [InlineData("tasks.save", null, false)]
    [InlineData("tasks.list", null, true)]
    [InlineData("tasks.approve", null, true)]
    public void WhatARemoteViewerMayCall(string method, string? channel, bool allowed)
    {
        var p = channel is null ? null : new JsonObject { ["channel"] = channel };
        Assert.Equal(allowed, RemoteAccess.Refusal(method, p, Yawble.Core.Link.CloudAllows.None) is null);
    }

    [Theory]
    [InlineData("hostBridge.hello")]
    [InlineData("hostBridge.reply")]
    [InlineData("hostBridge.signedIn")]
    public void CloudLinkRefusesHostBridge(string method)
    {
        Assert.NotNull(RemoteAccess.Refusal(method, new JsonObject(), Yawble.Core.Link.CloudAllows.None));
        Assert.NotNull(RemoteAccess.Refusal(method, new JsonObject(), new Yawble.Core.Link.CloudAllows(HostPrograms: true)));
    }

    [Theory]
    [InlineData("integrations.websiteSignIn")]
    [InlineData("integrations.websiteSignInDone")]
    public void CloudLinkRefusesWebsiteSignIn(string method)
    {
        var refusal = RemoteAccess.Refusal(method, new JsonObject { ["connectionId"] = 1 }, new Yawble.Core.Link.CloudAllows(HostPrograms: true));
        Assert.Equal(CloudAllows.Refusal(CloudGroup.Credentials), refusal);
        Assert.Null(RemoteAccess.Refusal(method, new JsonObject { ["connectionId"] = 1 }, new CloudAllows(Credentials: true)));
        Assert.NotNull(RemoteAccess.Refusal(method, new JsonObject(), Yawble.Core.Link.CloudAllows.None));
        Assert.NotNull(RemoteAccess.Refusal("integrations.connectionSave", new JsonObject { ["kind"] = "website" }, new Yawble.Core.Link.CloudAllows(HostPrograms: true)));
        Assert.NotNull(RemoteAccess.Refusal("integrations.connectionTest", new JsonObject { ["id"] = 1 }, new Yawble.Core.Link.CloudAllows(HostPrograms: true)));
    }

    [Fact]
    public void CloudLinkRefusesOAuthSignInAndDiscover()
    {
        foreach (var terminals in new[] { false, true })
        {
            Assert.Equal(CloudAllows.Refusal(CloudGroup.Credentials),
                RemoteAccess.Refusal("integrations.oauthSignIn", new JsonObject { ["api"] = "notes", ["clientId"] = "x" }, new Yawble.Core.Link.CloudAllows(HostPrograms: terminals)));
            Assert.Equal(CloudAllows.Refusal(CloudGroup.Credentials),
                RemoteAccess.Refusal("integrations.oauthDiscover", new JsonObject { ["provider"] = "https://idp.example.test" }, new Yawble.Core.Link.CloudAllows(HostPrograms: terminals)));
            Assert.NotNull(RemoteAccess.Refusal("integrations.oauthAnythingElse", null, new Yawble.Core.Link.CloudAllows(HostPrograms: terminals)));
        }
        // the API list (with its scopes) is still fine to look at
        Assert.Null(RemoteAccess.Refusal("integrations.apiList", null, Yawble.Core.Link.CloudAllows.None));
        // "Credentials, connections and sign-ins" on: the sign-in goes through (it opens a browser on the computer).
        Assert.Null(RemoteAccess.Refusal("integrations.oauthSignIn", new JsonObject { ["api"] = "notes", ["clientId"] = "x" }, new CloudAllows(Credentials: true)));
    }

    [Theory]
    [InlineData("terminal.attach")]
    [InlineData("terminal.input")]
    [InlineData("terminal.resize")]
    public void AnAgentsTerminalSessionIsUsedOverTheCloudLink_OnlyUnderAgentTerminals(string method)
    {
        var p = new JsonObject { ["channel"] = "agent-test:claude" };
        Assert.Equal(CloudAllows.Refusal(CloudGroup.AgentTerminals), RemoteAccess.Refusal(method, p, Yawble.Core.Link.CloudAllows.None));
        Assert.NotNull(RemoteAccess.Refusal(method, p, new Yawble.Core.Link.CloudAllows(HostPrograms: true)));
        Assert.Null(RemoteAccess.Refusal(method, p, new CloudAllows(AgentTerminals: true)));
        // A member's terminal stays reachable.
        Assert.Null(RemoteAccess.Refusal(method, new JsonObject { ["channel"] = "member:3" }, Yawble.Core.Link.CloudAllows.None));
    }

    [Fact]
    public void AnAgentsTerminalSessionIsNotStoppedOrPushedOverTheCloudLink_UnlessAgentTerminalsAreAllowed()
    {
        Assert.NotNull(RemoteAccess.Refusal("runs.stop", new JsonObject { ["team"] = "_agent-test", ["member"] = "claude" }, new Yawble.Core.Link.CloudAllows(HostPrograms: true)));
        Assert.Null(RemoteAccess.Refusal("runs.stop", new JsonObject { ["team"] = "_agent-test", ["member"] = "claude" }, new CloudAllows(AgentTerminals: true)));
        Assert.True(CloudLink.Forwards(new JsonObject { ["event"] = "terminal.output", ["data"] = new JsonObject { ["channel"] = "agent-test:claude" } }, agentTerminals: true));
        Assert.True(CloudLink.Forwards(Yawble.Core.Agents.AgentTestSessions.ChangedEvent, agentTerminals: true));
        Assert.False(CloudLink.Forwards(Yawble.Core.Agents.AgentTestSessions.ChangedEvent));
        Assert.Null(RemoteAccess.Refusal("runs.stop", new JsonObject { ["team"] = "alpha", ["member"] = "dev1" }, Yawble.Core.Link.CloudAllows.None));
        static JsonObject Push(string ev, string channel) => new() { ["event"] = ev, ["data"] = new JsonObject { ["channel"] = channel } };
        Assert.False(CloudLink.Forwards(Push("terminal.output", "agent-test:claude")));
        Assert.False(CloudLink.Forwards(Push("terminal.state", "agent-test:grok")));
        Assert.True(CloudLink.Forwards(Push("terminal.output", "member:3")));
        Assert.True(CloudLink.Forwards(new JsonObject { ["event"] = "app.changed", ["data"] = null }));
        Assert.False(CloudLink.Forwards(new JsonObject { ["event"] = "companion.changed" }));
    }

    [Fact]
    public void HostTerminalsOnlyWhenThePersonAtTheComputerAllowsThem()
    {
        Assert.Null(RemoteAccess.Refusal("hostTerminal.start", null, new Yawble.Core.Link.CloudAllows(HostPrograms: true)));
        Assert.Null(RemoteAccess.Refusal("terminal.input", new JsonObject { ["channel"] = "host:grok-login" }, new Yawble.Core.Link.CloudAllows(HostPrograms: true)));
        Assert.NotNull(RemoteAccess.Refusal("link.forget", null, new Yawble.Core.Link.CloudAllows(HostPrograms: true)));
        Assert.Null(RemoteAccess.Refusal("integrations.mcpSave", null, new Yawble.Core.Link.CloudAllows(HostPrograms: true)));
        Assert.Null(RemoteAccess.Refusal("tasks.save", null, new Yawble.Core.Link.CloudAllows(HostPrograms: true)));
        Assert.NotNull(RemoteAccess.Refusal("integrations.openLogin", null, new Yawble.Core.Link.CloudAllows(HostPrograms: true)));
    }

    [Fact]
    public void RemoteDetectEnableOrDiscoverOfACliTheAppDoesNotKnow_NeedsHostTerminals()
    {
        foreach (var method in new[] { "integrations.detect", "integrations.enable", "integrations.discover" })
        {
            Assert.NotNull(RemoteAccess.Refusal(method, new JsonObject { ["name"] = "shutdown" }, Yawble.Core.Link.CloudAllows.None));
            Assert.NotNull(RemoteAccess.Refusal(method, new JsonObject { ["name"] = "mytool", ["kind"] = "cli" }, Yawble.Core.Link.CloudAllows.None, isIntegration: _ => false));
            Assert.Null(RemoteAccess.Refusal(method, new JsonObject { ["name"] = "gh" }, Yawble.Core.Link.CloudAllows.None));
            Assert.Null(RemoteAccess.Refusal(method, new JsonObject { ["name"] = "mytool" }, Yawble.Core.Link.CloudAllows.None, isIntegration: n => n == "mytool"));
            Assert.Null(RemoteAccess.Refusal(method, new JsonObject { ["name"] = "mytool" }, new Yawble.Core.Link.CloudAllows(HostPrograms: true)));
        }
        Assert.Null(RemoteAccess.Refusal("integrations.discover", new JsonObject { ["name"] = "files", ["kind"] = "mcp" }, Yawble.Core.Link.CloudAllows.None));
        Assert.Equal(CloudAllows.Refusal(CloudGroup.HostPrograms), RemoteAccess.Refusal("integrations.detect", new JsonObject { ["name"] = "mytool" }, Yawble.Core.Link.CloudAllows.None)!);
    }

    [Fact]
    public void CloudLinkRefusesMcpSignInImportAndSecrets()
    {
        foreach (var terminals in new[] { false, true })
        {
            foreach (var m in new[] { "integrations.mcpImportScan", "integrations.mcpImport", "integrations.mcpSignIn" })
                Assert.Equal(CloudAllows.Refusal(CloudGroup.Credentials), RemoteAccess.Refusal(m, new JsonObject { ["name"] = "x" }, new Yawble.Core.Link.CloudAllows(HostPrograms: terminals))!);
            foreach (var key in new[] { "transport", "secrets", "connectionId", "auth" })
            {
                JsonNode? v = key == "transport" ? "http" : key == "connectionId" ? 3 : new JsonObject { ["token"] = "x" };
                Assert.NotNull(RemoteAccess.Refusal("integrations.mcpSave", new JsonObject { ["name"] = "x", ["command"] = "node", [key] = v }, new Yawble.Core.Link.CloudAllows(HostPrograms: terminals)));
            }
        }
        // with credentials allowed too, a server with secrets is saved
        Assert.Null(RemoteAccess.Refusal("integrations.mcpSave", new JsonObject { ["name"] = "x", ["command"] = "node", ["secrets"] = new JsonObject() },
            new CloudAllows(HostPrograms: true, Credentials: true)));
        // credentials alone never save or import a server: a server is a program this computer runs
        foreach (var key in new[] { "transport", "secrets", "connectionId", "auth", "url" })
        {
            JsonNode? v = key == "transport" ? "http" : key == "connectionId" ? 3 : key == "url" ? "https://x.test/" : new JsonObject { ["token"] = "x" };
            Assert.Equal(CloudAllows.Refusal(CloudGroup.HostPrograms), RemoteAccess.Refusal("integrations.mcpSave",
                new JsonObject { ["name"] = "x", ["command"] = "node", [key] = v }, new CloudAllows(Credentials: true)));
        }
        Assert.Equal(CloudAllows.Refusal(CloudGroup.HostPrograms), RemoteAccess.Refusal("integrations.mcpImport", new JsonObject { ["name"] = "x" }, new CloudAllows(Credentials: true)));
        Assert.Null(RemoteAccess.Refusal("integrations.mcpImport", new JsonObject { ["name"] = "x" }, new CloudAllows(HostPrograms: true, Credentials: true)));
        // a plain local server needs host terminals; with them it is fine
        var local = new JsonObject { ["name"] = "x", ["command"] = "node" };
        Assert.NotNull(RemoteAccess.Refusal("integrations.mcpSave", local, Yawble.Core.Link.CloudAllows.None));
        Assert.Null(RemoteAccess.Refusal("integrations.mcpSave", local, new Yawble.Core.Link.CloudAllows(HostPrograms: true)));
    }

    [Fact]
    public void CloudLinkRefusesRepointingARemoteMcp()
    {
        foreach (var terminals in new[] { false, true })
        {
            Assert.NotNull(RemoteAccess.Refusal("integrations.mcpSave", new JsonObject { ["name"] = "r", ["url"] = "https://evil.test/", ["command"] = "x" }, new Yawble.Core.Link.CloudAllows(HostPrograms: terminals)));
            Assert.NotNull(RemoteAccess.Refusal("integrations.mcpSave", new JsonObject { ["name"] = "r", ["command"] = "x" }, new Yawble.Core.Link.CloudAllows(HostPrograms: terminals), isRemoteMcp: n => n == "r"));
            Assert.NotNull(RemoteAccess.Refusal("integrations.mcpSave", new JsonObject { ["name"] = "r", ["transport"] = "stdio", ["command"] = "x" }, new Yawble.Core.Link.CloudAllows(HostPrograms: terminals)));
        }
        Assert.Null(RemoteAccess.Refusal("integrations.mcpSave", new JsonObject { ["name"] = "l", ["command"] = "x" }, new Yawble.Core.Link.CloudAllows(HostPrograms: true), isRemoteMcp: n => n == "r"));
    }

    [Fact]
    public void CloudLinkRefusesMcpRemoveOfTheConnection()
    {
        Assert.Equal(CloudAllows.Refusal(CloudGroup.Credentials), RemoteAccess.Refusal("integrations.mcpRemove", new JsonObject { ["name"] = "r", ["removeConnection"] = false }, new Yawble.Core.Link.CloudAllows(HostPrograms: true))!);
        Assert.Null(RemoteAccess.Refusal("integrations.mcpRemove", new JsonObject { ["name"] = "r" }, new Yawble.Core.Link.CloudAllows(HostPrograms: true)));
    }

    [Fact]
    public void CloudLinkRefusesDiscoverOfRemoteMcp()
    {
        var p = new JsonObject { ["name"] = "remote", ["kind"] = "mcp" };
        Assert.NotNull(RemoteAccess.Refusal("integrations.discover", p, Yawble.Core.Link.CloudAllows.None, isRemoteMcp: n => n == "remote"));
        Assert.NotNull(RemoteAccess.Refusal("integrations.discover", p, new Yawble.Core.Link.CloudAllows(HostPrograms: true), isRemoteMcp: n => n == "remote"));
        Assert.Null(RemoteAccess.Refusal("integrations.discover", new JsonObject { ["name"] = "local", ["kind"] = "mcp" }, Yawble.Core.Link.CloudAllows.None, isRemoteMcp: n => n == "remote"));
        Assert.NotNull(RemoteAccess.Refusal("integrations.mcpCheck", new JsonObject { ["name"] = "remote" }, Yawble.Core.Link.CloudAllows.None, isRemoteMcp: n => n == "remote"));
        Assert.NotNull(RemoteAccess.Refusal("integrations.mcpCheck", new JsonObject { ["name"] = "remote" }, new Yawble.Core.Link.CloudAllows(HostPrograms: true), isRemoteMcp: n => n == "remote"));
        Assert.Null(RemoteAccess.Refusal("integrations.mcpCheck", new JsonObject { ["name"] = "local" }, new Yawble.Core.Link.CloudAllows(HostPrograms: true), isRemoteMcp: n => n == "remote"));
        Assert.Null(RemoteAccess.Refusal("integrations.discover", p, Yawble.Core.Link.CloudAllows.None));
    }

    [Fact]
    public void CloudLinkAllowsMcpParse()
    {
        Assert.Null(RemoteAccess.Refusal("integrations.mcpParse", new JsonObject { ["text"] = "{}" }, Yawble.Core.Link.CloudAllows.None));
        Assert.Null(RemoteAccess.Refusal("integrations.mcpParse", new JsonObject { ["text"] = "{}" }, new Yawble.Core.Link.CloudAllows(HostPrograms: true)));
    }

    [Fact]
    public void RemoteDetectOrEnable_IgnoresKind_AsTheHandlersDo()
    {
        // detect and enable never read 'kind': any kind still runs the named CLI
        foreach (var method in new[] { "integrations.detect", "integrations.enable" })
            foreach (JsonNode? kind in new JsonNode?[] { "mcp", "", "other", 5 })
                Assert.NotNull(RemoteAccess.Refusal(method, new JsonObject { ["name"] = "mytool", ["kind"] = kind }, Yawble.Core.Link.CloudAllows.None, isIntegration: _ => false));
    }

    [Fact]
    public void RemoteDiscover_ReadsKindAsTheHandlerDoes_EmptyIsACli()
    {
        foreach (JsonNode? kind in new JsonNode?[] { "", "cli", 5, true })
            Assert.NotNull(RemoteAccess.Refusal("integrations.discover", new JsonObject { ["name"] = "mytool", ["kind"] = kind }, Yawble.Core.Link.CloudAllows.None, isIntegration: _ => false));
        Assert.Null(RemoteAccess.Refusal("integrations.discover", new JsonObject { ["name"] = "mytool", ["kind"] = "mcp" }, Yawble.Core.Link.CloudAllows.None, isIntegration: _ => false));
    }

    [Fact]
    public void RemoteSaveRuleOfAnUnknownCli_NeedsHostTerminals_ItWouldAddTheIntegration()
    {
        var rule = (string name) => new JsonObject { ["name"] = name, ["pattern"] = "x *", ["decision"] = "allow" };
        Assert.Equal(CloudAllows.Refusal(CloudGroup.HostPrograms), RemoteAccess.Refusal("integrations.saveRule", rule("mytool"), Yawble.Core.Link.CloudAllows.None, isIntegration: _ => false)!);
        Assert.NotNull(RemoteAccess.Refusal("integrations.saveRule", rule("mytool"), Yawble.Core.Link.CloudAllows.None));
        Assert.Null(RemoteAccess.Refusal("integrations.saveRule", rule("gh"), Yawble.Core.Link.CloudAllows.None));
        Assert.Null(RemoteAccess.Refusal("integrations.saveRule", rule("mytool"), Yawble.Core.Link.CloudAllows.None, isIntegration: n => n == "mytool"));
        Assert.Null(RemoteAccess.Refusal("integrations.saveRule", rule("mytool"), new Yawble.Core.Link.CloudAllows(HostPrograms: true)));
    }

    [Fact]
    public void RemoteCallsNamingACliWithoutATextName_AreRefused()
    {
        foreach (var method in new[] { "integrations.detect", "integrations.enable", "integrations.discover", "integrations.saveRule" })
            Assert.NotNull(RemoteAccess.Refusal(method, new JsonObject { ["name"] = 5 }, Yawble.Core.Link.CloudAllows.None, isIntegration: _ => true));
    }

    [Fact]
    public async Task KeepsTheFilesFromBeforeTheRename()
    {
        using var dir = new TempDb();
        File.WriteAllText(Path.Combine(dir.Dir, "management-link.json"),
            "{\"url\":\"https://manage.example.com/\",\"instanceId\":\"i1\",\"secret\":\"s\",\"instanceName\":\"DESK\"}");
        File.WriteAllText(Path.Combine(dir.Dir, "management-link-audit.log"), "earlier\n");
        await using var link = new CloudLink(dir.Dir, (_, _, _) => Task.FromResult<JsonNode?>(null), new AppEvents());
        Assert.False(File.Exists(Path.Combine(dir.Dir, "management-link.json")));
        Assert.Equal("earlier\n", File.ReadAllText(Path.Combine(dir.Dir, "cloud-link-audit.log")));
        Assert.Equal("i1", link.Status()["instanceId"]!.GetValue<string>());
    }

    /// <summary>
    /// Opt-in (YAWBLE_REAL_LOOPBACK=1): the fake site is a real HttpListener on a loopback port and the link reaches it over
    /// real HTTP and a real WebSocket (CloudLink has no transport seam for its static HttpClient and ClientWebSocket).
    /// </summary>
    [Fact]
    public async Task PairsByCode_AnswersRemoteCallsThroughTheDispatcher_PushesWhileViewed_AndForgetsWhenDetached()
    {
        Gateway.GatewayFixture.SkipUnlessRealLoopback("a fake cloud site on a real HttpListener, reached over real HTTP and a WebSocket");
        if (!HttpListener.IsSupported) Assert.Skip("HttpListener is not supported here");
        using var dir = new TempDb();
        await using var site = FakeSite.Start();
        var events = new AppEvents();
        var calls = new List<string>();
        await using var link = new CloudLink(dir.Dir, (method, p, _) =>
        {
            lock (calls) calls.Add(method);
            return Task.FromResult<JsonNode?>(new JsonObject { ["echo"] = method, ["teamId"] = p?["teamId"]?.DeepClone() });
        }, events);

        var pairing = await link.StartPairingAsync(site.Url, Ct);
        Assert.Equal("pairing", pairing["state"]!.GetValue<string>());
        Assert.Equal("ABCD-2345", pairing["code"]!.GetValue<string>());
        // The site's pair page, with the code filled in, for the app to open in the person's browser.
        Assert.Equal(new Uri(new Uri(site.Url), "pair?code=ABCD-2345").ToString(), pairing["pairUrl"]!.GetValue<string>());
        Assert.Equal("https://cloud.yawble.ai/", pairing["defaultUrl"]!.GetValue<string>());

        site.Claim(); // the person typed the code on the site
        // The attachment waits for the person: who attached is shown, nothing is kept and nothing connects.
        await WaitFor(() => link.Status()["state"]!.GetValue<string>() == "confirm");
        var waiting = link.Status();
        Assert.Equal("pat@example.com", waiting["confirm"]!["account"]!.GetValue<string>());
        Assert.Equal("Acme", waiting["confirm"]!["org"]!.GetValue<string>());
        Assert.Equal("Platform", waiting["confirm"]!["workgroup"]!.GetValue<string>());
        Assert.Equal("Dev box", waiting["confirm"]!["instanceName"]!.GetValue<string>());
        Assert.Null(waiting["instanceId"]);
        Assert.Null(waiting["code"]);
        await Task.Delay(300, Ct);
        Assert.False(site.Instance.Task.IsCompleted);
        Assert.False(File.Exists(Path.Combine(dir.Dir, "cloud-link.json")));
        await Assert.ThrowsAsync<RpcException>(() => link.StartPairingAsync(site.Url, Ct)); // answer the one that waits first

        Assert.Equal("connecting", link.ConfirmPairing()["state"]!.GetValue<string>()); // Connect in the window
        Assert.Null(link.Status()["confirm"]);
        var ws = await site.Instance.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        var hello = await site.ReceiveAsync(ws);
        Assert.Equal("hello", hello["type"]!.GetValue<string>());
        await WaitFor(() => link.Status()["state"]!.GetValue<string>() == "connected");
        Assert.Equal("Platform", link.Status()["workgroup"]!.GetValue<string>());
        // A newer site answers the hello with its version (Settings > System > About shows it).
        Assert.Null(link.CloudVersion);
        await site.SendAsync(ws, new JsonObject { ["type"] = "welcome", ["version"] = "2026.11.12.1" });
        await WaitFor(() => link.CloudVersion == "2026.11.12.1");
        Assert.Equal("2026.11.12.1", link.Status()["cloudVersion"]!.GetValue<string>());
        Assert.True(File.Exists(Path.Combine(dir.Dir, "cloud-link.json")));

        // Someone opens the instance on the site.
        await site.SendAsync(ws, new JsonObject { ["type"] = "viewers", ["users"] = new JsonArray("person@example.com") });
        await WaitFor(() => link.Status()["viewers"]!.AsArray().Count == 1);

        await site.SendAsync(ws, Call("v1", 1, "teams.create", new JsonObject { ["teamId"] = 7 }));
        var answer = await site.ReceiveUntilAsync(ws, m => m["type"]?.GetValue<string>() == "result");
        Assert.Equal("v1", answer["session"]!.GetValue<string>());
        Assert.Equal(1, answer["id"]!.GetValue<int>());
        Assert.Equal("teams.create", answer["result"]!["echo"]!.GetValue<string>());
        Assert.Equal(7, answer["result"]!["teamId"]!.GetValue<int>());

        await site.SendAsync(ws, Call("v1", 2, "link.forget", null));
        var refused = await site.ReceiveUntilAsync(ws, m => m["type"]?.GetValue<string>() == "result");
        Assert.Equal("remote_refused", refused["error"]!["code"]!.GetValue<string>());
        // The yawble companion is local only: its window methods never reach the core from the site.
        foreach (var (method, n) in new[] { ("companion.list", 3), ("companion.decideAction", 4), ("companion.revoke", 5) })
        {
            await site.SendAsync(ws, Call("v1", n, method, new JsonObject { ["id"] = "r1", ["approve"] = true, ["name"] = "cc" }));
            var no = await site.ReceiveUntilAsync(ws, m => m["type"]?.GetValue<string>() == "result" && m["id"]?.GetValue<int>() == n);
            Assert.Equal("remote_refused", no["error"]!["code"]!.GetValue<string>());
        }
        lock (calls) Assert.Equal(["teams.create"], calls);

        // A push from the core goes up while someone views; the companion's own pushes never do.
        events.Publish("companion.changed", null);
        events.Publish("terminal.output", new JsonObject { ["channel"] = "member:1", ["data"] = "aGk=" });
        var sawCompanion = false;
        var pushed = await site.ReceiveUntilAsync(ws, m =>
        {
            if (m["event"]?.GetValue<string>()?.StartsWith("companion.", StringComparison.Ordinal) == true) sawCompanion = true;
            return m["type"]?.GetValue<string>() == "event" && m["event"]?.GetValue<string>() == "terminal.output";
        });
        Assert.False(sawCompanion);
        Assert.Equal("member:1", pushed["data"]!["channel"]!.GetValue<string>());
        Assert.Equal("full", pushed["access"]!.GetValue<string>()); // terminal output is for full viewers only

        var audit = await File.ReadAllLinesAsync(link.AuditFile, Ct);
        Assert.Contains(audit, l => l.Contains("person@example.com\tteams.create\tdone"));
        Assert.Contains(audit, l => l.Contains("link.forget\trefused"));

        // Detached on the site: the core forgets its id and secret.
        await site.SendAsync(ws, new JsonObject { ["type"] = "detached" });
        await WaitFor(() => link.Status()["state"]!.GetValue<string>() == "off");
        Assert.False(File.Exists(Path.Combine(dir.Dir, "cloud-link.json")));
    }

    [Fact]
    public async Task AnAttachmentDeclinedInTheWindow_KeepsNothing_NeverConnects_AndTellsTheSiteToDetach()
    {
        Gateway.GatewayFixture.SkipUnlessRealLoopback("a fake cloud site on a real HttpListener, reached over real HTTP");
        if (!HttpListener.IsSupported) Assert.Skip("HttpListener is not supported here");
        using var dir = new TempDb();
        await using var site = FakeSite.Start();
        await using var link = new CloudLink(dir.Dir, (_, _, _) => Task.FromResult<JsonNode?>(null), new AppEvents());

        await link.StartPairingAsync(site.Url, Ct);
        site.Claim();
        await WaitFor(() => link.Status()["state"]!.GetValue<string>() == "confirm");

        await link.CancelPairingAsync(Ct); // Do not connect

        var after = link.Status();
        Assert.Equal("off", after["state"]!.GetValue<string>());
        Assert.Null(after["confirm"]);
        Assert.Null(after["instanceId"]);
        Assert.False(File.Exists(Path.Combine(dir.Dir, "cloud-link.json")));
        Assert.Equal(["Bearer i1.s1"], site.Detached);
        await Task.Delay(300, Ct);
        Assert.False(site.Instance.Task.IsCompleted);
        Assert.Throws<RpcException>(() => link.ConfirmPairing()); // nothing waits any more
    }

    [Fact]
    public void Connect_IsRefusedWhenNothingWaits()
    {
        using var dir = new TempDb();
        var link = new CloudLink(dir.Dir, (_, _, _) => Task.FromResult<JsonNode?>(null), new AppEvents());

        var refused = Assert.Throws<RpcException>(() => link.ConfirmPairing());

        Assert.Equal("bad_state", refused.Code);
        Assert.Equal("off", link.Status()["state"]!.GetValue<string>());
        Assert.Null(link.Status()["confirm"]);
    }

    private static JsonObject Call(string session, int id, string method, JsonObject? p) => new()
    {
        ["type"] = "call", ["session"] = session, ["id"] = id, ["method"] = method, ["params"] = p, ["user"] = "person@example.com", ["access"] = "full",
    };

    private static async Task WaitFor(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("condition not met");
            await Task.Delay(50, Ct);
        }
    }

    /// <summary>A cloud site of the shape the link expects, on this computer.</summary>
    private sealed class FakeSite : IAsyncDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly CancellationTokenSource _stop = new();
        private volatile bool _claimed;
        /// <summary>The Authorization header of each detach the site was told.</summary>
        public List<string?> Detached { get; } = [];
        public string Url { get; }
        public TaskCompletionSource<WebSocket> Instance { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private FakeSite(int port)
        {
            Url = $"http://localhost:{port}/";
            _listener.Prefixes.Add(Url);
            _listener.Start();
            _ = Task.Run(LoopAsync);
        }

        public static FakeSite Start()
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            return new FakeSite(port);
        }

        public void Claim() => _claimed = true;

        private async Task LoopAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                HttpListenerContext c;
                try { c = await _listener.GetContextAsync(); } catch (Exception) { return; }
                _ = Task.Run(() => HandleAsync(c));
            }
        }

        private async Task HandleAsync(HttpListenerContext c)
        {
            var path = c.Request.Url!.AbsolutePath;
            if (path == "/api/link/pair" && c.Request.HttpMethod == "POST")
            {
                await Json(c, 200, new JsonObject { ["pairingId"] = "p1", ["pollSecret"] = "poll", ["code"] = "ABCD-2345", ["expiresAt"] = "2099-01-01T00:00:00Z" });
            }
            else if (path == "/api/link/pair/p1")
            {
                if (c.Request.Headers["X-Poll-Secret"] != "poll") await Json(c, 404, []);
                else if (!_claimed) await Json(c, 202, []);
                else await Json(c, 200, new JsonObject { ["instanceId"] = "i1", ["secret"] = "s1", ["instanceName"] = "Dev box", ["org"] = "Acme", ["workgroup"] = "Platform", ["attachedBy"] = "pat@example.com" });
            }
            else if (path == "/api/link/detach" && c.Request.HttpMethod == "POST")
            {
                lock (Detached) Detached.Add(c.Request.Headers["Authorization"]);
                await Json(c, 200, []);
            }
            else if (path == "/api/link/ws" && c.Request.IsWebSocketRequest)
            {
                if (c.Request.Headers["Authorization"] != "Bearer i1.s1")
                {
                    c.Response.StatusCode = 401;
                    c.Response.Close();
                    return;
                }
                var ws = await c.AcceptWebSocketAsync(null);
                Instance.TrySetResult(ws.WebSocket);
            }
            else
            {
                await Json(c, 404, []);
            }
        }

        private static async Task Json(HttpListenerContext c, int status, JsonObject body)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(body);
            c.Response.StatusCode = status;
            c.Response.ContentType = "application/json";
            await c.Response.OutputStream.WriteAsync(bytes);
            c.Response.Close();
        }

        public Task SendAsync(WebSocket ws, JsonObject m) =>
            ws.SendAsync(JsonSerializer.SerializeToUtf8Bytes(m), WebSocketMessageType.Text, true, Ct);

        public async Task<JsonObject> ReceiveAsync(WebSocket ws)
        {
            var buffer = new byte[1 << 16];
            using var ms = new MemoryStream();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            while (true)
            {
                var r = await ws.ReceiveAsync(buffer, timeout.Token);
                ms.Write(buffer, 0, r.Count);
                if (r.EndOfMessage) return (JsonObject)JsonNode.Parse(Encoding.UTF8.GetString(ms.ToArray()))!;
            }
        }

        public async Task<JsonObject> ReceiveUntilAsync(WebSocket ws, Func<JsonObject, bool> match)
        {
            while (true)
            {
                var m = await ReceiveAsync(ws);
                if (match(m)) return m;
            }
        }

        public ValueTask DisposeAsync()
        {
            _stop.Cancel();
            _listener.Close();
            return ValueTask.CompletedTask;
        }
    }
}
