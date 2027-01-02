using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Yawble.Core.Bus;
using Yawble.Core.Link;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Ui;
using Yawble.Core.Ui.Routes;
using Xunit;

namespace Yawble.Core.Tests.Link;

/// <summary>
/// Read-only Cloud Link viewers: each call's access ("full" | "read"), the read/change table next to the allow
/// list, the Visitor refusal and its audit line, the hello's capability, and core.getInfo's remoteAccess; then the
/// values and names that only look right (an access that is not exactly "full" or "read", a method that only looks
/// like a read). Fakes only: the link's call handler is driven directly with a fake dispatcher and a fake send (no
/// socket, no network, no system programs).
/// </summary>
public class RemoteAccessLevelTests
{
    [Fact]
    public void ReleaseChanges_RefuseVisitorAndAllowFull_InTheSameTest()
    {
        foreach (var method in new[] { "teams.releaseCheckAgain", "teams.releaseUpdateCheckout" })
        {
            Assert.Equal(RemoteAccess.ReadOnlyRefusal, RemoteAccess.Refusal(method, null, RemoteAccess.Read));
            Assert.Null(RemoteAccess.Refusal(method, null, RemoteAccess.Full));
        }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Visitor = "You have read-only access to this computer (Workgroup Visitor). Ask a Workgroup Member or a Workgroup Owner for more.";

    [Fact]
    public void TheRefusalIsTheVisitorsSentence() => Assert.Equal(Visitor, RemoteAccess.ReadOnlyRefusal);

    /// <summary>Every method the core dispatches (read from its handlers' sources) that the allow list lets through is in the table.</summary>
    [Fact]
    public void EveryMethodOnTheAllowList_IsClassified()
    {
        var dispatched = DispatchedMethods();
        Assert.True(dispatched.Count > 150, $"only {dispatched.Count} methods found in the core's handlers");
        var allowed = dispatched.Where(RemoteAccess.OnAllowList).ToList();
        var missing = allowed.Where(m => !RemoteAccess.Kinds.ContainsKey(m)).ToList();
        Assert.True(missing.Count == 0, "not classified as read or change: " + string.Join(", ", missing));
        // ...and the table names only real methods on the allow list (no typo silently left as a change).
        var stray = RemoteAccess.Kinds.Keys.Where(m => !dispatched.Contains(m) || !RemoteAccess.OnAllowList(m)).ToList();
        Assert.True(stray.Count == 0, "in the table but not an allowed method: " + string.Join(", ", stray));
    }

    /// <summary>The reads every viewer makes (the few a full viewer's only, <see cref="RemoteAccess.FullViewerReads"/>, are tested on their own).</summary>
    public static TheoryData<string> ReadMethods() =>
        [.. RemoteAccess.Kinds.Where(k => k.Value != RemoteAccess.Kind.Changes && !RemoteAccess.FullViewerReads.Contains(k.Key)).Select(k => k.Key)];

    public static TheoryData<string> ChangeMethods() => [.. RemoteAccess.Kinds.Where(k => k.Value == RemoteAccess.Kind.Changes).Select(k => k.Key)];

    [Theory]
    [MemberData(nameof(ReadMethods))]
    public void AReadCall_PassesForAReadOnlyViewer_AsForAFullOne(string method)
    {
        Assert.True(RemoteAccess.Reads(method, null));
        // A read passes for every viewer: the access never refuses it.
        Assert.Null(RemoteAccess.Refusal(method, null, RemoteAccess.Read));
        Assert.Null(RemoteAccess.Refusal(method, null, RemoteAccess.Full));
    }

    [Theory]
    [InlineData("app.overview")]
    [InlineData("teams.list")]
    [InlineData("teams.exportEstimate")]
    [InlineData("teams.dataDiagnostics")]
    [InlineData("teams.dataCleanupStatus")]
    [InlineData("docs.read")]
    [InlineData("board.list")]
    [InlineData("backlog.item")]
    [InlineData("monitor.messages")]
    [InlineData("monitor.message.get")]
    [InlineData("logs.query")]
    [InlineData("policy.getGlobal")]
    [InlineData("code.read")]
    [InlineData("core.getInfo")]
    public void TheScreensData_IsReadable(string method) =>
        Assert.Null(RemoteAccess.Refusal(method, null, RemoteAccess.Read));

    /// <summary>The Scripts place in a remote view: a Visitor reads every script read, and no change of a script passes.</summary>
    [Fact]
    public void TheScriptsPlace_ReadsForAVisitor_AndChangesOnlyWithFullAccess()
    {
        Assert.NotEmpty(Yawble.Core.Ui.ScriptsRpc.Reads);
        foreach (var read in Yawble.Core.Ui.ScriptsRpc.Reads)
            Assert.Null(RemoteAccess.Refusal(read, null, RemoteAccess.Read));
        foreach (var change in Yawble.Core.Ui.ScriptsRpc.Changes)
        {
            Assert.Equal(Visitor, RemoteAccess.Refusal(change, null, RemoteAccess.Read));
            Assert.Null(RemoteAccess.Refusal(change, null, RemoteAccess.Full));
        }
        // What the page hears: a run's state and output, a change to the working files, proposals and the code concierge's turn.
        string[] pushes = [Yawble.Core.Ui.ScriptsRpc.RunEvent, Yawble.Core.Ui.ScriptsRpc.OutputEvent, Yawble.Core.Ui.ScriptsRpc.FilesEvent,
            Yawble.Core.Ui.ScriptsRpc.ProposalsEvent, Yawble.Core.Scripts.ScriptCodeConcierge.TurnEvent,
            Yawble.Core.Ui.ScriptsRpc.DebugPausedEvent, Yawble.Core.Ui.ScriptsRpc.DebugResumedEvent, Yawble.Core.Ui.ScriptsRpc.BreakpointsEvent];
        // Breakpoints and a Debug run's controls: a full viewer's, refused for a Visitor.
        Assert.NotEmpty(Yawble.Core.Ui.ScriptsRpc.WindowOnly);
        foreach (var debug in Yawble.Core.Ui.ScriptsRpc.WindowOnly)
        {
            Assert.Equal(Visitor, RemoteAccess.Refusal(debug, null, RemoteAccess.Read));
            Assert.Null(RemoteAccess.Refusal(debug, null, RemoteAccess.Full));
        }
        Assert.All(pushes, e => Assert.Equal(RemoteAccess.Read, PushAccess.Of(e)));
        Assert.All(pushes, e => Assert.True(CloudLink.Forwards(e)));
    }

    [Theory]
    [MemberData(nameof(ChangeMethods))]
    public void AChangeCall_IsRefusedForAReadOnlyViewer_WithTheVisitorSentence(string method)
    {
        Assert.False(RemoteAccess.Reads(method, null));
        Assert.Equal(Visitor, RemoteAccess.Refusal(method, null, RemoteAccess.Read));
    }

    [Theory]
    [InlineData("terminal.input", "member:3")]
    [InlineData("terminal.attach", "member:3")]
    [InlineData("terminal.resize", "member:3")]
    [InlineData("terminal.input", "host:shell")]
    [InlineData("terminal.attach", "agent-test:claude")]
    public void Terminals_AreChanges_HostOrAgent(string method, string channel)
    {
        var p = new JsonObject { ["channel"] = channel };
        Assert.Equal(Visitor, RemoteAccess.Refusal(method, p, RemoteAccess.Read));
        Assert.Equal(Visitor, RemoteAccess.Refusal("hostTerminal.start", null, RemoteAccess.Read));
    }

    [Fact]
    public void AMethodMissingFromTheTable_IsAChange()
    {
        Assert.False(RemoteAccess.Kinds.ContainsKey("teams.somethingNew"));
        Assert.True(RemoteAccess.OnAllowList("teams.somethingNew"));
        Assert.False(RemoteAccess.Reads("teams.somethingNew", null));
        Assert.Equal(Visitor, RemoteAccess.Refusal("teams.somethingNew", null, RemoteAccess.Read));
        // A full viewer is not refused by the table (the handler answers it).
        Assert.Null(RemoteAccess.Refusal("teams.somethingNew", null, RemoteAccess.Full));
    }

    /// <summary>Custom agents appear in the cloud's agent pickers: the agentProfiles reads pass for every viewer.</summary>
    [Theory]
    [InlineData("agentProfiles.list")]
    [InlineData("agentProfiles.history")]
    [InlineData("agentProfiles.check")]
    public void TheAgentProfileReads_PassForEveryViewer(string method)
    {
        Assert.True(RemoteAccess.Reads(method, null));
        Assert.Null(RemoteAccess.Refusal(method, null, RemoteAccess.Read));
        Assert.Null(RemoteAccess.Refusal(method, null, RemoteAccess.Full));
    }

    [Theory]
    [InlineData("teams.push")]
    [InlineData("teams.syncToBase")]
    public void AGetOrSetCall_ReadsWithoutOn_ChangesWithIt(string method)
    {
        Assert.Null(RemoteAccess.Refusal(method, new JsonObject { ["teamId"] = 1 }, RemoteAccess.Read));
        Assert.Equal(Visitor, RemoteAccess.Refusal(method, new JsonObject { ["teamId"] = 1, ["on"] = true }, RemoteAccess.Read));
    }

    [Fact]
    public void TeamKeys_AreReadByAnyViewer_AndChangedOrTheNoticeDismissedOnlyByAFullOne()
    {
        foreach (var read in new[] { "teams.keys", "teams.suggestKey", "teams.checkBranchName", "teams.keyNotice", "teams.keyClashes" })
        {
            Assert.True(RemoteAccess.OnAllowList(read));
            Assert.Equal(RemoteAccess.Kind.Reads, RemoteAccess.Kinds[read]);
            Assert.Null(RemoteAccess.Refusal(read, new JsonObject { ["name"] = "Web Platform" }, RemoteAccess.Read));
        }
        foreach (var change in new[] { "teams.setKey", "teams.releaseKey", "teams.dismissKeyNotice", "teams.keyClashes.recheck" })
        {
            Assert.True(RemoteAccess.OnAllowList(change));
            Assert.Equal(RemoteAccess.Kind.Changes, RemoteAccess.Kinds[change]);
            Assert.Equal(Visitor, RemoteAccess.Refusal(change, new JsonObject { ["teamId"] = 1, ["key"] = "WEB" }, RemoteAccess.Read));
            Assert.Null(RemoteAccess.Refusal(change, new JsonObject { ["teamId"] = 1, ["key"] = "WEB" }, RemoteAccess.Full));
        }
    }

    [Fact]
    public void BackgroundExportAndImport_ListingIsARead_StartingAnExportIsAFullViewers_TheRestAreWindowOnlyChanges()
    {
        Assert.True(RemoteAccess.OnAllowList("teams.backgroundOps"));
        Assert.Equal(RemoteAccess.Kind.Reads, RemoteAccess.Kinds["teams.backgroundOps"]);
        Assert.Null(RemoteAccess.Refusal("teams.backgroundOps", new JsonObject(), RemoteAccess.Read));
        Assert.Null(RemoteAccess.Refusal("teams.backgroundOps", new JsonObject(), RemoteAccess.Full));
        // Starting an export: a full viewer may (with or without a path), a read-only viewer may not.
        Assert.True(RemoteAccess.OnAllowList("teams.exportStart"));
        Assert.Equal(RemoteAccess.Kind.Changes, RemoteAccess.Kinds["teams.exportStart"]);
        Assert.DoesNotContain("teams.exportStart", RemoteAccess.PackageWindowOnly);
        Assert.Null(RemoteAccess.Refusal("teams.exportStart", new JsonObject { ["teamId"] = 1 }, RemoteAccess.Full));
        Assert.Null(RemoteAccess.Refusal("teams.exportStart", new JsonObject { ["teamId"] = 1, ["path"] = "C:/x.yawble-team" }, RemoteAccess.Full));
        Assert.Equal(Visitor, RemoteAccess.Refusal("teams.exportStart", new JsonObject { ["teamId"] = 1 }, RemoteAccess.Read));
        foreach (var change in new[] { "teams.importStart", "teams.backgroundOp.cancel", "teams.backgroundOp.dismiss" })
        {
            Assert.Contains(change, RemoteAccess.PackageWindowOnly);
            Assert.Equal(RemoteAccess.Kind.Changes, RemoteAccess.Kinds[change]);
            Assert.Equal(Visitor, RemoteAccess.Refusal(change, new JsonObject(), RemoteAccess.Read));
            // Refused to a full viewer as well: the files are on the computer itself.
            Assert.Equal(RemoteAccess.PackageWindowOnlyRefusal, RemoteAccess.Refusal(change, new JsonObject(), RemoteAccess.Full));
        }
        Assert.Equal(RemoteAccess.Read, PushAccess.Of(Yawble.Core.Bus.BusEngine.BackgroundOpsEvent));
    }

    [Fact]
    public async Task TheKeyCodesOfATeamMove_AreTheComputersWindowsOnly_AtAnyAccess_AndNeverReachTheCoreOverTheLink()
    {
        string[] methods = ["integrations.aliasRemove", "teams.moveFailureDismiss", "teams.moveKeyAnswer", "teams.moveKeyPending", "teams.movePeerForget", "teams.movePeers",
            "teams.moveRemoveCreated", "teams.moveRemovePreview", "teams.moveSecretsAnswer", "teams.moveUncheckedAnswer", "teams.readyKeepValue"];
        Assert.Equal(methods, RemoteAccess.MoveWindowOnly.Order(StringComparer.Ordinal));
        await using var fx = new Fixture();
        var p = new JsonObject { ["moveId"] = "move0123456789", ["same"] = true, ["code"] = "AAAAAAAAAAAAAAAAAAAA" };
        foreach (var method in methods)
        {
            Assert.False(RemoteAccess.OnAllowList(method));
            Assert.Equal(RemoteAccess.MoveWindowOnlyRefusal, RemoteAccess.Refusal(method, p, RemoteAccess.Full));
            Assert.Equal(Visitor, RemoteAccess.Refusal(method, p, RemoteAccess.Read));
            foreach (var (access, text) in new[] { ("full", RemoteAccess.MoveWindowOnlyRefusal), ("read", Visitor) })
            {
                var sent = await fx.CallAsync("v3", 1, method, p.DeepClone().AsObject(), access);
                Assert.Equal(text, sent["error"]!["message"]!.GetValue<string>());
            }
        }
        Assert.Empty(fx.Calls);
        // A neighbour is not refused with them.
        Assert.Null(RemoteAccess.Refusal("teams.moveNotesDismiss", p, RemoteAccess.Full));
    }

    [Fact]
    public async Task ChoosingAProgramsFile_IsTheComputersWindowsOnly_AtEveryAccess_AndNeverReachesTheCoreOverTheLink()
    {
        const string method = "integrations.choosePath";
        var p = new JsonObject { ["name"] = "gh", ["path"] = "/opt/homebrew/bin/gh" };
        await using var fx = new Fixture();
        Assert.False(RemoteAccess.OnAllowList(method));
        Assert.Equal(RemoteAccess.ChoosePathRefusal, RemoteAccess.Refusal(method, p, RemoteAccess.Full));
        Assert.Equal(Visitor, RemoteAccess.Refusal(method, p, RemoteAccess.Read));
        foreach (var (access, text) in new[] { ("full", RemoteAccess.ChoosePathRefusal), ("read", Visitor) })
        {
            var sent = await fx.CallAsync("v3", 1, method, p.DeepClone().AsObject(), access);
            Assert.Equal(text, sent["error"]!["message"]!.GetValue<string>());
        }
        Assert.Empty(fx.Calls);
        // its neighbours are not refused with it
        Assert.Null(RemoteAccess.Refusal("integrations.detect", p, RemoteAccess.Full));
    }

    [Fact]
    public async Task LookingUpAProgramForTheSetup_NeverReachesTheCoreForAVisitor_AndReadingAnEntryHereDoes()
    {
        await using var fx = new Fixture();
        var look = new JsonObject { ["kind"] = "cli", ["command"] = "gh" };
        var refused = await fx.CallAsync("v3", 1, "integrations.setupLook", look.DeepClone().AsObject(), "read");
        Assert.Equal(Visitor, refused["error"]!["message"]!.GetValue<string>());
        Assert.Empty(fx.Calls);
        Assert.Null((await fx.CallAsync("v3", 2, "integrations.setupLook", look, "full"))["error"]);
        Assert.Null((await fx.CallAsync("v3", 3, "integrations.linkTarget", new JsonObject { ["type"] = "api", ["id"] = 1 }, "read"))["error"]);
        Assert.Equal(["integrations.setupLook", "integrations.linkTarget"], fx.Calls);
    }

    [Fact]
    public async Task TheNamesATeamMoveChanged_AreReadByEveryoneWhoReadsTheIntegrations()
    {
        await using var fx = new Fixture();
        foreach (var method in new[] { "integrations.list", "integrations.aliases" })
        {
            Assert.Equal(RemoteAccess.Kind.Reads, RemoteAccess.Kinds[method]);
            foreach (var access in new[] { "full", "read" })
            {
                Assert.Null(RemoteAccess.Refusal(method, null, access));
                Assert.Null((await fx.CallAsync("v3", 1, method, [], access))["error"]);
            }
        }
        Assert.Equal(4, fx.Calls.Count);
    }

    [Fact]
    public void ThePermissionToReadCopilotsSignIn_IsTheComputersWindowsOnly_AtAnyAccess()
    {
        const string method = "agents.allowSignInRead";
        Assert.Equal(method, RemoteAccess.AllowSignInRead);
        Assert.Equal(RemoteAccess.Kind.Changes, RemoteAccess.Kinds[method]);
        var p = new JsonObject { ["cli"] = "copilot" };
        Assert.Equal(Visitor, RemoteAccess.Refusal(method, p, RemoteAccess.Read));
        Assert.Equal(RemoteAccess.AllowSignInReadRefusal, RemoteAccess.Refusal(method, p, RemoteAccess.Full));
        Assert.Null(RemoteAccess.Refusal("agents.signIn", p, RemoteAccess.Full)); // its neighbour is not refused here
    }

    [Fact]
    public async Task ThePermissionToReadCopilotsSignIn_SentOverTheLink_NeverReachesTheCore()
    {
        await using var fx = new Fixture();
        foreach (var (access, text) in new[] { ("full", RemoteAccess.AllowSignInReadRefusal), ("read", Visitor) })
        {
            var sent = await fx.CallAsync("v2", 1, "agents.allowSignInRead", new JsonObject { ["cli"] = "copilot" }, access);
            Assert.Equal(text, sent["error"]!["message"]!.GetValue<string>());
        }
        Assert.Empty(fx.Calls);
    }

    [Fact]
    public void TheKillSwitch_IsAChangeOnTheLink_NeverAVisitors_AndTheHelloSaysSo()
    {
        Assert.True(RemoteAccess.OnAllowList("computer.killSwitch"));
        Assert.Equal(RemoteAccess.Kind.Changes, RemoteAccess.Kinds["computer.killSwitch"]);
        Assert.Equal(Visitor, RemoteAccess.Refusal("computer.killSwitch", new JsonObject(), RemoteAccess.Read));
        Assert.Null(RemoteAccess.Refusal("computer.killSwitch", new JsonObject(), RemoteAccess.Full));
        Assert.Equal("killSwitch", CloudLink.KillSwitchCap);
        Assert.Contains("killSwitch", CloudLink.Hello()["caps"]!.AsArray().Select(c => c!.GetValue<string>()));
    }

    [Fact]
    public async Task TheKillSwitch_OnTheLink_RunsOnlyOnTheKillSwitchSession()
    {
        await using var fx = new Fixture();
        var ok = await fx.CallAsync("kill-switch", 1, "computer.killSwitch", new JsonObject(), "full");
        Assert.Null(ok["error"]);
        Assert.Equal(["computer.killSwitch"], fx.Calls);

        var other = await fx.CallAsync("v2", 2, "computer.killSwitch", new JsonObject(), "full");
        Assert.Equal("remote_refused", other["error"]!["code"]!.GetValue<string>());
        Assert.Equal(CloudLink.KillSwitchRefusal, other["error"]!["message"]!.GetValue<string>());
        Assert.Equal("the Kill Switch can be thrown over the link only by an Org Admin, from the cloud's Kill Switch", CloudLink.KillSwitchRefusal);

        var visitor = await fx.CallAsync("kill-switch", 3, "computer.killSwitch", new JsonObject(), "read");
        Assert.Equal(Visitor, visitor["error"]!["message"]!.GetValue<string>());
        Assert.Equal(["computer.killSwitch"], fx.Calls);

        // The window's own call does not pass the link.
        Assert.Null(RemoteAccess.Refusal("computer.killSwitch", new JsonObject(), RemoteAccess.Full));
    }

    [Fact]
    public async Task TheKillSwitchOn_RunsOnlyOnTheKillSwitchSession_AndUnsignedUnderRequiredSigning()
    {
        await using var fx = new Fixture();
        var ok = await fx.CallAsync("kill-switch", 1, "computer.killSwitchOn", new JsonObject(), "full");
        Assert.Null(ok["error"]);
        Assert.Equal(["computer.killSwitchOn"], fx.Calls);

        var other = await fx.CallAsync("v2", 2, "computer.killSwitchOn", new JsonObject(), "full");
        Assert.Equal("remote_refused", other["error"]!["code"]!.GetValue<string>());
        Assert.Equal(CloudLink.KillSwitchRefusal, other["error"]!["message"]!.GetValue<string>());

        var visitor = await fx.CallAsync("kill-switch", 3, "computer.killSwitchOn", new JsonObject(), "read");
        Assert.Equal(Visitor, visitor["error"]!["message"]!.GetValue<string>());
        Assert.Equal(["computer.killSwitchOn"], fx.Calls);

        Assert.True(RemoteAccess.OnAllowList("computer.killSwitchOn"));
        Assert.Equal("killHold", CloudLink.KillHoldCap);
        Assert.True(DeviceKeys.AlwaysUnsigned("computer.killSwitchOn", CloudLink.KillSwitchSession, RemoteAccess.Full));
        Assert.False(DeviceKeys.AlwaysUnsigned("computer.killSwitchOn", "v2", RemoteAccess.Full));

        fx.Link.Devices.SetSigning(new JsonObject { ["mode"] = DeviceKeys.Required });
        var unsigned = await fx.CallAsync("kill-switch", 4, "computer.killSwitchOn", new JsonObject(), "full");
        Assert.Null(unsigned["error"]);
        var otherUnsigned = await fx.CallAsync("v2", 5, "computer.killSwitchOn", new JsonObject(), "full");
        Assert.Equal(DeviceKeys.UnsignedCode, otherUnsigned["error"]!["code"]!.GetValue<string>());
    }

    [Fact]
    public async Task UnderRequiredSigning_TheKillSwitchSessionsKill_RunsUnsigned_AndNothingElseDoes()
    {
        await using var fx = new Fixture();
        fx.Link.Devices.SetSigning(new JsonObject { ["mode"] = DeviceKeys.Required });
        Assert.Equal(DeviceKeys.Required, fx.Link.Devices.Signing);

        var ok = await fx.CallAsync("kill-switch", 1, "computer.killSwitch", new JsonObject(), "full");
        Assert.Null(ok["error"]);
        Assert.Equal(["computer.killSwitch"], fx.Calls);

        // Another session is refused as unsigned, before the kill-switch-only check.
        var other = await fx.CallAsync("v2", 2, "computer.killSwitch", new JsonObject(), "full");
        Assert.Equal(DeviceKeys.UnsignedCode, other["error"]!["code"]!.GetValue<string>());
        Assert.Equal(DeviceKeys.UnsignedMessage, other["error"]!["message"]!.GetValue<string>());

        // The kill-switch session may send only the kill unsigned.
        var pause = await fx.CallAsync("kill-switch", 3, "teams.pause", new JsonObject { ["teamId"] = 1 }, "full");
        Assert.Equal(DeviceKeys.UnsignedCode, pause["error"]!["code"]!.GetValue<string>());
        Assert.Equal(["computer.killSwitch"], fx.Calls);

        Assert.True(DeviceKeys.AlwaysUnsigned("computer.killSwitch", CloudLink.KillSwitchSession, RemoteAccess.Full));
        Assert.False(DeviceKeys.AlwaysUnsigned("computer.killSwitch", "v2", RemoteAccess.Full));
        Assert.False(DeviceKeys.AlwaysUnsigned("computer.killswitch", CloudLink.KillSwitchSession, RemoteAccess.Full));
        Assert.False(DeviceKeys.AlwaysUnsigned("teams.pause", CloudLink.KillSwitchSession, RemoteAccess.Full));
    }

    /// <summary>The real computer.killSwitch route on a real engine; the link's dispatcher calls it as the link's actor.</summary>
    private static Route KillRoute(BusEngine bus)
    {
        var routes = new RouteTable();
        new TeamRoutes(bus, null!, null!).Register(routes);
        return routes.Find("computer.killSwitch")!;
    }

    private static Func<string, JsonObject?, CancellationToken, Task<JsonNode?>> Through(Route route) =>
        (_, p, ct) => route.Handler(new Yawble.Core.Ipc.RpcArgs(p), ct);

    [Fact]
    public async Task KillSwitchWithHold_FromTheKillSwitchSession_SetsTheHold_AndSaysHeld()
    {
        using var db = new TempDb();
        await using var bus = new BusEngine(db.OpenStore(), new UnavailableRunner());
        await using var fx = new Fixture(Through(KillRoute(bus)));

        var sent = await fx.CallAsync("kill-switch", 1, "computer.killSwitch", new JsonObject { ["hold"] = true }, "full");
        Assert.Null(sent["error"]);
        Assert.True(sent["result"]!["held"]!.GetValue<bool>());
        Assert.True(await bus.KillHeldAsync(Ct));
    }

    [Fact]
    public async Task KillSwitchWithHold_FromAnotherLinkSession_IsRefused_AndSetsNoHold()
    {
        using var db = new TempDb();
        await using var bus = new BusEngine(db.OpenStore(), new UnavailableRunner());
        await using var fx = new Fixture(Through(KillRoute(bus)));

        var sent = await fx.CallAsync("v2", 1, "computer.killSwitch", new JsonObject { ["hold"] = true }, "full");
        Assert.Equal("remote_refused", sent["error"]!["code"]!.GetValue<string>());
        Assert.Equal(CloudLink.KillSwitchRefusal, sent["error"]!["message"]!.GetValue<string>());
        Assert.Null(sent["result"]);
        Assert.False(await bus.KillHeldAsync(Ct));
    }

    [Fact]
    public async Task KillSwitchWithHold_FromTheWindowsOwnRoute_SetsNoHold_AndHasNoHeldField()
    {
        using var db = new TempDb();
        await using var bus = new BusEngine(db.OpenStore(), new UnavailableRunner());
        var route = KillRoute(bus);

        // No actor (the window's own call), and the same call as another cloud session would reach the route.
        var local = (await route.Handler(new Yawble.Core.Ipc.RpcArgs(new JsonObject { ["hold"] = true }), Ct))!.AsObject();
        Assert.False(local.ContainsKey("held"));
        Assert.False(await bus.KillHeldAsync(Ct));

        using (Yawble.Core.Provenance.Actor.Use(Yawble.Core.Provenance.Actor.CloudViewer("v", "full", "v2")))
        {
            var other = (await route.Handler(new Yawble.Core.Ipc.RpcArgs(new JsonObject { ["hold"] = true }), Ct))!.AsObject();
            Assert.False(other.ContainsKey("held"));
        }
        Assert.False(await bus.KillHeldAsync(Ct));
    }

    [Fact]
    public async Task KillSwitchOnRoute_RefusesTheWindowAndOtherSessions_AndClearsTheHoldOnlyInTheKillSwitchSession()
    {
        using var db = new TempDb();
        await using var bus = new BusEngine(db.OpenStore(), new UnavailableRunner());
        var routes = new RouteTable();
        new TeamRoutes(bus, null!, null!).Register(routes);
        var on = routes.Find("computer.killSwitchOn")!;
        await bus.KillSwitchAsync(Ct, true);
        Assert.True(await bus.KillHeldAsync(Ct));

        // (a) no actor: the window's own route table.
        var local = await Assert.ThrowsAsync<Yawble.Core.Ipc.RpcException>(() => on.Handler(new Yawble.Core.Ipc.RpcArgs(new JsonObject()), Ct));
        Assert.Equal("remote_refused", local.Code);
        Assert.Equal(CloudLink.KillSwitchRefusal, local.Message);
        Assert.True(await bus.KillHeldAsync(Ct));

        // (b) a cloud actor in another session.
        using (Yawble.Core.Provenance.Actor.Use(Yawble.Core.Provenance.Actor.CloudViewer("v", "full", "v2")))
        {
            var other = await Assert.ThrowsAsync<Yawble.Core.Ipc.RpcException>(() => on.Handler(new Yawble.Core.Ipc.RpcArgs(new JsonObject()), Ct));
            Assert.Equal("remote_refused", other.Code);
        }
        Assert.True(await bus.KillHeldAsync(Ct));

        // (c) the kill-switch session.
        using (Yawble.Core.Provenance.Actor.Use(Yawble.Core.Provenance.Actor.CloudViewer("v", "full", CloudLink.KillSwitchSession)))
        {
            var ok = (await on.Handler(new Yawble.Core.Ipc.RpcArgs(new JsonObject()), Ct))!.AsObject();
            Assert.False(ok["held"]!.GetValue<bool>());
        }
        Assert.False(await bus.KillHeldAsync(Ct));
    }

    [Fact]
    public void RenamingATeam_IsAFullViewersChange()
    {
        Assert.True(RemoteAccess.OnAllowList("teams.rename"));
        Assert.Equal(RemoteAccess.Kind.Changes, RemoteAccess.Kinds["teams.rename"]);
        Assert.Equal(Visitor, RemoteAccess.Refusal("teams.rename", new JsonObject { ["teamId"] = 1, ["name"] = "Web" }, RemoteAccess.Read));
        Assert.Null(RemoteAccess.Refusal("teams.rename", new JsonObject { ["teamId"] = 1, ["name"] = "Web" }, RemoteAccess.Full));
    }

    [Fact]
    public void TheDeliverableExpirySetting_ReadsWithoutDays_ChangesWithThem_AndExtendIsAChange()
    {
        // teams.deliverableExpiry is a get-or-set on "days"; bus.deliverableExtend changes the deliverable.
        Assert.True(RemoteAccess.OnAllowList("teams.deliverableExpiry"));
        Assert.Null(RemoteAccess.Refusal("teams.deliverableExpiry", new JsonObject { ["teamId"] = 1 }, RemoteAccess.Read));
        Assert.Null(RemoteAccess.Refusal("teams.deliverableExpiry", new JsonObject { ["teamId"] = 1, ["on"] = true }, RemoteAccess.Read));
        Assert.Equal(Visitor, RemoteAccess.Refusal("teams.deliverableExpiry", new JsonObject { ["teamId"] = 1, ["days"] = 7 }, RemoteAccess.Read));
        Assert.Null(RemoteAccess.Refusal("teams.deliverableExpiry", new JsonObject { ["teamId"] = 1, ["days"] = 7 }, RemoteAccess.Full));

        Assert.True(RemoteAccess.OnAllowList("bus.deliverableExtend"));
        Assert.Equal(RemoteAccess.Kind.Changes, RemoteAccess.Kinds["bus.deliverableExtend"]);
        Assert.Equal(Visitor, RemoteAccess.Refusal("bus.deliverableExtend", new JsonObject { ["teamId"] = 1, ["deliverable"] = 4 }, RemoteAccess.Read));
        Assert.Null(RemoteAccess.Refusal("bus.deliverableExtend", new JsonObject { ["teamId"] = 1, ["deliverable"] = 4 }, RemoteAccess.Full));
        Assert.False(RemoteAccess.Kinds.ContainsKey("teams.setDeliverableExpiry")); // the setting has one method, a get-or-set
    }

    [Theory]
    [InlineData(null)]
    [InlineData("full")]
    [InlineData("FULL")]
    [InlineData("Read")]
    [InlineData("readonly")]
    [InlineData("")]
    public void OnlyTheTextsFullAndRead_AreAnAccess(string? sent)
    {
        Assert.Equal(sent == "full" ? RemoteAccess.Full : null, RemoteAccess.AccessOf(sent is null ? null : JsonValue.Create(sent)));
        Assert.Equal(RemoteAccess.Read, RemoteAccess.AccessOf(JsonValue.Create("read")));
        Assert.Null(RemoteAccess.AccessOf(JsonValue.Create(5)));
        Assert.Null(RemoteAccess.AccessOf(new JsonArray("read")));
    }

    [Theory]
    [MemberData(nameof(ChangeMethods))]
    public void AFullViewer_IsCheckedAsAViewerWithNoAccessLevelGiven(string method) =>
        Assert.Equal(RemoteAccess.Refusal(method, null),
            RemoteAccess.Refusal(method, null, RemoteAccess.Full));

    [Fact]
    public void TheHello_CarriesTheAccessCapability_AndItsFields()
    {
        var hello = CloudLink.Hello();
        Assert.Equal("hello", hello["type"]!.GetValue<string>());
        Assert.Equal(["access", "summary", "logsTail", "actions", "killSwitch", "killHold"], hello["caps"]!.AsArray().Select(c => c!.GetValue<string>()));
        Assert.NotNull(hello["name"]);
        Assert.NotNull(hello["os"]);
        Assert.NotNull(hello["version"]);
    }

    [Fact]
    public async Task AReadOnlyViewersChangeCall_IsRefused_NotRun_AndAudited()
    {
        await using var fx = new Fixture();
        var reply = await fx.CallAsync("v1", 1, "bus.tellManager", new JsonObject { ["teamId"] = 2, ["text"] = "hi" }, "read");
        Assert.Equal("remote_refused", reply["error"]!["code"]!.GetValue<string>());
        Assert.Equal(Visitor, reply["error"]!["message"]!.GetValue<string>());
        Assert.Null(reply["result"]);
        Assert.Empty(fx.Calls);
        var audit = await File.ReadAllLinesAsync(fx.Link.AuditFile, Ct);
        Assert.Contains(audit, l => l.Contains("\tvisitor@example.com\tbus.tellManager\trefused: " + Visitor));
    }

    [Fact]
    public async Task AReadOnlyViewersReadCall_IsRun()
    {
        await using var fx = new Fixture();
        var reply = await fx.CallAsync("v1", 1, "board.list", new JsonObject { ["team"] = "web" }, "read");
        Assert.Null(reply["error"]);
        Assert.Equal("board.list", reply["result"]!["echo"]!.GetValue<string>());
        Assert.Equal(["board.list"], fx.Calls);
    }

    [Fact]
    public async Task AMissingAccess_IsRefused_AndNothingRuns()
    {
        await using var fx = new Fixture();
        var reply = await fx.CallAsync("v1", 1, "bus.tellManager", new JsonObject { ["teamId"] = 2, ["text"] = "hi" }, access: null);
        Assert.Equal("remote_refused", reply["error"]!["code"]!.GetValue<string>());
        Assert.Equal(RemoteAccess.NoAccessRefusal, reply["error"]!["message"]!.GetValue<string>());
        Assert.Empty(fx.Calls);
        Assert.Null(fx.Link.SessionAccess("v1"));
        var audit = await File.ReadAllLinesAsync(fx.Link.AuditFile, Ct);
        Assert.Contains(audit, l => l.Contains("\tvisitor@example.com\tbus.tellManager\trefused: "));
    }

    /// <summary>
    /// A program's Always allow switch over the link: a Visitor's call (looking at what it covers, turning it on, turning
    /// it off) is refused with the Visitor sentence before it reaches the core; the same calls of a full viewer reach it.
    /// </summary>
    [Fact]
    public async Task TheAlwaysAllowSwitch_IsRefusedForAVisitor_AndReachesTheCoreForAFullViewer()
    {
        await using var fx = new Fixture();
        JsonObject[] calls =
        [
            new() { ["teamId"] = 1, ["name"] = "release" },
            new() { ["teamId"] = 1, ["name"] = "release", ["on"] = true, ["key"] = "k" },
            new() { ["teamId"] = 1, ["name"] = "release", ["on"] = false },
        ];
        var id = 0;
        foreach (var p in calls)
        {
            var refused = await fx.CallAsync("visitor", ++id, "tasks.alwaysAllow", (JsonObject)p.DeepClone(), "read");
            Assert.Equal(Visitor, refused["error"]!["message"]!.GetValue<string>());
        }
        Assert.Empty(fx.Calls);
        foreach (var p in calls)
        {
            var allowed = await fx.CallAsync("member", ++id, "tasks.alwaysAllow", (JsonObject)p.DeepClone(), "full");
            Assert.Null(allowed["error"]);
            Assert.Equal("tasks.alwaysAllow", allowed["result"]!["echo"]!.GetValue<string>());
        }
        Assert.Equal(3, fx.Calls.Count);
    }

    [Fact]
    public async Task EachSessionKeepsItsAccess()
    {
        await using var fx = new Fixture();
        await fx.CallAsync("visitor", 1, "app.overview", null, "read");
        await fx.CallAsync("member", 1, "app.overview", null, "full");
        Assert.Equal(RemoteAccess.Read, fx.Link.SessionAccess("visitor"));
        Assert.Equal(RemoteAccess.Full, fx.Link.SessionAccess("member"));
        Assert.Null(fx.Link.SessionAccess("never-called"));
    }

    [Theory]
    [InlineData("read", "read")]
    [InlineData("full", "full")]
    [InlineData(null, null)]
    [InlineData("owner", null)]
    public async Task CoreGetInfo_OverTheLink_SaysTheViewersAccess_AndIsRefusedWithoutOne(string? sent, string? expected)
    {
        await using var fx = new Fixture();
        var reply = await fx.CallAsync("v1", 7, "core.getInfo", null, sent);
        if (expected is null)
        {
            Assert.Null(reply["result"]);
            Assert.Equal(RemoteAccess.NoAccessRefusal, reply["error"]!["message"]!.GetValue<string>());
            return;
        }
        Assert.Equal(expected, reply["result"]!["remoteAccess"]!.GetValue<string>());
        Assert.Equal("Yawble", reply["result"]!["product"]!.GetValue<string>());
        // The window's own answer (the dispatcher's) carries no remoteAccess.
        Assert.Null(((JsonObject)Fixture.Info())["remoteAccess"]);
    }

    // ------------------------------------------------------------------ access values

    public static TheoryData<string> NotQuiteAnAccess() =>
        ["READ", " read", "read ", "read\n", "rea", "visitor", "Full", " full", "full ", "ful", "fullest", "admin", "owner", "null"];

    [Theory]
    [MemberData(nameof(NotQuiteAnAccess))]
    public void AnyTextOtherThanExactFullOrRead_IsNoAccess(string sent) =>
        Assert.Null(RemoteAccess.AccessOf(JsonValue.Create(sent)));

    [Fact]
    public void NonTextAccessValues_AreNoAccess()
    {
        Assert.Null(RemoteAccess.AccessOf(null));
        Assert.Null(RemoteAccess.AccessOf(JsonValue.Create(0)));
        Assert.Null(RemoteAccess.AccessOf(JsonValue.Create(1)));
        Assert.Null(RemoteAccess.AccessOf(JsonValue.Create(1.5)));
        Assert.Null(RemoteAccess.AccessOf(JsonValue.Create(true)));
        Assert.Null(RemoteAccess.AccessOf(new JsonObject { ["access"] = "read" }));
        Assert.Null(RemoteAccess.AccessOf(new JsonArray("read")));
        Assert.Null(RemoteAccess.AccessOf(new JsonArray("full")));
        // As parsed off the wire, too (a JsonElement-backed value, not a created one).
        Assert.Equal(RemoteAccess.Read, RemoteAccess.AccessOf(JsonNode.Parse("""{"a":"read"}""")!["a"]));
        Assert.Equal(RemoteAccess.Full, RemoteAccess.AccessOf(JsonNode.Parse("""{"a":"full"}""")!["a"]));
        Assert.Null(RemoteAccess.AccessOf(JsonNode.Parse("""{"a":"READ"}""")!["a"]));
        Assert.Null(RemoteAccess.AccessOf(JsonNode.Parse("""{"a":"FULL"}""")!["a"]));
        Assert.Null(RemoteAccess.AccessOf(JsonNode.Parse("""{"a":null}""")!["a"]));
        Assert.Null(RemoteAccess.AccessOf(JsonNode.Parse("""{"a":42}""")!["a"]));
    }

    [Theory]
    [InlineData("""{"access":"READ"}""")]
    [InlineData("""{"access":""}""")]
    [InlineData("""{"access":null}""")]
    [InlineData("""{"access":5}""")]
    [InlineData("""{"access":["read"]}""")]
    [InlineData("""{"access":"FULL"}""")]
    [InlineData("""{"access":"owner"}""")]
    [InlineData("""{"access":true}""")]
    [InlineData("""{}""")]
    public async Task OverTheLink_ACallWhoseAccessIsNotExactlyFullOrRead_IsRefused_AChangeAndARead(string extra)
    {
        await using var fx = new Fixture();
        var id = 0;
        foreach (var method in new[] { "board.move", "board.list", "core.getInfo" })
        {
            var call = fx.Call("s1", ++id, method, new JsonObject { ["id"] = 3, ["lane"] = "done" });
            foreach (var kv in (JsonObject)JsonNode.Parse(extra)!) call[kv.Key] = kv.Value?.DeepClone();
            var reply = await fx.AnswerAsync(call);
            Assert.Equal("remote_refused", reply["error"]!["code"]!.GetValue<string>());
            Assert.Equal(RemoteAccess.NoAccessRefusal, reply["error"]!["message"]!.GetValue<string>());
            Assert.Null(reply["result"]);
        }
        Assert.Empty(fx.Calls);
        Assert.Null(fx.Link.SessionAccess("s1"));
        // Written down like any other refusal.
        var audit = await File.ReadAllLinesAsync(fx.Link.AuditFile, Ct);
        Assert.Contains(audit, l => l.Contains("\tboard.move\trefused: ") && l.Contains("full or read"));
    }

    [Fact]
    public async Task OverTheLink_ACallWithNoValidAccess_DoesNotChangeWhatTheSessionSaid()
    {
        await using var fx = new Fixture();
        await fx.AnswerAsync(fx.Call("s1", 1, "app.overview", null, "read"));
        await fx.AnswerAsync(fx.Call("s1", 2, "board.move", null));
        Assert.Equal(RemoteAccess.Read, fx.Link.SessionAccess("s1"));
        Assert.Equal(["app.overview"], fx.Calls);
    }

    // ------------------------------------------------------------------ allow list vs the table

    [Theory]
    [InlineData("board.listEverything")]
    [InlineData("backlog.newThing")]
    [InlineData("logs.export")]
    [InlineData("network.forget")]
    [InlineData("concierge.pin")]
    [InlineData("integrations.list2")]
    [InlineData("runs.listAndStop")]
    [InlineData("agents.get")]
    [InlineData("guardrail.reset")]
    [InlineData("tasks.list.all")]
    public void AnAllowListedMethodMissingFromTheTable_IsRefusedForRead_NotForFull(string method)
    {
        Assert.True(RemoteAccess.OnAllowList(method), $"{method} should be on the allow list (a prefix)");
        Assert.False(RemoteAccess.Kinds.ContainsKey(method));
        Assert.Equal(Visitor, RemoteAccess.Refusal(method, null, RemoteAccess.Read));
        Assert.NotEqual(Visitor, RemoteAccess.Refusal(method, null, RemoteAccess.Full));
    }

    [Fact]
    public void EveryUiScreenPrefix_HasNoReadByDefault()
    {
        // A screen prefix itself, or a name under it the table does not list, is never a read.
        foreach (var prefix in UiRpc.Prefixes)
        {
            Assert.False(RemoteAccess.Reads(prefix, null), prefix);
            Assert.False(RemoteAccess.Reads(prefix + "zzzNew", null), prefix + "zzzNew");
        }
    }

    [Theory]
    [InlineData("board.list ")]
    [InlineData(" board.list")]
    [InlineData("Board.list")]
    [InlineData("board.List")]
    [InlineData("board.list\u0000")]
    [InlineData("board..list")]
    [InlineData("board.list.move")]
    [InlineData("")]
    public void ANameThatOnlyLooksLikeARead_IsNotARead(string method) =>
        Assert.Equal(Visitor, RemoteAccess.Refusal(method, null, RemoteAccess.Read));

    // ------------------------------------------------------------------ terminals and read-looking changes

    [Theory]
    [InlineData("terminal.openInteractive", "member:3")]
    [InlineData("terminal.input", "host:1")]
    [InlineData("terminal.stop", "member:3")]
    public void AnInteractiveTerminal_IsRefusedForRead(string method, string channel)
    {
        var p = new JsonObject { ["channel"] = channel, ["data"] = "ls\r" };
        Assert.Equal(Visitor, RemoteAccess.Refusal(method, p, RemoteAccess.Read));
        Assert.Equal(Visitor, RemoteAccess.Refusal("hostTerminal.start", new JsonObject(), RemoteAccess.Read));
    }

    /// <summary>Changes whose verb is one the audit log treats as a read (check, test, preview, attach, input...).</summary>
    [Theory]
    [InlineData("tasks.preview")]
    [InlineData("integrations.mcpCheck")]
    [InlineData("integrations.connectionTest")]
    [InlineData("tools.checkAgain")]
    [InlineData("terminal.attach")]
    [InlineData("terminal.input")]
    [InlineData("agents.checkForUpdates")]
    [InlineData("integrations.detect")]
    [InlineData("integrations.discover")]
    [InlineData("triggers.runNow")]
    [InlineData("backlog.restore")]
    [InlineData("board.restore")]
    [InlineData("logs.prune")]
    [InlineData("logs.setRetention")]
    [InlineData("credentials.setMode")]
    public void AChangeThatLooksLikeARead_IsRefusedForRead(string method)
    {
        Assert.Equal(RemoteAccess.Kind.Changes, RemoteAccess.Kinds[method]);
        Assert.Equal(Visitor, RemoteAccess.Refusal(method, new JsonObject { ["teamId"] = 1 }, RemoteAccess.Read));
    }

    [Theory]
    [InlineData("""{"teamId":1,"on":false}""")]
    [InlineData("""{"teamId":1,"on":"yes"}""")]
    [InlineData("""{"teamId":1,"on":0}""")]
    public void AGetOrSetCall_WithAnyOnValue_IsAChange(string json)
    {
        var p = (JsonObject)JsonNode.Parse(json)!;
        Assert.Equal(Visitor, RemoteAccess.Refusal("teams.push", p, RemoteAccess.Read));
        Assert.Equal(Visitor, RemoteAccess.Refusal("teams.syncToBase", (JsonObject)p.DeepClone(), RemoteAccess.Read));
    }

    [Fact]
    public void AReadOnlyViewer_GetsTheVisitorSentence_ForWindowOnlyChangesToo()
    {
        foreach (var method in new[] { "link.settings", "credentials.setAnthropicApiKey", "ops.restore", "git.install", "tools.install", "companion.approve" })
            Assert.Equal(Visitor, RemoteAccess.Refusal(method, null, RemoteAccess.Read));
    }

    [Fact]
    public void AHostRunsLiveView_IsARead_ButStoppingIt_NeedsThePersonsLevel()
    {
        var p = new JsonObject { ["runId"] = 59 };
        Assert.Equal(RemoteAccess.Kind.Reads, RemoteAccess.Kinds["tasks.run"]);
        Assert.Null(RemoteAccess.Refusal("tasks.run", (JsonObject)p.DeepClone(), RemoteAccess.Read));
        Assert.Equal(RemoteAccess.Kind.Changes, RemoteAccess.Kinds["tasks.stop"]);
        Assert.Equal(Visitor, RemoteAccess.Refusal("tasks.stop", (JsonObject)p.DeepClone(), RemoteAccess.Read));
        Assert.Null(RemoteAccess.Refusal("tasks.stop", (JsonObject)p.DeepClone(), RemoteAccess.Full));
    }

    [Fact]
    public void AFullViewersOnlyReads_AreRefusedForAVisitor_AndPassForAFullViewer()
    {
        Assert.Equal(["agents.testSessions", "integrations.setupLook", "logs.prunePreview"], RemoteAccess.FullViewerReads.Order(StringComparer.Ordinal));
        foreach (var method in RemoteAccess.FullViewerReads)
        {
            Assert.True(RemoteAccess.Reads(method, null));
            Assert.Equal(Visitor, RemoteAccess.Refusal(method, null, RemoteAccess.Read));
            Assert.Null(RemoteAccess.Refusal(method, null, RemoteAccess.Full));
        }
        // The code browser is read by every viewer.
        Assert.Null(RemoteAccess.Refusal("code.read", null, RemoteAccess.Read));
    }

    // ------------------------------------------------------------------ audit

    public static TheoryData<string> SomeChanges() =>
    [
        "bus.tellManager", "bus.answer", "teams.delete", "docs.write", "board.move", "backlog.dispatch", "network.answer",
        "integrations.approve", "tasks.approve", "policy.saveGlobal", "guardrail.start", "terminal.input", "hostTerminal.start",
        "board.somethingNew", "link.settings",
    ];

    [Theory]
    [MemberData(nameof(SomeChanges))]
    public async Task EachRefusal_IsAuditedWithTheExactMessage(string method)
    {
        await using var fx = new Fixture();
        var reply = await fx.AnswerAsync(fx.Call("s1", 9, method, new JsonObject { ["teamId"] = 1, ["channel"] = "member:1" }, "read", user: "vis\titor@example.com"));
        Assert.Equal(Visitor, reply["error"]!["message"]!.GetValue<string>());
        Assert.Empty(fx.Calls);
        var lines = await File.ReadAllLinesAsync(fx.Link.AuditFile, Ct);
        var line = Assert.Single(lines);
        var fields = line.Split('\t');
        Assert.Equal(4, fields.Length);
        Assert.True(DateTimeOffset.TryParse(fields[0], out _), fields[0]);
        Assert.Equal("vis itor@example.com", fields[1]);
        Assert.Equal(method, fields[2]);
        Assert.Equal("refused: " + Visitor, fields[3]);
    }

    [Fact]
    public async Task AReadOnlyViewersReads_AreNotAudited_AndItsRefusalsAreEachAudited()
    {
        await using var fx = new Fixture();
        await fx.AnswerAsync(fx.Call("s1", 1, "board.list", null, "read"));
        await fx.AnswerAsync(fx.Call("s1", 2, "board.move", null, "read"));
        await fx.AnswerAsync(fx.Call("s1", 3, "app.overview", null, "read"));
        await fx.AnswerAsync(fx.Call("s1", 4, "board.move", null, "read"));
        var lines = await File.ReadAllLinesAsync(fx.Link.AuditFile, Ct);
        Assert.Equal(2, lines.Length);
        Assert.All(lines, l => Assert.EndsWith("\tboard.move\trefused: " + Visitor, l));
        Assert.Equal(["board.list", "app.overview"], fx.Calls);
    }

    // ------------------------------------------------------------------ pushes

    [Fact]
    public async Task Pushes_AreForwardedTheSame_AfterAReadOnlyViewerCalls()
    {
        var pushes = new[]
        {
            new JsonObject { ["event"] = "app.changed", ["data"] = null },
            new JsonObject { ["event"] = "terminal.output", ["data"] = new JsonObject { ["channel"] = "member:3", ["data"] = "x" } },
            new JsonObject { ["event"] = "terminal.state", ["data"] = new JsonObject { ["channel"] = "member:3" } },
        };
        var before = pushes.Select(p => CloudLink.Forwards(p)).ToArray();
        Assert.All(before, Assert.True);
        await using var fx = new Fixture();
        await fx.AnswerAsync(fx.Call("visitor", 1, "app.overview", null, "read"));
        await fx.AnswerAsync(fx.Call("visitor", 2, "board.move", null, "read"));
        Assert.Equal(RemoteAccess.Read, fx.Link.SessionAccess("visitor"));
        // Whether a push goes up does not depend on who is viewing: each push says the least access that receives it instead.
        Assert.Equal(before, pushes.Select(p => CloudLink.Forwards(p)).ToArray());
    }

    // ------------------------------------------------------------------ per session

    [Fact]
    public async Task AccessDoesNotLeak_BetweenTwoSessions_EvenInterleaved()
    {
        await using var fx = new Fixture();
        var gate = new TaskCompletionSource();
        fx.Hold = gate.Task; // the dispatcher waits, so the two sessions' calls overlap
        var memberCall = fx.AnswerAsync(fx.Call("member", 1, "board.move", null, "full", user: "member@example.com"));
        var visitorCall = fx.AnswerAsync(fx.Call("visitor", 1, "board.move", null, "read", user: "visitor@example.com"));
        var visitorReply = await visitorCall; // refused at once, while the member's call is still running
        gate.SetResult();
        var memberReply = await memberCall;
        Assert.Null(memberReply["error"]);
        Assert.Equal(Visitor, visitorReply["error"]!["message"]!.GetValue<string>());
        Assert.Equal(["board.move"], fx.Calls);
        Assert.Equal(RemoteAccess.Full, fx.Link.SessionAccess("member"));
        Assert.Equal(RemoteAccess.Read, fx.Link.SessionAccess("visitor"));

        // A session id that is not text, or none at all, records nothing and changes no other session.
        var noSession = fx.Call("x", 2, "board.move", null, "full");
        noSession.Remove("session");
        await fx.AnswerAsync(noSession, checkSession: false);
        var numberSession = fx.Call("x", 3, "board.move", null, "full");
        numberSession["session"] = 5;
        await fx.AnswerAsync(numberSession, checkSession: false);
        Assert.Equal(RemoteAccess.Read, fx.Link.SessionAccess("visitor"));
        Assert.Null(fx.Link.SessionAccess("5"));

        // Each call is checked by its own access, not the session's last one.
        var r = await fx.AnswerAsync(fx.Call("member", 4, "board.move", null, "read", user: "member@example.com"));
        Assert.Equal(Visitor, r["error"]!["message"]!.GetValue<string>());
        Assert.Equal(RemoteAccess.Read, fx.Link.SessionAccess("member"));
        Assert.Equal(RemoteAccess.Read, fx.Link.SessionAccess("visitor"));
    }

    [Fact]
    public async Task CoreGetInfo_SaysEachSessionsOwnAccess()
    {
        await using var fx = new Fixture();
        var a = await fx.AnswerAsync(fx.Call("visitor", 1, "core.getInfo", null, "read"));
        var b = await fx.AnswerAsync(fx.Call("member", 1, "core.getInfo", null, "full"));
        var c = await fx.AnswerAsync(fx.Call("says-nothing", 1, "core.getInfo", null, null));
        Assert.Equal("read", a["result"]!["remoteAccess"]!.GetValue<string>());
        Assert.Equal("full", b["result"]!["remoteAccess"]!.GetValue<string>());
        Assert.Null(c["result"]);
        Assert.Equal(RemoteAccess.NoAccessRefusal, c["error"]!["message"]!.GetValue<string>());
        // The wire form is exactly the string, as the shell's CoreInfo.remoteAccess reads it.
        Assert.Contains("\"remoteAccess\":\"read\"", a["result"]!.ToJsonString());
    }

    /// <summary>A CloudLink with a fake dispatcher that records and echoes the method, answering calls through a fake send.</summary>
    private sealed class Fixture : IAsyncDisposable
    {
        private readonly TempDb _dir = new();
        public List<string> Calls { get; } = [];
        public CloudLink Link { get; }

        /// <summary>When set, the dispatcher waits for it before it answers, so calls can overlap.</summary>
        public Task? Hold { get; set; }

        public Fixture(Func<string, JsonObject?, CancellationToken, Task<JsonNode?>>? dispatch = null)
        {
            Link = new CloudLink(_dir.Dir, dispatch ?? (async (method, _, _) =>
            {
                if (Hold is { } h) await h;
                lock (Calls) Calls.Add(method);
                return method == "core.getInfo" ? Info() : new JsonObject { ["echo"] = method };
            }), new AppEvents());
        }

        public static JsonNode Info() => new JsonObject { ["product"] = "Yawble", ["version"] = "test" };

        public JsonObject Call(string session, int id, string method, JsonObject? p, string? access = null, string user = "visitor@example.com")
        {
            var call = new JsonObject
            {
                ["type"] = "call", ["session"] = session, ["id"] = id, ["method"] = method, ["params"] = p, ["user"] = user,
            };
            if (access is not null) call["access"] = access;
            return call;
        }

        public async Task<JsonObject> AnswerAsync(JsonObject call, bool checkSession = true)
        {
            JsonObject? sent = null;
            var session = call["session"]?.ToJsonString();
            await Link.AnswerAsync(call, m => { sent = m; return Task.CompletedTask; }, Ct);
            Assert.NotNull(sent);
            Assert.Equal("result", sent!["type"]!.GetValue<string>());
            if (checkSession) Assert.Equal(session, sent["session"]?.ToJsonString());
            return sent;
        }

        public async Task<JsonObject> CallAsync(string session, int id, string method, JsonObject? p, string? access)
        {
            var sent = await AnswerAsync(Call(session, id, method, p, access));
            Assert.Equal(id, sent["id"]!.GetValue<int>());
            return sent;
        }

        public async ValueTask DisposeAsync()
        {
            await Link.DisposeAsync();
            _dir.Dispose();
        }
    }

    /// <summary>
    /// The method names the core's handlers dispatch, read from their sources ("x.y" =&gt; / case "x.y": / "x.y" or "x.z"
    /// in a match, and a route added to a route table): what a new handler adds shows up here without being listed by hand.
    /// </summary>
    private static HashSet<string> DispatchedMethods()
    {
        var src = Path.Combine(RepoRoot(), "core", "src");
        var pattern = new Regex("""(?:case |^\s*|\bor |\bis )"([a-z][A-Za-z]*(?:\.[A-Za-z]+)+)"(?=(?:\s+or\s+"[^"]+")*\s*(?:=>|:|when\b|or\b|;|\)))""", RegexOptions.Multiline);
        var route = new Regex("""\broutes\.(?:Read|Change|ReadOrSet)\(\s*"([a-z][A-Za-z]*(?:\.[A-Za-z]+)+)\x22""");
        var methods = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories))
        {
            if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") || file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}")) continue;
            var text = File.ReadAllText(file);
            foreach (Match m in pattern.Matches(text)) methods.Add(m.Groups[1].Value);
            foreach (Match m in route.Matches(text)) methods.Add(m.Groups[1].Value);
        }
        return methods;
    }

    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "core", "src", "Yawble.Core", "Ipc", "RpcDispatcher.cs"))) return dir.FullName;
        throw new InvalidOperationException("the repository's sources were not found above " + AppContext.BaseDirectory);
    }
}
