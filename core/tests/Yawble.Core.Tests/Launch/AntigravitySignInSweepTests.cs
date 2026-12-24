using Yawble.Core.Agents;
using Yawble.Core.Concierge;
using Yawble.Core.Launch;
using Yawble.Core.Ops;
using Yawble.Core.Tests.Credentials;
using Yawble.Core.Tests.Ops;
using Xunit;

namespace Yawble.Core.Tests.Launch;

/// <summary>
/// The removal, at core start, of the Google sign-in copies earlier Antigravity runs left in the homes under
/// teams/&lt;team&gt;/members/&lt;member&gt;: from the folders on disk alone, one failure never stopping the others, and never
/// through a link. Temp folders and a fake credential store; the person's own files are stand-ins outside the app's folder.
/// </summary>
public sealed class AntigravitySignInSweepTests : IDisposable
{
    private const string Copy = "{\"refresh_token\":\"1//FAKE-sweep-copy\"}";
    private const string PersonsOwn = "{\"refresh_token\":\"1//FAKE-sweep-persons-own\"}";

    private readonly string _root = Directory.CreateDirectory(Path.Combine(TestTemp.Root, "agysweep-" + Guid.NewGuid().ToString("N")[..8])).FullName;
    private readonly List<string> _log = [];

    private string App => Path.Combine(_root, "app");
    private string Outside => Path.Combine(_root, "person");

    public void Dispose()
    {
        PathLinks.SeenAsLink.Value = null;
        foreach (var file in Directory.GetFiles(_root, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
            File.SetAttributes(file, FileAttributes.Normal);
        TestLinks.DeleteTree(_root);
    }

    private string Member(string team, string member) => Path.Combine(App, "teams", team, "members", member);
    private string Gemini(string team, string member) => Path.Combine(Member(team, member), "home", ".gemini");
    private string Token(string team, string member) => Path.Combine(Gemini(team, member), "antigravity-cli", "antigravity-oauth-token");

    private static string Put(string file, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, text);
        return file;
    }

    private string Leftover(string team, string member) => Put(Token(team, member), Copy);

    private void Sweep()
    {
        AntigravitySignInFile.RemoveAll(App, _log.Add);
        Assert.DoesNotContain(_log, l => l.Contains("FAKE-sweep", StringComparison.Ordinal));
    }

    [Fact]
    public void EveryHomeOnDisk_LosesItsCopy_TheConciergesTheAgentTestsAndARemovedMembersToo()
    {
        // No database at all: whatever has a folder is covered.
        string[] copies =
        [
            Leftover("payments", "eve"), Leftover("payments", "a-script"), Leftover("a-removed-team", "gone"),
            Leftover(ConciergeService.Team, "c1"), Leftover(AgentTestSessions.Team, "claude"),
        ];

        Sweep();

        Assert.All(copies, c => Assert.False(File.Exists(c), c));
        Assert.Contains("from 5 member folder(s)", Assert.Single(_log));
    }

    [Fact]
    public void TheOtherFilesOfGemini_AndTheMembersOtherFolders_Stay()
    {
        Leftover("payments", "eve");
        string[] others =
        [
            Put(Path.Combine(Gemini("payments", "eve"), "settings.json"), "{}"),
            Put(Path.Combine(Gemini("payments", "eve"), "antigravity-cli", "settings.json"), "{}"),
            Put(Token("payments", "eve") + ".bak", "x"),
            Put(Token("payments", "eve") + ".yawble-notes", "x"),
            Put(Path.Combine(Member("payments", "eve"), "repo", ".gemini", "antigravity-cli", "antigravity-oauth-token"), "x"),
        ];

        Sweep();

        Assert.False(File.Exists(Token("payments", "eve")));
        Assert.All(others, o => Assert.True(File.Exists(o), o));
    }

    [Fact]
    public void AWriteCutOffBeforeItsRename_IsRemovedToo()
    {
        var unfinished = Put(Token("payments", "eve") + ".yawble-0123456789ab", Copy);

        Sweep();

        Assert.False(File.Exists(unfinished));
    }

    [Fact]
    public void WithNoCopy_NoTeams_OrAMemberWithNoHome_NothingIsMadeAndNothingIsLogged()
    {
        Sweep();
        Assert.False(Directory.Exists(App));

        Directory.CreateDirectory(Member("payments", "eve"));
        Directory.CreateDirectory(Path.Combine(Member("payments", "ada"), "home"));
        Directory.CreateDirectory(Path.Combine(App, "teams", "no-members"));
        Put(Path.Combine(App, "teams", "a-file"), "x");
        Sweep();

        Assert.Empty(_log);
        Assert.False(Directory.Exists(Gemini("payments", "ada")));
        Assert.False(Directory.Exists(Path.Combine(Member("payments", "eve"), "home")));
    }

    [Fact]
    public void AReadOnlyCopy_IsRemoved()
    {
        File.SetAttributes(Leftover("payments", "eve"), FileAttributes.ReadOnly);

        Sweep();

        Assert.False(File.Exists(Token("payments", "eve")));
    }

    [Fact]
    public void ALockedCopy_IsLogged_TheOthersAreRemoved_AndTheNextTryRemovesIt()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("an open file blocks its delete only on Windows");
        var locked = Leftover("payments", "ada");
        var other = Leftover("payments", "eve");
        using (new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.None)) Sweep();

        Assert.True(File.Exists(locked));
        Assert.False(File.Exists(other));
        Assert.Contains(_log, l => l.Contains(locked, StringComparison.Ordinal) && l.Contains("could not be removed", StringComparison.Ordinal));

        Sweep();
        Assert.False(File.Exists(locked));
    }

    [Fact]
    public void ALinkAtTheCopysName_IsRemovedItself_AndItsTargetStays()
    {
        var persons = Put(Path.Combine(Outside, "token"), PersonsOwn);
        Directory.CreateDirectory(Path.GetDirectoryName(Token("payments", "eve"))!);
        if (!TestLinks.TryFileLink(Token("payments", "eve"), persons)) Assert.Skip("this computer refuses to make the link");

        Sweep();

        Assert.Null(new FileInfo(Token("payments", "eve")).LinkTarget);
        Assert.Equal(PersonsOwn, File.ReadAllText(persons));
    }

    /// <summary>
    /// A link at .gemini, at antigravity-cli or at any folder above them: what is behind it stays, it is logged, and the
    /// next member is still cleaned. Where links cannot be made the link check is told to see one.
    /// </summary>
    [Theory]
    [InlineData("payments")]
    [InlineData("payments/members")]
    [InlineData("payments/members/eve")]
    [InlineData("payments/members/eve/home")]
    [InlineData("payments/members/eve/home/.gemini")]
    [InlineData("payments/members/eve/home/.gemini/antigravity-cli")]
    public void AFolderLinkOnTheWay_IsNotFollowed_AndTheOthersAreStillCleaned(string linked)
    {
        var link = Path.GetFullPath(Path.Combine([App, "teams", .. linked.Split('/')]));
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        Directory.CreateDirectory(Outside);
        var behind = TestLinks.FolderLinkOrStandIn(link, Outside);
        var persons = Put(Path.Combine(behind, Path.GetRelativePath(link, Token("payments", "eve"))), PersonsOwn);
        var other = Leftover("shop", "zoe");

        Sweep();

        Assert.Equal(PersonsOwn, File.ReadAllText(persons));
        Assert.False(File.Exists(other));
        Assert.Contains(_log, l => l.Contains(link, StringComparison.OrdinalIgnoreCase) && l.Contains("is a link", StringComparison.Ordinal));
    }

    [Fact]
    public void ThePersonsOwnGemini_AndTheCredentialStore_AreNeverOpened()
    {
        var before = SignInCatalog.Store;
        var store = new FakeKeychain().Set(SignInCatalog.AntigravityTarget, PersonsOwn);
        SignInCatalog.Store = store;
        try
        {
            // Beside the app's folder, held open with no sharing: a read or a delete of it would fail and be logged.
            var persons = Put(Path.Combine(Outside, ".gemini", "antigravity-cli", "antigravity-oauth-token"), PersonsOwn);
            Leftover("payments", "eve");
            using (new FileStream(persons, FileMode.Open, FileAccess.Read, FileShare.None)) Sweep();

            Assert.Single(_log);
            Assert.Equal(PersonsOwn, File.ReadAllText(persons));
            Assert.Empty(store.Reads);
            Assert.Empty(store.Checks);
        }
        finally { SignInCatalog.Store = before; }
    }
}
