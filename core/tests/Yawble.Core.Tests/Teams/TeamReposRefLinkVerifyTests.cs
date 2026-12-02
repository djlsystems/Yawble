using Yawble.Core.Teams;
using Yawble.Core.Tests.Ops;
using Xunit;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// TeamRepos.IsLink moved onto PathLinks, which also guards the clone's ref reads and the rename's
/// ref move. Seen through PathLinks.SeenWithReparseTag: a symbolic link, a junction and an unreadable tag on refs/heads,
/// the loose ref or packed-refs make CloneBranchTip give null and MoveCloneRefThrough refuse; a cloud or deduplicated
/// one is plain. Files only, no git.
/// </summary>
public sealed class TeamReposRefLinkVerifyTests : IDisposable
{
    private const string Tip = "0123456789abcdef0123456789abcdef01234567";
    private readonly string _root = Directory.CreateTempSubdirectory("yawble-reflinks-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    public static TheoryData<string> Kinds() => new(ReparseTagSeam.Names);

    private string Clone(string name, bool loose)
    {
        var clone = Path.Combine(_root, name);
        var git = Path.Combine(clone, ".git");
        Directory.CreateDirectory(Path.Combine(git, "objects", "info"));
        Directory.CreateDirectory(Path.Combine(git, "refs", "heads"));
        File.WriteAllText(Path.Combine(git, "HEAD"), "ref: refs/heads/main\n");
        if (loose) File.WriteAllText(Path.Combine(git, "refs", "heads", "docs"), Tip + "\n");
        else File.WriteAllText(Path.Combine(git, "packed-refs"), $"# pack-refs with: peeled fully-peeled sorted\n{Tip} refs/heads/docs\n");
        return clone;
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void CloneBranchTip_ReadsThroughRefsHeadsAndTheLooseRefOnlyWhenPlain(string kind)
    {
        var link = ReparseTagSeam.Links.Contains(kind);
        var clone = Clone("tip-" + kind, loose: true);
        Assert.Equal(Tip, TeamRepos.CloneBranchTip(clone, "docs"));
        foreach (var at in new[] { Path.Combine(".git", "refs", "heads"), Path.Combine(".git", "refs", "heads", "docs") })
        {
            string? tip;
            using (ReparseTagSeam.At(Path.Combine(clone, at), kind)) tip = TeamRepos.CloneBranchTip(clone, "docs");
            Assert.Equal(link ? null : Tip, tip);
        }
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void CloneBranchTip_ReadsPackedRefsOnlyWhenPlain(string kind)
    {
        var clone = Clone("packed-" + kind, loose: false);
        Assert.Equal(Tip, TeamRepos.CloneBranchTip(clone, "docs"));
        string? tip;
        using (ReparseTagSeam.At(Path.Combine(clone, ".git", "packed-refs"), kind)) tip = TeamRepos.CloneBranchTip(clone, "docs");
        Assert.Equal(ReparseTagSeam.Links.Contains(kind) ? null : Tip, tip);
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void MoveCloneRefThrough_RefusesALinkedRefsHeadsOrLooseRef_AndMovesThroughAPlainOne(string kind)
    {
        var link = ReparseTagSeam.Links.Contains(kind);
        foreach (var at in new[] { Path.Combine("refs", "heads"), Path.Combine("refs", "heads", "docs") })
        {
            var git = Path.Combine(Clone("move-" + kind + "-" + at.Length, loose: true), ".git");
            string? refused;
            using (ReparseTagSeam.At(Path.Combine(git, at), kind)) refused = TeamRepos.MoveCloneRefThrough(git, "docs", "docs/docs", Tip);
            if (link)
            {
                Assert.Contains("link", refused ?? "", StringComparison.Ordinal);
                Assert.Equal(Tip, File.ReadAllText(Path.Combine(git, "refs", "heads", "docs")).Trim());
            }
            else
            {
                Assert.Null(refused);
                Assert.Equal(Tip, File.ReadAllText(Path.Combine(git, "refs", "heads", "docs", "docs")).Trim());
            }
        }
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void MoveCloneRefThrough_RefusesALinkedPackedRefs_AndMovesThroughAPlainOne(string kind)
    {
        var git = Path.Combine(Clone("movepacked-" + kind, loose: false), ".git");
        string? refused;
        using (ReparseTagSeam.At(Path.Combine(git, "packed-refs"), kind)) refused = TeamRepos.MoveCloneRefThrough(git, "docs", "docs/docs", Tip);
        if (ReparseTagSeam.Links.Contains(kind))
        {
            Assert.Equal("the clone's packed-refs is a link", refused);
            Assert.Contains("refs/heads/docs", File.ReadAllText(Path.Combine(git, "packed-refs")), StringComparison.Ordinal);
        }
        else
        {
            Assert.Null(refused);
            Assert.DoesNotContain(" refs/heads/docs\n", File.ReadAllText(Path.Combine(git, "packed-refs")), StringComparison.Ordinal);
            Assert.Equal(Tip, File.ReadAllText(Path.Combine(git, "refs", "heads", "docs", "docs")).Trim());
        }
    }
}
