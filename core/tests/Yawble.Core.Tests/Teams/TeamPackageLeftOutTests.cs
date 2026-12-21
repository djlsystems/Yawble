using System.IO.Compression;
using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Storage;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Policy;
using Xunit;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// An export of everything (homes walked whole) leaves out tool caches and build output under member homes, records them per
/// rule, and estimates the size. Essentials does not walk homes at all (TeamExportProfileTests).
/// </summary>
public class TeamPackageLeftOutTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _dir = Directory.CreateTempSubdirectory("yawble-leftout-").FullName;
    private readonly List<IDisposable> _dbs = [];

    public void Dispose()
    {
        foreach (var d in _dbs) d.Dispose();
        try { TestFiles.DeleteTree(_dir); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static void Put(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    /// <summary>A team folder with one member whose home holds kept files and every kind of left-out folder.</summary>
    private string MakeTeamRoot()
    {
        var root = Path.Combine(_dir, "teamroot");
        var home = Path.Combine(root, "members", "Ada", "home");
        Put(Path.Combine(root, "documents", "notes.md"), "# notes");
        Put(Path.Combine(root, "documents", "node_modules", "kept.txt"), "documents are carried whole");
        Put(Path.Combine(home, "todo.txt"), "todo");
        Put(Path.Combine(home, "scripts", "run.ps1"), "echo");
        Put(Path.Combine(home, ".claude", "settings.json"), "{}");
        Put(Path.Combine(home, ".claude", "projects", "p.jsonl"), "{}");
        Put(Path.Combine(home, ".claude", "cache", "c.bin"), "12345");
        Put(Path.Combine(home, ".claude", "statsig", "s.json"), "123");
        Put(Path.Combine(home, ".codex", "Cache2", "x"), "12");
        Put(Path.Combine(home, ".codex", "config.toml"), "x");
        Put(Path.Combine(home, ".nuget", "packages", "a", "a.dll"), "1234567890");
        Put(Path.Combine(home, ".nuget", "other.txt"), "kept");
        Put(Path.Combine(home, ".npm", "_cacache", "i"), "1234");
        Put(Path.Combine(home, ".cache", "x"), "1");
        Put(Path.Combine(home, ".pnpm-store", "x"), "1");
        Put(Path.Combine(home, ".gradle", "x"), "1");
        Put(Path.Combine(home, ".m2", "x"), "1");
        Put(Path.Combine(home, "go", "pkg", "mod", "x"), "1");
        Put(Path.Combine(home, "go", "src", "main.go"), "kept");
        Put(Path.Combine(home, ".cargo", "registry", "x"), "1");
        Put(Path.Combine(home, "AppData", "Local", "npm-cache", "x"), "1");
        Put(Path.Combine(home, "AppData", "Local", "Temp", "x"), "1");
        Put(Path.Combine(home, "AppData", "Local", "Foo", "CacheStorage", "x"), "1");
        Put(Path.Combine(home, "AppData", "Local", "Foo", "settings.ini"), "kept");
        // build output
        Put(Path.Combine(home, "work", "web", "node_modules", "left", "index.js"), "1234");
        Put(Path.Combine(home, "work", "py", "__pycache__", "m.pyc"), "12");
        Put(Path.Combine(home, "work", "app", "App.csproj"), "<Project/>");
        Put(Path.Combine(home, "work", "app", "bin", "Debug", "app.dll"), "123456");
        Put(Path.Combine(home, "work", "app", "obj", "x.cache"), "12");
        Put(Path.Combine(home, "work", "app", "Program.cs"), "kept");
        Put(Path.Combine(home, "notes", "bin", "ideas.txt"), "a folder of notes called bin is kept");
        Put(Path.Combine(home, "work", "lib", "Lib.sln"), "sln");
        Put(Path.Combine(home, "work", "lib", "obj", "y"), "1");
        Put(Path.Combine(home, ".ssh", "id_rsa"), "SECRETKEY");
        Put(Path.Combine(home, "work", "app", "api.token"), "SECRET");
        return root;
    }

    private static ExportSource SourceOf(string teamRoot, string? transcripts = null, params PackageRepo[] repos) => new(teamRoot, transcripts, repos);

    [Fact]
    public void CachesAndBuildOutput_AreLeftOut_AndTheRestOfTheHomeIsKept()
    {
        var walk = TeamPackage.WalkFiles(SourceOf(MakeTeamRoot()), ExportOptions.Everything, ct: Ct);
        var kept = walk.Files.Select(f => f.Relative).ToList();
        const string h = "team/members/Ada/home/";

        foreach (var keep in new[]
        {
            "team/documents/notes.md", "team/documents/node_modules/kept.txt", h + "todo.txt", h + "scripts/run.ps1", h + ".claude/settings.json",
            h + ".claude/projects/p.jsonl", h + ".codex/config.toml", h + ".nuget/other.txt", h + "go/src/main.go", h + "AppData/Local/Foo/settings.ini",
            h + "work/app/Program.cs", h + "work/app/App.csproj", h + "notes/bin/ideas.txt", h + "work/lib/Lib.sln",
        })
            Assert.Contains(keep, kept);

        Assert.DoesNotContain(kept, k => k.Contains("/cache/") || k.Contains("/statsig/") || k.Contains("Cache2") || k.Contains(".nuget/packages")
            || k.Contains("/.npm/") || k.Contains("/.cache/") || k.Contains(".pnpm-store") || k.Contains("/.gradle/") || k.Contains("/.m2/")
            || k.Contains("go/pkg/mod") || k.Contains(".cargo/registry") || k.Contains("npm-cache") || k.Contains("Local/Temp") || k.Contains("CacheStorage")
            || k.Contains("/node_modules/") && k.Contains("/work/") || k.Contains("__pycache__") || k.Contains("/work/app/bin/") || k.Contains("/work/app/obj/")
            || k.Contains("/work/lib/obj/"));
    }

    [Fact]
    public void LeftOut_IsCountedAndSizedPerRule_NeverPerFile()
    {
        var walk = TeamPackage.WalkFiles(SourceOf(MakeTeamRoot()), ExportOptions.Everything, ct: Ct);
        var caches = walk.LeftOut.Single(r => r.Rule == "tool caches");
        var build = walk.LeftOut.Single(r => r.Rule == "build output");
        Assert.Equal(2, walk.LeftOut.Count);
        // cache(5) statsig(3) Cache2(2) nuget(10) npm(4) .cache, pnpm, gradle, m2, go, cargo, npm-cache, Temp, CacheStorage (1 each = 9)
        Assert.Equal(14, caches.Count);
        Assert.Equal(5 + 3 + 2 + 10 + 4 + 9, caches.Bytes);
        // node_modules(4) __pycache__(2) bin(6) obj(2) lib obj(1)
        Assert.Equal(5, build.Count);
        Assert.Equal(4 + 2 + 6 + 2 + 1, build.Bytes);
    }

    [Fact]
    public void Credentials_AreStillLeftOutPerFile()
    {
        var walk = TeamPackage.WalkFiles(SourceOf(MakeTeamRoot()), ExportOptions.Everything, ct: Ct);
        Assert.Contains("team/members/Ada/home/.ssh/id_rsa", walk.Credentials);
        Assert.Contains("team/members/Ada/home/work/app/api.token", walk.Credentials);
        Assert.DoesNotContain(walk.Files, f => f.Relative.Contains("id_rsa") || f.Relative.EndsWith("api.token"));
        Assert.DoesNotContain(walk.LeftOut, r => r.Count == 0);
    }

    [Fact]
    public void ABinFolder_WithNoProjectFileBeside_IsKept()
    {
        var root = Path.Combine(_dir, "t2");
        Put(Path.Combine(root, "members", "Ada", "home", "bin", "tool.sh"), "x");
        Put(Path.Combine(root, "members", "Ada", "home", "obj", "o.txt"), "x");
        var walk = TeamPackage.WalkFiles(SourceOf(root), ExportOptions.Everything, ct: Ct);
        Assert.Equal(2, walk.Files.Count);
        Assert.Empty(walk.LeftOut);
    }

    [Fact]
    public void AMemberFolderOutsideHome_AndTheTeamFolderItself_AreNotCarried()
    {
        var root = Path.Combine(_dir, "t3");
        Put(Path.Combine(root, "members", "Ada", "other", "x.txt"), "x");
        Put(Path.Combine(root, "stray.txt"), "x");
        Put(Path.Combine(root, "members", "Ada", "home", "y.txt"), "x");
        Assert.Equal(["team/members/Ada/home/y.txt"], TeamPackage.WalkFiles(SourceOf(root), ExportOptions.Everything, ct: Ct).Files.Select(f => f.Relative).ToList());
    }

    [Fact]
    public void FolderRule_IsCaseInsensitive_AndOnlyUnderAppDataForCacheNames()
    {
        Assert.Equal("tool caches", TeamPackage.FolderRule(["appdata", "local", "TEMP"], "x"));
        Assert.Equal("tool caches", TeamPackage.FolderRule(["AppData", "Roaming", "App", "cache_data"], "x"));
        Assert.Null(TeamPackage.FolderRule(["work", "Cache"], "x"));
        Assert.Null(TeamPackage.FolderRule([".claude", "projects", "cache"], "x"));
        Assert.Equal("build output", TeamPackage.FolderRule(["a", "b", "NODE_MODULES"], "x"));
    }

    [Fact]
    public void Estimate_MatchesTheWalk_AndAddsTheRepoFolders()
    {
        var root = MakeTeamRoot();
        var repo = Path.Combine(_dir, "repo");
        Put(Path.Combine(repo, ".git", "HEAD"), "1234567");
        Put(Path.Combine(repo, "a.txt"), "123");
        var source = SourceOf(root, null, new PackageRepo("repo", "team", repo));
        var walk = TeamPackage.WalkFiles(source, ExportOptions.Everything, ct: Ct);

        var estimate = TeamPackage.Estimate(source, Ct, ExportOptions.Everything);

        Assert.Equal(walk.Files.Count, estimate.Files);
        Assert.Equal(walk.Files.Sum(f => new FileInfo(f.Absolute).Length) + 10, estimate.Bytes);
        Assert.Equal(walk.LeftOut, estimate.LeftOut);
    }

    private async Task<(BusEngine Engine, TempDb Db, string Root)> NewComputer(string name)
    {
        var root = Path.Combine(_dir, name);
        Directory.CreateDirectory(root);
        var db = new TempDb();
        var engine = new BusEngine(new BusStore(db.ConnectionString) { AppDataRoot = root }, new ScriptedRunner(),
            new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(100), IdleOffer = false })
        { DrainPoll = TimeSpan.FromMilliseconds(10), TeamBundler = new Bundler() };
        await engine.StartAsync(Ct);
        _dbs.Add(db);
        _dbs.Add(new Disposer(() => engine.DisposeAsync().AsTask().GetAwaiter().GetResult()));
        return (engine, db, root);
    }

    private sealed class Disposer(Action dispose) : IDisposable
    {
        public void Dispose() => dispose();
    }

    private sealed class Bundler : ITeamRepoBundler
    {
        public RepoBundleInfo Bundle(string repoPath, string bundleFile)
        {
            File.WriteAllText(bundleFile, "bundle");
            return new RepoBundleInfo(new Dictionary<string, string> { ["main"] = "abc" }, null);
        }

        public void Restore(string bundleFile, string destPath, string? fromPart, string? toPart) => Directory.CreateDirectory(destPath);
    }

    private async Task<(BusEngine Engine, BusEngine Target, long Id)> TeamWithBuildOutput()
    {
        var (engine, db, root) = await NewComputer("source");
        var id = await engine.CreateTeamAsync("Alpha", ct: Ct);
        await engine.AddMemberAsync("Alpha", "Ada", ct: Ct);
        using (var c = Db.Open(db.ConnectionString))
        {
            var folder = c.ScalarString("SELECT folder FROM teams WHERE id = $id;", ("$id", id))!;
            var home = Path.Combine(root, "teams", folder, "members", "Ada", "home");
            Put(Path.Combine(home, "todo.txt"), "todo");
            Put(Path.Combine(home, ".npm", "x"), "12345");
            Put(Path.Combine(home, "web", "node_modules", "m", "i.js"), "123");
            Put(Path.Combine(home, "web", "node_modules", "n.js"), "1");
        }
        var (target, _, _) = await NewComputer("target");
        return (engine, target, id);
    }

    [Fact]
    public async Task TheManifest_ListsOneEntryPerRule_AndTheEstimateRouteAnswersTheSameNumbers()
    {
        var (source, _, id) = await TeamWithBuildOutput();
        var estimate = await source.ExportEstimateAsync(id, Ct, ExportOptions.Everything);
        var file = Path.Combine(_dir, "a.yawble-team");
        await source.ExportTeamAsync(id, file, Ct, ExportOptions.Everything);

        using var zip = ZipFile.OpenRead(file);
        var manifest = JsonNode.Parse(new StreamReader(zip.GetEntry("manifest.json")!.Open()).ReadToEnd())!;
        var left = manifest["leftOut"]!.AsArray();
        Assert.Equal(2, left.Count);
        Assert.Equal("tool caches", left[0]!["rule"]!.GetValue<string>());
        Assert.Equal(1, left[0]!["count"]!.GetValue<long>());
        Assert.Equal(5, left[0]!["bytes"]!.GetValue<long>());
        Assert.Equal("build output", left[1]!["rule"]!.GetValue<string>());
        Assert.Equal(2, left[1]!["count"]!.GetValue<long>());
        Assert.Equal(4, left[1]!["bytes"]!.GetValue<long>());
        Assert.Null(zip.GetEntry("files/team/members/Ada/home/.npm/x"));
        Assert.NotNull(zip.GetEntry("files/team/members/Ada/home/todo.txt"));
        Assert.Equal(2, estimate.LeftOut.Count);
        Assert.Equal(estimate.LeftOut[1], new LeftOutRule("build output", 2, 4));
    }

    [Fact]
    public async Task TheImportPreview_ReadsLeftOut_AndAnOlderPackageHasNone()
    {
        var (source, target, id) = await TeamWithBuildOutput();
        var file = Path.Combine(_dir, "b.yawble-team");
        await source.ExportTeamAsync(id, file, Ct, ExportOptions.Everything);

        var preview = await target.ImportPreviewAsync(file, null, Ct);
        Assert.Equal([new LeftOutRule("tool caches", 1, 5), new LeftOutRule("build output", 2, 4)], preview.LeftOut);

        var old = Path.Combine(_dir, "old.yawble-team");
        var entries = new List<(string, byte[])>();
        using (var zip = ZipFile.OpenRead(file))
            foreach (var e in zip.Entries)
            {
                using var ms = new MemoryStream();
                using (var s = e.Open()) s.CopyTo(ms);
                entries.Add((e.FullName, ms.ToArray()));
            }
        using (var output = ZipFile.Open(old, ZipArchiveMode.Create))
            foreach (var (name, bytes) in entries)
            {
                var data = bytes;
                if (name == "manifest.json")
                {
                    var m = JsonNode.Parse(bytes)!.AsObject();
                    m.Remove("leftOut");
                    data = System.Text.Encoding.UTF8.GetBytes(m.ToJsonString());
                }
                using var w = output.CreateEntry(name).Open();
                w.Write(data);
            }
        Assert.Empty((await target.ImportPreviewAsync(old, null, Ct)).LeftOut);
    }
}
