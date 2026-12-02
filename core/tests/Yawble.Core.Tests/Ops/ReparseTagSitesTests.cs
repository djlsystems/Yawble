using Yawble.Core.Concierge;
using Yawble.Core.Lifetime;
using Yawble.Core.Ops;
using Yawble.Core.Tasks;
using Xunit;

namespace Yawble.Core.Tests.Ops;

/// <summary>
/// The link checks that used to count every reparse point as a link now follow PathLinks' rule, seen through its
/// SeenWithReparseTag seam: a symbolic link, a junction or a tag that cannot be read is still refused; a cloud
/// (OneDrive Files On-Demand) or deduplicated file is plain. Host tasks' workdir/file check, a clone's .git/HEAD,
/// and the stale IPC folder sweep.
/// </summary>
public sealed class ReparseTagSitesTests : IDisposable
{
    private const string Marked = "marked";
    private readonly string _root = Directory.CreateDirectory(Path.Combine(TestTemp.Root, "reparse-sites-" + Guid.NewGuid().ToString("N")[..8])).FullName;

    public void Dispose()
    {
        PathLinks.SeenWithReparseTag.Value = null;
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    /// <summary>Each case: the tag the seam gives the marked path (null for "cannot be read"), and whether it counts as a link.</summary>
    public static TheoryData<string, bool> Tags() => new()
    {
        { "symlink", true }, { "junction", true }, { "unreadable", true }, { "cloud", false }, { "dedup", false },
    };

    private static uint TagOf(string kind) => kind switch
    {
        "symlink" => 0xA000000C,
        "junction" => 0xA0000003,
        "cloud" => 0x9000001A,
        "dedup" => 0x80000013,
        _ => throw new IOException("the reparse tag cannot be read"),
    };

    /// <summary>The seam marks every path whose last component is <paramref name="name"/>; every other path is left to the file system.</summary>
    private static void See(string name, string kind) =>
        PathLinks.SeenWithReparseTag.Value = p => string.Equals(Path.GetFileName(p), name, StringComparison.OrdinalIgnoreCase) ? TagOf(kind) : null;

    [Theory]
    [MemberData(nameof(Tags))]
    public void AHostTasksWorkdirOrFile_IsALinkOnlyByTheRule(string kind, bool link)
    {
        var repo = Directory.CreateDirectory(Path.Combine(_root, "repo")).FullName;
        var file = Path.Combine(repo, Marked, "build", "run.ps1");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "");

        Assert.False(HostTaskService.PathHasLink(repo, file));
        See(Marked, kind);
        Assert.Equal(link, HostTaskService.PathHasLink(repo, file));            // a folder on the way
        Assert.Equal(link, HostTaskService.PathHasLink(repo, Path.Combine(repo, Marked)));
        See("run.ps1", kind);
        Assert.Equal(link, HostTaskService.PathHasLink(repo, file));            // the file itself
        See("repo", kind);
        Assert.False(HostTaskService.PathHasLink(repo, file));                  // the repository itself is not checked here
    }

    [Theory]
    [MemberData(nameof(Tags))]
    public void ACloneHead_IsUnreadableOnlyWhenItIsALinkByTheRule(string kind, bool link)
    {
        var gitDir = Directory.CreateDirectory(Path.Combine(_root, "clone", ".git")).FullName;
        File.WriteAllText(Path.Combine(gitDir, "HEAD"), "ref: refs/heads/members/ada\n");

        See("HEAD", kind);
        var head = CloneHead.Read(gitDir);

        if (link) Assert.Null(head);
        else Assert.Equal("members/ada", head?.Branch); // a cloud or deduplicated HEAD is read
    }

    [Theory]
    [MemberData(nameof(Tags))]
    public void AStaleIpcFolder_IsKeptOnlyWhenItOrAnEntryIsALinkByTheRule(string kind, bool link)
    {
        var now = DateTime.UtcNow.AddMinutes(10);
        var folders = new RuntimeFolders(_ => false, () => now);
        var baseDir = Directory.CreateDirectory(Path.Combine(_root, "rt")).FullName;
        var launch = Directory.CreateDirectory(Path.Combine(baseDir, "yawble-aaaaaa")).FullName;
        File.WriteAllText(Path.Combine(launch, "core.sock"), "");
        var entry = Directory.CreateDirectory(Path.Combine(baseDir, "yawble-bbbbbb")).FullName;
        File.WriteAllText(Path.Combine(entry, "core.sock"), "");

        PathLinks.SeenWithReparseTag.Value = p => Path.GetFileName(p) switch
        {
            "yawble-aaaaaa" => TagOf(kind),                                      // the launch folder itself
            "core.sock" when p.StartsWith(entry, StringComparison.OrdinalIgnoreCase) => TagOf(kind), // an entry in it
            _ => null,
        };
        var removed = folders.SweepStale(baseDir, own: null);

        if (link) Assert.Empty(removed);
        else Assert.Equal(new[] { launch, entry }.Order(), removed.Order());
        Assert.Equal(link, Directory.Exists(launch));
        Assert.Equal(link, Directory.Exists(entry));
    }
}
