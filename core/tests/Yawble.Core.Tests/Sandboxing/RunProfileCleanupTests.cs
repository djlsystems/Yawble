using Yawble.Core.Sandboxing;
using Xunit;

namespace Yawble.Core.Tests.AgentCommands;

/// <summary>The per-member removal of finished runs' profile folders and old test temp entries: fakes only, plus one real-folder check.</summary>
public class RunProfileCleanupTests
{
    private const string Home = @"C:\app\teams\alpha\members\ada\home";
    private static readonly string Packages = Home + @"\AppData\Local\Packages";
    private static readonly string Yt = Home + @"\yt";

    private sealed class FakeFiles : IProfileFiles
    {
        public readonly Dictionary<string, List<ProfileEntry>> Folders = new(StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<string, long> Sizes = new(StringComparer.OrdinalIgnoreCase);
        public readonly HashSet<string> Locked = new(StringComparer.OrdinalIgnoreCase);
        public readonly List<string> Deleted = [];

        public void Add(string folder, string name, DateTime written, bool dir = true, bool link = false, long size = 0)
        {
            if (!Folders.TryGetValue(folder, out var list)) Folders[folder] = list = [];
            var path = folder + "\\" + name;
            list.Add(new ProfileEntry(name, path, dir, link, written));
            Sizes[path] = size;
        }

        public IReadOnlyList<ProfileEntry> Children(string folder) => Folders.TryGetValue(folder, out var l) ? [.. l] : [];
        public long Size(ProfileEntry entry) => Sizes.GetValueOrDefault(entry.Path);

        public void Delete(ProfileEntry entry)
        {
            if (Locked.Contains(entry.Path)) throw new IOException("in use: " + entry.Path);
            Deleted.Add(entry.Name);
            foreach (var list in Folders.Values) list.RemoveAll(e => string.Equals(e.Path, entry.Path, StringComparison.OrdinalIgnoreCase));
        }
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private static readonly DateTimeOffset Now = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);

    private static (RunProfileCleanup Cleanup, FakeFiles Files, List<string> Log, MemberRunFlags Flags, HashSet<string> Going) Make()
    {
        var files = new FakeFiles();
        var log = new List<string>();
        var flags = new MemberRunFlags();
        var going = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var clock = new FixedClock(Now);
        return (new RunProfileCleanup(files, clock, (t, m) => going.Contains(t + "/" + m), flags, log.Add), files, log, flags, going);
    }

    private static DateTime Ago(TimeSpan span) => (Now - span).UtcDateTime;

    [Fact]
    public void ARunEndRemovesTheMembersProfilesAndLeavesTheTempFolder()
    {
        var (cleanup, files, _, flags, _) = Make();
        files.Add(Packages, "sandbox.aaa", Ago(TimeSpan.FromMinutes(5)), size: 1048576);
        files.Add(Yt, "old-entry", Ago(TimeSpan.FromDays(5)));
        flags.Enter("alpha", "ada");
        flags.Exit("alpha", "ada");

        var result = cleanup.SweepMember("alpha", "ada", Home, includeTemp: false);

        Assert.Equal(["sandbox.aaa"], files.Deleted);
        Assert.Equal(1, result.Profiles);
        Assert.Equal(0, result.TempEntries);
    }

    [Fact]
    public void AMemberWithALaunchGoingIsLeftAlone_AndTwoLaunchesNeedBothToEnd()
    {
        var (cleanup, files, _, flags, _) = Make();
        files.Add(Packages, "sandbox.aaa", Ago(TimeSpan.FromDays(9)));
        files.Add(Yt, "old-entry", Ago(TimeSpan.FromDays(9)));
        flags.Enter("alpha", "ada");
        flags.Enter("ALPHA", "Ada");

        cleanup.SweepMember("alpha", "ada", Home);
        Assert.Empty(files.Deleted);

        flags.Exit("alpha", "ada");
        cleanup.SweepMember("alpha", "ada", Home);
        Assert.Empty(files.Deleted);

        flags.Exit("alpha", "ada");
        cleanup.SweepMember("alpha", "ada", Home);
        Assert.Equal(2, files.Deleted.Count);
    }

    [Fact]
    public void AMemberWithARunInTheRegistryIsLeftAlone()
    {
        var (cleanup, files, _, _, going) = Make();
        files.Add(Packages, "sandbox.aaa", Ago(TimeSpan.FromDays(9)));
        files.Add(Yt, "old-entry", Ago(TimeSpan.FromDays(9)));
        going.Add("alpha/ada");

        var result = cleanup.SweepMember("alpha", "ada", Home);

        Assert.Empty(files.Deleted);
        Assert.False(result.Acted);
    }

    [Fact]
    public void TheSweepRemovesOldTempEntriesAndKeepsYoungOnes()
    {
        var (cleanup, files, _, _, _) = Make();
        files.Add(Yt, "young", Ago(TimeSpan.FromHours(47)));
        files.Add(Yt, "old", Ago(TimeSpan.FromHours(49)));
        files.Add(Yt, "old-file.txt", Ago(TimeSpan.FromDays(30)), dir: false);

        var result = cleanup.SweepMember("alpha", "ada", Home);

        Assert.Equal(["old", "old-file.txt"], files.Deleted);
        Assert.Equal(2, result.TempEntries);
    }

    [Fact]
    public void OtherFoldersLinksAndNonProfilesAreNeverTouched()
    {
        var (cleanup, files, _, _, _) = Make();
        var old = Ago(TimeSpan.FromDays(30));
        // beside yt: the worktree folders and the member's own work folders
        files.Add(Home, "t", old);
        files.Add(Home, "wt1", old);
        files.Add(Home, "wt-card", old);
        files.Add(Home, "yt", old);
        // under Packages: a package that is not a sandbox profile, a profile-named file and a link
        files.Add(Packages, "Microsoft.Windows.Something", old);
        files.Add(Packages, "sandbox.file", old, dir: false);
        files.Add(Packages, "sandbox.link", old, link: true);
        files.Add(Yt, "linked", old, link: true);
        // inside yt: a nested entry is not a direct child
        files.Add(Yt + @"\old-dir", "nested", old);

        cleanup.SweepMember("alpha", "ada", Home);

        Assert.Empty(files.Deleted);
    }

    [Fact]
    public void TheCliStateFoldersAreNeverTouchedByTheRunEndOrTheSweep()
    {
        var (cleanup, files, _, _, _) = Make();
        var old = Ago(TimeSpan.FromDays(30));
        foreach (var name in new[] { ".claude", ".codex", ".grok", ".gemini", ".yawble" })
        {
            files.Add(Home, name, old);
            files.Add(Home + "\\" + name, "auth.json", old, dir: false);
        }
        files.Add(Packages, "sandbox.aaa", old);

        cleanup.SweepMember("alpha", "ada", Home, includeTemp: false);
        cleanup.SweepMember("alpha", "ada", Home);

        Assert.Equal(["sandbox.aaa"], files.Deleted);
    }

    [Fact]
    public void ALockedEntryIsSkippedWithoutAnErrorAndTheOthersAreRemoved()
    {
        var (cleanup, files, log, _, _) = Make();
        files.Add(Packages, "sandbox.locked", Ago(TimeSpan.FromDays(1)), size: 5 * 1048576);
        files.Add(Packages, "sandbox.free", Ago(TimeSpan.FromDays(1)), size: 2 * 1048576);
        files.Locked.Add(Packages + @"\sandbox.locked");

        var result = cleanup.SweepMember("alpha", "ada", Home);

        Assert.Equal(["sandbox.free"], files.Deleted);
        Assert.Equal(1, result.Skipped);
        Assert.Equal(1, result.Profiles);
        Assert.Equal(2 * 1048576, result.Bytes);
        Assert.Equal(["alpha/ada: removed 1 profiles, 0 temp entries, 2.0 MB (1 locked, skipped)"], log);
    }

    [Fact]
    public void TheLogHasOneLinePerMember()
    {
        var (cleanup, files, log, _, _) = Make();
        files.Add(Packages, "sandbox.a", Ago(TimeSpan.FromDays(1)), size: 1048576 + 524288);
        files.Add(Packages, "sandbox.b", Ago(TimeSpan.FromDays(1)), size: 1048576);
        files.Add(Yt, "old", Ago(TimeSpan.FromDays(4)), size: 3 * 1048576);

        cleanup.SweepMember("alpha", "ada", Home);
        cleanup.SweepMember("alpha", "nobody", Home.Replace("ada", "nobody"));

        Assert.Equal(["alpha/ada: removed 2 profiles, 1 temp entries, 5.5 MB"], log);
    }

    [Fact]
    public void TheSweepGoesThroughEveryMemberAndAMemberFolderThatCannotBeAFolderNameIsSkipped()
    {
        var (cleanup, _, log, _, _) = Make();
        cleanup.SweepAll(@"C:\app", [("alpha", "alpha", "ada"), ("alpha", "alpha", ".."), ("beta", "beta-folder", "bo")]);
        Assert.Single(log);
        Assert.Contains("alpha/..: profile cleanup failed", log[0]);
        Assert.Equal(@"C:\app\teams\beta-folder\members\bo\home", RunProfileCleanup.HomeOf(@"C:\app", "beta-folder", "bo"));
    }

    [Fact]
    public void OnARealFolderOnlyTheProfilesAndOldTempEntriesGoAndTheSignInFoldersStay()
    {
        var root = Directory.CreateTempSubdirectory("yawble-profile-").FullName;
        try
        {
            var home = Path.Combine(root, "home");
            var profile = Path.Combine(home, "AppData", "Local", "Packages", "sandbox.1234", "AC", "Temp");
            Directory.CreateDirectory(profile);
            File.WriteAllText(Path.Combine(profile, "scratch.txt"), "x");
            var other = Path.Combine(home, "AppData", "Local", "Packages", "Other.Package");
            Directory.CreateDirectory(other);
            var keep = new List<string>();
            foreach (var name in new[] { ".claude", ".codex", ".grok", ".gemini", ".yawble", "t", "wt1" })
            {
                var file = Path.Combine(home, name, "state.json");
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.WriteAllText(file, "keep");
                keep.Add(file);
            }
            var oldTemp = Path.Combine(home, "yt", "old");
            var youngTemp = Path.Combine(home, "yt", "young");
            Directory.CreateDirectory(oldTemp);
            Directory.CreateDirectory(youngTemp);
            Directory.SetLastWriteTimeUtc(oldTemp, DateTime.UtcNow.AddDays(-5));
            var cleanup = new RunProfileCleanup(new DiskProfileFiles(), TimeProvider.System, (_, _) => false, new MemberRunFlags());

            var result = cleanup.SweepMember("alpha", "ada", home);

            Assert.Equal(1, result.Profiles);
            Assert.Equal(1, result.TempEntries);
            Assert.False(Directory.Exists(Path.Combine(home, "AppData", "Local", "Packages", "sandbox.1234")));
            Assert.True(Directory.Exists(other));
            Assert.False(Directory.Exists(oldTemp));
            Assert.True(Directory.Exists(youngTemp));
            Assert.All(keep, file => Assert.True(File.Exists(file), file));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
