using Yawble.Core.Teams;
using Xunit;

namespace Yawble.Core.Tests.Teams;

/// <summary>The bounded retry of a git call that reaches a repository by path (clone, fetch, ls-remote), with a fake runner: no git, no local transport.</summary>
public class LocalCloneRetryTests : IDisposable
{
    private const string Transport = "fatal: Could not read from remote repository.\n\nPlease make sure you have the correct access rights";
    private static readonly TimeSpan Pause = TimeSpan.FromMilliseconds(1);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly string _dir = Path.Combine(TestTemp.Root, "local-clone-retry-" + Guid.NewGuid().ToString("N"));

    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    [Fact]
    public async Task ATransportFailureThenSuccess_IsOneRetryAndSucceeds_AndTheHalfMadeFolderIsRemoved()
    {
        var calls = 0;
        var seenOnRetry = true;
        var retries = new List<int>();
        var result = await HostGit.RetryCloneAsync(_ =>
        {
            calls++;
            if (calls == 1) { Directory.CreateDirectory(_dir); File.WriteAllText(Path.Combine(_dir, "half"), "x"); return Task.FromResult(new GitResult(128, "", Transport)); }
            seenOnRetry = Directory.Exists(_dir);
            return Task.FromResult(new GitResult(0, "", ""));
        }, _dir, 3, Pause, (n, _) => retries.Add(n), Ct);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(2, calls);
        Assert.Equal([1], retries);
        Assert.False(seenOnRetry);
    }

    [Fact]
    public async Task ANonTransportFailure_IsNotTriedAgain()
    {
        var calls = 0;
        var result = await HostGit.RetryCloneAsync(_ => { calls++; return Task.FromResult(new GitResult(128, "", "fatal: repository '/x' does not exist")); },
            _dir, 3, Pause, null, Ct);

        Assert.Equal(1, calls);
        Assert.Equal(128, result.ExitCode);
    }

    [Fact]
    public async Task ATransportFailureOnEveryTry_ReturnsTheLastError_AfterTheBoundedTries()
    {
        var calls = 0;
        var result = await HostGit.RetryCloneAsync(_ => { calls++; return Task.FromResult(new GitResult(128, "", Transport + " #" + calls)); },
            _dir, 3, Pause, null, Ct);

        Assert.Equal(3, calls);
        Assert.Equal(128, result.ExitCode);
        Assert.EndsWith("#3", result.Stderr);
    }

    [Fact]
    public async Task ARetriedTransportFailure_IsReportedToOnRunOnce_ButRunsEveryTry()
    {
        var runs = 0;
        var notified = 0;
        var result = await HostGit.RetryTransportAsync(HostGit.NotifyOnFirstTry((notify, _) =>
        {
            runs++;
            if (notify) notified++;
            return Task.FromResult(runs < 3 ? new GitResult(128, "", Transport) : new GitResult(0, "", ""));
        }), 3, Pause, null, Ct);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(3, runs);
        Assert.Equal(1, notified);
    }

    [Fact]
    public async Task ARetriedClone_IsReportedToOnRunOnce_AndStillClearsTheHalfMadeFolder()
    {
        var runs = 0;
        var notified = 0;
        var result = await HostGit.RetryCloneAsync(HostGit.NotifyOnFirstTry((notify, _) =>
        {
            runs++;
            if (notify) notified++;
            if (runs == 1) { Directory.CreateDirectory(_dir); return Task.FromResult(new GitResult(128, "", Transport)); }
            return Task.FromResult(new GitResult(0, "", ""));
        }), _dir, 3, Pause, null, Ct);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal((2, 1), (runs, notified));
        Assert.False(Directory.Exists(_dir));
    }

    [Fact]
    public async Task TheCloneAndTheFetchShareTheSameBound()
    {
        var git = new HostGit(Path.Combine(_dir, "empty.gitconfig"));
        Assert.Equal(3, git.LocalFetchAttempts);
        var missing = Path.Combine(_dir, "no-such-source");
        var e = await Assert.ThrowsAsync<GitException>(() => git.CloneLocalOrThrowAsync(Path.Combine(_dir, "dest"), ["clone", "-q", "--local", missing, Path.Combine(_dir, "dest")], Ct));
        Assert.Contains("failed (", e.Message);
    }
}
