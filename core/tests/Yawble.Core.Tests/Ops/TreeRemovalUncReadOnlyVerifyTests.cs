using Yawble.Core.Ops;
using Xunit;

namespace Yawble.Core.Tests.Ops;

// Bypass inputs first. No network or filesystem calls: the fake models the native calls
// with their production path conversion. TestTemp initializes the process temp root.
public sealed class TreeRemovalUncReadOnlyVerifyTests : IDisposable
{
    private static readonly string[] Names = ["ro", "ro.", "ro..", "ro ", "ro. "];
    public void Dispose() => TreeRemoval.Files.Value = null;
    private static void Windows()
    {
        Assert.NotEmpty(TestTemp.Root);
        if (!OperatingSystem.IsWindows()) Assert.Skip("Windows path rules");
    }

    public static TheoryData<string, string> Roots => new()
    {
        { @"\\server\share\d", @"\\?\UNC\server\share\d" },
        { @"\\?\UNC\server\share\d", @"\\?\UNC\server\share\d" },
        { @"\\?\unc\server\share\d", @"\\?\unc\server\share\d" },
        { @"\\?\Unc\server\share\d", @"\\?\Unc\server\share\d" },
        { @"\\.\UNC\server\share\d", @"\\?\UNC\server\share\d" },
        { @"\\.\unc\server\share\d", @"\\?\UNC\server\share\d" },
        { @"\\.\Unc\server\share\d", @"\\?\UNC\server\share\d" },
        { @"\\server\share\d\", @"\\?\UNC\server\share\d" },
        { "//server/share/d", @"\\?\UNC\server\share\d" },
    };

    [Theory, MemberData(nameof(Roots))]
    public void EverySpelling_AllFiveNeighbours_ExactNativeSequence(string root, string native)
    {
        Windows();
        foreach (var refused in Names.Append("none"))
        foreach (var stage in new[] { "dispose", "attributes", "delete" })
        {
            var calls = new List<string>();
            var expected = new List<string>();
            var left = new List<string>();
            void Call(string operation, string p)
            {
                calls.Add(operation + " " + WindowsDelete.Extended(p));
                if (p.EndsWith("\\" + refused, StringComparison.Ordinal) && operation == stage)
                    throw new IOException("refused " + stage);
            }
            TreeRemoval.Files.Value = new()
            {
                Windows = true,
                DisposeIgnoringReadOnly = p => { Call("dispose", p); return new(false, 1); },
                SetAttributes = (p, a) => { Assert.Equal(FileAttributes.Archive, a); Call("attributes", p); },
                DeleteFile = p => Call("delete", p),
            };
            foreach (var name in Names)
            {
                // A slash-spelled caller root is normalized BEFORE enumeration; the
                // enumerated child name is then appended without normalizing it.
                var walkedRoot = root.Contains('/') ? WindowsDelete.Given(root) : root;
                var path = walkedRoot.TrimEnd('\\', '/') + "\\" + name;
                TreeRemoval.RemoveListedFile(path, FileAttributes.ReadOnly | FileAttributes.Archive, left);
                foreach (var operation in new[] { "dispose", "attributes", "delete" })
                {
                    expected.Add(operation + " " + native + "\\" + name);
                    if (name == refused && operation == stage) break;
                }
            }
            Assert.Equal(expected, calls);
            if (refused == "none") Assert.Empty(left);
            else Assert.EndsWith("\\" + refused + ": refused " + stage, Assert.Single(left));
        }
    }

    [Theory]
    [InlineData(@"\\.\UNC\server\share\d\.\ro.")]
    [InlineData(@"\\.\UNC\server\share\d\..\ro.")]
    [InlineData(@"\\.\UNC\server\share\d/ro.")]
    public void DeviceDotSegmentsOrSlash_AreNotConverted(string path)
    {
        Windows();
        Assert.Equal(path, WindowsDelete.HandleOpen(path).Path);
    }

    [Theory]
    [InlineData(@"C:\d\ro.", @"\\?\C:\d\ro.")]
    [InlineData(@"\\?\C:\d\ro.", @"\\?\C:\d\ro.")]
    [InlineData(@"\\.\C:\d\ro.", @"\\.\C:\d\ro.")]
    [InlineData(@"\\.\pipe\x", @"\\.\pipe\x")]
    public void LocalCalls_MatchCe09e57f(string path, string baseline)
    {
        Windows();
        Assert.Equal(baseline, WindowsDelete.HandleOpen(path).Path);
    }

    [Fact]
    public void UnsupportedSet_IsExactlyOneFiftyEightySeven()
    {
        for (var error = -1; error <= 65535; error++)
            Assert.Equal(error is 1 or 50 or 87, WindowsDelete.Unsupported(error));
    }

    [Theory, MemberData(nameof(Roots))]
    public void LinkNeighbours_AllKindsAndOutcomes_OnlyOwnExactName(string root, string native)
    {
        Windows();
        foreach (var folder in new[] { false, true })
        foreach (var outcome in new[] { "deleted", "unsupported", "32" })
        {
            var remaining = new HashSet<string>(new[] { "ln", "ro", "ro.", "ro..", "ro " });
            foreach (var name in remaining.ToArray())
            {
                var walked = (root.Contains('/') ? WindowsDelete.Given(root) : root).TrimEnd('\\', '/') + "\\" + name;
                var calls = new List<string>();
                var left = new List<string>();
                var before = remaining.ToHashSet();
                TreeRemoval.Files.Value = new()
                {
                    Windows = true,
                    GetAttributes = p =>
                    {
                        Assert.Equal(walked, p);
                        calls.Add("get " + WindowsDelete.Extended(p));
                        return FileAttributes.ReadOnly | FileAttributes.ReparsePoint
                            | (folder ? FileAttributes.Directory : FileAttributes.Archive);
                    },
                    DisposeIgnoringReadOnly = p =>
                    {
                        Assert.Equal(walked, p);
                        calls.Add("dispose " + WindowsDelete.HandleOpen(p).Path);
                        Assert.NotEqual(0u, WindowsDelete.HandleOpen(p).Flags & 0x00200000u);
                        if (outcome == "32") throw new IOException("refused (error 32)", unchecked((int)0x80070020));
                        if (outcome == "deleted") remaining.Remove(name);
                        return new(outcome == "deleted", 1);
                    },
                    SetAttributes = (_, _) => Assert.Fail("link attributes changed"),
                    DeleteFile = _ => Assert.Fail("file recorder saw link"),
                    DeleteLink = _ => Assert.Fail("plain delete of read-only link"),
                    DeleteDirectory = _ => Assert.Fail("plain directory delete of read-only link"),
                };
                TreeRemoval.RemoveListedLink(walked, left);
                Assert.Equal(new[] { "get " + native + "\\" + name, "dispose " + native + "\\" + name }, calls);
                if (outcome == "deleted") { Assert.Empty(left); before.Remove(name); }
                else
                {
                    Assert.StartsWith(walked + ": ", Assert.Single(left), StringComparison.Ordinal);
                    Assert.Contains(outcome == "32" ? "error 32" : "left as it is", left[0]);
                }
                Assert.True(before.SetEquals(remaining), "another name or the target was removed");
            }
        }
    }

    [Theory]
    [InlineData(@"C:\d\ln", @"\\?\C:\d\ln")]
    [InlineData(@"\\?\C:\d\ln", @"\\?\C:\d\ln")]
    [InlineData(@"\\.\C:\d\ln", @"\\.\C:\d\ln")]
    public void LocalLinks_EveryBranch_PreservesCallOrder(string path, string native)
    {
        Windows();
        foreach (var folder in new[] { false, true })
        foreach (var mode in new[] { "plain", "readonly", "denied", "unreadable" })
        {
            var calls = new List<string>();
            void Call(string op, string p) { Assert.Equal(path, p); calls.Add(op + " " + WindowsDelete.Extended(p)); }
            TreeRemoval.Files.Value = new()
            {
                Windows = false, // RemoveLink must still use the real Windows platform branch.
                GetAttributes = p => { Call("get", p); if (mode == "unreadable") throw new IOException("unreadable"); return FileAttributes.ReparsePoint | (folder ? FileAttributes.Directory : 0) | (mode == "readonly" ? FileAttributes.ReadOnly : 0); },
                DeleteLink = p => { Call("unlink", p); if (mode == "denied" || (mode == "unreadable" && folder)) throw new UnauthorizedAccessException(); },
                DeleteDirectory = p => { Call("rmdir", p); if (mode == "denied") throw new IOException("denied", unchecked((int)0x80070005)); },
                DisposeIgnoringReadOnly = p => { Call("dispose", p); return new(true, 0); },
                SetAttributes = (_, _) => Assert.Fail("link attribute change"),
                DeleteFile = _ => Assert.Fail("link reached file recorder"),
            };
            var left = new List<string>();
            TreeRemoval.RemoveListedLink(path, left);
            var expected = new List<string> { "get " + native };
            if (mode != "readonly") expected.Add((mode == "unreadable" || !folder ? "unlink " : "rmdir ") + native);
            if (mode == "unreadable" && folder) expected.Add("rmdir " + native);
            if (mode is "readonly" or "denied") expected.Add("dispose " + native);
            Assert.Equal(expected, calls);
            Assert.Empty(left);
        }
    }

    [Fact]
    public void OmittedLinkMembers_UseRealCalls_WithoutFileRecorder()
    {
        Assert.NotEmpty(TestTemp.Root);
        var root = Directory.CreateTempSubdirectory("verify-link-defaults-").FullName;
        try
        {
            TreeRemoval.Files.Value = new()
            {
                Windows = true,
                DeleteFile = _ => Assert.Fail("file recorder"),
                SetAttributes = (_, _) => Assert.Fail("attribute recorder"),
                DisposeIgnoringReadOnly = _ => throw new InvalidOperationException("unexpected handle delete"),
            };
            var file = Path.Combine(root, "file");
            File.WriteAllText(file, "untouched until real delete");
            Assert.Equal(File.GetAttributes(file), TreeRemoval.Files.Value.GetAttributes(file));
            var left = new List<string>();
            TreeRemoval.RemoveListedLink(file, left);
            Assert.Empty(left);
            Assert.False(File.Exists(file));
            var dir = Directory.CreateDirectory(Path.Combine(root, "dir")).FullName;
            TreeRemoval.Files.Value.DeleteDirectory(dir);
            Assert.False(Directory.Exists(dir));
        }
        finally { Directory.Delete(root); }
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 2)]
    public void SuccessfulHandleOrTwoHardLinkedNames_NeverChangesAttributes(bool deleted, int links)
    {
        Windows();
        var calls = new List<string>();
        TreeRemoval.Files.Value = new()
        {
            Windows = true,
            DisposeIgnoringReadOnly = p => { calls.Add(WindowsDelete.HandleOpen(p).Path); return new(deleted, links); },
            SetAttributes = (_, _) => Assert.Fail("attribute change"),
            DeleteFile = _ => Assert.Fail("fallback delete"),
        };
        var left = new List<string>();
        foreach (var name in new[] { "ro", "ro." })
            TreeRemoval.RemoveListedFile(@"\\server\share\d\" + name, FileAttributes.ReadOnly, left);
        Assert.Equal(new[] { @"\\?\UNC\server\share\d\ro", @"\\?\UNC\server\share\d\ro." }, calls);
        Assert.Equal(deleted ? 0 : 2, left.Count);
        Assert.All(left, x => Assert.Contains("has 2 names", x));
    }

    [Fact]
    public void DeleteFailureAfterFallback_TodayLeavesReadOnlyCleared_DeferredBehaviour()
    {
        var attributes = FileAttributes.ReadOnly | FileAttributes.Archive;
        TreeRemoval.Files.Value = new()
        {
            Windows = true,
            DisposeIgnoringReadOnly = _ => new(false, 1),
            SetAttributes = (_, a) => attributes = a,
            DeleteFile = _ => throw new IOException("delete refused"),
        };
        var left = new List<string>();
        TreeRemoval.RemoveListedFile(@"\\server\share\d\ro.", attributes, left);
        Assert.Equal(FileAttributes.Archive, attributes);
        Assert.EndsWith(": delete refused", Assert.Single(left));
    }
}
