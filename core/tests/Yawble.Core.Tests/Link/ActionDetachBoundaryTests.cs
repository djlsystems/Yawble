using System.Text.Json.Nodes;
using Xunit;
using Yawble.Core.Link;

namespace Yawble.Core.Tests.Link;

public class ActionDetachBoundaryTests
{
    [Fact]
    public async Task DetachDuringHelloResend_DoesNotSendTheRemainingOldResultsOnTheFreshLink()
    {
        using var r = new ActionsRig();
        await r.PinAsync();
        await r.Handle(r.Run(FakeOrgKeys.NewBundleId()));
        await r.Client.IdleAsync();
        await r.Handle(r.Run(FakeOrgKeys.NewBundleId()));
        await r.Client.IdleAsync();
        r.Client.Disconnected();
        var freshSends = new List<System.Text.Json.Nodes.JsonObject>();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resend = r.Client.ConnectedAsync(async _ =>
        {
            entered.TrySetResult();
            await release.Task;
        });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        r.Client.Disconnected();
        r.Store.Forget();
        Assert.Equal(OrgActionsSetting.AskFirst, r.Store.Effective);
        await r.Client.ConnectedAsync(m =>
        {
            freshSends.Add((System.Text.Json.Nodes.JsonObject)m.DeepClone());
            return Task.CompletedTask;
        });
        await r.PinAsync();
        release.SetResult();
        await resend;
        Assert.Empty(freshSends);
    }

    private static string? Type(JsonObject m) => (string?)m["type"];

    private static string? Id(JsonObject m) => (string?)m["bundleId"];

    [Fact]
    public async Task AnAckOnALinkFromBeforeADetach_LeavesTheNewAttachmentsResultWithTheSameId()
    {
        using var r = new ActionsRig();
        await r.PinAsync();
        var id = FakeOrgKeys.NewBundleId();
        await r.Handle(r.Run(id));
        await r.Client.IdleAsync();

        // Detached while the link made before stays open; attached again and the same id runs for the new attachment.
        r.Store.Forget();
        r.Store.SetValue(OrgActionsSetting.RunAndTell);
        await r.PinAsync();
        lock (r.Sent) r.Sent.Clear();
        await r.Handle(r.Run(id));
        await r.Client.IdleAsync();
        // Nothing of the new attachment goes through the old attachment's link.
        Assert.Empty(r.Of("action.result", id));
        lock (r.Store.Gate) Assert.True(r.Store.Data.Results.ContainsKey(id));

        await r.Handle(new JsonObject { ["type"] = "action.result.ack", ["bundleId"] = id });
        lock (r.Store.Gate) Assert.True(r.Store.Data.Results.ContainsKey(id));

        // The new attachment's own link sends it after its hello, and its ack removes it.
        r.Client.Disconnected();
        r.Connect();
        Assert.Equal("done", (string?)r.Result(id)["status"]);
        await r.Handle(new JsonObject { ["type"] = "action.result.ack", ["bundleId"] = id });
        lock (r.Store.Gate) Assert.False(r.Store.Data.Results.ContainsKey(id));
    }

    [Fact]
    public async Task AResultWhoseSendWaitsOverADetach_GoesOnlyThroughItsOwnLink_AndIsNotKept()
    {
        using var r = new ActionsRig();
        await r.PinAsync();
        r.Client.Disconnected();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await r.Client.ConnectedAsync(async m =>
        {
            if (Type(m) != "action.result") return;
            entered.TrySetResult();
            await release.Task;
        });
        var id = FakeOrgKeys.NewBundleId();
        await r.Handle(r.Run(id));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        r.Client.Disconnected();
        r.Store.Forget();
        var fresh = new List<JsonObject>();
        await r.Client.ConnectedAsync(m =>
        {
            lock (fresh) fresh.Add((JsonObject)m.DeepClone());
            return Task.CompletedTask;
        });
        await r.PinAsync();
        release.SetResult();
        await r.Client.IdleAsync();

        lock (fresh) Assert.DoesNotContain(fresh, m => Id(m) == id);
        lock (r.Store.Gate) Assert.Empty(r.Store.Data.Results);
    }

    [Fact]
    public async Task ARefusalWhoseAttachmentEndsBeforeItIsSent_IsNotSentOnTheFreshLink()
    {
        using var r = new ActionsRig(connect: false, setting: OrgActionsSetting.Never);
        var fresh = new List<JsonObject>();
        var old = new List<JsonObject>();
        ActionDeliveryClient? client = null;
        var detached = false;
        // The detach and a fresh connection come right after the refusal is kept, before it is sent.
        client = new ActionDeliveryClient(r.Store, () => ActionsRig.Instance, s =>
        {
            if (detached || !s.Contains("was refused", StringComparison.Ordinal)) return;
            detached = true;
            client!.Disconnected();
            r.Store.Forget();
            client.ConnectedAsync(m =>
            {
                lock (fresh) fresh.Add((JsonObject)m.DeepClone());
                return Task.CompletedTask;
            }).GetAwaiter().GetResult();
        });
        using var _ = client;
        await client.ConnectedAsync(m =>
        {
            lock (old) old.Add((JsonObject)m.DeepClone());
            return Task.CompletedTask;
        });
        await client.HandleAsync(r.Keys.KeyMessage(null));
        var id = FakeOrgKeys.NewBundleId();
        await client.HandleAsync(r.Run(id));

        Assert.True(detached);
        lock (fresh) Assert.Empty(fresh);
        lock (old) Assert.DoesNotContain(old, m => Id(m) == id);
        lock (r.Store.Gate) Assert.Empty(r.Store.Data.Results);
    }

    [Fact]
    public async Task DetachWhileAnActionWaits_DoesNotRestoreResultsOrStartSteps()
    {
        using var r = new ActionsRig();
        await r.PinAsync();
        r.Handler.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var id = FakeOrgKeys.NewBundleId();
        await r.Handle(r.Run(id));
        await r.Handler.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        r.Client.Disconnected();
        r.Store.Forget();
        lock (r.Store.Gate)
        {
            Assert.Null(r.Store.Data.Trust);
            Assert.Empty(r.Store.Data.Journal);
            Assert.Empty(r.Store.Data.Results);
        }

        r.Handler.Gate.SetResult();
        await r.Client.IdleAsync();
        lock (r.Store.Gate) Assert.Empty(r.Store.Data.Results);
        Assert.Empty(r.Handler.Ran);
    }

    /// <summary>A handler that does not stop when cancelled: it waits for the test, then asks for its first step and
    /// answers done whatever it was told.</summary>
    private sealed class StubbornHandler : IOrgActionHandler
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool? StepAllowed { get; private set; }

        public async Task<OrgActionOutcome> RunAsync(OrgAction action, IOrgActionRun run, CancellationToken ct)
        {
            Entered.TrySetResult();
            await Release.Task;
            StepAllowed = run.StepStarting(1);
            return OrgActionOutcome.Done(1, [new OrgActionStepOutcome(1, true)], "1 step done");
        }
    }

    [Fact]
    public async Task AResultArrivingAfterADetachAndAFreshAttach_IsNeitherKeptNorSent_NorResentAfterTheNextHello()
    {
        using var r = new ActionsRig();
        var stubborn = new StubbornHandler();
        r.Client.SetHandler(OrgActionKind.Run, stubborn);
        await r.PinAsync();
        var id = FakeOrgKeys.NewBundleId();
        await r.Handle(r.Run(id));
        await stubborn.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        r.Client.Disconnected();
        r.Store.Forget();
        // Attached again: a key pinned afresh and a hello on the new link.
        r.Connect();
        await r.PinAsync();
        lock (r.Store.Gate) Assert.NotNull(r.Store.Data.Trust);

        stubborn.Release.SetResult();
        await r.Client.IdleAsync();

        Assert.False(stubborn.StepAllowed);
        lock (r.Store.Gate)
        {
            Assert.Empty(r.Store.Data.Results);
            Assert.False(r.Store.Data.Journal.ContainsKey(id));
        }
        Assert.Empty(r.Of("action.result", id));

        // The next hello sends nothing of it either.
        r.Client.Disconnected();
        r.Connect();
        Assert.Empty(r.Of("action.result", id));

        // The new attachment still runs its own bundles (the detach gave the setting back to its default).
        r.Store.SetValue(OrgActionsSetting.RunAndTell);
        var next = FakeOrgKeys.NewBundleId();
        r.Client.SetHandler(OrgActionKind.Run, r.Handler);
        await r.Handle(r.Run(next));
        await r.Client.IdleAsync();
        Assert.Equal("done", (string?)r.Result(next)["status"]);
    }
}
