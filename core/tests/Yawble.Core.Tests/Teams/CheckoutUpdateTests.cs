using Yawble.Core.Teams;
using Xunit;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// Bringing the person's checkout of a team repository up to date with origin (TeamRepos.CheckoutUpdateAsync): a
/// fast-forward only, refused with nothing moved otherwise. Origin's state is written with update-ref and the fetch is a
/// seam: git's local transport cannot run in a sandbox.
/// </summary>
public class CheckoutUpdateTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Rig : IDisposable
    {
        public TeamsFixture F { get; } = new();
        public long TeamId { get; }
        public string Checkout { get; }
        public TeamRepos Repos { get; }
        public int Fetches;
        public GitResult FetchAnswer = new(0, "", "");

        public Rig(bool withOrigin = true)
        {
            var (manager, _, _) = F.Team();
            TeamId = manager.TeamId;
            Checkout = Path.Combine(F.Db.Dir, "checkout");
            Directory.CreateDirectory(Checkout);
            Git("init", "-q", "-b", "trunk");
            Git("config", "user.name", "Person");
            Git("config", "user.email", "p@example.invalid");
            Git("config", "commit.gpgsign", "false");
            File.WriteAllText(Path.Combine(Checkout, "README.md"), "# service\n");
            Git("add", "README.md");
            Git("commit", "-q", "-m", "initial");
            if (withOrigin)
            {
                // Never contacted: the fetch is the seam below.
                Git("remote", "add", "origin", "https://git.example.invalid/acme/service.git");
                Git("update-ref", "refs/remotes/origin/trunk", "HEAD");
            }
            Repos = new TeamRepos(F.AppRoot, F.Db.ConnectionString)
            {
                Pusher = F.Repos.Pusher,
                FetchOriginSeam = (_, _) => { Fetches++; return Task.FromResult(FetchAnswer); },
            };
        }

        public string Git(params string[] args) => AgentGit.Host(Checkout, args);

        public string Rev(string reference) => Git("rev-parse", reference);

        /// <summary>A commit on top of <paramref name="parent"/> that adds a file, made without touching the checkout or its index.</summary>
        public string CommitOn(string parent, string file, string content)
        {
            var index = Path.Combine(F.Db.Dir, "index-" + Guid.NewGuid().ToString("N")[..6]);
            var env = new Dictionary<string, string> { ["GIT_INDEX_FILE"] = index };
            AgentGit.HostWithEnv(Checkout, env, "read-tree", parent);
            var source = Path.Combine(F.Db.Dir, "blob-" + Guid.NewGuid().ToString("N")[..6]);
            File.WriteAllText(source, content);
            var blob = Git("hash-object", "-w", source);
            AgentGit.HostWithEnv(Checkout, env, "update-index", "--add", "--cacheinfo", $"100644,{blob},{file}");
            var tree = AgentGit.HostWithEnv(Checkout, env, "write-tree");
            return Git("-c", "user.name=Other", "-c", "user.email=o@example.invalid", "commit-tree", tree, "-p", parent, "-m", "add " + file);
        }

        /// <summary>Origin's trunk (as a fetch would leave it) moves on by one commit adding <paramref name="file"/>.</summary>
        public string OriginMovesOn(string file, string content = "x\n")
        {
            var sha = CommitOn(Rev("refs/remotes/origin/trunk"), file, content);
            Git("update-ref", "refs/remotes/origin/trunk", sha);
            return sha;
        }

        public Task<TeamGitResult> UpdateAsync() => Repos.CheckoutUpdateAsync(TeamId, "Alpha", Checkout, "trunk", Ct);

        public void Dispose() => F.Dispose();
    }

    private static string Short(string sha) => sha[..12];

    [Fact]
    public async Task ItFastForwardsTheCheckoutToOrigins_FilesIncluded_AndSaysOldToNew()
    {
        using var rig = new Rig();
        var old = rig.Rev("HEAD");
        var next = rig.OriginMovesOn("new.txt", "new\n");

        var r = await rig.UpdateAsync();
        Assert.Equal("brought-current", r.Outcome);
        Assert.True(r.Changed);
        Assert.Equal($"Checkout {rig.Checkout}: {Short(old)} -> {Short(next)}.", r.Message);
        Assert.Equal(next, rig.Rev("refs/heads/trunk"));
        Assert.Equal("new\n", File.ReadAllText(Path.Combine(rig.Checkout, "new.txt")));
        Assert.Equal("", rig.Git("status", "--porcelain"));
        Assert.Equal(1, rig.Fetches);
        Assert.Equal(1, r.CommitCount);

        var again = await rig.UpdateAsync();
        Assert.Equal("up-to-date", again.Outcome);
        Assert.False(again.Changed);
        Assert.Equal($"Checkout {rig.Checkout} is already up to date at {Short(next)}.", again.Message);
    }

    [Fact]
    public async Task UncommittedChanges_AreRefused_AndNothingMoves()
    {
        using var rig = new Rig();
        var old = rig.Rev("HEAD");
        rig.OriginMovesOn("new.txt");
        File.WriteAllText(Path.Combine(rig.Checkout, "README.md"), "# my edit in progress\n");

        var r = await rig.UpdateAsync();
        Assert.Equal("refused", r.Outcome);
        Assert.False(r.Changed);
        Assert.Contains("uncommitted changes", r.Message);
        Assert.Equal(old, rig.Rev("refs/heads/trunk"));
        Assert.Equal("# my edit in progress\n", File.ReadAllText(Path.Combine(rig.Checkout, "README.md")));
        Assert.False(File.Exists(Path.Combine(rig.Checkout, "new.txt")));
    }

    [Fact]
    public async Task ACrlfOnlyCheckoutUnderAutocrlf_IsNotDirty_AndIsBroughtCurrent()
    {
        using var rig = new Rig();
        // An LF file in the repository, checked out with CRLF as Git for Windows does under core.autocrlf=true.
        rig.Git("config", "core.autocrlf", "true");
        File.Delete(Path.Combine(rig.Checkout, "README.md"));
        rig.Git("checkout", "--", "README.md");
        Assert.Equal("# service\r\n", File.ReadAllText(Path.Combine(rig.Checkout, "README.md")));
        var next = rig.OriginMovesOn("new.txt");

        var r = await rig.UpdateAsync();
        Assert.Equal("brought-current", r.Outcome);
        Assert.Equal(next, rig.Rev("refs/heads/trunk"));
        Assert.Equal("# service\r\n", File.ReadAllText(Path.Combine(rig.Checkout, "README.md"))); // its line endings kept
        Assert.True(File.Exists(Path.Combine(rig.Checkout, "new.txt")));
    }

    [Fact]
    public async Task ALocalBaseWithCommitsOriginLacks_IsRefusedSayingHowMany()
    {
        using var rig = new Rig();
        rig.OriginMovesOn("theirs.txt");
        File.WriteAllText(Path.Combine(rig.Checkout, "mine.txt"), "mine\n");
        rig.Git("add", "mine.txt");
        rig.Git("commit", "-q", "-m", "mine");
        var mine = rig.Rev("HEAD");

        var r = await rig.UpdateAsync();
        Assert.Equal("refused", r.Outcome);
        Assert.Contains("has 1 commit(s) origin does not have", r.Message);
        Assert.Equal(mine, rig.Rev("refs/heads/trunk"));
        Assert.False(File.Exists(Path.Combine(rig.Checkout, "theirs.txt")));
    }

    [Fact]
    public async Task AnotherBranchCheckedOut_IsRefusedNamingIt()
    {
        using var rig = new Rig();
        var old = rig.Rev("HEAD");
        rig.OriginMovesOn("new.txt");
        rig.Git("checkout", "-q", "-b", "feature");

        var r = await rig.UpdateAsync();
        Assert.Equal("refused", r.Outcome);
        Assert.Equal($"{rig.Checkout} has feature checked out, not trunk; nothing changed.", r.Message);
        Assert.Equal(old, rig.Rev("refs/heads/trunk"));
        Assert.Equal(0, rig.Fetches);
    }

    [Fact]
    public async Task NoOrigin_IsRefused()
    {
        using var rig = new Rig(withOrigin: false);
        var old = rig.Rev("HEAD");
        var r = await rig.UpdateAsync();
        Assert.Equal("refused", r.Outcome);
        Assert.Contains("has no origin", r.Message);
        Assert.Equal(old, rig.Rev("refs/heads/trunk"));
        Assert.Equal(0, rig.Fetches);
    }

    [Fact]
    public async Task AFailedFetch_ChangesNothing()
    {
        using var rig = new Rig();
        var old = rig.Rev("HEAD");
        rig.OriginMovesOn("new.txt");
        rig.FetchAnswer = new GitResult(128, "", "fatal: unable to access 'https://user:secret@git.example.invalid/': Could not resolve host");

        var r = await rig.UpdateAsync();
        Assert.Equal("fetch-failed", r.Outcome);
        Assert.DoesNotContain("secret", r.Message);
        Assert.Equal(old, rig.Rev("refs/heads/trunk"));
    }
}
