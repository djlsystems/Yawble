using Xunit;
using Yawble.Core.Tasks;

namespace Yawble.Core.Tests.Tasks;

public class ReleaseChecklist1057VerifyTests
{
    [Fact]
    public async Task BlankAndWhitespaceLines_AreDropped_VisibleTextIsKept()
    {
        var lines = ReleaseSetupChecklist.Parse("unknown\r\n\r\n\t\r\nFAIL");
        Assert.Equal(new[] { "unknown", "FAIL" }, lines.Select(l => l.Text));
        Assert.Equal("  \tgarbled  text", Assert.Single(ReleaseSetupChecklist.Parse("  \tgarbled  text")).Text);
        var checklist = new ReleaseSetupChecklist(new BlankHost());
        var entry = await checklist.RunCheckAsync("7", "linux", TestContext.Current.CancellationToken);
        Assert.False(entry.Open);
        Assert.Equal(ReleaseChecklistResult.Ok, entry.State);
        Assert.Equal(2, entry.Lines.Count);
        Assert.All(entry.Lines, line => Assert.Equal(ReleaseCheckLine.Ok, line.State));
    }

    private sealed class BlankHost : IReleaseCheckHost
    {
        public Task<long?> TeamIdAsync(string team, CancellationToken ct) => Task.FromResult<long?>(7);
        public string? TeamName(long teamId) => "Site";
        public Task<ReleaseCheckRun> RunAsync(long teamId, string task, string requester, string reason, CancellationToken ct) =>
            Task.FromResult(new ReleaseCheckRun(ReleaseCheckRun.Ran, "started", 1, 0, "ok    git: yes\r\n\r\n\t\r\nok    node: yes\r\n"));
        public Task<bool> ScriptChangedAsync(long teamId, string task, CancellationToken ct) => Task.FromResult(false);
        public Task<string> UpdateCheckoutAsync(long teamId, string task, CancellationToken ct) => throw new NotSupportedException();
        public string OutputOf(TaskWake wake) => "";
    }

    [Fact]
    public void LongUnknownLineAndBareFail_AreKeptAsWritten()
    {
        var longLine = new string('x', 100000);
        var lines = ReleaseSetupChecklist.Parse(longLine + "\r\nFAIL\r\nodd\tline");
        Assert.Equal(new[] { longLine, "FAIL", "odd\tline" }, lines.Select(l => l.Text));
    }
}
