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
