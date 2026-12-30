using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;
using Yawble.Core.Bus;
using Yawble.Core.Storage;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// A team's repositories keep their address through an export, an import, a copy and a move, without a password in it, and an address
/// that cannot be used or reached is told in the import's needs. Fakes only: a fake git and the reach seam; no network. The
/// real-git class at the end needs git but not its local transport.
/// </summary>
public class TeamRepoOriginTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Pw = "pw-not-real-77";

    private readonly string _dir = Directory.CreateTempSubdirectory("yawble-origin-").FullName;
    private readonly List<IDisposable> _owned = [];

    public void Dispose()
    {
        for (var i = _owned.Count - 1; i >= 0; i--) _owned[i].Dispose();
        NewTeamRepos.ReachSeam.Value = null;
        RepoOriginAsk.LimitSeam.Value = null;
        try { TestFiles.DeleteTree(_dir); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private sealed class Disposer(Action dispose) : IDisposable
    {
        public void Dispose() => dispose();
    }

    /// <summary>Gives each repository folder the address its folder name is mapped to, and records what the import sets.</summary>
    private sealed class FakeGit(Dictionary<string, string?> addresses) : ITeamRepoBundler, IMemberCloneMaker
    {
        public List<(string Dest, string Url)> Origins { get; } = [];
        public bool FailSetOrigin { get; set; }

        public RepoBundleInfo Bundle(string repoPath, string bundleFile)
        {
            File.WriteAllText(bundleFile, "bundle of " + repoPath);
            return new RepoBundleInfo(new Dictionary<string, string> { ["main"] = "abc123" }, addresses.GetValueOrDefault(Path.GetFileName(repoPath)));
        }

        public void Restore(string bundleFile, string destPath, string? fromPart, string? toPart)
        {
            Directory.CreateDirectory(destPath);
            File.WriteAllText(Path.Combine(destPath, "restored.txt"), "x");
        }

        public void CloneMember(MemberClonePlan plan, CancellationToken ct) => Directory.CreateDirectory(plan.ClonePath);

        public void SetOrigin(string repoPath, string url, string repoName, CancellationToken ct)
        {
            if (FailSetOrigin) throw new InvalidOperationException("git remote failed");
            Origins.Add((repoPath, url));
        }
    }

    private sealed class Pc(BusEngine engine, FakeGit git, string root, TempDb db)
    {
        public BusEngine Engine => engine;
        public FakeGit Git => git;
        public string Root => root;
        public TempDb Db => db;
    }

    private Pc NewPc(string name, Dictionary<string, string?>? addresses = null)
    {
        var root = Path.Combine(_dir, name);
        Directory.CreateDirectory(root);
        var db = new TempDb();
        var git = new FakeGit(addresses ?? []);
        var engine = new BusEngine(new BusStore(db.ConnectionString) { AppDataRoot = root }, new ScriptedRunner(),
            new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(100), IdleOffer = false })
        { DrainPoll = TimeSpan.FromMilliseconds(10), TeamBundler = git };
        _owned.Add(db);
        _owned.Add(new Disposer(() => engine.DisposeAsync().AsTask().GetAwaiter().GetResult()));
        return new Pc(engine, git, root, db);
    }

    /// <summary>A team with the main repository and two extra ones (folders "one" and "two"), exported; returns the file.</summary>
    private async Task<(Pc Pc, string File, long TeamId)> Exported(Dictionary<string, string?> addresses)
    {
        var pc = NewPc("home", addresses);
        await pc.Engine.StartAsync(Ct);
        var id = await pc.Engine.CreateTeamAsync("Alpha", ct: Ct);
        var root = Path.Combine(pc.Root, "teams", Folder(pc, id));
        Directory.CreateDirectory(Path.Combine(root, "repo"));
        File.WriteAllText(Path.Combine(root, "repo", "code.txt"), "code");
        using (var c = Db.Open(pc.Db.ConnectionString))
        {
            c.Exec("INSERT INTO team_repos (team_id, path, managed, base_branch, created_at) VALUES ($id, 'repo', 1, 'main', 't');", ("$id", id));
            foreach (var extra in new[] { "one", "two" })
            {
                var path = Path.Combine(root, "repos", extra);
                Directory.CreateDirectory(path);
                c.Exec("INSERT INTO team_extra_repos (team_id, name, path, writable, base_branch, created_at) VALUES ($id, $n, $p, 1, 'main', 't');", ("$id", id), ("$n", extra), ("$p", path));
            }
        }
        var file = Path.Combine(_dir, "alpha.yawble-team");
        await pc.Engine.ExportTeamAsync(id, file, Ct);
        return (pc, file, id);
    }

    private static string Folder(Pc pc, long id)
    {
        using var c = Db.Open(pc.Db.ConnectionString);
        return c.ScalarString("SELECT folder FROM teams WHERE id = $id;", ("$id", id))!;
    }

    private static string ManifestText(string file)
    {
        using var zip = ZipFile.OpenRead(file);
        using var r = new StreamReader(zip.GetEntry("manifest.json")!.Open(), Encoding.UTF8);
        return r.ReadToEnd();
    }

    private static JsonObject RepoEntries(string file) => JsonNode.Parse(ManifestText(file))!.AsObject();

    private static string? RemoteOf(string file, string name) =>
        RepoEntries(file)["repos"]!.AsArray().Single(r => r!["name"]!.GetValue<string>() == name)!["remoteUrl"]?.GetValue<string>();

    // ---- the helper

    [Theory]
    [InlineData("https://git.example.test/o/r.git", "https://git.example.test/o/r.git")]
    [InlineData("https://bob:pw-not-real-77@git.example.test/o/r.git", "https://git.example.test/o/r.git")]
    [InlineData("https://ghp_tokenlike@git.example.test:8443/o/r", "https://git.example.test:8443/o/r")]
    [InlineData("HTTP://bob@git.example.test/o/r", "http://git.example.test/o/r")]
    [InlineData("https://git.example.test/o/r.git?x=1", null)]
    [InlineData("https://git.example.test/o/r.git#frag", null)]
    [InlineData("https://bob:pw-not-real-77@git.example.test/o/r.git?x=1", null)]
    [InlineData("ssh://git@git.example.test/o/r.git", "ssh://git@git.example.test/o/r.git")]
    [InlineData("ssh://git@git.example.test:2222/o/r.git", "ssh://git@git.example.test:2222/o/r.git")]
    [InlineData("ssh://git.example.test/o/r.git", "ssh://git.example.test/o/r.git")]
    [InlineData("ssh://git:pw-not-real-77@git.example.test/o/r.git", null)]
    [InlineData("ssh://bob@git.example.test/o/r.git", null)]
    [InlineData("git@git.example.test:o/r.git", "git@git.example.test:o/r.git")]
    [InlineData("bob@git.example.test:o/r.git", null)]
    [InlineData("git@git.example.test:o/r.git?x=1", null)]
    [InlineData("git@git.example.test:o/r.git#frag", null)]
    [InlineData("git@-evil.test:o/r.git", null)]
    [InlineData("https://-evil.test/o/r.git", null)]
    [InlineData("file:///srv/repo", null)]
    [InlineData("file://server/share/repo", null)]
    [InlineData("C:\\code\\repo", null)]
    [InlineData("\\\\server\\share\\repo", null)]
    [InlineData("/srv/repo", null)]
    [InlineData("../repo", null)]
    [InlineData("https://git.example.test/o/my repo.git", null)]
    [InlineData("https://git.example.test/o/r.git\n", "https://git.example.test/o/r.git")]
    [InlineData("https://git.example.test/o/r\u0007.git", null)]
    [InlineData("--upload-pack=x", null)]
    [InlineData("ext::sh -c x", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void RepoAddress_Clean_FollowsTheRules(string? raw, string? expected)
    {
        Assert.Equal(expected, RepoAddress.Clean(raw));
    }

    // ---- export

    [Fact]
    public async Task Export_WritesOnlyTheCleanedAddress_AndNullWhenItCannotBeUsed()
    {
        var (_, file, _) = await Exported(new()
        {
            ["repo"] = "https://bob:" + Pw + "@git.example.test/o/main.git",
            ["one"] = "file:///srv/one",
            ["two"] = null,
        });

        Assert.Equal("https://git.example.test/o/main.git", RemoteOf(file, "repo"));
        Assert.Null(RemoteOf(file, "one"));
        Assert.Null(RemoteOf(file, "two"));
        Assert.DoesNotContain(Pw, ManifestText(file));
    }

    // ---- import: the cause, and the three shapes

    [Fact]
    public async Task Import_SetsOriginOnTheMainAndEveryExtra_FromTheFile()
    {
        var (_, file, _) = await Exported(new()
        {
            ["repo"] = "https://bob:" + Pw + "@git.example.test/o/main.git",
            ["one"] = "git@git.example.test:o/one.git",
            ["two"] = "ssh://git@git.example.test/o/two.git",
        });
        NewTeamRepos.ReachSeam.Value = (_, _) => Task.FromResult(new NewTeamRepoCheck(true, null));
        var target = NewPc("target");
        await target.Engine.StartAsync(Ct);

        var result = await target.Engine.ImportTeamAsync(file, null, Ct);

        Assert.Equal(3, target.Git.Origins.Count);
        Assert.Contains(target.Git.Origins, o => o.Dest.EndsWith("repo") && o.Url == "https://git.example.test/o/main.git");
        Assert.Contains(target.Git.Origins, o => o.Dest.EndsWith("one") && o.Url == "git@git.example.test:o/one.git");
        Assert.Contains(target.Git.Origins, o => o.Dest.EndsWith("two") && o.Url == "ssh://git@git.example.test/o/two.git");
        Assert.DoesNotContain(result.Needs, n => n.Contains("address", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(Pw, string.Join("\n", result.Needs));
    }

    [Fact]
    public async Task Import_WithNoAddressInTheFile_SetsNoOrigin_AndSaysNothing()
    {
        var (_, file, _) = await Exported(new());
        var asked = 0;
        NewTeamRepos.ReachSeam.Value = (_, _) => { asked++; return Task.FromResult(new NewTeamRepoCheck(true, null)); };
        var target = NewPc("target");
        await target.Engine.StartAsync(Ct);

        var result = await target.Engine.ImportTeamAsync(file, null, Ct);

        Assert.Empty(target.Git.Origins);
        Assert.Equal(0, asked);
        Assert.DoesNotContain(result.Needs, n => n.Contains("address", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Import_Mixed_SetsTheUsableOnes_AndTellsTheOneThatCannotBeUsed()
    {
        var (_, file, _) = await Exported(new() { ["repo"] = "https://git.example.test/o/main.git", ["one"] = "file:///srv/one", ["two"] = null });
        // An older file: the unusable address is in the file as written.
        var asked = new List<string>();
        NewTeamRepos.ReachSeam.Value = (url, _) => { lock (asked) asked.Add(url); return Task.FromResult(new NewTeamRepoCheck(true, null)); };
        var older = Rewrite(file, m => { m["repos"]!.AsArray().Single(r => r!["name"]!.GetValue<string>() == "one")!["remoteUrl"] = "file:///srv/one"; });
        var target = NewPc("target");
        await target.Engine.StartAsync(Ct);

        var result = await target.Engine.ImportTeamAsync(older, null, Ct);

        Assert.Single(target.Git.Origins);
        Assert.Equal(["https://git.example.test/o/main.git"], asked);
        var line = Assert.Single(result.Needs, n => n.Contains("repository one", StringComparison.Ordinal));
        Assert.Contains("fetch, push or open pull requests", line);
        Assert.Contains("Settings > Repositories", line);
        Assert.DoesNotContain("srv/one", line);
        Assert.DoesNotContain(result.Needs, n => n.Contains("repository two", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Import_OfAnOlderFileWithAPassword_NeverHoldsIt_InPreviewNeedsOrOrigin()
    {
        var (_, file, _) = await Exported(new() { ["repo"] = "https://git.example.test/o/main.git" });
        var older = Rewrite(file, m => { m["repos"]!.AsArray()[0]!["remoteUrl"] = "https://bob:" + Pw + "@git.example.test/o/main.git"; });
        Assert.Contains(Pw, ManifestText(older));
        NewTeamRepos.ReachSeam.Value = (_, _) => Task.FromResult(new NewTeamRepoCheck(true, null));
        var target = NewPc("target");
        await target.Engine.StartAsync(Ct);

        var preview = await target.Engine.ImportPreviewAsync(older, null, Ct);
        var result = await target.Engine.ImportTeamAsync(older, null, Ct);

        Assert.Equal("https://git.example.test/o/main.git", preview.Repos.Single(r => r.Role == "team").RemoteUrl);
        var origin = Assert.Single(target.Git.Origins);
        Assert.Equal("https://git.example.test/o/main.git", origin.Url);
        Assert.DoesNotContain(Pw, string.Join("\n", result.Needs) + preview.Repos.Single(r => r.Role == "team").RemoteUrl + origin.Url);
    }

    [Fact]
    public async Task Import_WhereGitRefusesTheOrigin_StillFinishes_WithTheLine()
    {
        var (_, file, _) = await Exported(new() { ["repo"] = "https://git.example.test/o/main.git" });
        NewTeamRepos.ReachSeam.Value = (_, _) => Task.FromResult(new NewTeamRepoCheck(true, null));
        var target = NewPc("target");
        target.Git.FailSetOrigin = true;
        await target.Engine.StartAsync(Ct);

        var result = await target.Engine.ImportTeamAsync(file, null, Ct);

        Assert.Contains(result.Needs, n => n.Contains("the main repository", StringComparison.Ordinal) && n.Contains("Settings > Repositories", StringComparison.Ordinal));
    }

    // ---- the question to the address

    [Fact]
    public async Task Import_WhenAnAddressDoesNotAnswer_EndsDone_WithALine_AndTheOriginStaysSet()
    {
        var (_, file, _) = await Exported(new() { ["repo"] = "https://git.example.test/o/main.git", ["one"] = "https://git.example.test/o/one.git" });
        NewTeamRepos.ReachSeam.Value = (url, _) => Task.FromResult(url.EndsWith("one.git") ? new NewTeamRepoCheck(false, "no answer") : new NewTeamRepoCheck(true, null));
        var target = NewPc("target");
        await target.Engine.StartAsync(Ct);

        var result = await target.Engine.ImportTeamAsync(file, null, Ct);

        Assert.Equal(2, target.Git.Origins.Count);
        var line = Assert.Single(result.Needs, n => n.Contains("did not answer", StringComparison.Ordinal));
        Assert.Contains("repository one", line);
        Assert.Contains("sign in", line);
        Assert.DoesNotContain("one.git", line);
        Assert.Equal(1, Scalar(target, "SELECT COUNT(*) FROM teams WHERE name = 'Alpha';"));
    }

    [Fact]
    public async Task Import_WhenAnAddressNeverAnswers_EndsWithinTheLimit_WithTheLine()
    {
        var (_, file, _) = await Exported(new() { ["repo"] = "https://git.example.test/o/main.git" });
        NewTeamRepos.ReachSeam.Value = async (_, ct) => { await Task.Delay(Timeout.Infinite, ct); return new NewTeamRepoCheck(true, null); };
        RepoOriginAsk.LimitSeam.Value = TimeSpan.FromMilliseconds(300);
        var target = NewPc("target");
        await target.Engine.StartAsync(Ct);

        var clock = Stopwatch.StartNew();
        var result = await target.Engine.ImportTeamAsync(file, null, Ct);

        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(15), clock.Elapsed.ToString());
        Assert.Contains(result.Needs, n => n.Contains("did not answer", StringComparison.Ordinal));
        Assert.Single(target.Git.Origins);
    }

    [Fact]
    public async Task Import_WhenTheSeamThrows_StillEndsDone_WithTheLine()
    {
        var (_, file, _) = await Exported(new() { ["repo"] = "https://git.example.test/o/main.git" });
        NewTeamRepos.ReachSeam.Value = (_, _) => throw new InvalidOperationException("boom");
        var target = NewPc("target");
        await target.Engine.StartAsync(Ct);

        var result = await target.Engine.ImportTeamAsync(file, null, Ct);

        Assert.Contains(result.Needs, n => n.Contains("did not answer", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Import_AsACopy_OnTheSameComputer_SetsTheOriginsToo()
    {
        var (pc, file, _) = await Exported(new() { ["repo"] = "https://git.example.test/o/main.git", ["one"] = "https://git.example.test/o/one.git" });
        NewTeamRepos.ReachSeam.Value = (_, _) => Task.FromResult(new NewTeamRepoCheck(true, null));

        var result = await pc.Engine.ImportTeamAsync(file, "Beta", Ct, asCopy: true, newKey: "BET");

        Assert.Equal(2, pc.Git.Origins.Count);
        Assert.DoesNotContain(result.Needs, n => n.Contains("did not answer", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Import_ForAMove_SetsTheOriginsAndAsksOnce()
    {
        var (_, file, _) = await Exported(new() { ["repo"] = "https://git.example.test/o/main.git", ["one"] = "https://git.example.test/o/one.git" });
        var asked = 0;
        NewTeamRepos.ReachSeam.Value = (_, _) => { Interlocked.Increment(ref asked); return Task.FromResult(new NewTeamRepoCheck(false, "no answer")); };
        var target = NewPc("target");
        await target.Engine.StartAsync(Ct);

        var result = await target.Engine.ImportTeamAsync(file, null, Ct, goAheadAnyway: true, byMove: "move-1");

        Assert.Equal(2, target.Git.Origins.Count);
        Assert.Equal(2, asked);
        Assert.Equal(2, result.Needs.Count(n => n.Contains("did not answer", StringComparison.Ordinal)));
    }

    private static long Scalar(Pc pc, string sql)
    {
        using var c = Db.Open(pc.Db.ConnectionString);
        return c.ScalarLong(sql);
    }

    /// <summary>A copy of the package with its manifest changed by <paramref name="edit"/> (an older file's text).</summary>
    private string Rewrite(string file, Action<JsonObject> edit)
    {
        var copy = Path.Combine(_dir, "older-" + Guid.NewGuid().ToString("N") + ".yawble-team");
        File.Copy(file, copy);
        var manifest = RepoEntries(file);
        edit(manifest);
        using (var zip = ZipFile.Open(copy, ZipArchiveMode.Update))
        {
            zip.GetEntry("manifest.json")!.Delete();
            var entry = zip.CreateEntry("manifest.json");
            using var w = new StreamWriter(entry.Open(), new UTF8Encoding(false));
            w.Write(manifest.ToJsonString());
        }
        return copy;
    }

    // ---- real git (a bundle and a config file need no local transport)

    private static string Git(string cwd, params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = cwd, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in new[] { "-c", "user.name=t", "-c", "user.email=t@example.test" }.Concat(args)) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var output = p.StandardOutput.ReadToEnd();
        p.StandardError.ReadToEnd();
        p.WaitForExit();
        Assert.Equal(0, p.ExitCode);
        return output;
    }

    [Fact]
    public void RealGit_ExportCleansThePassword_AndRestoreSetsOnlyTheCleanedOrigin_AndMemberClonesKeepNoRemote()
    {
        SandboxGit.RequireLocalTransport();
        var source = Path.Combine(_dir, "src");
        Directory.CreateDirectory(source);
        Git(source, "init", "-b", "main");
        File.WriteAllText(Path.Combine(source, "a.txt"), "a");
        Git(source, "add", "-A");
        Git(source, "commit", "-m", "first");
        Git(source, "remote", "add", "origin", "https://bob:" + Pw + "@git.example.test/o/r.git");
        var bundler = new GitRepoBundler();
        var bundle = Path.Combine(_dir, "r.bundle");

        var info = bundler.Bundle(source, bundle);

        Assert.Equal("https://git.example.test/o/r.git", info.RemoteUrl);
        var dest = Path.Combine(_dir, "restored");
        bundler.Restore(bundle, dest, null, null);
        Assert.DoesNotContain("[remote", File.ReadAllText(Path.Combine(dest, ".git", "config")));
        bundler.SetOrigin(dest, info.RemoteUrl!, "repo", Ct);
        var config = File.ReadAllText(Path.Combine(dest, ".git", "config"));
        Assert.Contains("url = https://git.example.test/o/r.git", config);
        Assert.DoesNotContain(Pw, config);

        var clone = Path.Combine(_dir, "member-clone");
        new GitMemberCloneMaker(_dir).CloneMember(new MemberClonePlan("Ada", "Alpha", "repo", dest, "main", clone, "members/alpha/ada"), Ct);
        Assert.DoesNotContain("[remote", File.ReadAllText(Path.Combine(clone, ".git", "config")));
    }
}
