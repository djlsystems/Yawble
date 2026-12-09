using System.Text;
using System.Text.Json.Nodes;
using Xunit;
using Yawble.Core.Link;

namespace Yawble.Core.Tests.Link;

/// <summary>
/// Every refusal code of an action, in the order the computer checks (bad_bundle, too_large, bad_signature, bad_bundle
/// for the payload's form, wrong_target, expired, replayed, then the setting): each alone, and a bundle failing two
/// checks answered with the earlier code. A refusal is an action.result (refused) with no ack before it. Bundles are
/// serialised and signed as the cloud does (ActionBundles.Build), so the exact bytes verify.
/// </summary>
public class ActionBundleVerifierTests
{
    private static JsonObject Draft(ActionsRig r, string id, int steps = 2) => FakeOrgKeys.Draft("run", id, ActionsRig.Org, ActionsRig.Instance,
        "run_Z9y8X7w6V5u4", r.Clock.Now, r.Clock.Now.AddHours(72), r.Keys.Current.Kid,
        new JsonArray(Enumerable.Range(1, steps).Select(i => (JsonNode)FakeOrgKeys.RunStep(i)).ToArray()));

    private static async Task<string?> Send(ActionsRig r, JsonObject message, string id)
    {
        var acks = r.Acks(id).Length;
        var results = r.Of("action.result", id).Length;
        await r.Handle(message);
        // No ack before a refusal, and one result for it.
        Assert.Equal(acks, r.Acks(id).Length);
        Assert.Equal(results + 1, r.Of("action.result", id).Length);
        var result = r.Result(id);
        Assert.Equal("refused", (string)result["status"]!);
        Assert.False((bool)result["ok"]!);
        Assert.Equal(0, (int)result["stepReached"]!);
        Assert.Empty(result["steps"]!.AsArray());
        return (string?)result["code"];
    }

    [Fact]
    public async Task ABundleBuiltAndSignedAsTheCloudDoes_Verifies_AndIsTakenOnce()
    {
        using var r = new ActionsRig();
        await r.PinAsync();
        var id = FakeOrgKeys.NewBundleId();
        var bytes = FakeOrgKeys.Bytes(Draft(r, id));
        // Non-ASCII as it is, no BOM: the signature covers these exact bytes.
        Assert.Equal((byte)'{', bytes[0]);
        Assert.Contains("\"rené@example.com\"", Encoding.UTF8.GetString(bytes));
        await r.Handle(r.Keys.Message(bytes));
        Assert.Equal(["running"], r.Acks(id));
        await r.Client.IdleAsync();
        Assert.Equal("done", (string)r.Result(id)["status"]!);
        Assert.Equal([$"{id}.1", $"{id}.2"], r.Handler.Ran);
    }

    [Fact]
    public async Task TheTestBundles_HaveTheCloudsShapes_AndRollbackAndPolicyVerify()
    {
        string[] Keys(JsonNode? n) => [.. n!.AsObject().Select(x => x.Key)];
        string[] top = ["v", "kind", "bundleId", "org", "instance", "run", "approval", "requester", "approvers", "issued", "expires", "nonce", "kid", "script", "steps"];
        using var r = new ActionsRig();
        await r.PinAsync();

        // A run: its steps in the cloud's order whatever order they were given in, no rollbackOf or policy at all.
        var given = new JsonObject { ["summary"] = "List C:", ["undo"] = new JsonObject { ["params"] = new JsonObject(), ["method"] = "settings.set" }, ["params"] = new JsonObject(), ["method"] = "files.list", ["n"] = 1 };
        var run = FakeOrgKeys.Draft("run", FakeOrgKeys.NewBundleId(), ActionsRig.Org, ActionsRig.Instance, "run_Z9y8X7w6V5u4", r.Clock.Now, r.Clock.Now.AddHours(72),
            r.Keys.Current.Kid, [given]);
        var p = JsonNode.Parse(FakeOrgKeys.Bytes(run))!.AsObject();
        Assert.Equal(top, Keys(p));
        Assert.Equal(["id", "email", "user"], Keys(p["requester"]));
        Assert.Equal(["id", "version", "name", "contentHash"], Keys(p["script"]));
        Assert.Equal(["n", "method", "params", "summary", "undo"], Keys(p["steps"]![0]));
        Assert.Equal(["method", "params"], Keys(p["steps"]![0]!["undo"]));

        // A rollback: steps { n, undo } in reverse, a step given in the run's shape loses its run fields, rollbackOf { run, bundleId }, no approval.
        var of = FakeOrgKeys.NewBundleId();
        var rb = FakeOrgKeys.NewBundleId();
        var rollback = FakeOrgKeys.Draft("rollback", rb, ActionsRig.Org, ActionsRig.Instance, "run_Rb1Rb2Rb3Rb4", r.Clock.Now, r.Clock.Now.AddHours(24), r.Keys.Current.Kid,
            [FakeOrgKeys.UndoStep(3), FakeOrgKeys.RunStep(1, "settings.set", new JsonObject { ["method"] = "settings.set", ["params"] = new JsonObject() })],
            rollbackOf: new JsonObject { ["bundleId"] = of, ["run"] = "run_Z9y8X7w6V5u4" });
        var rbBytes = FakeOrgKeys.Bytes(rollback);
        p = JsonNode.Parse(rbBytes)!.AsObject();
        Assert.Equal([.. top, "rollbackOf"], Keys(p));
        Assert.All(p["steps"]!.AsArray(), s => Assert.Equal(["n", "undo"], Keys(s)));
        Assert.Equal([3, 1], p["steps"]!.AsArray().Select(s => (int)s!["n"]!));
        Assert.Null(p["steps"]![0]!["undo"]);
        Assert.Equal(["run", "bundleId"], Keys(p["rollbackOf"]));
        Assert.Null(p["approval"]);
        Assert.Empty(p["approvers"]!.AsArray());
        Assert.Contains("\"undo\":null", Encoding.UTF8.GetString(rbBytes), StringComparison.Ordinal);

        // A policy: no run, script or steps, policy { version, settings }, no rollbackOf.
        var pol = FakeOrgKeys.NewBundleId();
        var policy = FakeOrgKeys.Draft("policy", pol, ActionsRig.Org, ActionsRig.Instance, null, r.Clock.Now, r.Clock.Now.AddHours(72), r.Keys.Current.Kid, [],
            policy: new JsonObject { ["settings"] = new JsonObject { ["agent.noYolo"] = true }, ["version"] = 4 });
        var polBytes = FakeOrgKeys.Bytes(policy);
        p = JsonNode.Parse(polBytes)!.AsObject();
        Assert.Equal([.. top, "policy"], Keys(p));
        Assert.Equal(["version", "settings"], Keys(p["policy"]));
        Assert.Null(p["run"]);
        Assert.Null(p["script"]);
        Assert.DoesNotContain("rollbackOf", Encoding.UTF8.GetString(polBytes), StringComparison.Ordinal);

        // The desktop takes both as the cloud signs them.
        await r.Handle(r.Keys.Message(polBytes));
        await r.Client.IdleAsync();
        Assert.Equal("done", (string)r.Result(pol)["status"]!);
        await r.Handle(r.Keys.Message(rbBytes));
        await r.Client.IdleAsync();
        Assert.NotEqual("bad_bundle", r.Code(rb));
        Assert.Contains("running", r.Acks(rb));
    }

    [Fact]
    public async Task NotBase64url_IsBadBundle_AndWithNoIdNothingIsSent()
    {
        using var r = new ActionsRig();
        await r.PinAsync();
        var m = r.Run(FakeOrgKeys.NewBundleId());
        m["bundle"] = "not base64url!";
        await r.Handle(m);
        Assert.Empty(r.Of("action.result"));
        Assert.Empty(r.Of("action.ack"));
        Assert.Contains(r.Client.ToJson()["activity"]!.AsArray(), a => (bool)a!["dim"]! && ((string)a["text"]!).Contains("bad_bundle"));
    }

    [Fact]
    public async Task OverTheSize_IsTooLarge_BeforeTheSignatureIsChecked()
    {
        using var r = new ActionsRig();
        await r.PinAsync();
        var id = FakeOrgKeys.NewBundleId();
        var draft = Draft(r, id);
        draft["steps"]![0]!["params"]!["pad"] = new string('x', ActionBundleVerifier.MaxPayloadBytes);
        var m = r.Keys.Message(FakeOrgKeys.Bytes(draft));
        Assert.Equal("too_large", await Send(r, m, id));
        // Signed wrong too: still too_large (the earlier check).
        var id2 = FakeOrgKeys.NewBundleId();
        var draft2 = Draft(r, id2);
        draft2["steps"]![0]!["params"]!["pad"] = new string('x', ActionBundleVerifier.MaxPayloadBytes);
        var bad = r.Keys.Message(FakeOrgKeys.Bytes(draft2));
        bad["sig"]!["s"] = FakeOrgKeys.B64(new byte[64]);
        Assert.Equal("too_large", await Send(r, bad, id2));
    }

    [Fact]
    public async Task AtTheSizeLimit_ItIsNotTooLarge()
    {
        using var r = new ActionsRig();
        await r.PinAsync();
        var id = FakeOrgKeys.NewBundleId();
        var draft = Draft(r, id);
        draft["steps"]![0]!["params"]!["pad"] = "";
        var size = FakeOrgKeys.Bytes(draft).Length;
        draft["steps"]![0]!["params"]!["pad"] = new string('x', ActionBundleVerifier.MaxPayloadBytes - size);
        var bytes = FakeOrgKeys.Bytes(draft);
        Assert.Equal(ActionBundleVerifier.MaxPayloadBytes, bytes.Length);
        await r.Handle(r.Keys.Message(bytes));
        Assert.Equal(["running"], r.Acks(id));
    }

    public static TheoryData<string> BadSignatures => ["an unknown kid", "a signature by another key", "no prefix signed", "a short signature", "no sig", "sig v 2", "no pin yet"];

    [Theory]
    [MemberData(nameof(BadSignatures))]
    public async Task ASignatureThatDoesNotVerify_IsBadSignature(string how)
    {
        using var r = new ActionsRig();
        if (how != "no pin yet") await r.PinAsync();
        var id = FakeOrgKeys.NewBundleId();
        var bytes = FakeOrgKeys.Bytes(Draft(r, id));
        var m = r.Keys.Message(bytes);
        using var other = new FakeOrgKeys(ActionsRig.Org, ActionsRig.Start);
        switch (how)
        {
            case "an unknown kid": m = other.Message(bytes, sigKid: other.Current.Kid); break;
            case "a signature by another key": m["sig"]!["s"] = other.Message(bytes)["sig"]!["s"]!.DeepClone(); break;
            case "no prefix signed":
                m["sig"]!["s"] = FakeOrgKeys.B64(r.Keys.Current.Ec.SignData(bytes, System.Security.Cryptography.HashAlgorithmName.SHA256,
                    System.Security.Cryptography.DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
                break;
            case "a short signature": m["sig"]!["s"] = FakeOrgKeys.B64(new byte[63]); break;
            case "no sig": m.Remove("sig"); break;
            case "sig v 2": m["sig"]!["v"] = 2; break;
        }
        Assert.Equal("bad_signature", await Send(r, m, id));
        Assert.Equal(ActionBundleVerifier.BadSignatureSummary, (string)r.Result(id)["summary"]!);
        Assert.Equal("run_Z9y8X7w6V5u4", (string?)r.Result(id)["run"]);
    }

    public static TheoryData<string> BadForms => ["v 2", "v as text", "no bundleId", "a short bundleId", "no org", "requester missing", "steps not a list",
        "no steps", "101 steps", "a step without params", "kid not sig.kid", "issued 6 minutes ahead", "expires not a time", "run missing",
        "a policy without its policy", "a rollback without rollbackOf", "4 approvers", "unknown kind", "not JSON"];

    [Theory]
    [MemberData(nameof(BadForms))]
    public async Task APayloadNotInItsForm_IsBadBundle_AfterTheSignature(string how)
    {
        using var r = new ActionsRig();
        await r.PinAsync();
        var id = FakeOrgKeys.NewBundleId();
        var d = Draft(r, id);
        byte[]? raw = null;
        switch (how)
        {
            case "v 2": d["v"] = 2; break;
            case "v as text": d["v"] = "1"; break;
            case "no bundleId": d.Remove("bundleId"); break;
            case "a short bundleId": d["bundleId"] = "ab_short"; break;
            case "no org": d.Remove("org"); break;
            case "requester missing": d.Remove("requester"); break;
            case "steps not a list": d["steps"] = new JsonObject(); break;
            case "no steps": d["steps"] = new JsonArray(); break;
            case "101 steps": d["steps"] = new JsonArray(Enumerable.Range(1, 101).Select(i => (JsonNode)FakeOrgKeys.RunStep(Math.Min(i, 100))).ToArray()); break;
            case "a step without params": d["steps"]![0]!.AsObject().Remove("params"); break;
            case "kid not sig.kid": d["kid"] = new string('d', 64); break;
            case "issued 6 minutes ahead": d["issued"] = FakeOrgKeys.At(r.Clock.Now.AddMinutes(6)); break;
            case "expires not a time": d["expires"] = "soon"; break;
            case "run missing": d.Remove("run"); break;
            case "a policy without its policy": d["kind"] = "policy"; d["run"] = null; d["steps"] = new JsonArray(); break;
            case "a rollback without rollbackOf": d["kind"] = "rollback"; break;
            case "4 approvers": d["approvers"] = new JsonArray("a@x", "b@x", "c@x", "d@x"); break;
            case "unknown kind": d["kind"] = "script"; break;
            case "not JSON": raw = Encoding.UTF8.GetBytes("{\"bundleId\":\"" + id + "\", oops"); break;
        }
        var m = r.Keys.Message(raw ?? FakeOrgKeys.Bytes(d));
        await r.Handle(m);
        Assert.Empty(r.Acks(id));
        if (how is "no bundleId" or "a short bundleId" or "not JSON")
        {
            // No id to answer with: nothing goes up, an Activity line stays.
            Assert.Empty(r.Of("action.result"));
            return;
        }
        Assert.Equal("bad_bundle", r.Code(id));
    }

    [Fact]
    public async Task IssuedUpTo5MinutesAhead_IsTaken()
    {
        using var r = new ActionsRig();
        await r.PinAsync();
        var id = FakeOrgKeys.NewBundleId();
        var d = Draft(r, id);
        d["issued"] = FakeOrgKeys.At(r.Clock.Now.AddMinutes(5));
        await r.Handle(r.Keys.Message(FakeOrgKeys.Bytes(d)));
        Assert.Equal(["running"], r.Acks(id));
    }

    [Theory]
    [InlineData("org")]
    [InlineData("instance")]
    public async Task AnotherOrgOrComputer_IsWrongTarget(string field)
    {
        using var r = new ActionsRig();
        await r.PinAsync();
        var id = FakeOrgKeys.NewBundleId();
        var d = Draft(r, id);
        d[field] = field == "org" ? "org_Other0000" : "inst_Other000";
        Assert.Equal("wrong_target", await Send(r, r.Keys.Message(FakeOrgKeys.Bytes(d)), id));
    }

    [Fact]
    public async Task PastItsExpiry_IsExpired_AndAtItsExpiryIsTaken()
    {
        using var r = new ActionsRig();
        await r.PinAsync();
        var at = FakeOrgKeys.NewBundleId();
        var d = Draft(r, at);
        d["expires"] = FakeOrgKeys.At(r.Clock.Now);
        await r.Handle(r.Keys.Message(FakeOrgKeys.Bytes(d)));
        Assert.Equal(["running"], r.Acks(at));
        var past = FakeOrgKeys.NewBundleId();
        var p = Draft(r, past);
        p["issued"] = FakeOrgKeys.At(r.Clock.Now.AddHours(-2));
        p["expires"] = FakeOrgKeys.At(r.Clock.Now.AddTicks(-10));
        Assert.Equal("expired", await Send(r, r.Keys.Message(FakeOrgKeys.Bytes(p)), past));
    }

    [Fact]
    public async Task AKnownIdWithAnotherPayload_IsReplayed_AndAReSignIsTheSameBundle()
    {
        using var r = new ActionsRig();
        await r.PinAsync();
        var id = FakeOrgKeys.NewBundleId();
        await r.Handle(r.Keys.Message(FakeOrgKeys.Bytes(Draft(r, id))));
        await r.Client.IdleAsync();
        Assert.Equal("done", (string)r.Result(id)["status"]!);
        // Re-signed (new nonce, issued, kid after a rotation): the same bundle, answered with its result, not run again.
        var old = r.Keys.Current;
        r.Keys.Rotate(r.Clock.Now);
        await r.Handle(r.Keys.KeyMessage(old.Kid));
        r.Clock.Advance(TimeSpan.FromMinutes(1));
        var again = Draft(r, id);
        await r.Handle(r.Keys.Message(FakeOrgKeys.Bytes(again)));
        Assert.Equal(2, r.Of("action.result", id).Length);
        Assert.Equal("done", (string)r.Result(id)["status"]!);
        Assert.Equal(2, r.Handler.Ran.Count);
        // The same id with other steps: replayed.
        Assert.Equal("replayed", await Send(r, r.Keys.Message(FakeOrgKeys.Bytes(Draft(r, id, steps: 3))), id));
        Assert.Equal(2, r.Handler.Ran.Count);
    }

    [Fact]
    public async Task APolicyNotNewerThanTheOneApplied_IsReplayed()
    {
        using var r = new ActionsRig();
        await r.PinAsync();
        r.Policy = 7;
        var same = FakeOrgKeys.NewBundleId();
        Assert.Equal("replayed", await Send(r, r.PolicyBundle(same, 7), same));
        var older = FakeOrgKeys.NewBundleId();
        Assert.Equal("replayed", await Send(r, r.PolicyBundle(older, 6), older));
        var newer = FakeOrgKeys.NewBundleId();
        await r.Handle(r.PolicyBundle(newer, 8));
        Assert.Equal(["running"], r.Acks(newer));
    }

    [Fact]
    public async Task ARollbackOfABundleAlreadyUndone_IsReplayed()
    {
        using var r = new ActionsRig();
        await r.PinAsync();
        var original = FakeOrgKeys.NewBundleId();
        r.Handler.Answer = a => a.Kind == OrgActionKind.Rollback
            ? new OrgActionOutcome(OrgActionStatus.Undone, null, 1, [new OrgActionStepOutcome(1, true)], "Undone")
            : OrgActionOutcome.Done(2, [], "done");
        var first = FakeOrgKeys.NewBundleId();
        await r.Handle(r.Rollback(first, original));
        await r.Client.IdleAsync();
        Assert.Equal("undone", (string)r.Result(first)["status"]!);
        var second = FakeOrgKeys.NewBundleId();
        Assert.Equal("replayed", await Send(r, r.Rollback(second, original), second));
    }

    [Fact]
    public async Task TheReplayRecord_IsKeptToExpiresPlusOneDay_ThenDropped()
    {
        using var r = new ActionsRig();
        await r.PinAsync();
        var id = FakeOrgKeys.NewBundleId();
        var expires = r.Clock.Now.AddHours(1);
        await r.Handle(r.Run(id, expires: expires));
        await r.Client.IdleAsync();
        // Before expiry, another payload under the id is replayed.
        Assert.Equal("replayed", await Send(r, r.Keys.Message(r.RunPayload(id, steps: 3, expires: expires)), id));
        r.Clock.Now = expires + OrgActionsStore.ReplayAfterExpiry;
        r.Client.Sweep();
        lock (r.Store.Gate) Assert.True(r.Store.Data.Journal.ContainsKey(id));
        r.Clock.Advance(TimeSpan.FromTicks(1));
        r.Client.Sweep();
        lock (r.Store.Gate) Assert.False(r.Store.Data.Journal.ContainsKey(id));
        // Past the window the record is gone, and the bundle itself has expired.
        Assert.Equal("expired", await Send(r, r.Run(id, expires: expires), id));
    }

    public static TheoryData<string, string> TwoFaults => new()
    {
        { "too_large", "bad signature" },
        { "bad_signature", "wrong target" },
        { "bad_signature", "bad form" },
        { "bad_bundle", "wrong target" },
        { "wrong_target", "expired" },
        { "expired", "replayed" },
        { "replayed", "disabled" },
    };

    [Theory]
    [MemberData(nameof(TwoFaults))]
    public async Task ABundleFailingTwoChecks_GetsTheEarlierCode(string expected, string second)
    {
        using var r = new ActionsRig();
        await r.PinAsync();
        var id = FakeOrgKeys.NewBundleId();
        var d = Draft(r, id);
        var resign = false;
        switch (expected)
        {
            case "too_large": d["steps"]![0]!["params"]!["pad"] = new string('x', ActionBundleVerifier.MaxPayloadBytes); break;
            case "bad_signature": resign = true; break;
            case "bad_bundle": d["v"] = 2; break;
            case "wrong_target": d["instance"] = "inst_Other000"; break;
            case "expired": d["issued"] = FakeOrgKeys.At(r.Clock.Now.AddHours(-3)); d["expires"] = FakeOrgKeys.At(r.Clock.Now.AddHours(-1)); break;
            case "replayed":
                await r.Handle(r.Keys.Message(FakeOrgKeys.Bytes(Draft(r, id, steps: 1))));
                await r.Client.IdleAsync();
                break;
        }
        switch (second)
        {
            case "bad signature": resign = true; break;
            case "wrong target": d["org"] = "org_Other0000"; break;
            case "bad form": d["v"] = 9; break;
            case "expired": d["issued"] = FakeOrgKeys.At(r.Clock.Now.AddHours(-3)); d["expires"] = FakeOrgKeys.At(r.Clock.Now.AddHours(-1)); break;
            case "replayed":
                // Known under this id with another payload, and expired: expired first.
                var known = Draft(r, id, steps: 1);
                await r.Handle(r.Keys.Message(FakeOrgKeys.Bytes(known)));
                await r.Client.IdleAsync();
                break;
            case "disabled": r.Store.SetValue(OrgActionsSetting.Never); break;
        }
        var m = r.Keys.Message(FakeOrgKeys.Bytes(d));
        if (resign) m["sig"]!["s"] = FakeOrgKeys.B64(new byte[64]);
        await r.Handle(m);
        Assert.Equal(expected, r.Code(id));
    }
}
