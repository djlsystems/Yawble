using Yawble.Core.Ops;
using Xunit;

namespace Yawble.CodeBrowser.Tests;

/// <summary>
/// The code browser counts links by the core's PathLinks rule (compiled in as shared source, so this assembly has its own
/// SeenWithReparseTag seam): a symbolic link, a junction or a tag that cannot be read is a link and is never opened; a cloud
/// (OneDrive Files On-Demand) or deduplicated file or folder is plain and is listed and read like any other.
/// </summary>
public sealed class ReparseTagTests : IDisposable
{
    private readonly TempDir _tmp = new();
    private readonly string _clone;

    public ReparseTagTests()
    {
        _clone = _tmp.Sub("clone");
        TempDir.Write(_clone, "docs/notes.md", "# notes\n");
        TempDir.Write(_clone, "src/app.cs", "class A {}\n");
    }

    public void Dispose()
    {
        PathLinks.SeenWithReparseTag.Value = null;
        _tmp.Dispose();
    }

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

    private static void See(string name, string kind) =>
        PathLinks.SeenWithReparseTag.Value = p => string.Equals(Path.GetFileName(p), name, StringComparison.OrdinalIgnoreCase) ? TagOf(kind) : null;

    [Theory]
    [MemberData(nameof(Tags))]
    public void IsLink_FollowsTheTagRule(string kind, bool link)
    {
        See("notes.md", kind);
        Assert.Equal(link, SafeTree.IsLink(new FileInfo(Path.Combine(_clone, "docs", "notes.md"))));
        Assert.False(SafeTree.IsLink(new FileInfo(Path.Combine(_clone, "src", "app.cs"))));
        See("docs", kind);
        Assert.Equal(link, SafeTree.IsLink(new DirectoryInfo(Path.Combine(_clone, "docs"))));
    }

    [Theory]
    [MemberData(nameof(Tags))]
    public void AFolderAndAFile_AreListedAndOpenedOnlyWhenPlainByTheRule(string kind, bool link)
    {
        var tree = new SafeTree(_clone);

        See("docs", kind);
        Assert.Equal(link ? "link" : "dir", tree.List("").Single(e => e.Name == "docs").Kind);
        if (link) Assert.Equal(CodeBrowserException.Refused, Assert.Throws<CodeBrowserException>(() => tree.List("docs")).Code);
        else Assert.Equal("notes.md", Assert.Single(tree.List("docs")).Name);

        See("notes.md", kind);
        Assert.Equal(link ? "link" : "file", Assert.Single(tree.List("docs")).Kind);
        if (link) Assert.Equal(CodeBrowserException.Refused, Assert.Throws<CodeBrowserException>(() => tree.OpenFile("docs/notes.md")).Code);
        else
        {
            var (stream, relative) = tree.OpenFile("docs/notes.md");
            using (stream) Assert.Equal("# notes\n", new StreamReader(stream).ReadToEnd());
            Assert.Equal("docs/notes.md", relative);
        }
    }
}
