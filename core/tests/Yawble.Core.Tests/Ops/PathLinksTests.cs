using Yawble.Core.Ops;
using Xunit;

namespace Yawble.Core.Tests.Ops;

/// <summary>
/// A reparse point is a link unless its reparse tag says it is a plain file or folder: cloud files and folders (OneDrive
/// Files On-Demand), deduplicated files and compressed system files are, so a granted OneDrive folder still works.
/// Symbolic links, junctions, any other tag and a tag that cannot be read are links.
/// </summary>
public sealed class PathLinksTests
{
    private const FileAttributes Reparse = FileAttributes.ReparsePoint | FileAttributes.Directory;

    [Theory]
    [InlineData(0xA000000Cu)] // symbolic link
    [InlineData(0xA0000003u)] // junction or mount point
    public void ALinkTagIsALink(uint tag) => Assert.True(PathLinks.CountsAsLink(Reparse, tag));

    [Theory]
    [InlineData(0x9000001Au)] // cloud
    [InlineData(0x9000601Au)] // cloud, one of the CLOUD_1..F tags
    [InlineData(0x9000F01Au)]
    [InlineData(0x80000013u)] // deduplicated
    [InlineData(0x80000017u)] // compressed system file
    public void APlainFileTagIsNotALink(uint tag) => Assert.False(PathLinks.CountsAsLink(Reparse, tag));

    [Theory]
    [InlineData(0x12345678u)]
    [InlineData(0x9000001Bu)]
    [InlineData(0x9001001Au)]
    [InlineData(0x80000014u)]
    public void AnUnknownTagIsALink(uint tag) => Assert.True(PathLinks.CountsAsLink(Reparse, tag));

    [Fact]
    public void AReparsePointWhoseTagCannotBeReadIsALink() =>
        Assert.True(PathLinks.CountsAsLink(Reparse, reparseTag: null));

    [Theory]
    [InlineData(null)]
    [InlineData(0xA000000Cu)]
    [InlineData(0x12345678u)]
    public void WithoutReparsePointNothingIsALink(uint? tag) =>
        Assert.False(PathLinks.CountsAsLink(FileAttributes.Archive | FileAttributes.Directory, tag));

    [Fact]
    public void APlainFolderAndAMissingPathAreNotLinks()
    {
        var root = Directory.CreateTempSubdirectory("pathlinks-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "plain"));
            File.WriteAllText(Path.Combine(root, "plain", "file.txt"), "x");
            Assert.False(PathLinks.IsLink(Path.Combine(root, "plain")));
            Assert.False(PathLinks.IsLink(Path.Combine(root, "plain", "file.txt")));
            Assert.False(PathLinks.IsLink(Path.Combine(root, "missing")));
            Assert.Null(PathLinks.FirstLink(root, Path.Combine("plain", "file.txt")));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void ThroughTheSeam_IsLinkAndFirstLinkAgree()
    {
        var root = Directory.CreateTempSubdirectory("pathlinks-").FullName;
        var tags = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase)
        {
            ["cloud"] = 0x9000601A,
            ["dedup"] = 0x80000013,
            ["wof"] = 0x80000017,
            ["symlink"] = 0xA000000C,
            ["junction"] = 0xA0000003,
            ["unknown"] = 0x12345678,
        };
        PathLinks.SeenWithReparseTag.Value = p =>
        {
            var name = Path.GetFileName(p);
            if (name == "unreadable") throw new IOException("tag cannot be read");
            return tags.TryGetValue(name, out var t) ? t : null;
        };
        try
        {
            foreach (var (name, expected) in new[]
            {
                ("cloud", false), ("dedup", false), ("wof", false), ("plain", false),
                ("symlink", true), ("junction", true), ("unknown", true), ("unreadable", true),
            })
            {
                Directory.CreateDirectory(Path.Combine(root, name));
                Assert.Equal(expected, PathLinks.IsLink(Path.Combine(root, name)));
                var relative = Path.Combine(name, "below", "leaf.txt");
                Assert.Equal(expected ? Path.Combine(root, name) : null, PathLinks.FirstLink(root, relative));
            }

            // A folder walk sees the same through the entry overload.
            var walked = new System.IO.Enumeration.FileSystemEnumerable<(string Name, bool Link)>(
                root, (ref System.IO.Enumeration.FileSystemEntry e) => (e.FileName.ToString(), PathLinks.IsLink(ref e)));
            foreach (var (name, link) in walked)
                Assert.Equal(PathLinks.IsLink(Path.Combine(root, name)), link);
        }
        finally
        {
            PathLinks.SeenWithReparseTag.Value = null;
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void SeenAsLinkComesBeforeTheTagSeam()
    {
        PathLinks.SeenAsLink.Value = _ => true;
        PathLinks.SeenWithReparseTag.Value = _ => 0x9000001A;
        try { Assert.True(PathLinks.IsLink(Path.Combine(TestTemp.Root, "anything"))); }
        finally
        {
            PathLinks.SeenAsLink.Value = null;
            PathLinks.SeenWithReparseTag.Value = null;
        }
    }
}
