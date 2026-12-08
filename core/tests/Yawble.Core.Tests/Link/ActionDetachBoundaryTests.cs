using Xunit;

namespace Yawble.Core.Tests.Link;

public class ActionDetachBoundaryTests
{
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
}
