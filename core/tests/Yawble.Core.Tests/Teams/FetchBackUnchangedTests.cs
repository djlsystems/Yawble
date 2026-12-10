using Yawble.Core.Bus;
using Yawble.Core.Logs;
using Yawble.Core.Teams;
using Xunit;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// A fetch-back of a clone whose branch has not moved since the last one does nothing but read the clone's tip: no
/// fetch, no landing, no shared-view update, and team.bundle keeps its bytes and time. A new commit, a branch reset in
/// the team repository or an error left from the last fetch-back are fetched as before; the bundle is rewritten only
/// when a branch head in the shared view moved. Local repositories in temp dirs, no network.
/// </summary>
public class FetchBackUnchangedTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Commit(MemberCheckout checkout, string file, string message)
    {
        File.WriteAllText(Path.Combine(checkout.ClonePath, file), message);
        AgentGit.Ok(checkout, "add", file);
        AgentGit.Ok(checkout, "commit", "-q", "-m", message);
        return AgentGit.Ok(checkout, "rev-parse", "HEAD");
    }

    /// <summary>Every git the host runs from here on, as "subcommand ..." lines.</summary>
    private static List<string> GitCalls(TeamRepos repos)
    {
        var calls = new List<string>();
        repos.Git.OnRun = (_, args) => { lock (calls) calls.Add(string.Join(' ', args)); };
        return calls;
    }

    private static bool Is(string call, string subcommand) => call.StartsWith(subcommand + " ", StringComparison.Ordinal);

    private static (byte[] Bytes, DateTime Time) Snapshot(string file) => (File.ReadAllBytes(file), File.GetLastWriteTimeUtc(file));

    private static async Task<(TeamsFixture F, MemberRef Ada, MemberCheckout Clone, string Team, string Bundle, string First)> AdaFetchedOnce()
    {
        SandboxGit.RequireLocalTransport();
        var f = new TeamsFixture();
        var (_, ada, _) = f.Team();
        var clone = await f.Repos.PrepareAsync(ada, Ct);
        var first = Commit(clone, "a.txt", "a");
        Assert.True((await f.Repos.FetchBackAsync(ada, Ct)).Fetched);
        var bundle = Path.Combine(f.Repos.SharedRepoPath("Alpha"), TeamRepos.SharedBundleFile);
        Assert.True(File.Exists(bundle));
        // Far enough in the past that a rewrite now could never leave the same time.
        File.SetLastWriteTimeUtc(bundle, DateTime.UtcNow.AddHours(-1));
        return (f, ada, clone, f.Repos.RepoOf(ada.TeamId)!.Path, bundle, first);
    }

    [Fact]
    public async Task TheSameCommitTwice_TheSecondFetchBackRunsNoFetch_AndLeavesTheBundleAsItWas()
    {
        var (f, ada, _, team, bundle, first) = await AdaFetchedOnce();
        using var _f = f;
        var seen = new List<DiagEntry>();
        using var capture = Diag.Capture(e => { lock (seen) seen.Add(e); });
        var was = Snapshot(bundle);
        var events = f.Repos.CodeEvents.Read("Alpha").Count;
        lock (f.Log) f.Log.Clear();
        var calls = GitCalls(f.Repos);

        var result = await f.Repos.FetchBackAsync(ada, Ct, deliverableId: 7);

        Assert.Equal(FetchResult.Nothing, result);
        lock (calls)
        {
            // The clone's tip is read and the branch checked for it; nothing else.
            Assert.Equal(2, calls.Count);
            Assert.True(Is(calls[0], "ls-remote"), calls[0]);
            Assert.Equal($"merge-base --is-ancestor {first} refs/heads/members/alpha/ada", calls[1]);
            Assert.DoesNotContain(calls, c => Is(c, "fetch") || Is(c, "bundle") || Is(c, "update-ref") || Is(c, "for-each-ref"));
        }
        var now = Snapshot(bundle);
        Assert.Equal(was.Bytes, now.Bytes);
        Assert.Equal(was.Time, now.Time);
        Assert.Equal(first, AgentGit.Host(team, "rev-parse", "refs/heads/members/alpha/ada"));
        Assert.Equal(events, f.Repos.CodeEvents.Read("Alpha").Count);
        Assert.Null(f.Repos.Row(ada.Id)!.LastError);
        // Nothing above debug, and nothing for the person's log.
        lock (seen) Assert.DoesNotContain(seen, e => e.Area == "teams" && e.Level != LogLevels.Debug);
        lock (f.Log) Assert.Empty(f.Log);
    }

    [Fact]
    public async Task ANewCommit_IsFetchedAndLanded_AndTheBundleIsRewritten()
    {
        var (f, ada, clone, team, bundle, _) = await AdaFetchedOnce();
        using var _f = f;
        var was = Snapshot(bundle);
        var second = Commit(clone, "b.txt", "b");
        var calls = GitCalls(f.Repos);

        var result = await f.Repos.FetchBackAsync(ada, Ct, deliverableId: 8);

        Assert.True(result.Fetched, result.Error);
        Assert.Equal(second, result.Sha);
        Assert.Equal(second, AgentGit.Host(team, "rev-parse", "refs/heads/members/alpha/ada"));
        Assert.Equal(second, f.Repos.Row(ada.Id)!.FetchedSha);
        Assert.Contains(f.Repos.CodeEvents.Read("Alpha"), e => e.Sha == second && e.DeliverableId == 8);
        lock (calls)
        {
            Assert.Contains(calls, c => Is(c, "fetch") && c.Contains("refs/sandbox/fetch/", StringComparison.Ordinal));
            Assert.Contains(calls, c => Is(c, "bundle"));
        }
        Assert.NotEqual(was.Time, File.GetLastWriteTimeUtc(bundle));
        Assert.Contains(second + " refs/heads/members/alpha/ada", AgentGit.Host(team, "bundle", "list-heads", bundle));
    }

    [Fact]
    public async Task TheFetchedCommit_NoLongerOnTheBranch_IsFetchedAgain()
    {
        var (f, ada, clone, team, bundle, first) = await AdaFetchedOnce();
        using var _f = f;
        var second = Commit(clone, "b.txt", "b");
        Assert.True((await f.Repos.FetchBackAsync(ada, Ct)).Fetched);
        Assert.Equal(second, f.Repos.Row(ada.Id)!.FetchedSha);
        // The member's branch is reset in the team repository: the clone's commit (still the fetched one) is not on it.
        AgentGit.Host(team, "update-ref", "refs/heads/members/alpha/ada", first);
        var calls = GitCalls(f.Repos);

        var result = await f.Repos.FetchBackAsync(ada, Ct);

        Assert.True(result.Fetched, result.Error);
        lock (calls) Assert.Contains(calls, c => Is(c, "fetch") && c.Contains("refs/sandbox/fetch/", StringComparison.Ordinal));
        Assert.Equal(second, AgentGit.Host(team, "rev-parse", "refs/heads/members/alpha/ada"));
        Assert.Contains(second + " refs/heads/members/alpha/ada", AgentGit.Host(team, "bundle", "list-heads", bundle));
    }

    [Fact]
    public async Task AnErrorLeftFromTheLastFetchBack_IsFetchedAgain_ButNoHeadMoved_SoTheBundleIsKept()
    {
        var (f, ada, clone, _, bundle, _) = await AdaFetchedOnce();
        using var _f = f;
        // A fetch-back fails (the .git is out of place for a while) and leaves its error on the clone's row.
        var gitDir = Path.Combine(clone.ClonePath, ".git");
        Directory.Move(gitDir, gitDir + ".aside");
        Assert.NotNull((await f.Repos.FetchBackAsync(ada, Ct)).Error);
        Directory.Move(gitDir + ".aside", gitDir);
        Assert.NotNull(f.Repos.Row(ada.Id)!.LastError);
        var was = Snapshot(bundle);
        var calls = GitCalls(f.Repos);

        var result = await f.Repos.FetchBackAsync(ada, Ct);

        Assert.True(result.Fetched, result.Error);
        Assert.Null(f.Repos.Row(ada.Id)!.LastError);
        lock (calls)
        {
            Assert.Contains(calls, c => Is(c, "fetch") && c.Contains("refs/sandbox/fetch/", StringComparison.Ordinal));
            // The shared view was fetched into, its heads compared with its own and the bundle's, and the bundle not written.
            Assert.Contains(calls, c => Is(c, "fetch") && c.Contains("+refs/heads/*:refs/heads/*", StringComparison.Ordinal));
            Assert.Contains(calls, c => Is(c, "bundle list-heads"));
            Assert.DoesNotContain(calls, c => Is(c, "bundle create"));
        }
        var now = Snapshot(bundle);
        Assert.Equal(was.Bytes, now.Bytes);
        Assert.Equal(was.Time, now.Time);
    }

    [Fact]
    public async Task AStartUpWithAnUnchangedClone_CountsItAsUnchanged()
    {
        var (f, ada, clone, _, bundle, _) = await AdaFetchedOnce();
        using var _f = f;
        // The clone's ref files cannot be read with certainty (a reftable folder, which git ignores in a files-format
        // repository), so the start-up check leaves it to the fetch-back, which finds the commit unchanged.
        Directory.CreateDirectory(Path.Combine(clone.ClonePath, ".git", "reftable"));
        Assert.Null(TeamRepos.CloneBranchTip(clone.ClonePath, clone.Branch));
        var seen = new List<DiagEntry>();
        using var capture = Diag.Capture(e => { lock (seen) seen.Add(e); });
        var was = Snapshot(bundle);
        var calls = GitCalls(f.Repos);

        await f.Repos.FetchBackAllAsync([ada], Ct);

        // The start-up pass reads the shared view and its bundle (they match), and fetches or writes nothing.
        lock (calls) Assert.DoesNotContain(calls, c => Is(c, "fetch") || Is(c, "bundle create"));
        lock (seen) Assert.Equal("start-up fetch-back: fetched 0 clones, 0 behind, 1 unchanged",
            Assert.Single(seen, e => e.Text.StartsWith("start-up fetch-back", StringComparison.Ordinal)).Text);
        Assert.Equal(was.Time, File.GetLastWriteTimeUtc(bundle));
    }
}
