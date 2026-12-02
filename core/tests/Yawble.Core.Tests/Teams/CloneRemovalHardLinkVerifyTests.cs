using Microsoft.Data.Sqlite;
using Yawble.Core.Bus;
using Yawble.Core.Ops;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;
using Xunit;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// Every clone-removal path with a hard link inside what it removes, 5 deep, to a read-only file outside (two names to it
/// in one tree): RemoveExtra (reference, shared view, each member's clone), a failed add (RemoveCloneQuietly), MakeMain's
/// clean-up of the shared view, team delete and member reset. Hard links are refused in the sandbox (error 5), so
/// <see cref="TreeRemoval.Files"/> models the shared inode: a SetAttributes on a name registered as a hard link is passed
/// on to the real file outside. Modes: "windows" (the handle delete ignoring ReadOnly), "fallback" (unsupported: 2+ names
/// left and reported), "posix" (no attribute or mode call at all). Asserted each time: the file outside keeps its bytes and
/// ReadOnly, no attribute call was made on a hard-linked name, and the name inside goes (or, in "fallback", stays).
/// git clone is <see cref="TeamRepos.CloneSeam"/>; everything is under TestTemp.
/// </summary>
public sealed class CloneRemovalHardLinkVerifyTests : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private const string Url = "https://git.example.invalid/owner/lib.git";

    private readonly TempDb _db = new();
    private readonly string _outsideRoot = Directory.CreateTempSubdirectory("clone-hardlink-966-outside-").FullName;
    private TeamRepos _repos = null!;
    private BusEngine _bus = null!;
    private readonly Dictionary<string, string> _hardLinks = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _setAttributes = [];
    private readonly List<string> _log = [];

    public async ValueTask InitializeAsync()
    {
        _repos = new TeamRepos(_db.Dir, _db.ConnectionString, log: line => { lock (_log) _log.Add(line); }) { CloneSeam = Clone };
        _bus = new BusEngine(_db.OpenStore(), new ScriptedRunner(), new BusOptions { Repos = _repos, IdleOffer = false });
        await _bus.CreateTeamAsync("Alpha", ct: Ct);
        await _bus.AddMemberAsync("Alpha", "Ada", ct: Ct);
        await _bus.AddMemberAsync("Alpha", "Ben", ct: Ct);
    }

    private static Task<GitResult> Clone(string url, string target, CancellationToken ct)
    {
        Directory.CreateDirectory(target);
        AgentGit.Host(target, "init", "-q", "-b", "trunk");
        File.WriteAllText(Path.Combine(target, "README.md"), "# lib\n");
        AgentGit.Host(target, "add", "README.md");
        AgentGit.Host(target, "-c", "user.name=Person", "-c", "user.email=p@example.invalid", "commit", "-q", "-m", "initial");
        return Task.FromResult(new GitResult(0, "", ""));
    }

    public async ValueTask DisposeAsync()
    {
        TreeRemoval.Files.Value = null;
        await _bus.DisposeAsync();
        foreach (var dir in new[] { _db.Dir, _outsideRoot })
            if (Directory.Exists(dir))
                foreach (var f in Directory.EnumerateFiles(dir, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 }))
                    File.SetAttributes(f, FileAttributes.Normal);
        _db.Dispose();
        try { Directory.Delete(_outsideRoot, recursive: true); } catch (Exception) { }
    }

    private void Fake(string mode) => TreeRemoval.Files.Value = new TreeRemoval.FileOps
    {
        Windows = mode != "posix",
        DeleteFile = p =>
        {
            if (mode != "posix" && File.GetAttributes(p).HasFlag(FileAttributes.ReadOnly)) throw new UnauthorizedAccessException($"Access to the path '{p}' is denied.");
            File.SetAttributes(p, FileAttributes.Normal);
            File.Delete(p);
        },
        SetAttributes = (p, a) =>
        {
            lock (_setAttributes) _setAttributes.Add(p);
            if (mode == "posix") throw new InvalidOperationException("an attribute or mode was changed outside Windows: " + p);
            File.SetAttributes(p, a);
            lock (_hardLinks) if (_hardLinks.TryGetValue(p, out var outside)) File.SetAttributes(outside, a);
        },
        DisposeIgnoringReadOnly = p =>
        {
            if (mode == "posix") throw new InvalidOperationException("the Windows handle delete was used outside Windows: " + p);
            if (mode == "fallback")
            {
                lock (_hardLinks)
                {
                    if (!_hardLinks.TryGetValue(p, out var o)) return new TreeRemoval.DisposeResult(false, 1);
                    return new TreeRemoval.DisposeResult(false, 1 + _hardLinks.Count(kv => kv.Value == o && File.Exists(kv.Key)));
                }
            }
            File.SetAttributes(p, FileAttributes.Normal);
            File.Delete(p);
            return new TreeRemoval.DisposeResult(true, 0);
        },
    };

    private static void ReadOnlyFile(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        File.SetAttributes(path, FileAttributes.ReadOnly);
    }

    /// <summary>In <paramref name="folder"/>: a read-only git object, and two (faked) hard links to one new read-only file outside, one 5 deep.</summary>
    private (string Outside, string[] Names) Plant(string folder)
    {
        ReadOnlyFile(Path.Combine(folder, ".git", "objects", "ab", "cdef"), "object");
        var outside = Path.Combine(_outsideRoot, Guid.NewGuid().ToString("N")[..8], "keep.txt");
        ReadOnlyFile(outside, "outside bytes");
        var names = new[] { Path.Combine(folder, "a", "b", "c", "d", "e", "hard.txt"), Path.Combine(folder, "second.txt") };
        foreach (var n in names)
        {
            ReadOnlyFile(n, "outside bytes");
            lock (_hardLinks) _hardLinks[n] = outside;
        }
        return (outside, names);
    }

    private void AssertKept(string mode, (string Outside, string[] Names) p)
    {
        Assert.True(File.Exists(p.Outside), "the file outside was deleted");
        Assert.Equal("outside bytes", File.ReadAllText(p.Outside));
        Assert.True(File.GetAttributes(p.Outside).HasFlag(FileAttributes.ReadOnly), "the read-only attribute of the file outside was changed: " + p.Outside);
        lock (_setAttributes) Assert.DoesNotContain(_setAttributes, s => p.Names.Any(n => string.Equals(Path.GetFullPath(s), Path.GetFullPath(n), StringComparison.OrdinalIgnoreCase)));
        foreach (var n in p.Names)
        {
            if (mode == "fallback") Assert.True(File.Exists(n), "a name with 2+ links was removed in the fallback: " + n);
            else Assert.False(File.Exists(n), "the name inside was not removed: " + n);
        }
    }

    private long TeamId
    {
        get
        {
            using var store = _db.OpenStore();
            return store.TeamIdOf("Alpha")!.Value;
        }
    }

    public static TheoryData<string> Modes() => new("windows", "fallback", "posix");

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task RemoveExtra_TheReferenceTheSharedViewAndEachClone(string mode)
    {
        await _repos.AddExtraAsync(TeamId, "Alpha", null, null, Url, writable: true, Ct);
        var folders = new[]
        {
            _repos.ReferencePath("Alpha", "lib"), _repos.ExtraSharedPath("Alpha", "lib"),
            _repos.ExtraClonePath("Alpha", "Ada", "lib"), _repos.ExtraClonePath("Alpha", "Ben", "lib"),
        };
        var planted = folders.Select(Plant).ToList();
        Fake(mode);

        var left = _repos.RemoveExtra(TeamId, "Alpha", ["Manager", "Ada", "Ben"], "lib");

        foreach (var p in planted) AssertKept(mode, p);
        if (mode == "fallback") Assert.Equal(planted.Count * 2, left.Count(l => l.Contains("hard links", StringComparison.Ordinal)));
        else Assert.DoesNotContain(left, l => l.Contains("hard", StringComparison.Ordinal));
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task AFailedAdd_RemoveCloneQuietly(string mode)
    {
        var target = _repos.ExtraClonePathFor("Alpha", "lib");
        using (var c = new SqliteConnection(_db.ConnectionString))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "CREATE TRIGGER fail_966 BEFORE INSERT ON team_extra_repos BEGIN SELECT RAISE(ABORT, 'injected-966'); END;";
            cmd.ExecuteNonQuery();
        }
        (string, string[]) planted = default;
        var repos = new TeamRepos(_db.Dir, _db.ConnectionString, log: line => { lock (_log) _log.Add(line); })
        {
            CloneSeam = async (url, t, ct) =>
            {
                var r = await Clone(url, t, ct);
                planted = Plant(t);
                return r;
            },
        };
        Fake(mode);

        await Assert.ThrowsAsync<SqliteException>(() => repos.AddExtraAsync(TeamId, "Alpha", null, null, Url, writable: true, Ct));

        AssertKept(mode, planted);
        if (mode == "fallback") lock (_log) Assert.Contains(_log, l => l.Contains("hard links", StringComparison.Ordinal));
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task MakeMain_TheSharedViewOfTheAddedRepository(string mode)
    {
        using var f = new TeamsFixture();
        var (_, ada, _) = f.Team("Gamma");
        var main = PlainRepo(f.Db.Dir, "service");
        var cloud = PlainRepo(f.Db.Dir, "cloud");
        await f.Repos.UseExistingRepoAsync(ada.TeamId, "Gamma", main, Ct);
        await f.Repos.AddExtraAsync(ada.TeamId, "Gamma", "cloud", cloud, null, writable: true, Ct);
        var planted = Plant(f.Repos.ExtraSharedPath("Gamma", "cloud"));
        Fake(mode);
        try
        {
            await f.Repos.MakeMainAsync(ada.TeamId, "Gamma", "cloud", _ => Task.FromResult<IReadOnlyList<string>>([]), Ct);
            Assert.Equal(cloud, f.Repos.RepoOf(ada.TeamId)!.Path);
            AssertKept(mode, planted);
        }
        finally
        {
            foreach (var file in Directory.EnumerateFiles(f.Db.Dir, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 }))
                File.SetAttributes(file, FileAttributes.Normal);
        }
    }

    private static string PlainRepo(string under, string name)
    {
        var dir = Path.Combine(under, name);
        Directory.CreateDirectory(dir);
        AgentGit.Host(dir, "init", "-q", "-b", "trunk");
        File.WriteAllText(Path.Combine(dir, name + ".txt"), name);
        AgentGit.Host(dir, "add", name + ".txt");
        AgentGit.Host(dir, "-c", "user.name=Person", "-c", "user.email=p@example.invalid", "commit", "-q", "-m", "initial " + name);
        return dir;
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task DeletingATeam_AClone_AHome_AndTheDocuments(string mode)
    {
        var root = _repos.TeamRoot("Alpha");
        var ada = _repos.MemberRoot("Alpha", "Ada");
        var planted = new[] { Plant(Path.Combine(ada, "repo")), Plant(Path.Combine(ada, "home")), Plant(Path.Combine(root, TeamDocuments.Folder, "specs")) };
        Fake(mode);

        var left = await _bus.DeleteTeamAsync("Alpha", Ct);

        foreach (var p in planted) AssertKept(mode, p);
        if (mode == "fallback") Assert.Contains(left, l => l.Contains("hard links", StringComparison.Ordinal));
        else Assert.False(Directory.Exists(root), "the team folder is left: " + string.Join("; ", left));
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task AMemberReset_HomeTmpRepoReposAndDocuments(string mode)
    {
        var ada = _repos.MemberRoot("Alpha", "Ada");
        var docs = Path.Combine(_repos.TeamRoot("Alpha"), TeamDocuments.Folder);
        var planted = new[] { "home", "tmp", "repo", Path.Combine("repos", "lib") }.Select(f => Plant(Path.Combine(ada, f))).Append(Plant(docs)).ToList();
        Fake(mode);

        var result = await _bus.ResetTeamAsync("Alpha", ["Ada"], new TeamResetOptions(true, true, true, true), Ct);

        foreach (var p in planted) AssertKept(mode, p);
        if (mode == "fallback") Assert.Contains(result.Left, l => l.Contains("hard links", StringComparison.Ordinal));
        else Assert.DoesNotContain(result.Left, l => l.Contains("hard", StringComparison.Ordinal));
    }
}
