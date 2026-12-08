using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Xunit;
using Yawble.Core.Ipc;
using Yawble.Core.Link;

namespace Yawble.Core.Tests.Link;

/// <summary>
/// The org action key on this computer: the first action.key is pinned without asking (a notice with the fingerprint,
/// an Activity line); a rotation is followed through the endorsement chain silently and the key before kept for grace;
/// repin: true waits for Trust the new key or Not now; a chain that fails offers nothing and refuses every bundle until a
/// detach; the detach clears the record. Keys are ES256 keys made in the test as the cloud makes them.
/// </summary>
public class ActionKeyTrustTests
{
    private static JsonObject Json(ActionsRig r) => r.Client.ToJson();

    [Fact]
    public async Task TheFirstKey_IsPinnedWithoutAsking_WithANoticeAndAnActivityLine()
    {
        using var r = new ActionsRig();
        Assert.Null(r.Client.Trust.PinnedKid);
        await r.PinAsync();
        var key = r.Keys.Current;
        Assert.Equal(key.Kid, r.Client.Trust.PinnedKid);
        Assert.Equal(ActionsRig.Org, r.Client.Trust.Org);
        var j = Json(r);
        Assert.Equal(FakeOrgKeys.Fp(key.Kid), (string)j["key"]!["fingerprint"]!);
        Assert.Equal(FakeOrgKeys.Fp(key.Kid), (string)j["notice"]!["fingerprint"]!);
        Assert.Equal(ActionKeyTrust.Stamp(ActionsRig.Start), (string)j["key"]!["since"]!);
        Assert.Null(j["repin"]);
        Assert.Contains(j["activity"]!.AsArray(), a => ((string)a!["text"]!).Contains($"Pinned the organization's key {FakeOrgKeys.Fp(key.Kid)}"));
        // OK on the notice: gone, the pin stays.
        r.Client.Trust.Dismiss();
        Assert.Null(Json(r)["notice"]);
        Assert.Equal(key.Kid, r.Client.Trust.PinnedKid);
        // Kept across a restart.
        r.Restart();
        Assert.Equal(key.Kid, r.Client.Trust.PinnedKid);
    }

    [Fact]
    public async Task ARotation_WithAGoodChain_IsFollowedSilently_AndTheKeyBeforeKeptForGrace()
    {
        using var r = new ActionsRig();
        await r.PinAsync();
        var first = r.Keys.Current;
        var second = r.Keys.Rotate(ActionsRig.Start.AddDays(1));
        await r.Handle(r.Keys.KeyMessage(first.Kid));
        Assert.Equal(second.Kid, r.Client.Trust.PinnedKid);
        var j = Json(r);
        Assert.Equal(first.Kid, (string)j["key"]!["previous"]!["kid"]!);
        Assert.Null(j["repin"]);
        Assert.Null(j["broken"]);
        Assert.Contains(j["activity"]!.AsArray(), a => ((string)a!["text"]!).Contains($"renewed ({FakeOrgKeys.Fp(first.Kid)} → {FakeOrgKeys.Fp(second.Kid)})"));

        // Grace: a bundle still signed with the key before verifies.
        var id = FakeOrgKeys.NewBundleId();
        await r.Handle(r.Keys.Message(r.RunPayload(id, kid: first.Kid), by: first));
        Assert.Equal(["running"], r.Acks(id));

        // Two more rotations in one chain: the new key, and the one before it for grace; the first is gone.
        var third = r.Keys.Rotate(ActionsRig.Start.AddDays(2));
        var fourth = r.Keys.Rotate(ActionsRig.Start.AddDays(3));
        await r.Handle(r.Keys.KeyMessage(second.Kid));
        Assert.Equal(fourth.Kid, r.Client.Trust.PinnedKid);
        Assert.Equal(third.Kid, (string)Json(r)["key"]!["previous"]!["kid"]!);
        var old = FakeOrgKeys.NewBundleId();
        await r.Handle(r.Keys.Message(r.RunPayload(old, kid: second.Kid), by: second));
        Assert.Equal("bad_signature", r.Code(old));
        var grace = FakeOrgKeys.NewBundleId();
        await r.Handle(r.Keys.Message(r.RunPayload(grace, kid: third.Kid), by: third));
        Assert.Equal(["running"], r.Acks(grace));
    }

    public static TheoryData<string> BadChains => ["endorsed by another key", "a link after the wrong key", "a link's kid is not its key's", "no chain",
        "the chain stops short", "another organization", "a chain of 21"];

    [Theory]
    [MemberData(nameof(BadChains))]
    public async Task AChainThatFails_OffersNoTrust_AndRefusesEveryBundleUntilADetach(string how)
    {
        using var r = new ActionsRig();
        await r.PinAsync();
        var pinned = r.Keys.Current;
        JsonObject m;
        using var stranger = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        switch (how)
        {
            case "endorsed by another key":
                r.Keys.Rotate(ActionsRig.Start.AddDays(1), endorser: stranger);
                m = r.Keys.KeyMessage(pinned.Kid);
                break;
            case "a link after the wrong key":
                r.Keys.Rotate(ActionsRig.Start.AddDays(1));
                m = r.Keys.KeyMessage(pinned.Kid);
                m["chain"]![0]!["prevKid"] = new string('0', 64);
                break;
            case "a link's kid is not its key's":
                r.Keys.Rotate(ActionsRig.Start.AddDays(1));
                m = r.Keys.KeyMessage(pinned.Kid);
                m["chain"]![0]!["kid"] = new string('a', 64);
                break;
            case "no chain":
                r.Keys.Rotate(ActionsRig.Start.AddDays(1));
                m = r.Keys.KeyMessage(pinned.Kid);
                m["chain"] = new JsonArray();
                break;
            case "the chain stops short":
                r.Keys.Rotate(ActionsRig.Start.AddDays(1));
                r.Keys.Rotate(ActionsRig.Start.AddDays(2));
                m = r.Keys.KeyMessage(pinned.Kid);
                m["chain"]!.AsArray().RemoveAt(1);
                break;
            case "another organization":
                r.Keys.Rotate(ActionsRig.Start.AddDays(1));
                m = r.Keys.KeyMessage(pinned.Kid);
                m["org"] = "org_Other0000";
                break;
            default:
                for (var i = 0; i < 21; i++) r.Keys.Rotate(ActionsRig.Start.AddDays(1 + i));
                // The site sends at most 20 links (it asks for a re-pin instead); a desktop sent 21 refuses the chain.
                m = r.Keys.KeyMessage(pinned.Kid);
                Assert.True((bool)m["repin"]!);
                m["repin"] = false;
                m["chain"] = new JsonArray(r.Keys.Keys.Skip(1).Select(l => (JsonNode)new JsonObject
                {
                    ["kid"] = l.Kid, ["publicKey"] = l.PublicKey, ["prevKid"] = l.PrevKid, ["created"] = l.Created, ["endorsement"] = l.Endorsement,
                }).ToArray());
                Assert.Equal(21, m["chain"]!.AsArray().Count);
                break;
        }
        await r.Handle(m);
        Assert.Equal(pinned.Kid, r.Client.Trust.PinnedKid);
        var j = Json(r);
        Assert.NotNull(j["broken"]);
        Assert.Null(j["repin"]);
        // No trust offer: the window cannot trust anything.
        var e = Assert.Throws<RpcException>(() => r.Client.Trust.Trust(r.Keys.Current.Kid));
        Assert.Equal("bad_state", e.Code);
        // Every bundle is refused, even one by the key still pinned.
        var id = FakeOrgKeys.NewBundleId();
        await r.Handle(r.Keys.Message(r.RunPayload(id, kid: pinned.Kid), by: pinned));
        Assert.Equal("bad_signature", r.Code(id));
        Assert.Equal(ActionKeyTrust.BrokenSummary, (string)r.Result(id)["summary"]!);
        Assert.Empty(r.Acks(id));
        // A good chain afterwards changes nothing: only the detach starts again.
        await r.Handle(r.Keys.KeyMessage(null));
        Assert.Equal(pinned.Kid, r.Client.Trust.PinnedKid);
        Assert.NotNull(Json(r)["broken"]);
        r.Store.Forget();
        Assert.Null(r.Client.Trust.PinnedKid);
        await r.Handle(r.Keys.KeyMessage(null));
        Assert.Equal(r.Keys.Current.Kid, r.Client.Trust.PinnedKid);
        Assert.Null(Json(r)["broken"]);
    }

    [Fact]
    public async Task ARepin_PinsNothing_AndWaitsForTrustTheNewKey()
    {
        using var r = new ActionsRig();
        await r.PinAsync();
        var pinned = r.Keys.Current;
        // The vault's key was lost: a new first key, no chain to it.
        var lost = new FakeOrgKeys(ActionsRig.Org, ActionsRig.Start);
        var m = lost.KeyMessage(pinned.Kid);
        Assert.True((bool)m["repin"]!);
        await r.Handle(m);
        Assert.Equal(pinned.Kid, r.Client.Trust.PinnedKid);
        var j = Json(r);
        Assert.Equal(lost.Current.Kid, (string)j["repin"]!["kid"]!);
        Assert.Equal(FakeOrgKeys.Fp(pinned.Kid), (string)j["repin"]!["trusted"]!);
        Assert.False((bool)j["repin"]!["hidden"]!);

        // Meanwhile every bundle is refused, signed by either key.
        var byNew = FakeOrgKeys.NewBundleId();
        await r.Handle(lost.Message(r.RunPayload(byNew, kid: lost.Current.Kid)));
        Assert.Equal("bad_signature", r.Code(byNew));
        Assert.Equal(ActionKeyTrust.RepinSummary, (string)r.Result(byNew)["summary"]!);
        var byOld = FakeOrgKeys.NewBundleId();
        await r.Handle(r.Keys.Message(r.RunPayload(byOld)));
        Assert.Equal("bad_signature", r.Code(byOld));

        // Trust needs the key the window showed.
        Assert.Equal("not_found", Assert.Throws<RpcException>(() => r.Client.Trust.Trust(pinned.Kid)).Code);
        r.Client.Trust.Trust(lost.Current.Kid);
        Assert.Equal(lost.Current.Kid, r.Client.Trust.PinnedKid);
        j = Json(r);
        Assert.Null(j["repin"]);
        Assert.True((bool)j["key"]!["byUser"]!);
        // The old pin is dropped, not kept for grace.
        Assert.Null(j["key"]!["previous"]);
        Assert.Contains(j["activity"]!.AsArray(), a => ((string)a!["text"]!).Contains("(confirmed by the user)"));
        var after = FakeOrgKeys.NewBundleId();
        await r.Handle(lost.Message(r.RunPayload(after, kid: lost.Current.Kid)));
        Assert.Equal(["running"], r.Acks(after));
        var stale = FakeOrgKeys.NewBundleId();
        await r.Handle(r.Keys.Message(r.RunPayload(stale)));
        Assert.Equal("bad_signature", r.Code(stale));
        lost.Dispose();
    }

    [Fact]
    public async Task NotNow_HidesTheRepin_UntilTheSiteAsksAgain()
    {
        using var r = new ActionsRig();
        await r.PinAsync();
        using var lost = new FakeOrgKeys(ActionsRig.Org, ActionsRig.Start);
        await r.Handle(lost.KeyMessage(r.Keys.Current.Kid));
        r.Client.Trust.Dismiss();
        Assert.True((bool)Json(r)["repin"]!["hidden"]!);
        // Still not trusted: bundles still refused.
        var id = FakeOrgKeys.NewBundleId();
        await r.Handle(lost.Message(r.RunPayload(id, kid: lost.Current.Kid)));
        Assert.Equal("bad_signature", r.Code(id));
        // The next hello's action.key asks again: shown again.
        await r.Handle(lost.KeyMessage(r.Keys.Current.Kid));
        Assert.False((bool)Json(r)["repin"]!["hidden"]!);
    }

    [Fact]
    public async Task TheDetach_ClearsTheTrustRecord_AndTheNextKeyIsAFirstPin()
    {
        using var r = new ActionsRig();
        await r.PinAsync();
        r.Store.Forget();
        Assert.Null(r.Client.Trust.PinnedKid);
        Assert.Null(Json(r)["key"]);
        r.Restart();
        Assert.Null(r.Client.Trust.PinnedKid);
        // Another org's key now pins on first use.
        using var other = new FakeOrgKeys("org_Other0000", ActionsRig.Start);
        await r.Handle(other.KeyMessage(null));
        Assert.Equal(other.Current.Kid, r.Client.Trust.PinnedKid);
        Assert.Equal("org_Other0000", r.Client.Trust.Org);
    }

    [Fact]
    public async Task AKeyThatIsNotValid_IsIgnored()
    {
        using var r = new ActionsRig();
        var m = r.Keys.KeyMessage(null);
        m["current"]!["kid"] = new string('b', 64);
        await r.Handle(m);
        Assert.Null(r.Client.Trust.PinnedKid);
        var alg = r.Keys.KeyMessage(null);
        alg["current"]!["alg"] = "RS256";
        await r.Handle(alg);
        Assert.Null(r.Client.Trust.PinnedKid);
    }
}
