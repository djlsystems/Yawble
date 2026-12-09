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
/// Yuri's one-off actions over the Cloud Link (CloudLink.AnswerAsync, DeviceKeys.Check / AnswerYuri): a call in the
/// "yuri" session signed by the person's browser key, carrying that key as deviceKey. An approved key runs as a viewer's
/// signed call; a key not approved yet is held as a request the window answers (link.answerYuriRequest), but only after
/// its device key, time, signature and nonce passed. Every remote_bad_signature refusal carries its reason slug. Real
/// ECDSA P-256 keys signing in IEEE P1363 as WebCrypto does, a clock the test moves, a fake dispatcher and a fake send.
/// </summary>
public class YuriSignedCallTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Computer = "computer-a";
    private const string Ada = "ada@example.com";
    private const string Bo = "bo@example.com";
    private const string Visitor = "You have read-only access to this computer (Workgroup Visitor). Ask a Workgroup Member, a Workgroup Owner or an Org Admin for more.";

    // ---------- an approved key ----------

    [Fact]
    public async Task AKeyAlreadyApproved_RunsTheYuriCall_WithItsSignedParams_AndNoRequest()
    {
        await using var fx = new Fixture();
        using var key = new DeviceKey();
        fx.Enrol(key, Ada, "full");
        var reply = await fx.AnswerAsync(fx.Yuri(key, "board.move", """{"card":7,"lane":"done"}""", Ada));
        Assert.Null(reply["error"]);
        Assert.Equal("board.move", reply["result"]!["echo"]!.GetValue<string>());
        var (method, p) = Assert.Single(fx.Calls);
        Assert.Equal("board.move", method);
        Assert.Equal("""{"card":7,"lane":"done"}""", p!.ToJsonString());
        Assert.Empty(fx.Requests());
    }

    [Fact]
    public async Task AnApprovedKey_RunsWithTheLowerAccess_AsAViewerCallDoes()
    {
        await using var fx = new Fixture();
        using var key = new DeviceKey();
        fx.Enrol(key, Ada, "read");
        var reply = await fx.AnswerAsync(fx.Yuri(key, "board.move", "{}", Ada));
        Assert.Equal("remote_refused", reply["error"]!["code"]!.GetValue<string>());
        Assert.Equal(Visitor, reply["error"]!["message"]!.GetValue<string>());
        Assert.Empty(fx.Calls);
    }

    [Fact]
    public async Task AnotherPersonsApprovedKey_IsRefused_AndMakesNoRequest()
    {
        await using var fx = new Fixture();
        using var key = new DeviceKey();
        fx.Enrol(key, Ada, "full");
        await fx.AssertRefusedAsync(fx.Yuri(key, "board.list", "{}", Bo), DeviceKeys.AnotherPersonsKey, "another_persons_key");
    }

    // ---------- a key not approved yet ----------

    [Fact]
    public async Task AKeyNotApproved_MakesARequest_AndApproving_RunsTheHeldCallWithP()
    {
        await using var fx = new Fixture();
        var pushed = new List<JsonObject>();
        using var sub = fx.Events.Subscribe(m =>
        {
            if (m["event"]?.GetValue<string>() == DeviceKeys.ChangedEvent && m["data"] is JsonObject d) lock (pushed) pushed.Add(d);
            return Task.CompletedTask;
        });
        using var key = new DeviceKey();
        const string p = """{"card":7,"lane":"done","note":"hunter2-secret"}""";
        var call = fx.Yuri(key, "board.move", p, Ada);
        call["deviceKey"]!["fingerprint"] = "0000-0000-0000-0000";
        var answer = fx.Start(call);

        var request = await fx.OneRequestAsync();
        Assert.StartsWith("yuri-", request["id"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal(Ada, request["user"]!.GetValue<string>());
        Assert.Equal("board.move", request["method"]!.GetValue<string>());
        Assert.Equal(p, request["params"]!.GetValue<string>());
        Assert.Equal(key.Kid, request["kid"]!.GetValue<string>());
        // Computed from the public key, never the deviceKey's own fingerprint.
        Assert.Equal(DeviceKeys.Fingerprint(key.Kid), request["fingerprint"]!.GetValue<string>());
        Assert.Equal(fx.Start0, request["requestedAt"]!.GetValue<DateTimeOffset>());
        Assert.Equal(fx.Start0 + TimeSpan.FromMinutes(10), request["expiresAt"]!.GetValue<DateTimeOffset>());
        Assert.False(answer.IsCompleted, "the held call was answered before the window approved it");
        Assert.Empty(fx.Calls);

        // The window hears of it with link.devicesChanged.
        for (var i = 0; i < 100 && !PushedRequest(); i++) await Task.Delay(20, Ct);
        Assert.True(PushedRequest(), "link.devicesChanged did not carry the Yuri request");
        bool PushedRequest() { lock (pushed) return pushed.Any(d => d["yuriRequests"] is JsonArray { Count: 1 }); }

        var devices = await fx.Window(DeviceKeys.AnswerYuriMethod, new JsonObject { ["id"] = request["id"]!.GetValue<string>(), ["approve"] = true });
        Assert.Empty(devices["yuriRequests"]!.AsArray());
        var person = Assert.Single(devices["people"]!.AsArray())!;
        Assert.Equal(Ada, person["user"]!.GetValue<string>());
        Assert.Equal("full", person["access"]!.GetValue<string>());
        Assert.Equal(key.Kid, person["devices"]![0]!["kid"]!.GetValue<string>());

        var reply = await answer.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.Null(reply["error"]);
        Assert.Equal("board.move", reply["result"]!["echo"]!.GetValue<string>());
        var (method, ran) = Assert.Single(fx.Calls);
        Assert.Equal("board.move", method);
        Assert.Equal(p, ran!.ToJsonString());

        // The audit says what happened, never the parameters.
        var audit = File.ReadAllText(fx.Link.AuditFile);
        Assert.Contains($"\t{Ada}\tboard.move\twaiting: the window is asked to approve the browser with key {DeviceKeys.Fingerprint(key.Kid)}", audit);
        Assert.Contains($"\t{Ada}\tboard.move\tdone", audit);
        Assert.DoesNotContain("hunter2", audit, StringComparison.Ordinal);

        // The next Yuri action from that browser needs no prompt.
        Assert.Null((await fx.AnswerAsync(fx.Yuri(key, "board.list", "{}", Ada)))["error"]);
        Assert.Empty(fx.Requests());
    }

    [Fact]
    public async Task ApprovingForAPersonAlreadyHere_KeepsTheirRecordedAccess()
    {
        await using var fx = new Fixture();
        using var first = new DeviceKey();
        using var key = new DeviceKey();
        fx.Enrol(first, Ada, "read");
        var answer = fx.Start(fx.Yuri(key, "board.move", "{}", Ada));
        var request = await fx.OneRequestAsync();
        var devices = await fx.Window(DeviceKeys.AnswerYuriMethod, new JsonObject { ["id"] = request["id"]!.DeepClone(), ["approve"] = true });
        var person = Assert.Single(devices["people"]!.AsArray())!;
        Assert.Equal("read", person["access"]!.GetValue<string>());
        Assert.Equal(2, person["devices"]!.AsArray().Count);
        var reply = await answer.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.Equal(Visitor, reply["error"]!["message"]!.GetValue<string>());
        Assert.Empty(fx.Calls);
    }

    [Fact]
    public async Task NotNow_RefusesTheCallAsUnknownKey_AndTheKeyStaysUnapproved()
    {
        await using var fx = new Fixture();
        using var key = new DeviceKey();
        var answer = fx.Start(fx.Yuri(key, "board.move", "{}", Ada));
        var request = await fx.OneRequestAsync();
        var devices = await fx.Window(DeviceKeys.AnswerYuriMethod, new JsonObject { ["id"] = request["id"]!.DeepClone(), ["approve"] = false });
        Assert.Empty(devices["yuriRequests"]!.AsArray());
        Assert.Empty(devices["people"]!.AsArray());
        AssertRefusal(await answer.WaitAsync(TimeSpan.FromSeconds(10), Ct), DeviceKeys.UnknownKey, "unknown_key");
        Assert.Empty(fx.Calls);
        // A viewer call from that browser is still an unknown key.
        await fx.AssertRefusedAsync(fx.Signed(key, "board.list", "{}", Ada), DeviceKeys.UnknownKey, "unknown_key");
    }

    [Fact]
    public async Task NoAnswerInTheWindow_IsUnknownKey_AndApprovingLater_EnrolsTheKey_RunsNothing_AndIsAudited()
    {
        await using var fx = new Fixture();
        using var key = new DeviceKey();
        var answer = fx.Start(fx.Yuri(key, "board.move", "{}", Ada));
        var request = await fx.OneRequestAsync();

        // Inside the window nothing is answered yet.
        fx.Clock.Advance(TimeSpan.FromSeconds(59));
        fx.Link.Devices.SweepYuri();
        await Task.Delay(100, Ct);
        Assert.False(answer.IsCompleted);

        fx.Clock.Advance(TimeSpan.FromSeconds(2));
        fx.Link.Devices.SweepYuri();
        AssertRefusal(await answer.WaitAsync(TimeSpan.FromSeconds(10), Ct), DeviceKeys.UnknownKey, "unknown_key");

        // The request stays for the window.
        Assert.Equal(request["id"]!.GetValue<string>(), Assert.Single(fx.Requests())!["id"]!.GetValue<string>());
        var devices = await fx.Window(DeviceKeys.AnswerYuriMethod, new JsonObject { ["id"] = request["id"]!.DeepClone(), ["approve"] = true });
        Assert.Equal(key.Kid, Assert.Single(devices["people"]!.AsArray())!["devices"]![0]!["kid"]!.GetValue<string>());
        Assert.Empty(fx.Calls);
        Assert.Contains($"\t{Ada}\tboard.move\t{DeviceKeys.ApprovedTooLate}", File.ReadAllText(fx.Link.AuditFile));
        Assert.Equal("Approved the browser; the action itself had expired. Ask Yuri again.", DeviceKeys.ApprovedTooLate);
    }

    [Fact]
    public async Task ApprovedAfterTheWindow_IsStale_AndTheKeyIsEnrolled()
    {
        await using var fx = new Fixture();
        using var key = new DeviceKey();
        var answer = fx.Start(fx.Yuri(key, "board.move", "{}", Ada));
        var request = await fx.OneRequestAsync();
        fx.Clock.Advance(TimeSpan.FromSeconds(61));
        var devices = await fx.Window(DeviceKeys.AnswerYuriMethod, new JsonObject { ["id"] = request["id"]!.DeepClone(), ["approve"] = true });
        Assert.Single(devices["people"]!.AsArray());
        AssertRefusal(await answer.WaitAsync(TimeSpan.FromSeconds(10), Ct), DeviceKeys.Stale, "stale");
        Assert.Empty(fx.Calls);
        Assert.Contains($"\t{Ada}\tboard.move\t{DeviceKeys.ApprovedTooLate}", File.ReadAllText(fx.Link.AuditFile));
    }

    [Fact]
    public async Task ARequest_IsDroppedAfterTenMinutes()
    {
        await using var fx = new Fixture();
        using var key = new DeviceKey();
        var answer = fx.Start(fx.Yuri(key, "board.move", "{}", Ada));
        var request = await fx.OneRequestAsync();
        fx.Clock.Advance(TimeSpan.FromMinutes(10));
        Assert.Single(fx.Requests());
        fx.Clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Empty(fx.Requests());
        AssertRefusal(await answer.WaitAsync(TimeSpan.FromSeconds(10), Ct), DeviceKeys.UnknownKey, "unknown_key");
        var gone = await Assert.ThrowsAsync<RpcException>(() =>
            fx.Window(DeviceKeys.AnswerYuriMethod, new JsonObject { ["id"] = request["id"]!.DeepClone(), ["approve"] = true }));
        Assert.Equal("not_found", gone.Code);
        Assert.Empty(fx.Link.Devices.ToJson()["people"]!.AsArray());
    }

    // ---------- nothing is shown for a call that does not pass ----------

    [Fact]
    public async Task AStaleTs_IsRefused_WithNoRequest()
    {
        await using var fx = new Fixture();
        using var key = new DeviceKey();
        await fx.AssertRefusedAsync(fx.Yuri(key, "board.move", "{}", Ada, ts: fx.Clock.GetUtcNow().AddSeconds(-61).ToUnixTimeMilliseconds()),
            DeviceKeys.Stale, "stale");
        await fx.AssertRefusedAsync(fx.Yuri(key, "board.move", "{}", Ada, ts: fx.Clock.GetUtcNow().AddSeconds(61).ToUnixTimeMilliseconds()),
            DeviceKeys.Stale, "stale");
    }

    [Fact]
    public async Task AReusedNonce_IsRefused_WithNoSecondRequest()
    {
        await using var fx = new Fixture();
        using var key = new DeviceKey();
        var call = fx.Yuri(key, "board.move", "{}", Ada);
        var answer = fx.Start((JsonObject)call.DeepClone());
        var request = await fx.OneRequestAsync();
        await fx.AssertRefusedAsync(call, DeviceKeys.Replay, "replay", requests: 1);
        await fx.Window(DeviceKeys.AnswerYuriMethod, new JsonObject { ["id"] = request["id"]!.DeepClone(), ["approve"] = false });
        await answer.WaitAsync(TimeSpan.FromSeconds(10), Ct);
    }

    [Fact]
    public async Task ABadSignature_IsRefused_WithNoRequest()
    {
        await using var fx = new Fixture();
        using var key = new DeviceKey();
        var changedP = fx.Yuri(key, "board.move", """{"card":7}""", Ada);
        changedP["sig"]!["p"] = """{"card":8}""";
        await fx.AssertRefusedAsync(changedP, DeviceKeys.BadSignature, "bad_signature");
        var changedMethod = fx.Yuri(key, "board.list", "{}", Ada);
        changedMethod["method"] = "teams.delete";
        await fx.AssertRefusedAsync(changedMethod, DeviceKeys.BadSignature, "bad_signature");
        await fx.AssertRefusedAsync(fx.Yuri(key, "board.list", "{}", Ada, instance: "computer-b"), DeviceKeys.BadSignature, "bad_signature");
    }

    [Fact]
    public async Task ADeviceKeyWhoseKidIsNotItsHash_IsABadDeviceKey_WithNoRequest()
    {
        await using var fx = new Fixture();
        using var key = new DeviceKey();
        using var other = new DeviceKey();
        // deviceKey.kid names the signing key, but its publicKey is another key.
        var call = fx.Yuri(key, "board.move", "{}", Ada);
        call["deviceKey"]!["publicKey"] = other.PublicKey;
        await fx.AssertRefusedAsync(call, DeviceKeys.BadDeviceKey, "bad_device_key");
        // publicKey and sig agree, deviceKey.kid names another key.
        call = fx.Yuri(key, "board.move", "{}", Ada);
        call["deviceKey"]!["kid"] = other.Kid;
        await fx.AssertRefusedAsync(call, DeviceKeys.BadDeviceKey, "bad_device_key");
        // deviceKey is another (self-consistent) key: sig.kid is not its hash.
        call = fx.Yuri(key, "board.move", "{}", Ada);
        call["deviceKey"] = other.DeviceKeyJson();
        await fx.AssertRefusedAsync(call, DeviceKeys.BadDeviceKey, "bad_device_key");
        // The kid in upper case is not the kid.
        call = fx.Yuri(key, "board.move", "{}", Ada);
        call["deviceKey"]!["kid"] = key.Kid.ToUpperInvariant();
        await fx.AssertRefusedAsync(call, DeviceKeys.BadDeviceKey, "bad_device_key");
    }

    [Theory]
    [InlineData("\"yes\"")]
    [InlineData("{}")]
    [InlineData("{\"publicKey\":\"not-a-key\"}")]
    [InlineData("{\"publicKey\":42}")]
    public async Task ADeviceKeyOfTheWrongShape_IsABadDeviceKey(string json)
    {
        await using var fx = new Fixture();
        using var key = new DeviceKey();
        var call = fx.Yuri(key, "board.move", "{}", Ada);
        call["deviceKey"] = JsonNode.Parse(json);
        await fx.AssertRefusedAsync(call, DeviceKeys.BadDeviceKey, "bad_device_key");
    }

    [Fact]
    public async Task AP384DeviceKey_IsABadDeviceKey()
    {
        await using var fx = new Fixture();
        using var key = new DeviceKey();
        using var p384 = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        var spki = p384.ExportSubjectPublicKeyInfo();
        var call = fx.Yuri(key, "board.move", "{}", Ada);
        call["deviceKey"] = new JsonObject { ["publicKey"] = DeviceKeys.ToBase64Url(spki), ["kid"] = DeviceKeys.KidOf(spki) };
        await fx.AssertRefusedAsync(call, DeviceKeys.BadDeviceKey, "bad_device_key");
    }

    [Fact]
    public async Task AMalformedSig_IsMalformed_WithNoRequest()
    {
        await using var fx = new Fixture();
        using var key = new DeviceKey();
        var call = fx.Yuri(key, "board.move", "{}", Ada);
        call["sig"]!["s"] = "AAAA";
        await fx.AssertRefusedAsync(call, DeviceKeys.Malformed, "malformed");
    }

    [Fact]
    public async Task WithoutDeviceKey_AnUnapprovedKeyIsUnknown_AndAViewersDeviceKeyIsIgnored()
    {
        await using var fx = new Fixture();
        using var key = new DeviceKey();
        var call = fx.Yuri(key, "board.move", "{}", Ada);
        call.Remove("deviceKey");
        await fx.AssertRefusedAsync(call, DeviceKeys.UnknownKey, "unknown_key");
        call = fx.Yuri(key, "board.move", "{}", Ada);
        call["deviceKey"] = null;
        await fx.AssertRefusedAsync(call, DeviceKeys.UnknownKey, "unknown_key");
        // Only the yuri session's deviceKey is read.
        call = fx.Yuri(key, "board.move", "{}", Ada);
        call["session"] = "viewer-1";
        await fx.AssertRefusedAsync(call, DeviceKeys.UnknownKey, "unknown_key");
    }

    // ---------- unsigned Yuri calls ----------

    [Fact]
    public async Task AnUnsignedYuriCall_InRequiredMode_IsRemoteUnsigned_AndShowsNothing()
    {
        await using var fx = new Fixture();
        await fx.Window("link.setSigning", new JsonObject { ["mode"] = "required" });
        using var key = new DeviceKey();
        var call = fx.Call("board.move", new JsonObject { ["card"] = 1 }, Ada, "full", session: DeviceKeys.YuriSession);
        call["deviceKey"] = key.DeviceKeyJson();
        var reply = await fx.AnswerAsync(call);
        Assert.Equal("remote_unsigned", reply["error"]!["code"]!.GetValue<string>());
        Assert.Null(reply["error"]!["reason"]);
        Assert.Empty(fx.Calls);
        Assert.Empty(fx.Requests());
    }

    [Fact]
    public async Task AnUnsignedYuriCall_InWarnMode_Runs()
    {
        await using var fx = new Fixture();
        Assert.Equal("warn", fx.Link.Devices.Signing);
        using var key = new DeviceKey();
        var call = fx.Call("board.move", new JsonObject { ["card"] = 1 }, Ada, "full", session: DeviceKeys.YuriSession);
        call["deviceKey"] = key.DeviceKeyJson();
        Assert.Null((await fx.AnswerAsync(call))["error"]);
        Assert.Equal(1, Assert.Single(fx.Calls).Params!["card"]!.GetValue<int>());
        Assert.Empty(fx.Requests());
    }

    [Fact]
    public async Task WithSigningOff_TheSigAndDeviceKeyAreIgnored()
    {
        await using var fx = new Fixture();
        await fx.Window("link.setSigning", new JsonObject { ["mode"] = "off" });
        using var key = new DeviceKey();
        var call = fx.Yuri(key, "board.move", """{"card":7}""", Ada);
        call["params"] = new JsonObject { ["card"] = 1 };
        Assert.Null((await fx.AnswerAsync(call))["error"]);
        Assert.Equal(1, Assert.Single(fx.Calls).Params!["card"]!.GetValue<int>());
        Assert.Empty(fx.Requests());
    }

    // ---------- the reason on viewer calls ----------

    [Fact]
    public async Task EveryViewerRefusal_CarriesItsReason()
    {
        await using var fx = new Fixture();
        using var key = new DeviceKey();
        using var stranger = new DeviceKey();

        var malformed = fx.Signed(key, "board.list", "{}", Ada);
        malformed["sig"]!["v"] = 2;
        await fx.AssertRefusedAsync(malformed, DeviceKeys.Malformed, "malformed");
        await fx.AssertRefusedAsync(fx.Signed(stranger, "board.list", "{}", Ada), DeviceKeys.UnknownKey, "unknown_key");

        fx.Enrol(key, Ada, "full");
        await fx.AssertRefusedAsync(fx.Signed(key, "board.list", "{}", Bo), DeviceKeys.AnotherPersonsKey, "another_persons_key");
        await fx.AssertRefusedAsync(fx.Signed(key, "board.list", "{}", Ada, ts: fx.Clock.GetUtcNow().AddSeconds(-61).ToUnixTimeMilliseconds()),
            DeviceKeys.Stale, "stale");
        var bad = fx.Signed(key, "board.list", "{}", Ada);
        bad["sig"]!["p"] = """{"x":1}""";
        await fx.AssertRefusedAsync(bad, DeviceKeys.BadSignature, "bad_signature");
        var once = fx.Signed(key, "board.list", "{}", Ada);
        Assert.Null((await fx.AnswerAsync((JsonObject)once.DeepClone()))["error"]);
        await fx.AssertRefusedAsync(once, DeviceKeys.Replay, "replay");

        // The audit line keeps the message as it was.
        Assert.Contains("\tboard.list\trefused: This call's signature was refused (unknown key).", File.ReadAllText(fx.Link.AuditFile));
    }

    [Theory]
    [InlineData("malformed", "malformed")]
    [InlineData("unknown key", "unknown_key")]
    [InlineData("another person's key", "another_persons_key")]
    [InlineData("stale", "stale")]
    [InlineData("bad signature", "bad_signature")]
    [InlineData("replay", "replay")]
    [InlineData("bad device key", "bad_device_key")]
    public void TheReasonSlugs_AreThese(string reason, string slug) => Assert.Equal(slug, DeviceKeys.Slug(reason));

    // ---------- the window's call ----------

    [Fact]
    public async Task AnswerYuriRequest_IsRefusedFromTheSite_AndFromTheConcierge()
    {
        await using var fx = new Fixture();
        using var key = new DeviceKey();
        var answer = fx.Start(fx.Yuri(key, "board.move", "{}", Ada));
        var request = await fx.OneRequestAsync();
        var p = new JsonObject { ["id"] = request["id"]!.DeepClone(), ["approve"] = true };

        foreach (var (session, access) in new[] { ("viewer-1", "full"), ("viewer-1", "read"), (DeviceKeys.YuriSession, "full"), (CloudLink.HubSession, "read") })
        {
            var fromSite = await fx.AnswerAsync(fx.Call(DeviceKeys.AnswerYuriMethod, (JsonObject)p.DeepClone(), Ada, access, session: session));
            Assert.Equal("remote_refused", fromSite["error"]!["code"]!.GetValue<string>());
            Assert.Equal(access == "full" ? RemoteAccess.LinkLocalOnly : Visitor, fromSite["error"]!["message"]!.GetValue<string>());
        }
        var concierge = await Assert.ThrowsAsync<RpcException>(() =>
            fx.Dispatcher().DispatchAsAsync(new Actor(Actor.Concierge, "person"), DeviceKeys.AnswerYuriMethod, (JsonObject)p.DeepClone(), Ct));
        Assert.Equal("person_only", concierge.Code);

        // Still waiting, nothing ran, nobody enrolled.
        Assert.Single(fx.Requests());
        Assert.False(answer.IsCompleted);
        Assert.Empty(fx.Link.Devices.ToJson()["people"]!.AsArray());
        Assert.DoesNotContain(fx.Calls, c => c.Method == "board.move");

        await fx.Window(DeviceKeys.AnswerYuriMethod, new JsonObject { ["id"] = request["id"]!.DeepClone(), ["approve"] = false });
        await answer.WaitAsync(TimeSpan.FromSeconds(10), Ct);
    }

    [Fact]
    public async Task AnswerYuriRequest_NeedsAWaitingIdAndABoolean()
    {
        await using var fx = new Fixture();
        using var key = new DeviceKey();
        var answer = fx.Start(fx.Yuri(key, "board.move", "{}", Ada));
        var id = (await fx.OneRequestAsync())["id"]!.GetValue<string>();

        Assert.Equal("not_found", (await Assert.ThrowsAsync<RpcException>(() =>
            fx.Window(DeviceKeys.AnswerYuriMethod, new JsonObject { ["id"] = "yuri-nope", ["approve"] = true }))).Code);
        foreach (var bad in new[] { new JsonObject { ["approve"] = true }, new JsonObject { ["id"] = id }, new JsonObject { ["id"] = id, ["approve"] = "true" },
                     new JsonObject { ["id"] = id, ["approve"] = 1 }, new JsonObject { ["id"] = 5, ["approve"] = true } })
            Assert.Equal("bad_params", (await Assert.ThrowsAsync<RpcException>(() => fx.Window(DeviceKeys.AnswerYuriMethod, bad))).Code);
        Assert.Single(fx.Requests());

        await fx.Window(DeviceKeys.AnswerYuriMethod, new JsonObject { ["id"] = id, ["approve"] = false });
        // Answered: a second answer finds nothing.
        Assert.Equal("not_found", (await Assert.ThrowsAsync<RpcException>(() =>
            fx.Window(DeviceKeys.AnswerYuriMethod, new JsonObject { ["id"] = id, ["approve"] = true }))).Code);
        await answer.WaitAsync(TimeSpan.FromSeconds(10), Ct);
    }

    // ---------- limits and detaching ----------

    [Fact]
    public async Task RequestsAreLimited_ThreePerPerson_TenInAll_AndDetachingRefusesThem()
    {
        await using var fx = new Fixture();
        var keys = Enumerable.Range(0, 12).Select(_ => new DeviceKey()).ToList();
        var held = new List<Task<JsonObject>>();
        try
        {
            for (var i = 0; i < 3; i++) held.Add(fx.Start(fx.Yuri(keys[i], "board.move", "{}", Ada)));
            await fx.RequestsAsync(3);
            await fx.AssertRefusedAsync(fx.Yuri(keys[3], "board.move", "{}", Ada), DeviceKeys.UnknownKey, "unknown_key", requests: 3);

            for (var i = 3; i < 10; i++) held.Add(fx.Start(fx.Yuri(keys[i], "board.move", "{}", $"user{i}@example.com")));
            await fx.RequestsAsync(10);
            await fx.AssertRefusedAsync(fx.Yuri(keys[10], "board.move", "{}", "user10@example.com"), DeviceKeys.UnknownKey, "unknown_key", requests: 10);
            Assert.All(held, t => Assert.False(t.IsCompleted));

            // Detaching ends every held call and drops every request.
            await fx.Link.ForgetAsync(Ct);
            foreach (var t in held) AssertRefusal(await t.WaitAsync(TimeSpan.FromSeconds(10), Ct), DeviceKeys.UnknownKey, "unknown_key");
            Assert.Empty(fx.Requests());
            Assert.Empty(fx.Calls);
        }
        finally
        {
            foreach (var k in keys) k.Dispose();
        }
    }

    [Fact]
    public async Task ARestart_ForgetsHeldRequests()
    {
        await using var fx = new Fixture();
        using var key = new DeviceKey();
        var answer = fx.Start(fx.Yuri(key, "board.move", "{}", Ada));
        await fx.OneRequestAsync();
        var again = new DeviceKeys(fx.Dir);
        Assert.Empty(again.ToJson()["yuriRequests"]!.AsArray());
        Assert.DoesNotContain(key.Kid, File.Exists(Path.Combine(fx.Dir, DeviceKeys.FileName)) ? File.ReadAllText(Path.Combine(fx.Dir, DeviceKeys.FileName)) : "");
        await fx.Link.ForgetAsync(Ct);
        await answer.WaitAsync(TimeSpan.FromSeconds(10), Ct);
    }

    private static void AssertRefusal(JsonObject reply, string reason, string slug)
    {
        Assert.NotNull(reply["error"]);
        Assert.Equal("remote_bad_signature", reply["error"]!["code"]!.GetValue<string>());
        Assert.Equal($"This call's signature was refused ({reason}).", reply["error"]!["message"]!.GetValue<string>());
        Assert.Equal(slug, reply["error"]!["reason"]!.GetValue<string>());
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
        public JsonObject DeviceKeyJson() => new() { ["publicKey"] = PublicKey, ["kid"] = Kid, ["fingerprint"] = DeviceKeys.Fingerprint(Kid) };
        public byte[] Sign(byte[] data) => _key.SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        public void Dispose() => _key.Dispose();
    }

    private sealed class Fixture : IAsyncDisposable
    {
        public string Dir { get; } = Directory.CreateDirectory(Path.Combine(TestTemp.Root, "yawble-yuri-" + Guid.NewGuid().ToString("N")[..8])).FullName;
        public List<(string Method, JsonObject? Params)> Calls { get; } = [];
        public AppEvents Events { get; } = new();

        /// <summary>The fixed start of the clock: times are asserted against it, never a later read.</summary>
        public DateTimeOffset Start0 { get; } = new(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);

        public ManualClock Clock { get; }
        public CloudLink Link { get; }
        private readonly List<Task> _started = [];

        public Fixture()
        {
            Clock = new ManualClock(Start0);
            File.WriteAllText(Path.Combine(Dir, "cloud-link.json"),
                JsonSerializer.Serialize(new LinkSettings("https://cloud.example.com/", Computer, "fake-secret", "Desk", "Org", "Group"), new JsonSerializerOptions(JsonSerializerDefaults.Web)));
            Link = new CloudLink(Dir, (method, p, _) =>
            {
                lock (Calls) Calls.Add((method, (JsonObject?)p?.DeepClone()));
                return Task.FromResult<JsonNode?>(new JsonObject { ["echo"] = method });
            }, Events);
            Link.Devices.Clock = Clock;
            Link.Devices.WarnLine = _ => { };
        }

        public RpcDispatcher Dispatcher() => new(new Sandboxing.SandboxPlatformInfo(), () => [], link: Link);

        public async Task<JsonObject> Window(string method, JsonObject p) =>
            (JsonObject)(await Dispatcher().DispatchAsAsync(Actor.Window, method, p, Ct))!;

        public void Enrol(DeviceKey key, string user, string access)
        {
            Link.Devices.Enroll(user, "full", key.EnrollParams("test device"));
            Link.Devices.Approve(new JsonObject { ["kid"] = key.Kid, ["access"] = access });
        }

        public JsonArray Requests() => Link.Devices.ToJson()["yuriRequests"]!.AsArray();

        /// <summary>Waits until this many Yuri requests are listed.</summary>
        public async Task RequestsAsync(int count)
        {
            for (var i = 0; i < 250 && Requests().Count < count; i++) await Task.Delay(20, Ct);
            Assert.Equal(count, Requests().Count);
        }

        public async Task<JsonNode> OneRequestAsync()
        {
            await RequestsAsync(1);
            return Requests()[0]!.DeepClone();
        }

        public JsonObject Call(string method, JsonObject? p, string user, string access, string session = "viewer-1")
            => new() { ["type"] = "call", ["session"] = session, ["id"] = 1, ["method"] = method, ["params"] = p, ["user"] = user, ["access"] = access };

        /// <summary>A viewer's signed call (no deviceKey), as it arrives.</summary>
        public JsonObject Signed(DeviceKey key, string method, string p, string user, long? ts = null)
        {
            var call = Yuri(key, method, p, user, ts: ts);
            call["session"] = "viewer-1";
            call.Remove("deviceKey");
            return call;
        }

        /// <summary>A Yuri call as the site relays it: session yuri, access full, sig and the browser's deviceKey.</summary>
        public JsonObject Yuri(DeviceKey key, string method, string p, string user, string instance = Computer, long? ts = null)
        {
            var nonce = DeviceKeys.ToBase64Url(RandomNumberGenerator.GetBytes(16));
            var at = ts ?? Clock.GetUtcNow().ToUnixTimeMilliseconds();
            var s = key.Sign(DeviceKeys.SignedText(instance, method, p, nonce, at));
            var call = Call(method, null, user, "full", session: DeviceKeys.YuriSession);
            call.Remove("params");
            call["id"] = "yuri-" + Guid.NewGuid().ToString("N")[..8];
            call["sig"] = new JsonObject { ["v"] = 1, ["kid"] = key.Kid, ["nonce"] = nonce, ["ts"] = at, ["p"] = p, ["s"] = DeviceKeys.ToBase64Url(s) };
            call["deviceKey"] = key.DeviceKeyJson();
            return JsonNode.Parse(call.ToJsonString())!.AsObject();
        }

        public async Task<JsonObject> AnswerAsync(JsonObject call)
        {
            JsonObject? sent = null;
            // A call wrongly held would wait for the window forever: fail it instead of hanging the run.
            await Link.AnswerAsync(call, m => { sent = m; return Task.CompletedTask; }, Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);
            Assert.NotNull(sent);
            return sent!;
        }

        /// <summary>A call answered in the background (a held one waits for the window).</summary>
        public Task<JsonObject> Start(JsonObject call)
        {
            var t = Task.Run(() => AnswerAsync(call), Ct);
            lock (_started) _started.Add(t);
            return t;
        }

        /// <summary>Refused with this reason and slug: nothing ran and the number of requests did not change.</summary>
        public async Task AssertRefusedAsync(JsonObject call, string reason, string slug, int requests = 0)
        {
            var before = Calls.Count;
            AssertRefusal(await AnswerAsync(call), reason, slug);
            Assert.Equal(before, Calls.Count);
            Assert.Equal(requests, Requests().Count);
        }

        public async ValueTask DisposeAsync()
        {
            // Nothing is left waiting: detach ends every held call.
            Link.Devices.Forget();
            try { await Task.WhenAll(_started).WaitAsync(TimeSpan.FromSeconds(10)); } catch (Exception) { }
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
