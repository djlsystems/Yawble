using Yawble.Core.Updates;
using Xunit;

namespace Yawble.Core.Tests.Updates;

/// <summary>
/// MacSelfUpdate.Target counts /Applications or ~/Applications only when its given
/// and real form are the same, matched Ordinal. Bypass inputs through a realpath(3)-like fake that follows a link in ANY
/// component, so the app's real path and each Applications folder's real path come from the same disk.
/// </summary>
public sealed class MacTargetFixVerifyTests
{
    private const string Home = "/Users/someone";
    private const string CoreIn = "/Contents/Resources/core";

    /// <summary>realpath(3) over a map of links (absolute targets): every component followed, null on a loop.</summary>
    private static Func<string, string?> Disk(params (string Link, string Target)[] links) => path =>
    {
        var map = links.ToDictionary(l => l.Link, l => l.Target, StringComparer.Ordinal);
        var current = path.TrimEnd('/');
        for (var hops = 0; hops < 40; hops++)
        {
            var parts = current.Split('/', StringSplitOptions.RemoveEmptyEntries);
            var changed = false;
            for (var i = 1; i <= parts.Length; i++)
            {
                var prefix = "/" + string.Join('/', parts[..i]);
                if (map.TryGetValue(prefix, out var target))
                {
                    current = target.TrimEnd('/') + (i < parts.Length ? "/" + string.Join('/', parts[i..]) : "");
                    changed = true;
                    break;
                }
            }
            if (!changed) return current.Length == 0 ? "/" : current;
        }
        return null;
    };

    private static MacSelfUpdate.Answer Target(string app, Func<string, string?> real, string home = Home) =>
        MacSelfUpdate.Target(app + CoreIn, home, real, _ => true, _ => false);

    [Theory]
    [InlineData("/Users/someone/Applications", "/Users/someone/Downloads")]
    [InlineData("/Users/someone/Applications", "/tmp")]
    [InlineData("/Users/someone/Applications", "/private/tmp")]
    [InlineData("/Users/someone/Applications", "/Users/someone/Desktop/Apps")]
    [InlineData("/Applications", "/Users/someone/Downloads")]
    [InlineData("/Applications", "/tmp")]
    [InlineData("/Applications", "/private/var/folders/xy/T")]
    public void AnApplicationsFolderLinkedElsewhere_GetsTheReleasePage(string folder, string elsewhere)
    {
        var a = Target(folder + "/Yawble.app", Disk((folder, elsewhere)));
        Assert.Null(a.App);
        Assert.Contains("not in Applications", a.Problem);
    }

    [Theory]
    [InlineData("/Users/someone/Applications")]
    [InlineData("/Applications")]
    public void AnApplicationsFolderLinkedToAVolume_GetsTheReleasePage(string folder)
    {
        var a = Target(folder + "/Yawble.app", Disk((folder, "/Volumes/x")));
        Assert.Null(a.App);
        Assert.Contains("disk image", a.Problem);
    }

    [Fact]
    public void HomeApplicationsLinkedToTheSystemOne_GetsTheReleasePage_TheSystemOneStillCounts()
    {
        // ~/Applications -> /Applications: the app's real place is /Applications/Yawble.app, which is genuinely there;
        // the core hands its real path, which the shell accepts. ~/Applications itself does not count.
        var real = Disk(("/Users/someone/Applications", "/Applications"));
        Assert.Equal("/Applications/Yawble.app", Target("/Users/someone/Applications/Yawble.app", real).App);
        Assert.Equal("/Applications/Yawble.app", Target("/Applications/Yawble.app", real).App);
    }

    [Fact]
    public void SystemApplicationsLinkedToTheHomeOne_TheHomeOneStillCounts()
    {
        var real = Disk(("/Applications", "/Users/someone/Applications"));
        Assert.Equal("/Users/someone/Applications/Yawble.app", Target("/Applications/Yawble.app", real).App);
        Assert.Equal("/Users/someone/Applications/Yawble.app", Target("/Users/someone/Applications/Yawble.app", real).App);
    }

    [Fact]
    public void HomeApplicationsLinkedIntoALinkedSystemOne_OnlyTheRealPlaceCounts()
    {
        // ~/Applications -> /Applications -> /tmp/apps: neither counts, the real place /tmp/apps gets the release page.
        var real = Disk(("/Users/someone/Applications", "/Applications"), ("/Applications", "/tmp/apps"));
        Assert.Null(Target("/Applications/Yawble.app", real).App);
        Assert.Null(Target("/Users/someone/Applications/Yawble.app", real).App);
    }

    [Fact]
    public void TheHomeItselfLinkedToDownloadsParent_ApplicationsUnderALinkDoesNotCount()
    {
        // ~ -> /Volumes/x/someone is a volume; ~ -> /private/tmp/someone is not under any Applications folder.
        Assert.Null(Target("/Users/someone/Applications/Yawble.app", Disk(("/Users/someone", "/private/tmp/someone"))).App);
        Assert.Null(Target("/Users/someone/Applications/Yawble.app", Disk(("/Users/someone", "/Volumes/x/someone"))).App);
    }

    [Theory]
    [InlineData("/applications/Yawble.app")]
    [InlineData("/APPLICATIONS/Yawble.app")]
    [InlineData("/Users/someone/applications/Yawble.app")]
    [InlineData("/users/someone/Applications/Yawble.app")]
    public void AnotherCase_WithNoRealPathAnswer_IsRefused(string app)
    {
        var a = Target(app, _ => null);
        Assert.Null(a.App);
        Assert.Contains("not in Applications", a.Problem);
    }

    [Theory]
    [InlineData("/applications/Yawble.app", "/Applications/Yawble.app")]
    [InlineData("/Users/someone/applications/Yawble.app", "/Users/someone/Applications/Yawble.app")]
    public void AnotherCaseGiven_OnACaseInsensitiveDisk_IsJudgedByItsRealPlace(string given, string onDisk)
    {
        // APFS default: realpath(3) gives the name as stored, so the real place counts exactly.
        string? Real(string p) => string.Equals(p, given, StringComparison.Ordinal) ? onDisk
            : string.Equals(p, "/Applications", StringComparison.Ordinal) || string.Equals(p, "/Users/someone/Applications", StringComparison.Ordinal) ? p : null;
        Assert.Equal(onDisk, Target(given, Real).App);
    }

    [Theory]
    [InlineData("/Applications/Yawble.app")]
    [InlineData("/Users/someone/Applications/Yawble.app")]
    public void AnAppGenuinelyInApplications_StillCanInstall(string app)
    {
        Assert.Equal(app, Target(app, Disk()).App);                   // realpath answers the same form
        Assert.Equal(app, Target(app, _ => null).App);                // no realpath answer
        Assert.Equal(app, Target(app, p => p + "/").App);             // realpath answers with a trailing slash
        Assert.Equal(app, Target(app, Disk(), home: Home + "/").App); // home given with a trailing slash
        Assert.Equal(app, Target(app, Disk(), home: Home + "//").App);
    }

    [Fact]
    public void AnAppLinkedIntoApplicationsFromDownloads_GetsTheReleasePage()
    {
        var a = Target("/Applications/Yawble.app", Disk(("/Applications/Yawble.app", "/Users/someone/Downloads/Yawble.app")));
        Assert.Null(a.App);
        Assert.Contains("not in Applications", a.Problem);
    }

    [Fact]
    public void AnAppInASubfolderOfApplications_GetsTheReleasePage()
    {
        Assert.Null(Target("/Applications/Utilities/Yawble.app", Disk()).App);
        Assert.Null(Target("/Users/someone/Applications/Chrome Apps/Yawble.app", Disk()).App);
    }
}
