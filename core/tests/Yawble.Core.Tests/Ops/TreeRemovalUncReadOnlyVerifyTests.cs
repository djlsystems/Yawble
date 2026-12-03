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
