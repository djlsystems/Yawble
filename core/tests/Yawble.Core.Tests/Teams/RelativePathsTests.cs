using Xunit;
using Yawble.Core.Policy;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Policy;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// Stored relative paths: '/' only, joined to the root on read. Checked against the three layouts RunLayout builds (Windows,
/// macOS, Linux), so a path stored on one system resolves to the layout's own path on every system.
/// </summary>
public sealed class RelativePathsTests
{
    public static TheoryData<TargetOs> Systems => new() { TargetOs.Windows, TargetOs.MacOS, TargetOs.Linux };

    [Theory, MemberData(nameof(Systems))]
    public void EveryPathUnderTheTeamRoot_IsStoredWithSlashes_AndResolvesBackToTheLayoutsPath(TargetOs os)
    {
        var layout = PolicyFixtures.Layout(os, AgentCli.Claude) with { ReferenceRepoNames = ["lib"] };
        var paths = new PolicyPaths(os, layout.Home);
        var comparison = paths.Comparison;
        var cases = new (string Absolute, string Relative)[]
        {
            (layout.ClonePath, "members/dev1/repo"),
            (layout.Workspace, "members/dev1/home"),
            (layout.Tmp, "members/dev1/tmp"),
            (layout.MemberRoot, "members/dev1"),
            (layout.TeamDocumentsCandidate, "documents"),
            (layout.SharedRepoCandidate, "shared.git"),
            (layout.ReferencePaths[0], "reference/lib"),
        };
        foreach (var (absolute, relative) in cases)
        {
            var stored = RelativePaths.Relativize(layout.TeamRoot, absolute, comparison);
            Assert.Equal(relative, stored);
            Assert.DoesNotContain('\\', stored!);
            Assert.Equal(absolute, RelativePaths.Resolve(paths, layout.TeamRoot, stored!));
        }
    }

    [Theory, MemberData(nameof(Systems))]
    public void ThePathsOutsideTheTeamRoot_AreNotRelative(TargetOs os)
    {
        var layout = PolicyFixtures.Layout(os, AgentCli.Claude);
        var comparison = new PolicyPaths(os, layout.Home).Comparison;
        Assert.Null(RelativePaths.Relativize(layout.TeamRoot, layout.DatabasePath, comparison));
        Assert.Null(RelativePaths.Relativize(layout.TeamRoot, layout.TeamRoot + "-other/x", comparison));
        Assert.Null(RelativePaths.Relativize(layout.TeamRoot, layout.OtherTeamRoots[0], comparison));
        Assert.Equal("", RelativePaths.Relativize(layout.TeamRoot, layout.TeamRoot, comparison));
    }

    [Fact]
    public void Relativize_ReadsABackslashRootAndStoresSlashes()
    {
        Assert.Equal("members/Ann/repo",
            RelativePaths.Relativize(@"C:\app\teams\ENG", @"C:\app\teams\ENG\members\Ann\repo", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("members/Ann", RelativePaths.Relativize(@"C:\APP\teams\ENG\", @"c:\app\teams\eng\members\Ann", StringComparison.OrdinalIgnoreCase));
        Assert.Null(RelativePaths.Relativize("/app/teams/ENG", "/APP/teams/ENG/x", StringComparison.Ordinal));
    }

    [Fact]
    public void Resolve_JoinsWithTheSystemsOwnSeparator()
    {
        var root = Path.Combine(Path.GetTempPath(), "yawble-rel");
        var joined = RelativePaths.Resolve(root, "members/Ann/repo");
        Assert.Equal(Path.Combine(root, "members", "Ann", "repo"), joined);
        Assert.Equal(root, RelativePaths.Resolve(root, ""));
    }

    [Theory]
    [InlineData(@"members\Ann")]
    [InlineData("/members")]
    [InlineData("C:/x")]
    [InlineData("members/../x")]
    [InlineData("./members")]
    [InlineData("members//Ann")]
    [InlineData("members/")]
    public void AStoredPathThatIsNotRelativeWithSlashes_IsRefused(string bad)
    {
        Assert.False(RelativePaths.IsWellFormed(bad));
        Assert.Throws<ArgumentException>(() => RelativePaths.Resolve("/root", bad));
        Assert.Throws<ArgumentException>(() => RelativePaths.Resolve(new PolicyPaths(TargetOs.Linux, "/home/a"), "/root", bad));
    }

    [Fact]
    public void ANameWithASpaceOrDot_IsKept()
    {
        Assert.True(RelativePaths.IsWellFormed("members/Ann Lee/repo.before-make-main-1"));
    }
}
