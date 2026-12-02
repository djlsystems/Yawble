using Yawble.Core.Teams;
using Yawble.Core.Tests.Ops;
using Xunit;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// The member clone's link checks go through PathLinks (seen with PathLinks.SeenWithReparseTag): a symbolic link, a junction
/// and a reparse point whose tag cannot be read are links (the clone is refused, its .git never scrubbed through, a link's
/// ReadOnly never cleared); a cloud placeholder or deduplicated file or folder is plain. No git, no local transport.
/// </summary>
public sealed class TeamReposLinkTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("yawble-repolinks-").FullName;

    public void Dispose()
    {
        foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
            File.SetAttributes(file, FileAttributes.Normal);
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    /// <summary>A clone folder with the plain .git a fetch-back reads: objects/info and refs.</summary>
    private string Clone(string name)
    {
        var clone = Path.Combine(_root, name);
        Directory.CreateDirectory(Path.Combine(clone, ".git", "objects", "info"));
        Directory.CreateDirectory(Path.Combine(clone, ".git", "refs"));
        return clone;
    }

    public static TheoryData<string> Kinds() => new(ReparseTagSeam.Names);

    /// <summary>Each place CloneGitDirProblem checks for a link, relative to the clone ("" is the clone folder itself).</summary>
    private static readonly string[] Checked = ["", ".git", Path.Combine(".git", "objects"), Path.Combine(".git", "refs"), Path.Combine(".git", "objects", "info")];

    [Theory]
    [MemberData(nameof(Kinds))]
    public void TheCloneIsRefusedWhereAnyFolderOnItsGitPathIsSeenAsALink(string kind)
    {
        var clone = Clone("clone-" + kind);
        Assert.Null(TeamRepos.CloneGitDirProblem(clone));
        foreach (var at in Checked)
        {
            var path = Path.TrimEndingDirectorySeparator(Path.Combine(clone, at));
            string? problem;
            using (ReparseTagSeam.At(path, kind)) problem = TeamRepos.CloneGitDirProblem(clone);
            if (ReparseTagSeam.Links.Contains(kind)) Assert.Contains("link", problem ?? "", StringComparison.Ordinal);
            else Assert.Null(problem);
        }
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void ThePostRunCheckNeverScrubsThroughAGitFolderSeenAsALink(string kind)
    {
        var clone = Clone("scrub-" + kind);
        Assert.Equal(Path.Combine(clone, ".git"), TeamRepos.GitDirToScrub(clone));
        using (ReparseTagSeam.At(Path.Combine(clone, ".git"), kind))
        {
            var gitDir = TeamRepos.GitDirToScrub(clone);
            if (ReparseTagSeam.Links.Contains(kind)) Assert.Null(gitDir);
            else Assert.Equal(Path.Combine(clone, ".git"), gitDir);
        }
        Assert.Null(TeamRepos.GitDirToScrub(Path.Combine(_root, "no-clone-here")));
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void ReadOnlyIsNeverClearedOnAFileSeenAsALink(string kind)
    {
        var file = Path.Combine(_root, "config-" + kind);
        File.WriteAllText(file, "[core]\n");
        File.SetAttributes(file, FileAttributes.ReadOnly);
        using (ReparseTagSeam.At(file, kind)) TeamRepos.ClearReadOnly(file);
        Assert.Equal(ReparseTagSeam.Links.Contains(kind), File.GetAttributes(file).HasFlag(FileAttributes.ReadOnly));

        var plain = Path.Combine(_root, "plain-config");
        File.WriteAllText(plain, "[core]\n");
        File.SetAttributes(plain, FileAttributes.ReadOnly);
        TeamRepos.ClearReadOnly(plain);
        Assert.False(File.GetAttributes(plain).HasFlag(FileAttributes.ReadOnly));
    }

}
