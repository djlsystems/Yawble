using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;
using Yawble.Core.Ipc;
using Yawble.Core.Link;
using Yawble.Core.Ui;

namespace Yawble.Core.Tests.Link;

/// <summary>
/// The delivery protocol on this computer: the setting after the checks (Never: disabled; Ask me first: asking, then the
/// answer; Run and tell me: running), a policy bundle never asked or disabled, the lock, one result per bundle kept and
/// sent again after each hello until action.result.ack (30 days), action.cancel before and after a step started, the
/// handlers by kind (and the stubs), and the whole of it through the Cloud Link's socket: the hello's caps, actionKid
/// and policy, results again after a reconnect, and a detach clearing the trust.
/// </summary>
public class ActionDeliveryTests
{
    [Fact]
    public async Task RunAndTellMe_AcksRunning_RunsThroughTheRunHandler_AndAnswersOneResult()
    {
        using var r = new ActionsRig();
        await r.PinAsync();
        var id = FakeOrgKeys.NewBundleId();
        await r.Handle(r.Run(id));
        Assert.Equal(["running"], r.Acks(id));
        await r.Client.IdleAsync();
        var result = r.Result(id);
        Assert.Single(r.Of("action.result", id));
        Assert.True((bool)result["ok"]!);
        Assert.Equal(("done", 2, "run_Z9y8X7w6V5u4"), ((string)result["status"]!, (int)result["stepReached"]!, (string)result["run"]!));
        Assert.Null(result["code"]);
        Assert.Equal(2, result["steps"]!.AsArray().Count);
        Assert.Equal(ActionKeyTrust.Stamp(r.Clock.Now), (string)result["finished"]!);
    }

    [Fact]
    public async Task AskMeFirst_AcksAsking_ThenRunsOnYes_DeclinesOnNo_AndExpiresWhenTooLate()
    {
        using var r = new ActionsRig(setting: OrgActionsSetting.AskFirst);
        await r.PinAsync();
        var yes = FakeOrgKeys.NewBundleId();
        await r.Handle(r.Run(yes));
        Assert.Equal(["asking"], r.Acks(yes));
        Assert.Empty(r.Handler.Called);
        var asking = r.Client.ToJson()["asking"]!.AsArray();
        Assert.Equal(yes, (string)asking.Single()!["bundleId"]!);
        Assert.Equal("Clean up", (string)asking[0]!["payload"]!["script"]!["name"]!);
        // The same bundle again while asking: asking again, never a second entry.
        await r.Handle(r.Run(yes));
        Assert.Equal(["asking", "asking"], r.Acks(yes));
        await r.Client.AnswerAsync(yes, run: true);
        Assert.Equal(["asking", "asking", "running"], r.Acks(yes));
        await r.Client.IdleAsync();
        Assert.Equal("done", (string)r.Result(yes)["status"]!);

        var no = FakeOrgKeys.NewBundleId();
        await r.Handle(r.Run(no));
        await r.Client.AnswerAsync(no, run: false);
        Assert.Equal(("refused", "declined"), ((string)r.Result(no)["status"]!, (string)r.Result(no)["code"]!));
        Assert.Equal("not_found", (await Assert.ThrowsAsync<RpcException>(() => r.Client.AnswerAsync(no, run: true))).Code);

        var late = FakeOrgKeys.NewBundleId();
        await r.Handle(r.Run(late, expires: r.Clock.Now.AddHours(1)));
        r.Clock.Advance(TimeSpan.FromHours(2));
        await r.Client.AnswerAsync(late, run: true);
        Assert.Equal(("refused", "expired"), ((string)r.Result(late)["status"]!, (string)r.Result(late)["code"]!));

        // Nobody answers: at its expiry the sweep answers expired.
        var unanswered = FakeOrgKeys.NewBundleId();
        await r.Handle(r.Run(unanswered, expires: r.Clock.Now.AddHours(1)));
        r.Clock.Advance(TimeSpan.FromMinutes(61));
        r.Client.Sweep();
        await WaitFor(() => r.Of("action.result", unanswered).Length == 1);
        Assert.Equal("expired", r.Code(unanswered));
        Assert.Equal([yes], r.Handler.Called);
    }

    [Fact]
    public async Task Never_RefusesDisabled_ButAPolicyBundleIsNeverDisabledNorAsked()
    {
        using var r = new ActionsRig(setting: OrgActionsSetting.Never);
        await r.PinAsync();
        var id = FakeOrgKeys.NewBundleId();
        await r.Handle(r.Run(id));
        Assert.Empty(r.Acks(id));
        Assert.Equal("disabled", r.Code(id));
        var rb = FakeOrgKeys.NewBundleId();
        await r.Handle(r.Rollback(rb, FakeOrgKeys.NewBundleId()));
        Assert.Equal("disabled", r.Code(rb));
        var policy = FakeOrgKeys.NewBundleId();
        await r.Handle(r.PolicyBundle(policy, 1));
        Assert.Equal(["running"], r.Acks(policy));
        await r.Client.IdleAsync();
        Assert.Equal((1, "done"), ((int)r.Result(policy)["policyVersion"]!, (string)r.Result(policy)["status"]!));

        r.Store.SetValue(OrgActionsSetting.AskFirst);
        var policy2 = FakeOrgKeys.NewBundleId();
        r.Policy = 1;
        await r.Handle(r.PolicyBundle(policy2, 2));
        Assert.Equal(["running"], r.Acks(policy2));
    }

    [Fact]
    public async Task TheSetting_DefaultsToAskMeFirst_RunAndTellOnEnterprise_AndALockMakesItRunAndTell()
    {
        using var r = new ActionsRig(setting: null);
        Assert.Equal(OrgActionsSetting.AskFirst, r.Store.Effective);
        r.Store.Plan = () => "Enterprise";
        Assert.Equal(OrgActionsSetting.RunAndTell, r.Store.Effective);
        r.Store.Plan = () => "pro";
        Assert.Equal(OrgActionsSetting.AskFirst, r.Store.Effective);
        r.Store.SetValue(OrgActionsSetting.Never);
        Assert.Equal("bad_params", Assert.Throws<RpcException>(() => r.Store.SetValue("always")).Code);
        r.Store.SetLock(true, "Acme's policy (version 7)");
        Assert.Equal(OrgActionsSetting.RunAndTell, r.Store.Effective);
        var s = r.Store.SettingJson();
        Assert.Equal(("runAndTell", true, "Acme's policy (version 7)", "never"), ((string)s["value"]!, (bool)s["locked"]!, (string)s["lockedBy"]!, (string)s["chosen"]!));
        Assert.Equal("bad_state", Assert.Throws<RpcException>(() => r.Store.SetValue(OrgActionsSetting.AskFirst)).Code);
        // Locked: a run bundle runs without asking although the person chose Never.
        await r.PinAsync();
        var id = FakeOrgKeys.NewBundleId();
        await r.Handle(r.Run(id));
        Assert.Equal(["running"], r.Acks(id));
        r.Store.SetLock(false, null);
        Assert.Equal(OrgActionsSetting.Never, r.Store.Effective);
        r.Restart();
        Assert.Equal(OrgActionsSetting.Never, r.Store.Effective);
    }

    [Fact]
    public async Task AResult_IsSentAgainAfterEachHello_UntilItsAck_AndDroppedAfter30Days()
    {
        using var r = new ActionsRig();
        await r.PinAsync();
        var a = FakeOrgKeys.NewBundleId();
        var b = FakeOrgKeys.NewBundleId();
        await r.Handle(r.Run(a));
        await r.Handle(r.Run(b));
        await r.Client.IdleAsync();
        r.Client.Disconnected();
        r.Sent.Clear();
        r.Connect();
        Assert.Single(r.Of("action.result", a));
        Assert.Single(r.Of("action.result", b));
        await r.Handle(new JsonObject { ["type"] = "action.result.ack", ["bundleId"] = a });
        r.Sent.Clear();
        // After a restart too: the results are kept in the data folder.
        r.Restart();
        r.Connect();
        Assert.Empty(r.Of("action.result", a));
        Assert.Single(r.Of("action.result", b));
        r.Clock.Advance(OrgActionsStore.ResultsKeptFor + TimeSpan.FromMinutes(1));
        r.Sent.Clear();
        r.Connect();
        Assert.Empty(r.Of("action.result"));
    }

    [Fact]
    public async Task TheSameBundleAgain_IsAnsweredWithItsResult_NeverRunTwice()
    {
        using var r = new ActionsRig();
        await r.PinAsync();
        var id = FakeOrgKeys.NewBundleId();
        var m = r.Run(id);
        await r.Handle(m);
        await r.Client.IdleAsync();
        await r.Handle(m);
        await r.Client.IdleAsync();
        Assert.Equal(["running"], r.Acks(id));
        Assert.Equal(2, r.Of("action.result", id).Length);
        Assert.Single(r.Handler.Called);
    }

    [Fact]
    public async Task ACancel_BeforeAStepStarted_StopsIt_AndAfterIsIgnored()
    {
        using var r = new ActionsRig();
        await r.PinAsync();
        // The first bundle holds the one runner, before its first step; the second waits queued behind it.
        r.Handler.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = FakeOrgKeys.NewBundleId();
        var queued = FakeOrgKeys.NewBundleId();
        await r.Handle(r.Run(first));
        await r.Handler.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        await r.Handle(r.Run(queued));
        await r.Handle(new JsonObject { ["type"] = "action.cancel", ["bundleId"] = queued });
        Assert.Equal(("cancelled", false), ((string)r.Result(queued)["status"]!, (bool)r.Result(queued)["ok"]!));
        // The first is running but no step started yet: a cancel stops it too.
        await r.Handle(new JsonObject { ["type"] = "action.cancel", ["bundleId"] = first });
        Assert.Equal("cancelled", (string)r.Result(first)["status"]!);
        r.Handler.Gate.SetResult();
        await r.Client.IdleAsync();
        Assert.Single(r.Of("action.result", first));
        Assert.Single(r.Of("action.result", queued));
        Assert.Empty(r.Handler.Ran);
        Assert.DoesNotContain(queued, r.Handler.Called);

        // A step started: the cancel is ignored and the bundle reports as usual.
        var started = FakeOrgKeys.NewBundleId();
        var h = new RecordingHandler { Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), StartBeforeGate = true };
        r.Client.SetHandler(OrgActionKind.Run, h);
        await r.Handle(r.Run(started));
        await h.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        await r.Handle(new JsonObject { ["type"] = "action.cancel", ["bundleId"] = started });
        Assert.Empty(r.Of("action.result", started));
        h.Gate.SetResult();
        await r.Client.IdleAsync();
        Assert.Equal("done", (string)r.Result(started)["status"]!);

        // Asking: a cancel closes it.
        r.Store.SetValue(OrgActionsSetting.AskFirst);
        var asking = FakeOrgKeys.NewBundleId();
        await r.Handle(r.Run(asking));
        await r.Handle(new JsonObject { ["type"] = "action.cancel", ["bundleId"] = asking });
        Assert.Equal("cancelled", (string)r.Result(asking)["status"]!);
        Assert.Empty(r.Client.ToJson()["asking"]!.AsArray());
    }

    [Fact]
    public async Task WithNoHandlerBuilt_EachKindAnswersItsStubResult()
    {
        using var r = new ActionsRig();
        foreach (var kind in OrgActionKind.All) r.Client.SetHandler(kind, new NotBuiltOrgActionHandler(kind));
        await r.PinAsync();
        var run = FakeOrgKeys.NewBundleId();
        var rollback = FakeOrgKeys.NewBundleId();
        var policy = FakeOrgKeys.NewBundleId();
        await r.Handle(r.Run(run));
        await r.Handle(r.Rollback(rollback, FakeOrgKeys.NewBundleId()));
        await r.Handle(r.PolicyBundle(policy, 1));
        await r.Client.IdleAsync();
        Assert.Equal(("failed", "step_failed"), ((string)r.Result(run)["status"]!, (string)r.Result(run)["code"]!));
        Assert.Equal(("undo_failed", "undo_unavailable"), ((string)r.Result(rollback)["status"]!, (string)r.Result(rollback)["code"]!));
        Assert.Equal("failed", (string)r.Result(policy)["status"]!);
        Assert.Null(r.Result(policy)["code"]);
        Assert.Equal(NotBuiltOrgActionHandler.Summary, (string)r.Result(run)["summary"]!);
    }

    [Fact]
    public async Task AHandlersAnswer_IsCutToTheWireRules()
    {
        using var r = new ActionsRig();
        await r.PinAsync();
        r.Handler.Answer = a => new OrgActionOutcome(OrgActionStatus.Failed, OrgActionCode.StepFailed, 9,
            Enumerable.Range(1, 5).Select(n => new OrgActionStepOutcome(n, false, new string('c', 100), new string('m', 500))).ToList(),
            new string('s', 399) + "\U0001F600");
        var id = FakeOrgKeys.NewBundleId();
        await r.Handle(r.Run(id));
        await r.Client.IdleAsync();
        var result = r.Result(id);
        Assert.Equal(2, result["steps"]!.AsArray().Count);
        Assert.Equal(2, (int)result["stepReached"]!);
        Assert.Equal(64, ((string)result["steps"]![0]!["error"]!["code"]!).Length);
        Assert.Equal(400, ((string)result["steps"]![0]!["error"]!["message"]!).Length);
        // 399 units and half a surrogate pair: the half is dropped.
        Assert.Equal(399, ((string)result["summary"]!).Length);
        Assert.False((bool)result["ok"]!);
    }

    [Fact]
    public async Task AHandlerThatThrows_AnswersFailed()
    {
        using var r = new ActionsRig();
        await r.PinAsync();
        r.Handler.Answer = _ => throw new InvalidOperationException("boom");
        var id = FakeOrgKeys.NewBundleId();
        await r.Handle(r.Run(id));
        await r.Client.IdleAsync();
        Assert.Equal(("failed", "step_failed"), ((string)r.Result(id)["status"]!, (string)r.Result(id)["code"]!));
        Assert.Contains("InvalidOperationException", (string)r.Result(id)["summary"]!);
    }

    [Fact]
    public async Task ABundleRunningWhenTheAppStopped_EndsFailed_AtTheNextStart()
    {
        using var r = new ActionsRig();
        await r.PinAsync();
        r.Handler.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        r.Handler.StartBeforeGate = true;
        var id = FakeOrgKeys.NewBundleId();
        await r.Handle(r.Run(id));
        await r.Handler.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        r.Restart();
        r.Sent.Clear();
        r.Connect();
        var result = r.Result(id);
        Assert.Equal(("failed", "step_failed"), ((string)result["status"]!, (string)result["code"]!));
        Assert.Contains("while this action ran", (string)result["summary"]!);
        r.Handler.Gate.SetResult();
    }

    [Fact]
    public async Task ThroughTheCloudLink_TheHelloCarriesActions_AndTheProtocolRunsOnTheSocket()
    {
        using var keys = new FakeOrgKeys(ActionsRig.Org, ActionsRig.Start);
        var dir = Directory.CreateDirectory(Path.Combine(TestTemp.Root, "yawble-orgact-link-" + Guid.NewGuid().ToString("N")[..8])).FullName;
        File.WriteAllText(Path.Combine(dir, "cloud-link.json"), JsonSerializer.Serialize(
            new LinkSettings("https://cloud.example.test/", ActionsRig.Instance, "secret-1", "Desk", "Acme", "Group"), new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        var events = new AppEvents();
        var pushed = new List<string>();
        using var sub = events.Subscribe(m => { lock (pushed) pushed.Add((string)m["event"]!); return Task.CompletedTask; });
        await using var link = new CloudLink(dir, (_, _, _) => Task.FromResult<JsonNode?>(null), events);
        link.Actions.Store.SetValue(OrgActionsSetting.RunAndTell);
        link.Actions.PolicyVersion = () => 4;
        var sockets = System.Threading.Channels.Channel.CreateUnbounded<SiteSocket>();
        link.Wait = (_, ct) => Task.Delay(10, ct);
        link.OpenSocket = (_, _) =>
        {
            var s = new SiteSocket();
            sockets.Writer.TryWrite(s);
            return Task.FromResult<WebSocket>(s);
        };
        link.Start();
        var site = await sockets.Reader.ReadAsync(TestContext.Current.CancellationToken).AsTask().WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        var hello = await site.NextAsync("hello");
        Assert.Contains("actions", hello["caps"]!.AsArray().Select(c => (string)c!));
        Assert.True(hello.ContainsKey("actionKid"));
        Assert.Null(hello["actionKid"]);
        Assert.Equal(4, (int)hello["policy"]!["version"]!);

        // The key, then a bundle: pinned, acked, run (the stub answers), the result sent.
        site.Push(keys.KeyMessage(null));
        var id = FakeOrgKeys.NewBundleId();
        var draft = FakeOrgKeys.Draft("run", id, ActionsRig.Org, ActionsRig.Instance, "run_Z9y8X7w6V5u4", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddHours(72),
            keys.Current.Kid, [FakeOrgKeys.RunStep(1)]);
        site.Push(keys.Message(FakeOrgKeys.Bytes(draft)));
        Assert.Equal("running", (string)(await site.NextAsync("action.ack"))["state"]!);
        var result = await site.NextAsync("action.result");
        Assert.Equal((id, "failed"), ((string)result["bundleId"]!, (string)result["status"]!));
        Assert.Equal(keys.Current.Kid, link.Actions.Trust.PinnedKid);
        lock (pushed) Assert.Contains(ActionDeliveryClient.ChangedEvent, pushed);
        Assert.False(CloudLink.Forwards(ActionDeliveryClient.ChangedEvent));

        // The link drops: the next hello names the pinned key, and the result not acknowledged goes again after it.
        site.Hangup();
        var again = await sockets.Reader.ReadAsync(TestContext.Current.CancellationToken).AsTask().WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        var hello2 = await again.NextAsync("hello");
        Assert.Equal(keys.Current.Kid, (string)hello2["actionKid"]!);
        Assert.Equal(id, (string)(await again.NextAsync("action.result"))["bundleId"]!);
        again.Push(new JsonObject { ["type"] = "action.result.ack", ["bundleId"] = id });

        // A re-pin trusted in the window: the hello goes again with the new kid.
        using var lost = new FakeOrgKeys(ActionsRig.Org, ActionsRig.Start);
        again.Push(lost.KeyMessage(keys.Current.Kid));
        await WaitFor(() => link.Actions.ToJson()["repin"] is not null);
        link.TrustActionKey(new JsonObject { ["kid"] = lost.Current.Kid });
        Assert.Equal(lost.Current.Kid, (string)(await again.NextAsync("hello"))["actionKid"]!);

        // Detached on the site: the trust record goes with the link.
        again.Push(new JsonObject { ["type"] = "detached" });
        await WaitFor(() => link.Actions.Trust.PinnedKid is null);
        Assert.Null(link.Actions.ToJson()["key"]);
        lock (link.Actions.Store.Gate) Assert.Empty(link.Actions.Store.Data.Results);
    }

    private static async Task WaitFor(Func<bool> done)
    {
        for (var i = 0; i < 500 && !done(); i++) await Task.Delay(20);
        Assert.True(done());
    }
}
