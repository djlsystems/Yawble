using Yawble.Core.Bus;
using Yawble.Core.Logs;
using Yawble.Core.Storage;
using Yawble.Core.Teams;
using Xunit;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// team.bundle is compared with the shared view's branch heads on disk, so a bundle left behind by an update that was
/// cut off (the core died between the shared view's fetch and the bundle write, or between a fetch-back's record and
/// the shared view's update) is rewritten by the next update, and by the start-up fetch-back even when every clone is
/// unchanged. A bundle that matches is left as it is. The shared view's fetch goes through a bundle here
/// (<see cref="TeamRepos.SharedFetchSeam"/>), so these tests need no git transport between folders and run in an agent's
/// sandbox too. Local repositories in temp dirs, no network.
/// </summary>
public class SharedBundleOnDiskTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly string[] Identity = ["-c", "user.name=Test", "-c", "user.email=test@example.invalid"];

    /// <summary>A new commit on <paramref name="branch"/> (made from the base's tree, no work tree needed); its sha.</summary>
    private static string CommitOn(string repo, string branch, string message, string from = "HEAD")
    {
        var tree = AgentGit.Host(repo, "rev-parse", from + "^{tree}");
        var sha = AgentGit.Host(repo, [.. Identity, "commit-tree", tree, "-p", from, "-m", message]);
        AgentGit.Host(repo, "update-ref", "refs/heads/" + branch, sha);
        return sha;
    }

    /// <summary>
    /// The shared view's fetch as the product does it (every branch, pruned), through a bundle of the host repository.
    /// Records the shared view of each call.
    /// </summary>
    private static Func<string, string, CancellationToken, Task> BundleFetch(string scratch, List<string>? seen = null) => (shared, repo, _) =>
    {
        if (seen is not null) lock (seen) seen.Add(Path.GetFullPath(shared));
        Directory.CreateDirectory(scratch);
        var file = Path.Combine(scratch, Guid.NewGuid().ToString("N") + ".bundle");
        AgentGit.Host(repo, "bundle", "create", "-q", file, "--branches");
        AgentGit.Host(shared, "fetch", "-q", "--no-tags", "--prune", file, "+refs/heads/*:refs/heads/*");
        File.Delete(file);
        return Task.CompletedTask;
    };

    private static List<string> GitCalls(TeamRepos repos)
    {
        var calls = new List<string>();
        repos.Git.OnRun = (_, args) => { lock (calls) calls.Add(string.Join(' ', args)); };
        return calls;
    }

    private static string Heads(string repo) => AgentGit.Host(repo, "for-each-ref", "--format=%(refname) %(objectname)", "refs/heads/");

    private static string BundleHeads(string shared) =>
        TeamRepos.BundleHeads(AgentGit.Host(shared, "bundle", "list-heads", Path.Combine(shared, TeamRepos.SharedBundleFile)));

    private static (byte[] Bytes, DateTime Time) Snapshot(string file) => (File.ReadAllBytes(file), File.GetLastWriteTimeUtc(file));

    private static void Age(string file) => File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddHours(-1));

    /// <summary>A team with its managed repository and its shared view written once (bundle aged an hour).</summary>
    private static async Task<(TeamsFixture F, MemberRef Ada, TeamRepo Repo, string Shared, string Bundle)> TeamWithSharedView()
    {
        var f = new TeamsFixture();
        f.Repos.SharedFetchSeam = BundleFetch(Path.Combine(f.Db.Dir, "fetches"));
        var (_, ada, _) = f.Team();
        var repo = await f.Repos.EnsureTeamRepoAsync(ada.TeamId, ada.Team, Ct);
        var shared = f.Repos.SharedRepoPath(ada.Team);
        await f.Repos.UpdateSharedAtAsync(shared, repo.Path, repo.BaseBranch, Ct);
        var bundle = Path.Combine(shared, TeamRepos.SharedBundleFile);
        Assert.True(File.Exists(bundle));
        Age(bundle);
        return (f, ada, repo, shared, bundle);
    }

    // ---------------------------------------------------------------- the bundle compared on disk

    [Fact]
    public async Task ABundleBehindTheSharedView_IsRewrittenByTheNextUpdate()
    {
        var (f, _, repo, shared, bundle) = await TeamWithSharedView();
        using var _f = f;
        // An update cut off after its fetch: the shared view has the new head, the bundle does not, and no process
        // remembers it (a new TeamRepos, as after a restart).
        var moved = CommitOn(repo.Path, "members/alpha/ada", "work");
        await BundleFetch(Path.Combine(f.Db.Dir, "fetches"))(shared, repo.Path, Ct);
        Assert.Contains(moved, Heads(shared));
        Assert.DoesNotContain(moved, BundleHeads(shared));
        var after = new TeamRepos(f.AppRoot, f.Db.ConnectionString) { SharedFetchSeam = BundleFetch(Path.Combine(f.Db.Dir, "fetches")) };
        var calls = GitCalls(after);

        await after.UpdateSharedAtAsync(shared, repo.Path, repo.BaseBranch, Ct);

        lock (calls) Assert.Contains(calls, c => c.StartsWith("bundle create", StringComparison.Ordinal));
        Assert.True(File.GetLastWriteTimeUtc(bundle) > DateTime.UtcNow.AddMinutes(-10));
        Assert.Equal(SortedRefLines(Heads(shared)), BundleHeads(shared));
        Assert.Contains("refs/heads/members/alpha/ada " + moved, BundleHeads(shared));
    }

    [Fact]
    public async Task ABundleThatMatches_IsLeftAsItWas()
    {
        var (f, _, repo, shared, bundle) = await TeamWithSharedView();
        using var _f = f;
        var was = Snapshot(bundle);
        var after = new TeamRepos(f.AppRoot, f.Db.ConnectionString) { SharedFetchSeam = BundleFetch(Path.Combine(f.Db.Dir, "fetches")) };
        var calls = GitCalls(after);

        await after.UpdateSharedAtAsync(shared, repo.Path, repo.BaseBranch, Ct);

        lock (calls)
        {
            Assert.Contains(calls, c => c.StartsWith("bundle list-heads", StringComparison.Ordinal));
            Assert.DoesNotContain(calls, c => c.StartsWith("bundle create", StringComparison.Ordinal));
        }
        var now = Snapshot(bundle);
        Assert.Equal(was.Bytes, now.Bytes);
        Assert.Equal(was.Time, now.Time);
    }

    [Theory]
    [InlineData("junk")]
    [InlineData("empty")]
    [InlineData("header cut")]
    [InlineData("pack cut")]
    [InlineData("pack byte changed")]
    public async Task ADamagedOrTruncatedBundle_IsRewritten(string damage)
    {
        var (f, _, repo, shared, bundle) = await TeamWithSharedView();
        using var _f = f;
        var bytes = File.ReadAllBytes(bundle);
        Assert.True(await TeamRepos.BundlePackIntactAsync(bundle, Ct));
        var changed = (byte[])bytes.Clone();
        changed[^25] ^= 0xFF; // inside the pack, before its 20-byte checksum
        File.WriteAllBytes(bundle, damage switch
        {
            "junk" => "not a bundle at all\n"u8.ToArray(),
            "empty" => [],
            // Inside the first ref line: list-heads reads no branch from it.
            "header cut" => bytes[..30],
            // Inside the pack: list-heads and verify still read every branch from the header.
            "pack cut" => bytes[..^10],
            _ => changed,
        });
        Age(bundle);
        Assert.False(await TeamRepos.BundlePackIntactAsync(bundle, Ct));
        var calls = GitCalls(f.Repos);

        await f.Repos.UpdateSharedAtAsync(shared, repo.Path, repo.BaseBranch, Ct);

        lock (calls) Assert.Contains(calls, c => c.StartsWith("bundle create", StringComparison.Ordinal));
        Assert.True(File.GetLastWriteTimeUtc(bundle) > DateTime.UtcNow.AddMinutes(-10));
        Assert.True(await TeamRepos.BundlePackIntactAsync(bundle, Ct));
        Assert.Equal(SortedRefLines(Heads(shared)), BundleHeads(shared));
    }

    [Fact]
    public void BundleHeads_KeepsOnlyBranches_AsSortedRefShaLines()
    {
        var a = new string('a', 40);
        var b = new string('b', 40);
        var c = new string('c', 40);
        Assert.Equal($"refs/heads/main {b}\nrefs/heads/members/alpha/ada {a}",
            TeamRepos.BundleHeads($"{a} refs/heads/members/alpha/ada\n{c} HEAD\n{c} refs/tags/v1\n\n{b} refs/heads/main\n"));
        Assert.Equal("", TeamRepos.BundleHeads(""));
    }

    private static string SortedRefLines(string forEachRef) =>
        string.Join('\n', forEachRef.Split('\n', StringSplitOptions.RemoveEmptyEntries).Order(StringComparer.Ordinal));

    // ---------------------------------------------------------------- the start-up pass

    /// <summary>
    /// Ada's clone (a plain repository on her branch, made without any transport) with one commit, that commit landed in
    /// the team repository and recorded as fetched back: what a fetch-back leaves before it updates the shared view.
    /// </summary>
    private static string CloneWithWorkFetchedBack(TeamsFixture f, MemberRef ada, TeamRepo repo)
    {
        var checkout = f.Repos.CheckoutOf(ada, repo);
        Directory.CreateDirectory(checkout.ClonePath);
        AgentGit.Host(checkout.ClonePath, "init", "-q", "-b", checkout.Branch);
        var scratch = Path.Combine(f.Db.Dir, "fetches");
        Directory.CreateDirectory(scratch);
        var file = Path.Combine(scratch, "base.bundle");
        AgentGit.Host(repo.Path, "bundle", "create", "-q", file, repo.BaseBranch);
        AgentGit.Host(checkout.ClonePath, "fetch", "-q", "--update-head-ok", file,$"+refs/heads/{repo.BaseBranch}:refs/heads/{checkout.Branch}");
        var sha = CommitOn(checkout.ClonePath, checkout.Branch, "ada's work", from: "refs/heads/" + checkout.Branch);
        var back = Path.Combine(scratch, "work.bundle");
        AgentGit.Host(checkout.ClonePath, "bundle", "create", "-q", back, checkout.Branch);
        AgentGit.Host(repo.Path, "fetch", "-q", back, $"+refs/heads/{checkout.Branch}:refs/heads/{checkout.Branch}");
        using (var c = Db.Open(f.Db.ConnectionString))
            c.Exec("INSERT OR REPLACE INTO member_clones (member_id, path, branch, created_at, fetched_at, fetched_sha) VALUES ($m, $p, $b, $c, $c, $s);",
                ("$m", ada.Id), ("$p", checkout.ClonePath), ("$b", checkout.Branch), ("$c", DateTime.UtcNow.ToString("o")), ("$s", sha));
        Assert.Equal(sha, TeamRepos.CloneBranchTip(checkout.ClonePath, checkout.Branch));
        return sha;
    }

    [Fact]
    public async Task ACrashAfterTheFetchBackWasRecorded_TheNextStartUpBringsTheBundleToTheMembersCommit()
    {
        var (f, ada, repo, shared, bundle) = await TeamWithSharedView();
        using var _f = f;
        // The process dies here: the branch is in the team repository and fetched_sha says so; the shared view and
        // its bundle never got it.
        var sha = CloneWithWorkFetchedBack(f, ada, repo);
        Assert.DoesNotContain(sha, Heads(shared));
        Assert.DoesNotContain(sha, BundleHeads(shared));
        var seen = new List<DiagEntry>();
        using var capture = Diag.Capture(e => { lock (seen) seen.Add(e); });
        var log = new List<string>();
        var restarted = new TeamRepos(f.AppRoot, f.Db.ConnectionString, log: line => { lock (log) log.Add(line); })
            { SharedFetchSeam = BundleFetch(Path.Combine(f.Db.Dir, "fetches")) };
        var calls = GitCalls(restarted);

        await restarted.FetchBackAllAsync([ada], Ct);

        // The clone itself was left alone as unchanged; the shared view and its bundle were brought up to date.
        lock (calls) Assert.DoesNotContain(calls, c => c.StartsWith("ls-remote", StringComparison.Ordinal));
        lock (seen) Assert.Equal("start-up fetch-back: fetched 0 clones, 0 behind, 1 unchanged",
            Assert.Single(seen, e => e.Text.StartsWith("start-up fetch-back", StringComparison.Ordinal)).Text);
        Assert.Contains($"refs/heads/{f.Repos.CheckoutOf(ada, repo).Branch} {sha}", BundleHeads(shared));
        Assert.Equal(SortedRefLines(Heads(repo.Path)), BundleHeads(shared));
        lock (log) Assert.Empty(log);

        // The next start finds everything level: reads only, nothing fetched or written.
        Age(bundle);
        var was = Snapshot(bundle);
        var fetches = new List<string>();
        restarted.SharedFetchSeam = BundleFetch(Path.Combine(f.Db.Dir, "fetches"), fetches);
        lock (calls) calls.Clear();
        await restarted.FetchBackAllAsync([ada], Ct);
        lock (fetches) Assert.Empty(fetches);
        lock (calls) Assert.DoesNotContain(calls, c => c.StartsWith("bundle create", StringComparison.Ordinal));
        Assert.Equal(was.Time, File.GetLastWriteTimeUtc(bundle));
    }

    [Fact]
    public async Task AnExtraRepositorysSharedView_IsCoveredByTheStartUpPassToo()
    {
        var (f, ada, repo, shared, bundle) = await TeamWithSharedView();
        using var _f = f;
        var lib = Path.Combine(f.Db.Dir, "lib");
        Directory.CreateDirectory(lib);
        AgentGit.Host(lib, "init", "-q", "-b", "main");
        AgentGit.Host(lib, [.. Identity, "commit", "-q", "--allow-empty", "-m", "lib"]);
        var extra = await f.Repos.AddExtraAsync(ada.TeamId, ada.Team, "lib", lib, null, writable: true, Ct);
        var libShared = f.Repos.ExtraSharedPath(ada.Team, extra.Name);
        await f.Repos.UpdateSharedAtAsync(libShared, lib, extra.BaseBranch, Ct);
        var libBundle = Path.Combine(libShared, TeamRepos.SharedBundleFile);
        // The main repository's view is level (Ada's work was shared before the crash)...
        CloneWithWorkFetchedBack(f, ada, repo);
        await f.Repos.UpdateSharedAtAsync(shared, repo.Path, repo.BaseBranch, Ct);
        Age(bundle);
        var mainWas = Snapshot(bundle);
        // ...the extra's is not: a branch landed in it and the process died before its shared view was updated.
        var moved = CommitOn(lib, "members/alpha/ada", "ada's lib work");
        Assert.DoesNotContain(moved, BundleHeads(libShared));
        var fetches = new List<string>();
        var restarted = new TeamRepos(f.AppRoot, f.Db.ConnectionString) { SharedFetchSeam = BundleFetch(Path.Combine(f.Db.Dir, "fetches"), fetches) };

        await restarted.FetchBackAllAsync([ada], Ct);

        Assert.Contains("refs/heads/members/alpha/ada " + moved, BundleHeads(libShared));
        Assert.Equal(SortedRefLines(Heads(lib)), BundleHeads(libShared));
        // Only the view that was behind was fetched into; the main one's bundle kept its bytes and time.
        lock (fetches) Assert.Equal([Path.GetFullPath(libShared)], fetches);
        Assert.Equal(mainWas.Bytes, File.ReadAllBytes(bundle));
        Assert.Equal(mainWas.Time, File.GetLastWriteTimeUtc(bundle));
        Assert.True(File.Exists(libBundle));
    }

    [Fact]
    public async Task AStartUpPassThatFails_IsLoggedAndTheStartUpGoesOn()
    {
        var (f, ada, repo, shared, _) = await TeamWithSharedView();
        using var _f = f;
        CloneWithWorkFetchedBack(f, ada, repo);
        var log = new List<string>();
        var restarted = new TeamRepos(f.AppRoot, f.Db.ConnectionString, log: line => { lock (log) log.Add(line); })
            { SharedFetchSeam = (_, _, _) => throw new GitException("the fetch failed") };

        await restarted.FetchBackAllAsync([ada], Ct);

        lock (log) Assert.Contains(log, l => l.Contains("was not updated at start-up", StringComparison.Ordinal) && l.Contains("the fetch failed", StringComparison.Ordinal));
        // A later update (the stale flag set by the failure, and the bundle on disk) still rewrites it.
        restarted.SharedFetchSeam = BundleFetch(Path.Combine(f.Db.Dir, "fetches"));
        await restarted.UpdateSharedAtAsync(shared, repo.Path, repo.BaseBranch, Ct);
        Assert.Equal(SortedRefLines(Heads(repo.Path)), BundleHeads(shared));
    }
}
