using System.Text.Json;
using System.Text.Json.Nodes;
using Yawble.Core.Ipc;
using Yawble.Core.Link;
using Yawble.Core.Provenance;
using Yawble.Core.Ui;
using Xunit;

namespace Yawble.Core.Tests.Link;

/// <summary>
/// Signed Cloud Link calls made by the real browser code, checked by the core. The two sigs below were not made by .NET:
/// "site" by yawble-cloud web/src/deviceSigner.js (the site's page signing for its frame) and "local" by
/// shell/src/renderer/src/deviceKey.ts signCall (the remote view's own key), both for computer "computer-a", method
/// board.move and the same params, at ts 1796270044821, with Node's WebCrypto. The core must accept both for the same
/// call, refuse every tampered form of them, and accept them only once the window approved the key (device.enroll
/// through the link leaves it pending). Each refusal sits beside the allowed call.
/// </summary>
public class SignedCallJoinVerifyTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const long Ts = 1796270044821;
    private const string Computer = "computer-a";
    private const string Ada = "ada@example.com";
    private const string Bo = "bo@example.com";
    private const string Method = "board.move";
    private const string P = "{\"card\":7,\"lane\":\"done\",\"note\":\"héllo \\\"x\\\"\\n\"}";

    private static readonly Signer Site = new(
        "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAE9EV5PY7-QfNvMoG-phYXofQGxf0tGLJKAQG5cRxkycNj1TAZfoBc9eyZLi3zgX8Oo70eyJ-cUiWDxqv2tCkCYA",
        "6d6ec2a2fc72162713a8c70fafeb06763c41dcf409cff37b91fcc95e84c3cd42",
        "6D6E-C2A2-FC72-1627",
        "UFnRdkrfaLAPLIsZF2tQrg",
        "xHMsNRYv7oAsHdLo2YvtPnJ8exvKnzZ31gkw1GXS0ZWchRJrjHUCCh6NzRoVLPvCVmG-Ey9sDKJYKFuoEgZxZw");

    private static readonly Signer Local = new(
        "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEwJxRKJQOeyHKSzZUIErYa3pZR90VcGOW8u7iLs-SVh7HwRgvXlkrA8DpkEmsXzFWDTmmGLkLOYvLiz0EEKVm7A",
        "76085eb9c4bf95cee47f1d88aff9a947ccbb6e8e7ffc2c5827cf44fed705e5ad",
        "7608-5EB9-C4BF-95CE",
        "wvTwLh1xSx3X1uBxUTic1Q",
        "4ZBtEC2RolXZqZpvID7JnHa37-BvaDYOZJ4DdOclgAJd4YBNmYuMd6sPkSkaqATvlT1oZztdrhXZzN3THK1aZw");

    public static TheoryData<string> Signers => new() { "site", "local" };
    private static Signer Of(string name) => name == "site" ? Site : Local;

    [Fact]
    public void TheBrowsersKidAndFingerprint_AreTheCoresForTheSameKey()
    {
        foreach (var s in new[] { Site, Local })
        {
            Assert.Equal(s.Kid, DeviceKeys.KidOf(DeviceKeys.FromBase64Url(s.PublicKey)!));
            Assert.Equal(s.Fingerprint, DeviceKeys.Fingerprint(s.Kid));
            Assert.Matches("^[0-9a-f]{64}$", s.Kid); // what the frame (parentSigner.ts) accepts from the site
        }
    }

    [Fact]
    public async Task TheSameCall_SignedBySite_AndByLocalKey_BothRun_WithTheSignedParams()
    {
        await using var fx = new Fixture();
        fx.Enrol(Site, Ada, "full");
        fx.Enrol(Local, Ada, "full");
        foreach (var s in new[] { Site, Local })
        {
            var reply = await fx.AnswerAsync(fx.Signed(s, Ada, "full"));
            Assert.Null(reply["error"]);
        }
        Assert.Equal(2, fx.Calls.Count);
        foreach (var (method, p) in fx.Calls)
        {
            Assert.Equal(Method, method);
            Assert.Equal(7, p!["card"]!.GetValue<int>());
            Assert.Equal("héllo \"x\"\n", p["note"]!.GetValue<string>());
        }
    }

    [Theory]
    [MemberData(nameof(Signers))]
    public async Task Tampered_Refused_BesideTheUntouchedCallRunning(string name)
    {
        var s = Of(name);
        foreach (var (what, change, reason) in new (string, Action<JsonObject>, string)[]
        {
            ("method", c => c["method"] = "board.delete", DeviceKeys.BadSignature),
            ("p", c => c["sig"]!["p"] = P.Replace("\"card\":7", "\"card\":8", StringComparison.Ordinal), DeviceKeys.BadSignature),
            ("ts", c => c["sig"]!["ts"] = Ts + 1, DeviceKeys.BadSignature),
            ("nonce", c => c["sig"]!["nonce"] = "AAAAAAAAAAAAAAAAAAAAAA", DeviceKeys.BadSignature),
            ("another person's key", c => c["user"] = Bo, DeviceKeys.AnotherPersonsKey),
            ("s", c => c["sig"]!["s"] = (name == "site" ? Local : Site).S, DeviceKeys.BadSignature),
        })
        {
            await using var fx = new Fixture();
            fx.Enrol(s, Ada, "full");
            var bad = fx.Signed(s, Ada, "full");
            change(bad);
            await fx.AssertRefusedAsync(bad, reason);
            Assert.True(fx.Calls.Count == 0, $"{name}: {what} ran");
            Assert.Null((await fx.AnswerAsync(fx.Signed(s, Ada, "full")))["error"]);
            Assert.Single(fx.Calls);
        }
    }

    [Theory]
    [MemberData(nameof(Signers))]
    public async Task OuterParamsAdded_AreIgnored(string name)
    {
        await using var fx = new Fixture();
        fx.Enrol(Of(name), Ada, "full");
        var call = fx.Signed(Of(name), Ada, "full");
        call["params"] = new JsonObject { ["card"] = 99, ["lane"] = "trash" };
        Assert.Null((await fx.AnswerAsync(call))["error"]);
        Assert.Equal(P, Assert.Single(fx.Calls).Params!.ToJsonString(new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
    }

    [Theory]
    [MemberData(nameof(Signers))]
    public async Task ForAnotherComputer_IsABadSignature_ForThisOneItRuns(string name)
    {
        await using (var b = new Fixture("computer-b"))
        {
            b.Enrol(Of(name), Ada, "full");
            await b.AssertRefusedAsync(b.Signed(Of(name), Ada, "full"), DeviceKeys.BadSignature);
        }
        await using var a = new Fixture();
        a.Enrol(Of(name), Ada, "full");
        Assert.Null((await a.AnswerAsync(a.Signed(Of(name), Ada, "full")))["error"]);
    }

    [Theory]
    [MemberData(nameof(Signers))]
    public async Task Replay_AndStale_Refused_TheFirstInTimeRuns(string name)
    {
        await using var fx = new Fixture();
        fx.Enrol(Of(name), Ada, "full");
        fx.Clock.Advance(TimeSpan.FromSeconds(61));
        await fx.AssertRefusedAsync(fx.Signed(Of(name), Ada, "full"), DeviceKeys.Stale);
        fx.Clock.Advance(TimeSpan.FromSeconds(-2)); // 59 s after ts
        Assert.Null((await fx.AnswerAsync(fx.Signed(Of(name), Ada, "full")))["error"]);
        await fx.AssertRefusedAsync(fx.Signed(Of(name), Ada, "full"), DeviceKeys.Replay);
        Assert.Single(fx.Calls);
    }

    [Theory]
    [MemberData(nameof(Signers))]
    public async Task ACloudClaimOfFull_ForAPersonRecordedRead_RunsAsRead(string name)
    {
        await using var fx = new Fixture();
        fx.Enrol(Of(name), Ada, "read");
        var reply = await fx.AnswerAsync(fx.Signed(Of(name), Ada, "full"));
        Assert.Equal("remote_refused", reply["error"]!["code"]!.GetValue<string>());
        Assert.Empty(fx.Calls);
        // Beside it: the same sig for a person recorded full runs.
        await using var again = new Fixture();
        again.Enrol(Of(name), Ada, "full");
        Assert.Null((await again.AnswerAsync(again.Signed(Of(name), Ada, "full")))["error"]);
    }

    /// <summary>
    /// The e2e path at the core's edge, with the real browser sigs: in required mode a relayed device.enroll (unsigned,
    /// as the remote view sends it) leaves the key pending; its signed call is refused; link.approveDevice sent through
    /// the link is refused; the window's link.approveDevice enrols it; then the same signed call runs. Removing it in the
    /// window makes it unknown again.
    /// </summary>
    [Theory]
    [MemberData(nameof(Signers))]
    public async Task Required_EnrolThroughTheLink_SignedCallsRefused_UntilTheWindowApproves(string name)
    {
        var s = Of(name);
        await using var fx = new Fixture();
        await fx.Window("link.setSigning", new JsonObject { ["mode"] = "required" });

        // Unsigned: refused (beside it, device.enroll unsigned is accepted).
        Assert.Equal("remote_unsigned", (await fx.AnswerAsync(fx.Call(Method, JsonNode.Parse(P)!.AsObject(), Ada, "full")))["error"]!["code"]!.GetValue<string>());
        var enrol = await fx.AnswerAsync(fx.Call("device.enroll", new JsonObject { ["deviceName"] = "Chrome on Windows", ["publicKey"] = s.PublicKey }, Ada, "full"));
        Assert.Null(enrol["error"]);
        Assert.Equal(s.Kid, enrol["result"]!["kid"]!.GetValue<string>());
        Assert.Equal(s.Fingerprint, enrol["result"]!["fingerprint"]!.GetValue<string>());
        Assert.Equal("pending", enrol["result"]!["state"]!.GetValue<string>());

        // Pending: the signed call is refused, and nothing ran.
        await fx.AssertRefusedAsync(fx.Signed(s, Ada, "full"), DeviceKeys.UnknownKey);
        // The cloud approving it through the link is refused (full and read viewers): unsigned in required mode, and
        // in warn mode RemoteAccess's link.* refusal.
        foreach (var access in new[] { "full", "read" })
        {
            var r = await fx.AnswerAsync(fx.Call("link.approveDevice", new JsonObject { ["kid"] = s.Kid, ["access"] = "full" }, Ada, access));
            Assert.Equal("remote_unsigned", r["error"]!["code"]!.GetValue<string>());
        }
        await fx.Window("link.setSigning", new JsonObject { ["mode"] = "warn" });
        foreach (var access in new[] { "full", "read" })
        {
            var r = await fx.AnswerAsync(fx.Call("link.approveDevice", new JsonObject { ["kid"] = s.Kid, ["access"] = "full" }, Ada, access));
            Assert.Equal("remote_refused", r["error"]!["code"]!.GetValue<string>());
        }
        await fx.Window("link.setSigning", new JsonObject { ["mode"] = "required" });
        Assert.Equal("pending", (await fx.AnswerAsync(fx.Call("device.status", new JsonObject { ["kid"] = s.Kid }, Ada, "full")))["result"]!["state"]!.GetValue<string>());
        Assert.Empty(fx.Calls);

        // The window approves (what DeviceApprovalDialog's Approve sends).
        await fx.Window("link.approveDevice", new JsonObject { ["kid"] = s.Kid, ["access"] = "full" });
        Assert.Equal("enrolled", (await fx.AnswerAsync(fx.Call("device.status", new JsonObject { ["kid"] = s.Kid }, Ada, "full")))["result"]!["state"]!.GetValue<string>());
        fx.Clock.Advance(TimeSpan.FromSeconds(1));
        // The very sig refused while pending was not recorded as seen: it runs now.
        Assert.Null((await fx.AnswerAsync(fx.Signed(s, Ada, "full")))["error"]);
        Assert.Equal(Method, Assert.Single(fx.Calls).Method);

        // Removed in the window: unknown again.
        await fx.Window("link.removeDevice", new JsonObject { ["kid"] = s.Kid });
        await fx.AssertRefusedAsync(fx.Signed(s, Ada, "full"), DeviceKeys.UnknownKey);
    }

    // ---------- the rig ----------

    private sealed record Signer(string PublicKey, string Kid, string Fingerprint, string Nonce, string S);

    private sealed class Fixture : IAsyncDisposable
    {
        public string Dir { get; } = Directory.CreateTempSubdirectory("yawble-join-").FullName;
        public List<(string Method, JsonObject? Params)> Calls { get; } = [];
        public ManualClock Clock { get; } = new(DateTimeOffset.FromUnixTimeMilliseconds(Ts));
        public CloudLink Link { get; }

        public Fixture(string instance = Computer)
        {
            File.WriteAllText(Path.Combine(Dir, "cloud-link.json"),
                JsonSerializer.Serialize(new LinkSettings("https://cloud.example.com/", instance, "fake-secret", "Desk", "Org", "Group"), new JsonSerializerOptions(JsonSerializerDefaults.Web)));
            Link = new CloudLink(Dir, (method, p, _) =>
            {
                lock (Calls) Calls.Add((method, (JsonObject?)p?.DeepClone()));
                return Task.FromResult<JsonNode?>(new JsonObject { ["echo"] = method });
            }, new AppEvents());
            Link.Devices.Clock = Clock;
            Link.Devices.WarnLine = _ => { };
        }

        public async Task<JsonObject> Window(string method, JsonObject p) =>
            (JsonObject)(await new RpcDispatcher(new Sandboxing.SandboxPlatformInfo(), () => [], link: Link).DispatchAsAsync(Actor.Window, method, p, Ct))!;

        public void Enrol(Signer s, string user, string access)
        {
            Link.Devices.Enroll(user, "full", new JsonObject { ["deviceName"] = "browser", ["publicKey"] = s.PublicKey });
            Link.Devices.Approve(new JsonObject { ["kid"] = s.Kid, ["access"] = access });
        }

        /// <summary>A call as the hub forwards a viewer's (LinkHub adds session, user, access).</summary>
        public JsonObject Call(string method, JsonObject? p, string user, string access) => new()
        {
            ["type"] = "call", ["session"] = "viewer-1", ["id"] = 1, ["method"] = method, ["params"] = p, ["user"] = user, ["access"] = access,
        };

        /// <summary>The browser's signed call as the hub forwards it: no params, sig unchanged (parsed from the wire's text).</summary>
        public JsonObject Signed(Signer s, string user, string access)
        {
            var call = Call(Method, null, user, access);
            call.Remove("params");
            call["sig"] = new JsonObject { ["v"] = 1, ["kid"] = s.Kid, ["nonce"] = s.Nonce, ["ts"] = Ts, ["p"] = P, ["s"] = s.S };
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
            Assert.Equal("remote_bad_signature", reply["error"]?["code"]?.GetValue<string>());
            Assert.Equal($"This call's signature was refused ({reason}).", reply["error"]!["message"]!.GetValue<string>());
            Assert.Equal(before, Calls.Count);
        }

        public async ValueTask DisposeAsync()
        {
            await Link.DisposeAsync();
            try { Directory.Delete(Dir, recursive: true); } catch (IOException) { }
        }
    }

    private sealed class ManualClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }
}
