using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Yawble.Core.Ipc;
using Yawble.Core.Link;
using Yawble.Core.Provenance;
using Yawble.Core.Ui;
using Xunit;

namespace Yawble.Core.Tests.Link;

/// <summary>
/// Signed Cloud Link calls (Link/DeviceKeys.cs, CloudLink.AnswerAsync): a browser's device key, enrolled through the
/// remote view and approved only in the window, signs each call; the desktop checks the signature against its own
/// instance id, the call's method and the hash of p, and runs the call with p and the lower of the person's access here
/// and the cloud's. Fakes only: keys are .NET ECDsa P-256 keys signing in IEEE P1363 as WebCrypto does, the link's call
/// handler is driven directly with a fake dispatcher and a fake send (no socket, no network).
/// </summary>
public class SignedCallTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Computer = "computer-a";
    private const string Ada = "ada@example.com";
    private const string Bo = "bo@example.com";
    private const string Visitor = "You have read-only access to this computer (Workgroup Visitor). Ask a Workgroup Member or a Workgroup Owner for more.";

    [Fact]
    public async Task AValidSignature_RunsTheCall_WithItsSignedParams()
    {
        await using var fx = new Fixture();
        using var key = new DeviceKey();
        fx.Enrol(key, Ada, "full");
        var reply = await fx.AnswerAsync(fx.Signed(key, "board.move", """{"card":7,"lane":"done"}""", Ada, "full"));
        Assert.Null(reply["error"]);
        Assert.Equal("board.move", reply["result"]!["echo"]!.GetValue<string>());
        var (method, p) = Assert.Single(fx.Calls);
        Assert.Equal("board.move", method);
        Assert.Equal(7, p!["card"]!.GetValue<int>());
        Assert.Equal("done", p["lane"]!.GetValue<string>());
    }

    [Fact]
    public async Task AChangedMethod_IsABadSignature()
    {
        await using var fx = new Fixture();
        using var key = new DeviceKey();
        fx.Enrol(key, Ada, "full");
        var call = fx.Signed(key, "board.list", "{}", Ada, "full");
        call["method"] = "teams.delete";
        await fx.AssertRefusedAsync(call, DeviceKeys.BadSignature);
    }

    [Fact]
    public async Task AChangedP_IsABadSignature()
    {
        await using var fx = new Fixture();
        using var key = new DeviceKey();
        fx.Enrol(key, Ada, "full");
        var call = fx.Signed(key, "board.move", """{"card":7,"lane":"done"}""", Ada, "full");
        call["sig"]!["p"] = """{"card":8,"lane":"done"}""";
        await fx.AssertRefusedAsync(call, DeviceKeys.BadSignature);
    }

    [Fact]
    public async Task OuterParamsTheCloudAdds_AreIgnored()
    {
        await using var fx = new Fixture();
        using var key = new DeviceKey();
        fx.Enrol(key, Ada, "full");
        var call = fx.Signed(key, "board.move", """{"card":7}""", Ada, "full");
        call["params"] = new JsonObject { ["card"] = 99, ["extra"] = "cloud" };
        var reply = await fx.AnswerAsync(call);
        Assert.Null(reply["error"]);
        var (_, p) = Assert.Single(fx.Calls);
        Assert.Equal("""{"card":7}""", p!.ToJsonString());
    }

    [Fact]
    public async Task TheSameCallAgain_IsAReplay()
    {
        await using var fx = new Fixture();
        using var key = new DeviceKey();
        fx.Enrol(key, Ada, "full");
        var call = fx.Signed(key, "board.list", "{}", Ada, "full");
        Assert.Null((await fx.AnswerAsync((JsonObject)call.DeepClone()))["error"]);
        await fx.AssertRefusedAsync(call, DeviceKeys.Replay);
        Assert.Single(fx.Calls);
    }

    [Theory]
    [InlineData(-61)]
    [InlineData(61)]
    public async Task ATimeMoreThanAMinuteOff_IsStale(int seconds)
    {
        await using var fx = new Fixture();
        using var key = new DeviceKey();
        fx.Enrol(key, Ada, "full");
        var ts = fx.Clock.GetUtcNow().AddSeconds(seconds).ToUnixTimeMilliseconds();
        // Inside the minute it passes.
        Assert.Null((await fx.AnswerAsync(fx.Signed(key, "board.list", "{}", Ada, "full", ts: fx.Clock.GetUtcNow().AddSeconds(Math.Sign(seconds) * 59).ToUnixTimeMilliseconds())))["error"]);
        await fx.AssertRefusedAsync(fx.Signed(key, "board.list", "{}", Ada, "full", ts: ts), DeviceKeys.Stale);
    }

    [Fact]
    public async Task AKeyNeverEnrolled_IsUnknown()
    {
        await using var fx = new Fixture();
        using var key = new DeviceKey();
        await fx.AssertRefusedAsync(fx.Signed(key, "board.list", "{}", Ada, "full"), DeviceKeys.UnknownKey);
    }

    [Fact]
    public async Task ARemovedKey_IsUnknown()
    {
        await using var fx = new Fixture();
        using var key = new DeviceKey();
        fx.Enrol(key, Ada, "full");
        Assert.Null((await fx.AnswerAsync(fx.Signed(key, "board.list", "{}", Ada, "full")))["error"]);
        await fx.Window("link.removeDevice", new JsonObject { ["kid"] = key.Kid });
        await fx.AssertRefusedAsync(fx.Signed(key, "board.list", "{}", Ada, "full"), DeviceKeys.UnknownKey);
    }

    [Fact]
    public async Task ACallSignedForAnotherComputer_IsABadSignature()
    {
        await using var fx = new Fixture();
        using var key = new DeviceKey();
        fx.Enrol(key, Ada, "full");
        await fx.AssertRefusedAsync(fx.Signed(key, "board.list", "{}", Ada, "full", instance: "computer-b"), DeviceKeys.BadSignature);
    }

    [Fact]
    public async Task AnotherPersonsKey_IsRefused()
    {
        await using var fx = new Fixture();
        using var key = new DeviceKey();
        fx.Enrol(key, Ada, "full");
        await fx.AssertRefusedAsync(fx.Signed(key, "board.list", "{}", Bo, "full"), DeviceKeys.AnotherPersonsKey);
    }

    [Fact]
    public async Task TheCloudSayingFull_ForAPersonRecordedRead_RunsAsRead()
    {
        await using var fx = new Fixture();
        using var key = new DeviceKey();
        fx.Enrol(key, Ada, "read");
        var change = await fx.AnswerAsync(fx.Signed(key, "board.move", """{"card":7}""", Ada, "full"));
        Assert.Equal("remote_refused", change["error"]!["code"]!.GetValue<string>());
        Assert.Equal(Visitor, change["error"]!["message"]!.GetValue<string>());
        Assert.Empty(fx.Calls);
        var info = await fx.AnswerAsync(fx.Signed(key, "core.getInfo", "{}", Ada, "full"));
        Assert.Equal("read", info["result"]!["remoteAccess"]!.GetValue<string>());
    }

    [Fact]
    public async Task TheCloudCanLowerAPerson_NeverRaise()
    {
        await using var fx = new Fixture();
        using var key = new DeviceKey();
        fx.Enrol(key, Ada, "full");
        var change = await fx.AnswerAsync(fx.Signed(key, "board.move", "{}", Ada, "read"));
        Assert.Equal(Visitor, change["error"]!["message"]!.GetValue<string>());
    }

    [Fact]
    public async Task AWindowChangeOfAPersonsAccess_AppliesToTheNextCall()
    {
        await using var fx = new Fixture();
        using var key = new DeviceKey();
        fx.Enrol(key, Ada, "full");
        await fx.Window("link.setDeviceAccess", new JsonObject { ["user"] = Ada, ["access"] = "read" });
        var change = await fx.AnswerAsync(fx.Signed(key, "board.move", "{}", Ada, "full"));
        Assert.Equal(Visitor, change["error"]!["message"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("v", "2")]
    [InlineData("v", "\"1\"")]
    [InlineData("kid", "\"ABC\"")]
    [InlineData("nonce", "\"short\"")]
    [InlineData("ts", "\"1796270044821\"")]
    [InlineData("ts", "1.5")]
    [InlineData("p", "{}")]
    [InlineData("p", "\"[1,2]\"")]
    [InlineData("p", "\"not json\"")]
    [InlineData("s", "\"AAAA\"")]
    public async Task ASigOfTheWrongShape_IsMalformed(string field, string json)
    {
        await using var fx = new Fixture();
        using var key = new DeviceKey();
        fx.Enrol(key, Ada, "full");
        var call = fx.Signed(key, "board.list", "{}", Ada, "full");
        call["sig"]![field] = JsonNode.Parse(json);
        await fx.AssertRefusedAsync(call, DeviceKeys.Malformed);
    }

    [Fact]
    public async Task ASigThatIsNotAnObject_IsMalformed()
    {
        await using var fx = new Fixture();
        await fx.AssertRefusedAsync(fx.Call("board.list", null, Ada, "full", sig: "yes"), DeviceKeys.Malformed);
    }

    [Fact]
    public async Task TheRefusal_IsAudited_WithItsMessage()
    {
        await using var fx = new Fixture();
        using var key = new DeviceKey();
        await fx.AssertRefusedAsync(fx.Signed(key, "board.move", "{}", Ada, "full"), DeviceKeys.UnknownKey);
        var line = Assert.Single(File.ReadAllLines(fx.Link.AuditFile));
        Assert.EndsWith("\tboard.move\trefused: This call's signature was refused (unknown key).", line);
    }

    // ---------- unsigned calls, by mode ----------

    [Fact]
    public async Task Unsigned_WithSigningOff_RunsAsBefore_AndIsNotLogged()
    {
        await using var fx = new Fixture();
        await fx.Window("link.setSigning", new JsonObject { ["mode"] = "off" });
        var reply = await fx.AnswerAsync(fx.Call("board.move", new JsonObject { ["card"] = 1 }, Ada, "full"));
        Assert.Null(reply["error"]);
        Assert.Empty(fx.Warned);
    }

    [Fact]
    public async Task ASig_WithSigningOff_IsIgnored()
    {
        await using var fx = new Fixture();
        await fx.Window("link.setSigning", new JsonObject { ["mode"] = "off" });
        using var key = new DeviceKey();
        var call = fx.Signed(key, "board.move", """{"card":7}""", Ada, "full");
        call["params"] = new JsonObject { ["card"] = 1 };
        Assert.Null((await fx.AnswerAsync(call))["error"]);
        Assert.Equal(1, Assert.Single(fx.Calls).Params!["card"]!.GetValue<int>());
    }

    [Fact]
    public async Task Unsigned_InWarnMode_Runs_AndIsLoggedOncePerUserAndMethodInTenMinutes()
    {
        await using var fx = new Fixture();
        Assert.Equal("warn", fx.Link.Devices.Signing);
        var secret = new JsonObject { ["text"] = "hunter2-secret" };
        Assert.Null((await fx.AnswerAsync(fx.Call("board.move", secret, Ada, "full")))["error"]);
        Assert.Null((await fx.AnswerAsync(fx.Call("board.move", (JsonObject)secret.DeepClone(), Ada, "full")))["error"]);
        Assert.Null((await fx.AnswerAsync(fx.Call("board.move", null, Bo, "full")))["error"]);
        Assert.Equal(3, fx.Calls.Count);
        Assert.Equal(new[] { $"Cloud Link: unsigned call board.move from {Ada}", $"Cloud Link: unsigned call board.move from {Bo}" }, fx.Warned);
        Assert.DoesNotContain(fx.Warned, l => l.Contains("hunter2", StringComparison.Ordinal));

        fx.Clock.Advance(DeviceKeys.WarnEvery);
        await fx.AnswerAsync(fx.Call("board.move", null, Ada, "full"));
        Assert.Equal($"Cloud Link: unsigned call board.move from {Ada} (1 more not written in the last 10 minutes)", fx.Warned[^1]);
    }

    [Fact]
    public async Task Unsigned_InRequiredMode_IsRefused_AndNothingRuns()
    {
        await using var fx = new Fixture();
        await fx.Window("link.setSigning", new JsonObject { ["mode"] = "required" });
        var reply = await fx.AnswerAsync(fx.Call("board.list", null, Ada, "full"));
        Assert.Equal("remote_unsigned", reply["error"]!["code"]!.GetValue<string>());
        Assert.Equal("This device is not enrolled on this computer. Enrol it in the remote view, then approve it in the Yawble window on the computer.",
            reply["error"]!["message"]!.GetValue<string>());
        Assert.Empty(fx.Calls);
    }

    [Fact]
    public async Task InRequiredMode_EnrolmentAndTheSitesOwnReads_RunUnsigned()
    {
        await using var fx = new Fixture();
        await fx.Window("link.setSigning", new JsonObject { ["mode"] = "required" });
        using var key = new DeviceKey();
        var enrol = await fx.AnswerAsync(fx.Call("device.enroll", key.EnrollParams("Laptop"), Ada, "full"));
        Assert.Equal("pending", enrol["result"]!["state"]!.GetValue<string>());
        var status = await fx.AnswerAsync(fx.Call("device.status", new JsonObject { ["kid"] = key.Kid }, Ada, "read"));
        Assert.Equal("pending", status["result"]!["state"]!.GetValue<string>());

        // The site's reads run as they did, stats.workSeries too.
        foreach (var m in new[] { "org.summary", "org.summary.watch", "org.summary.unwatch", "logs.tail", "logs.untail", "stats.workSeries" })
            Assert.Null((await fx.AnswerAsync(fx.Call(m, null, "org dashboard", "read", session: CloudLink.HubSession)))["error"]);
        // With every parameter it takes for teams that two computers hold.
        var shared = JsonNode.Parse("""{"from":"2026-11-01","to":"2026-11-30","teams":true,"rows":["0193a000-0000-7000-8000-000000000001"],"except":{"0193a000-0000-7000-8000-000000000001":{"runs":["abcdefghijklmnop"]}}}""")!.AsObject();
        Assert.Null((await fx.AnswerAsync(fx.Call("stats.workSeries", shared, "org dashboard", "read", session: CloudLink.HubSession)))["error"]);

        // Only with read access, only those methods, only in the site's own session.
        Assert.Equal("remote_unsigned", Code(await fx.AnswerAsync(fx.Call("org.summary", null, "org dashboard", "full", session: CloudLink.HubSession))));
        Assert.Equal("remote_unsigned", Code(await fx.AnswerAsync(fx.Call("board.list", null, "org dashboard", "read", session: CloudLink.HubSession))));
        Assert.Equal("remote_unsigned", Code(await fx.AnswerAsync(fx.Call("org.summary", null, Ada, "read", session: "viewer-1"))));
        static string? Code(JsonObject reply) => reply["error"]?["code"]?.GetValue<string>();
    }

    [Fact]
    public async Task InRequiredMode_TheHubsLiveLogs_RunUnsigned_ButAWriteFromTheHubIsRefused()
    {
        // The org dashboard's live logs: logs.tail and logs.untail from "org-hub" with read access.
        await using var fx = new Fixture();
        await fx.Window("link.setSigning", new JsonObject { ["mode"] = "required" });
        Assert.Equal(new[] { "org.summary", "org.summary.watch", "org.summary.unwatch", "logs.tail", "logs.untail", "stats.workSeries" }.Order(),
            DeviceKeys.SiteReads.Order());
        Assert.Equal("org-hub", CloudLink.HubSession);

        foreach (var m in new[] { "logs.tail", "logs.untail" })
        {
            var reply = await fx.AnswerAsync(fx.Call(m, null, "org dashboard", "read", session: CloudLink.HubSession));
            Assert.Null(reply["error"]);
        }
        Assert.Equal(new[] { "logs.tail", "logs.untail" }, fx.Calls.Select(c => c.Method));

        // Any other method from the hub's session is an unsigned call like any other: refused, and nothing runs.
        var write = await fx.AnswerAsync(fx.Call("board.move", null, "org dashboard", "read", session: CloudLink.HubSession));
        Assert.Equal("remote_unsigned", write["error"]!["code"]!.GetValue<string>());
        Assert.Equal(2, fx.Calls.Count);
    }

    [Fact]
    public async Task InRequiredMode_ASignedCall_Runs()
    {
        await using var fx = new Fixture();
        using var key = new DeviceKey();
        fx.Enrol(key, Ada, "full");
        await fx.Window("link.setSigning", new JsonObject { ["mode"] = "required" });
        Assert.Null((await fx.AnswerAsync(fx.Signed(key, "board.move", "{}", Ada, "full")))["error"]);
    }

    // ---------- enrolment ----------

    [Fact]
    public async Task Enrolling_MakesAPendingRequest_ThatOnlyTheWindowApproves()
    {
        await using var fx = new Fixture();
        var pushed = new List<string>();
        using var sub = fx.Events.Subscribe(m => { if (m["event"]?.GetValue<string>() is { } e) lock (pushed) pushed.Add(e); return Task.CompletedTask; });
        using var key = new DeviceKey();
        var enrol = await fx.AnswerAsync(fx.Call("device.enroll", key.EnrollParams("  Ada's laptop  "), Ada, "read"));
        Assert.Null(enrol["error"]);
        Assert.Equal(key.Kid, enrol["result"]!["kid"]!.GetValue<string>());
        Assert.Matches("^[0-9A-F]{4}-[0-9A-F]{4}-[0-9A-F]{4}-[0-9A-F]{4}$", enrol["result"]!["fingerprint"]!.GetValue<string>());
        Assert.Equal(key.Kid[..4].ToUpperInvariant(), enrol["result"]!["fingerprint"]!.GetValue<string>()[..4]);
        Assert.Equal("pending", enrol["result"]!["state"]!.GetValue<string>());

        var devices = fx.Link.Devices.ToJson();
        var pending = Assert.Single(devices["pending"]!.AsArray())!;
        Assert.Equal("Ada's laptop", pending["name"]!.GetValue<string>());
        Assert.Equal(Ada, pending["user"]!.GetValue<string>());
        Assert.Equal("read", pending["cloudAccess"]!.GetValue<string>());
        // The window hears of it (the push is delivered on the subscriber's own queue).
        for (var i = 0; i < 100 && !Pushed(); i++) await Task.Delay(20, Ct);
        Assert.True(Pushed(), "link.devicesChanged was not pushed to the window");
        bool Pushed() { lock (pushed) return pushed.Contains(DeviceKeys.ChangedEvent); }

        // A pending key signs nothing yet.
        await fx.AssertRefusedAsync(fx.Signed(key, "board.list", "{}", Ada, "full"), DeviceKeys.UnknownKey);

        // The cloud cannot approve it, for any viewer.
        foreach (var access in new[] { "full", "read" })
        {
            var fromCloud = await fx.AnswerAsync(fx.Call("link.approveDevice", new JsonObject { ["kid"] = key.Kid, ["access"] = "full" }, Ada, access));
            Assert.Equal("remote_refused", fromCloud["error"]!["code"]!.GetValue<string>());
            Assert.Equal(access == "full" ? RemoteAccess.LinkLocalOnly : Visitor, fromCloud["error"]!["message"]!.GetValue<string>());
        }
        // Nor can the Concierge or an agent through the dispatcher.
        var dispatcher = fx.Dispatcher();
        var concierge = await Assert.ThrowsAsync<RpcException>(() =>
            dispatcher.DispatchAsAsync(new Actor(Actor.Concierge, "person"), "link.approveDevice", new JsonObject { ["kid"] = key.Kid, ["access"] = "full" }, Ct));
        Assert.Equal("person_only", concierge.Code);
        Assert.Equal("pending", (await fx.AnswerAsync(fx.Call("device.status", new JsonObject { ["kid"] = key.Kid }, Ada, "full")))["result"]!["state"]!.GetValue<string>());

        // The window approves it.
        var approved = await fx.Window("link.approveDevice", new JsonObject { ["kid"] = key.Kid, ["access"] = "full" });
        Assert.Empty(approved["pending"]!.AsArray());
        var person = Assert.Single(approved["people"]!.AsArray())!;
        Assert.Equal(Ada, person["user"]!.GetValue<string>());
        Assert.Equal("full", person["access"]!.GetValue<string>());
        Assert.Equal(key.Kid, person["devices"]![0]!["kid"]!.GetValue<string>());
        Assert.Equal("enrolled", (await fx.AnswerAsync(fx.Call("device.status", new JsonObject { ["kid"] = key.Kid }, Ada, "full")))["result"]!["state"]!.GetValue<string>());
        // Another person asking about it hears nothing.
        Assert.Equal("unknown", (await fx.AnswerAsync(fx.Call("device.status", new JsonObject { ["kid"] = key.Kid }, Bo, "full")))["result"]!["state"]!.GetValue<string>());
        Assert.Null((await fx.AnswerAsync(fx.Signed(key, "board.list", "{}", Ada, "full")))["error"]);

        // Kept in cloud-link-devices.json; a new link reads it back.
        Assert.True(File.Exists(Path.Combine(fx.Dir, DeviceKeys.FileName)));
        var again = new DeviceKeys(fx.Dir);
        Assert.Equal(key.Kid, again.ToJson()["people"]![0]!["devices"]![0]!["kid"]!.GetValue<string>());
    }

    [Fact]
    public async Task ADeniedRequest_SaysDenied_ToItsOwnUser()
    {
        await using var fx = new Fixture();
        using var key = new DeviceKey();
        await fx.AnswerAsync(fx.Call("device.enroll", key.EnrollParams("Phone"), Ada, "full"));
        await fx.Window("link.denyDevice", new JsonObject { ["kid"] = key.Kid });
        Assert.Equal("denied", (await fx.AnswerAsync(fx.Call("device.status", new JsonObject { ["kid"] = key.Kid }, Ada, "full")))["result"]!["state"]!.GetValue<string>());
        Assert.Equal("unknown", (await fx.AnswerAsync(fx.Call("device.status", new JsonObject { ["kid"] = key.Kid }, Bo, "full")))["result"]!["state"]!.GetValue<string>());
        fx.Clock.Advance(DeviceKeys.DeniedFor + TimeSpan.FromSeconds(1));
        Assert.Equal("unknown", (await fx.AnswerAsync(fx.Call("device.status", new JsonObject { ["kid"] = key.Kid }, Ada, "full")))["result"]!["state"]!.GetValue<string>());
    }

    // ---------- denied browsers: when to ask again, and allowing one after all ----------

    [Fact]
    public async Task ADeniedAnswer_SaysWhenItWasDenied_AndWhenToAskAgain_ThenANewRequestIsPending()
    {
        await using var fx = new Fixture();
        using var key = new DeviceKey();
        var start = fx.Clock.GetUtcNow();
        var first = (await fx.AnswerAsync(fx.Call("device.enroll", key.EnrollParams("Phone"), Ada, "full")))["result"]!;
        Assert.Null(first["deniedAt"]);
        Assert.Null(first["retryAt"]);
        Assert.Null((await fx.AnswerAsync(fx.Call("device.status", new JsonObject { ["kid"] = key.Kid }, Ada, "full")))["result"]!["deniedAt"]);
        fx.Clock.Advance(TimeSpan.FromSeconds(30));
        await fx.Window("link.denyDevice", new JsonObject { ["kid"] = key.Kid });
        var deniedAt = start + TimeSpan.FromSeconds(30);
        var retryAt = deniedAt + TimeSpan.FromMinutes(10);
        fx.Clock.Advance(TimeSpan.FromMinutes(3));

        var status = (await fx.AnswerAsync(fx.Call("device.status", new JsonObject { ["kid"] = key.Kid }, Ada, "full")))["result"]!;
        Assert.Equal("denied", status["state"]!.GetValue<string>());
        Assert.Equal(deniedAt, status["deniedAt"]!.GetValue<DateTimeOffset>());
        Assert.Equal(retryAt, status["retryAt"]!.GetValue<DateTimeOffset>());
        Assert.Equal(TimeSpan.Zero, status["retryAt"]!.GetValue<DateTimeOffset>().Offset);
        var enrol = (await fx.AnswerAsync(fx.Call("device.enroll", key.EnrollParams("Phone"), Ada, "full")))["result"]!;
        Assert.Equal("denied", enrol["state"]!.GetValue<string>());
        Assert.Equal(deniedAt, enrol["deniedAt"]!.GetValue<DateTimeOffset>());
        Assert.Equal(retryAt, enrol["retryAt"]!.GetValue<DateTimeOffset>());
        Assert.Empty(fx.Link.Devices.ToJson()["pending"]!.AsArray());
        // Another person hears nothing of it.
        var other = (await fx.AnswerAsync(fx.Call("device.status", new JsonObject { ["kid"] = key.Kid }, Bo, "full")))["result"]!;
        Assert.Equal("unknown", other["state"]!.GetValue<string>());
        Assert.Null(other["retryAt"]);

        // Exactly at retryAt it is still denied; past it, unknown, and enrolling makes a new pending request.
        fx.Clock.Advance(retryAt - fx.Clock.GetUtcNow());
        Assert.Equal("denied", (await fx.AnswerAsync(fx.Call("device.status", new JsonObject { ["kid"] = key.Kid }, Ada, "full")))["result"]!["state"]!.GetValue<string>());
        fx.Clock.Advance(TimeSpan.FromSeconds(1));
        var after = (await fx.AnswerAsync(fx.Call("device.status", new JsonObject { ["kid"] = key.Kid }, Ada, "full")))["result"]!;
        Assert.Equal("unknown", after["state"]!.GetValue<string>());
        Assert.Null(after["deniedAt"]);
        Assert.Empty(fx.Link.Devices.ToJson()["denied"]!.AsArray());
        var again = (await fx.AnswerAsync(fx.Call("device.enroll", key.EnrollParams("Phone"), Ada, "full")))["result"]!;
        Assert.Equal("pending", again["state"]!.GetValue<string>());
        Assert.Null(again["retryAt"]);
        Assert.Single(fx.Link.Devices.ToJson()["pending"]!.AsArray());
    }

    [Theory]
    [InlineData("off")]
    [InlineData("warn")]
    [InlineData("required")]
    public async Task DeviceStatus_SaysTheSigningMode_OnEveryAnswer(string mode)
    {
        await using var fx = new Fixture();
        await fx.Window("link.setSigning", new JsonObject { ["mode"] = mode });
        using var enrolled = new DeviceKey();
        using var pending = new DeviceKey();
        using var denied = new DeviceKey();
        using var unknown = new DeviceKey();
        fx.Enrol(enrolled, Ada, "full");
        fx.Link.Devices.Enroll(Ada, "full", pending.EnrollParams("p"));
        fx.Link.Devices.Enroll(Ada, "full", denied.EnrollParams("d"));
        await fx.Window("link.denyDevice", new JsonObject { ["kid"] = denied.Kid });
        foreach (var (key, state) in new[] { (enrolled, "enrolled"), (pending, "pending"), (denied, "denied"), (unknown, "unknown") })
        {
            var r = (await fx.AnswerAsync(fx.Call("device.status", new JsonObject { ["kid"] = key.Kid }, Ada, "read")))["result"]!;
            Assert.Equal(state, r["state"]!.GetValue<string>());
            Assert.Equal(mode, r["signing"]!.GetValue<string>());
            Assert.Equal(fx.Link.Devices.ToJson()["signing"]!.GetValue<string>(), r["signing"]!.GetValue<string>());
        }
    }

    [Fact]
    public async Task TheDevicesAnswer_ListsTheDeniedRequests_OldestFirst_ForTenMinutes()
    {
        await using var fx = new Fixture();
        using var a = new DeviceKey();
        using var b = new DeviceKey();
        var start = fx.Clock.GetUtcNow();
        fx.Link.Devices.Enroll(Ada, "read", a.EnrollParams("Ada's phone"));
        fx.Link.Devices.Enroll(Bo, "full", b.EnrollParams("Bo's laptop"));
        await fx.Window("link.denyDevice", new JsonObject { ["kid"] = a.Kid });
        fx.Clock.Advance(TimeSpan.FromMinutes(2));
        var devices = await fx.Window("link.denyDevice", new JsonObject { ["kid"] = b.Kid });

        var denied = devices["denied"]!.AsArray();
        Assert.Equal(2, denied.Count);
        Assert.Equal(a.Kid, denied[0]!["kid"]!.GetValue<string>());
        Assert.Equal(DeviceKeys.Fingerprint(a.Kid), denied[0]!["fingerprint"]!.GetValue<string>());
        Assert.Equal("Ada's phone", denied[0]!["name"]!.GetValue<string>());
        Assert.Equal(Ada, denied[0]!["user"]!.GetValue<string>());
        Assert.Equal("read", denied[0]!["cloudAccess"]!.GetValue<string>());
        Assert.Equal(start, denied[0]!["deniedAt"]!.GetValue<DateTimeOffset>());
        Assert.Equal(start + DeviceKeys.DeniedFor, denied[0]!["retryAt"]!.GetValue<DateTimeOffset>());
        Assert.Equal(b.Kid, denied[1]!["kid"]!.GetValue<string>());
        Assert.Equal("full", denied[1]!["cloudAccess"]!.GetValue<string>());
        Assert.Null(denied[0]!["publicKey"]);

        fx.Clock.Advance(TimeSpan.FromMinutes(8) + TimeSpan.FromSeconds(1));
        Assert.Equal(b.Kid, Assert.Single((await fx.Window("link.devices", new JsonObject()))["denied"]!.AsArray())!["kid"]!.GetValue<string>());
        fx.Clock.Advance(TimeSpan.FromMinutes(2));
        Assert.Empty((await fx.Window("link.devices", new JsonObject()))["denied"]!.AsArray());
    }

    [Fact]
    public async Task AllowingADeniedBrowser_EnrolsIt_AndItsStatusReadsEnrolled()
    {
        await using var fx = new Fixture();
        using var key = new DeviceKey();
        await fx.AnswerAsync(fx.Call("device.enroll", key.EnrollParams("Ada's laptop"), Ada, "full"));
        await fx.Window("link.denyDevice", new JsonObject { ["kid"] = key.Kid });
        await fx.AssertRefusedAsync(fx.Signed(key, "board.list", "{}", Ada, "full"), DeviceKeys.UnknownKey);
        fx.Clock.Advance(TimeSpan.FromMinutes(4));

        var answer = await fx.Window(DeviceKeys.AllowDeniedMethod, new JsonObject { ["kid"] = key.Kid, ["access"] = "full" });
        Assert.Empty(answer["denied"]!.AsArray());
        Assert.Empty(answer["pending"]!.AsArray());
        var person = Assert.Single(answer["people"]!.AsArray())!;
        Assert.Equal(Ada, person["user"]!.GetValue<string>());
        Assert.Equal("full", person["access"]!.GetValue<string>());
        var device = Assert.Single(person["devices"]!.AsArray())!;
        Assert.Equal(key.Kid, device["kid"]!.GetValue<string>());
        Assert.Equal("Ada's laptop", device["name"]!.GetValue<string>());

        var status = (await fx.AnswerAsync(fx.Call("device.status", new JsonObject { ["kid"] = key.Kid }, Ada, "full")))["result"]!;
        Assert.Equal("enrolled", status["state"]!.GetValue<string>());
        Assert.Null(status["retryAt"]);
        Assert.Null((await fx.AnswerAsync(fx.Signed(key, "board.list", "{}", Ada, "full")))["error"]);
        // Saved: a new link reads it back.
        Assert.Equal(key.Kid, new DeviceKeys(fx.Dir).ToJson()["people"]![0]!["devices"]![0]!["kid"]!.GetValue<string>());
        // The audit log says so, never the key itself.
        var audit = File.ReadAllText(fx.Link.AuditFile);
        Assert.Contains($"\t{Ada}\t{DeviceKeys.AllowDeniedMethod}\tallowed the denied browser {DeviceKeys.Fingerprint(key.Kid)} with full access", audit);
        Assert.DoesNotContain(key.PublicKey, audit);
        // Once allowed it is no longer denied: a second allow is not_found.
        var twice = await Assert.ThrowsAsync<RpcException>(() => fx.Window(DeviceKeys.AllowDeniedMethod, new JsonObject { ["kid"] = key.Kid, ["access"] = "full" }));
        Assert.Equal("not_found", twice.Code);
    }

    [Theory]
    [InlineData("read", "full", "read")]
    [InlineData("read", "read", "read")]
    [InlineData("full", "read", "read")]
    [InlineData("full", "full", "full")]
    public async Task AllowingADeniedBrowser_NeverGivesMoreThanItsCloudAccess(string cloudAccess, string asked, string given)
    {
        await using var fx = new Fixture();
        using var key = new DeviceKey();
        await fx.AnswerAsync(fx.Call("device.enroll", key.EnrollParams("Phone"), Ada, cloudAccess));
        await fx.Window("link.denyDevice", new JsonObject { ["kid"] = key.Kid });
        var answer = await fx.Window(DeviceKeys.AllowDeniedMethod, new JsonObject { ["kid"] = key.Kid, ["access"] = asked });
        Assert.Equal(given, Assert.Single(answer["people"]!.AsArray())!["access"]!.GetValue<string>());
    }

    [Fact]
    public async Task AllowingADeniedBrowser_IsTheWindowsAlone()
    {
        await using var fx = new Fixture();
        using var key = new DeviceKey();
        await fx.AnswerAsync(fx.Call("device.enroll", key.EnrollParams("Phone"), Ada, "full"));
        await fx.Window("link.denyDevice", new JsonObject { ["kid"] = key.Kid });
        var p = new JsonObject { ["kid"] = key.Kid, ["access"] = "full" };

        // The site, for any viewer, in its own session too.
        foreach (var access in new[] { "full", "read" })
        {
            var fromCloud = await fx.AnswerAsync(fx.Call(DeviceKeys.AllowDeniedMethod, (JsonObject)p.DeepClone(), Ada, access));
            Assert.Equal("remote_refused", fromCloud["error"]!["code"]!.GetValue<string>());
            Assert.Equal(access == "full" ? RemoteAccess.LinkLocalOnly : Visitor, fromCloud["error"]!["message"]!.GetValue<string>());
        }
        Assert.Equal("remote_refused", (await fx.AnswerAsync(fx.Call(DeviceKeys.AllowDeniedMethod, (JsonObject)p.DeepClone(), "org dashboard", "read", session: CloudLink.HubSession)))["error"]!["code"]!.GetValue<string>());
        Assert.Equal(RemoteAccess.LinkLocalOnly, RemoteAccess.Refusal(DeviceKeys.AllowDeniedMethod, p, RemoteAccess.Full));

        // The Concierge, a companion, an agent and a cloud viewer through the dispatcher.
        var dispatcher = fx.Dispatcher();
        foreach (var actor in new[] { new Actor(Actor.Concierge, "person"), Actor.ExternalClient("companion-1"), new Actor(Actor.Agent, "DeveloperX"), Actor.CloudViewer(Ada) })
        {
            var refused = await Assert.ThrowsAsync<RpcException>(() => dispatcher.DispatchAsAsync(actor, DeviceKeys.AllowDeniedMethod, (JsonObject)p.DeepClone(), Ct));
            Assert.Equal("person_only", refused.Code);
        }

        // Nothing changed: still denied, nobody enrolled.
        var devices = fx.Link.Devices.ToJson();
        Assert.Single(devices["denied"]!.AsArray());
        Assert.Empty(devices["people"]!.AsArray());
        Assert.Equal("denied", (await fx.AnswerAsync(fx.Call("device.status", new JsonObject { ["kid"] = key.Kid }, Ada, "full")))["result"]!["state"]!.GetValue<string>());
        Assert.False(File.Exists(fx.Link.AuditFile) && File.ReadAllText(fx.Link.AuditFile).Contains("allowed the denied browser", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AllowingADeniedBrowser_AfterItsTenMinutes_OrAnUnknownKid_IsNotFound()
    {
        await using var fx = new Fixture();
        using var key = new DeviceKey();
        using var never = new DeviceKey();
        await fx.AnswerAsync(fx.Call("device.enroll", key.EnrollParams("Phone"), Ada, "full"));
        await fx.Window("link.denyDevice", new JsonObject { ["kid"] = key.Kid });
        Assert.Equal("not_found", (await Assert.ThrowsAsync<RpcException>(() =>
            fx.Window(DeviceKeys.AllowDeniedMethod, new JsonObject { ["kid"] = never.Kid, ["access"] = "full" }))).Code);
        // A pending (not denied) key is not allowed this way either.
        await fx.AnswerAsync(fx.Call("device.enroll", never.EnrollParams("Tablet"), Ada, "full"));
        Assert.Equal("not_found", (await Assert.ThrowsAsync<RpcException>(() =>
            fx.Window(DeviceKeys.AllowDeniedMethod, new JsonObject { ["kid"] = never.Kid, ["access"] = "full" }))).Code);

        fx.Clock.Advance(DeviceKeys.DeniedFor + TimeSpan.FromSeconds(1));
        Assert.Equal("not_found", (await Assert.ThrowsAsync<RpcException>(() =>
            fx.Window(DeviceKeys.AllowDeniedMethod, new JsonObject { ["kid"] = key.Kid, ["access"] = "full" }))).Code);
        Assert.Empty(fx.Link.Devices.ToJson()["people"]!.AsArray());
    }

    [Theory]
    [InlineData(null, "full")]
    [InlineData("not-a-kid", "full")]
    [InlineData("KID", "full")]
    [InlineData("ok", null)]
    [InlineData("ok", "admin")]
    [InlineData("ok", "FULL")]
    public async Task AllowingADeniedBrowser_NeedsAKidAndAnAccess(string? kid, string? access)
    {
        await using var fx = new Fixture();
        using var key = new DeviceKey();
        await fx.AnswerAsync(fx.Call("device.enroll", key.EnrollParams("Phone"), Ada, "full"));
        await fx.Window("link.denyDevice", new JsonObject { ["kid"] = key.Kid });
        var p = new JsonObject
        {
            ["kid"] = kid switch { "ok" => key.Kid, "KID" => key.Kid.ToUpperInvariant(), _ => kid },
            ["access"] = access,
        };
        Assert.Equal("bad_params", (await Assert.ThrowsAsync<RpcException>(() => fx.Window(DeviceKeys.AllowDeniedMethod, p))).Code);
        Assert.Single(fx.Link.Devices.ToJson()["denied"]!.AsArray());
    }

    [Fact]
    public async Task AllowingADeniedBrowser_EnrolledMeanwhileForSomeoneElse_IsRefused_AndNothingChanges()
    {
        await using var fx = new Fixture();
        using var key = new DeviceKey();
        // Ada's request is denied; the same key then comes from Bo and the window approves Bo's.
        await fx.AnswerAsync(fx.Call("device.enroll", key.EnrollParams("Ada's"), Ada, "full"));
        await fx.Window("link.denyDevice", new JsonObject { ["kid"] = key.Kid });
        await fx.AnswerAsync(fx.Call("device.enroll", key.EnrollParams("Bo's"), Bo, "full"));
        await fx.Window("link.approveDevice", new JsonObject { ["kid"] = key.Kid, ["access"] = "read" });
        var before = fx.Link.Devices.ToJson().ToJsonString();

        var refused = await Assert.ThrowsAsync<RpcException>(() => fx.Window(DeviceKeys.AllowDeniedMethod, new JsonObject { ["kid"] = key.Kid, ["access"] = "full" }));
        Assert.Equal("bad_params", refused.Code);
        Assert.Equal(before, fx.Link.Devices.ToJson().ToJsonString());
        var bo = Assert.Single(fx.Link.Devices.ToJson()["people"]!.AsArray())!;
        Assert.Equal(Bo, bo["user"]!.GetValue<string>());
        Assert.Equal("read", bo["access"]!.GetValue<string>());
        Assert.Equal("denied", (await fx.AnswerAsync(fx.Call("device.status", new JsonObject { ["kid"] = key.Kid }, Ada, "full")))["result"]!["state"]!.GetValue<string>());
    }

    [Fact]
    public async Task PendingRequests_AreLimited_AndExpire()
    {
        await using var fx = new Fixture();
        var keys = Enumerable.Range(0, 22).Select(_ => new DeviceKey()).ToList();
        try
        {
            for (var i = 0; i < 6; i++)
                Assert.Null((await fx.AnswerAsync(fx.Call("device.enroll", keys[i].EnrollParams($"d{i}"), Ada, "full")))["error"]);
            var seventh = await fx.AnswerAsync(fx.Call("device.enroll", keys[6].EnrollParams("d6"), Ada, "full"));
            Assert.Equal("too_many_requests", seventh["error"]!["code"]!.GetValue<string>());
            // The same key again keeps its first request.
            Assert.Equal("pending", (await fx.AnswerAsync(fx.Call("device.enroll", keys[0].EnrollParams("renamed"), Ada, "full")))["result"]!["state"]!.GetValue<string>());
            Assert.Contains(fx.Link.Devices.ToJson()["pending"]!.AsArray(), p => p!["name"]!.GetValue<string>() == "d0");

            // 20 in all.
            for (var i = 6; i < 20; i++)
                Assert.Null((await fx.AnswerAsync(fx.Call("device.enroll", keys[i].EnrollParams($"d{i}"), $"user{i}@example.com", "full")))["error"]);
            Assert.Equal("too_many_requests", (await fx.AnswerAsync(fx.Call("device.enroll", keys[20].EnrollParams("d20"), "user20@example.com", "full")))["error"]!["code"]!.GetValue<string>());

            fx.Clock.Advance(DeviceKeys.PendingFor + TimeSpan.FromSeconds(1));
            Assert.Empty(fx.Link.Devices.ToJson()["pending"]!.AsArray());
            Assert.Null((await fx.AnswerAsync(fx.Call("device.enroll", keys[21].EnrollParams("d21"), Ada, "full")))["error"]);
        }
        finally
        {
            foreach (var k in keys) k.Dispose();
        }
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("   ", true)]
    [InlineData("a\u0007b", true)]
    [InlineData("x", false)]
    public async Task AnEnrolment_NeedsANameAndAP256Key(string name, bool refused)
    {
        await using var fx = new Fixture();
        using var key = new DeviceKey();
        var reply = await fx.AnswerAsync(fx.Call("device.enroll", key.EnrollParams(name), Ada, "full"));
        Assert.Equal(refused, reply["error"] is not null);
        if (refused) Assert.Equal("bad_params", reply["error"]!["code"]!.GetValue<string>());

        Assert.Equal("bad_params", (await fx.AnswerAsync(fx.Call("device.enroll", key.EnrollParams(new string('n', 61)), Ada, "full")))["error"]!["code"]!.GetValue<string>());
        using var p384 = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        var other = new JsonObject { ["deviceName"] = "x", ["publicKey"] = DeviceKeys.ToBase64Url(p384.ExportSubjectPublicKeyInfo()) };
        Assert.Equal("bad_params", (await fx.AnswerAsync(fx.Call("device.enroll", other, Ada, "full")))["error"]!["code"]!.GetValue<string>());
        var junk = new JsonObject { ["deviceName"] = "x", ["publicKey"] = "not-a-key" };
        Assert.Equal("bad_params", (await fx.AnswerAsync(fx.Call("device.enroll", junk, Ada, "full")))["error"]!["code"]!.GetValue<string>());
    }

    [Fact]
    public async Task TheSitesOwnSession_CannotEnrol()
    {
        await using var fx = new Fixture();
        using var key = new DeviceKey();
        var reply = await fx.AnswerAsync(fx.Call("device.enroll", key.EnrollParams("hub"), "org dashboard", "read", session: CloudLink.HubSession));
        Assert.Equal(CloudLink.DeviceRefusedForSite, reply["error"]!["message"]!.GetValue<string>());
        Assert.Empty(fx.Link.Devices.ToJson()["pending"]!.AsArray());
    }

    [Fact]
    public async Task Detaching_DeletesTheDevicesFile_AndForgetsTheKeys()
    {
        await using var fx = new Fixture();
        using var key = new DeviceKey();
        fx.Enrol(key, Ada, "full");
        var file = Path.Combine(fx.Dir, DeviceKeys.FileName);
        Assert.True(File.Exists(file));
        await fx.Link.ForgetAsync(Ct);
        Assert.False(File.Exists(file));
        Assert.Empty(fx.Link.Devices.ToJson()["people"]!.AsArray());
        Assert.Equal("warn", fx.Link.Devices.Signing);
    }

    [Fact]
    public void TheDevicesPush_StaysOnTheComputer()
    {
        Assert.False(CloudLink.Forwards(DeviceKeys.ChangedEvent));
        Assert.Null(CloudLink.PushMessage(new JsonObject { ["event"] = DeviceKeys.ChangedEvent, ["data"] = new JsonObject() }));
    }

    [Fact]
    public void TheSignedText_IsTheSixLines()
    {
        var text = System.Text.Encoding.UTF8.GetString(DeviceKeys.SignedText(Computer, "teams.list", "{}", "AAAAAAAAAAAAAAAAAAAAAA", 1796270044821));
        Assert.Equal("yawble-call/1\ncomputer-a\nteams.list\n44136fa355b3678a1146ad16f7e8649e94fb4fc21fe77e8310c060f61caaff8a\nAAAAAAAAAAAAAAAAAAAAAA\n1796270044821", text);
    }

    // ---------- the rig ----------

    /// <summary>A browser's device key, as WebCrypto makes one: ECDSA P-256, signing SHA-256 in IEEE P1363.</summary>
    private sealed class DeviceKey : IDisposable
    {
        private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        public byte[] Spki => _key.ExportSubjectPublicKeyInfo();
        public string PublicKey => DeviceKeys.ToBase64Url(Spki);
        public string Kid => DeviceKeys.KidOf(Spki);
        public JsonObject EnrollParams(string name) => new() { ["deviceName"] = name, ["publicKey"] = PublicKey };
        public byte[] Sign(byte[] data) => _key.SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        public void Dispose() => _key.Dispose();
    }

    private sealed class Fixture : IAsyncDisposable
    {
        public string Dir { get; } = Directory.CreateTempSubdirectory("yawble-signed-").FullName;
        public List<(string Method, JsonObject? Params)> Calls { get; } = [];
        public List<string> Warned { get; } = [];
        public AppEvents Events { get; } = new();
        public ManualClock Clock { get; } = new(DateTimeOffset.UtcNow);
        public CloudLink Link { get; }

        public Fixture()
        {
            File.WriteAllText(Path.Combine(Dir, "cloud-link.json"),
                JsonSerializer.Serialize(new LinkSettings("https://cloud.example.com/", Computer, "fake-secret", "Desk", "Org", "Group"), new JsonSerializerOptions(JsonSerializerDefaults.Web)));
            Link = new CloudLink(Dir, (method, p, _) =>
            {
                lock (Calls) Calls.Add((method, (JsonObject?)p?.DeepClone()));
                return Task.FromResult<JsonNode?>(method == "core.getInfo" ? new JsonObject { ["product"] = "Yawble" } : new JsonObject { ["echo"] = method });
            }, Events);
            Link.Devices.Clock = Clock;
            Link.Devices.WarnLine = line => { lock (Warned) Warned.Add(line); };
        }

        public RpcDispatcher Dispatcher() => new(new Sandboxing.SandboxPlatformInfo(), () => [], link: Link);

        /// <summary>A call from the app's own window.</summary>
        public async Task<JsonObject> Window(string method, JsonObject p) =>
            (JsonObject)(await Dispatcher().DispatchAsAsync(Actor.Window, method, p, Ct))!;

        /// <summary>The device asks to enrol and the window approves it with this access.</summary>
        public void Enrol(DeviceKey key, string user, string access)
        {
            Link.Devices.Enroll(user, "full", key.EnrollParams("test device"));
            Link.Devices.Approve(new JsonObject { ["kid"] = key.Kid, ["access"] = access });
        }

        public JsonObject Call(string method, JsonObject? p, string user, string access, string session = "viewer-1", JsonNode? sig = null)
        {
            var call = new JsonObject
            {
                ["type"] = "call", ["session"] = session, ["id"] = 1, ["method"] = method, ["params"] = p, ["user"] = user, ["access"] = access,
            };
            if (sig is not null) call["sig"] = sig;
            return call;
        }

        public JsonObject Signed(DeviceKey key, string method, string p, string user, string access, string instance = Computer, long? ts = null)
        {
            var nonce = DeviceKeys.ToBase64Url(RandomNumberGenerator.GetBytes(16));
            var at = ts ?? Clock.GetUtcNow().ToUnixTimeMilliseconds();
            var s = key.Sign(DeviceKeys.SignedText(instance, method, p, nonce, at));
            var sig = new JsonObject { ["v"] = 1, ["kid"] = key.Kid, ["nonce"] = nonce, ["ts"] = at, ["p"] = p, ["s"] = DeviceKeys.ToBase64Url(s) };
            // As it arrives: parsed from the wire's text.
            var call = Call(method, null, user, access, sig: sig);
            call.Remove("params");
            return JsonNode.Parse(call.ToJsonString())!.AsObject();
        }

        public async Task<JsonObject> AnswerAsync(JsonObject call)
        {
            JsonObject? sent = null;
            await Link.AnswerAsync(call, m => { sent = m; return Task.CompletedTask; }, Ct);
            Assert.NotNull(sent);
            return sent!;
        }

        public async Task AssertRefusedAsync(JsonObject call, string reason)
        {
            var before = Calls.Count;
            var reply = await AnswerAsync(call);
            Assert.NotNull(reply["error"]);
            Assert.Equal("remote_bad_signature", reply["error"]!["code"]!.GetValue<string>());
            Assert.Equal($"This call's signature was refused ({reason}).", reply["error"]!["message"]!.GetValue<string>());
            Assert.Equal(before, Calls.Count);
        }

        public async ValueTask DisposeAsync()
        {
            await Link.DisposeAsync();
            try { Directory.Delete(Dir, recursive: true); } catch (IOException) { }
        }
    }

    /// <summary>A clock the test moves by hand.</summary>
    private sealed class ManualClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }
}
