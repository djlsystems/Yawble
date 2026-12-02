using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Yawble.Core.Ipc;
using Yawble.Core.Provenance;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Updates;
using Xunit;

namespace Yawble.Core.Tests.Updates;

/// <summary>
/// macOS updates: the release's zip for this Mac's architecture is found by its name and the release's signed
/// SHA256SUMS-mac, unpacked into a private staging folder (nothing in it may lead out of Yawble.app), and the staged
/// bundle must pass codesign, Gatekeeper and carry the running app's Team ID before it is ready; only an app in
/// Applications the person may change updates itself. The feed and codesign/spctl are fakes and the zips are made here:
/// nothing reaches the network and no system program runs.
/// </summary>
public sealed class MacUpdateTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private const string Version = "2026.11.20.1";
    private const string Base = UpdateService.ReleasesUrl + "/download/v2026.11.20.1/";
    private const string Sums = "SHA256SUMS-mac";
    private const string RunningApp = "/Applications/Yawble.app";
    private static readonly string Zip = $"Yawble-{Version}-mac-arm64.zip";
    private readonly TempDb _db = new();
    private readonly string _dir = Directory.CreateTempSubdirectory("yawble-mac-update-").FullName;
    private readonly ECDsa _publisher = ECDsa.Create(ECCurve.NamedCurves.nistP256);

    public void Dispose()
    {
        _publisher.Dispose();
        _db.Dispose();
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private sealed class Feed : IReleaseFeed
    {
        public ReleaseInfo? Latest { get; set; }
        public Dictionary<string, byte[]> Files { get; } = [];
        public List<string> Downloads { get; } = [];
        public Task<ReleaseInfo?> LatestAsync(CancellationToken ct) => Task.FromResult(Latest);
        public Task<string> ReadTextAsync(string url, CancellationToken ct) => Task.FromResult(Encoding.UTF8.GetString(Files[url]));
        public async Task DownloadAsync(string url, string file, Action<long>? progress, CancellationToken ct)
        {
            Downloads.Add(url);
            await File.WriteAllBytesAsync(file, Files[url], ct);
        }
    }

    /// <summary>codesign and spctl as a Mac would answer for a sound, notarized bundle of the publisher, unless told otherwise.</summary>
    private sealed class Tools : IMacSigningTools
    {
        public int Verify { get; set; }
        public int Gatekeeper { get; set; }
        public string RunningTeam { get; set; } = MacBundleCheck.PublisherTeamId;
        public string StagedTeam { get; set; } = MacBundleCheck.PublisherTeamId;
        public string StagedId { get; set; } = "com.djlsystems.yawble";
        public List<string> Calls { get; } = [];

        public MacToolResult Run(string program, IReadOnlyList<string> args)
        {
            Calls.Add($"{program} {string.Join(' ', args)}");
            var target = args[^1];
            if (program == MacBundleCheck.Spctl) return new(Gatekeeper, Gatekeeper == 0 ? $"{target}: accepted" : $"{target}: rejected");
            if (args[0] == "--verify") return new(Verify, Verify == 0 ? "" : $"{target}: a sealed resource is missing or invalid");
            var running = target == RunningApp;
            var team = running ? RunningTeam : StagedTeam;
            var id = running ? "com.djlsystems.yawble" : StagedId;
            return new(0, $"Executable={target}/Contents/MacOS/Yawble\nIdentifier={id}\nFormat=app bundle with Mach-O thin (arm64)\nTeamIdentifier={team}\n");
        }
    }

    // ------------------------------------------------------------------ zips

    private const int Link = 0xA1FF, File644 = 0x81A4, File755 = 0x81ED;

    /// <summary>A zip of these entries: (name, unix mode, content or link target).</summary>
    private static byte[] MakeZip(params (string Name, int Mode, string Content)[] entries)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, mode, content) in entries)
            {
                var e = zip.CreateEntry(name);
                e.ExternalAttributes = mode << 16;
                if (name.EndsWith('/')) continue;
                using var s = e.Open();
                s.Write(Encoding.UTF8.GetBytes(content));
            }
        }
        return ms.ToArray();
    }

    private static (string, int, string)[] SoundApp(params (string, int, string)[] more) =>
    [
        ("Yawble.app/", 0x41ED, ""),
        ("Yawble.app/Contents/", 0x41ED, ""),
        ("Yawble.app/Contents/Info.plist", File644, "<plist/>"),
        ("Yawble.app/Contents/MacOS/Yawble", File755, "a made-up program"),
        ("Yawble.app/Contents/Resources/apply-update-mac.sh", File755, "#!/bin/sh\n"),
        .. more,
    ];

    private string Staging => Path.Combine(_dir, "staging");

    private string WriteZip(byte[] bytes)
    {
        var file = Path.Combine(_dir, "release.zip");
        File.WriteAllBytes(file, bytes);
        return file;
    }

    private static string? Unpack(string zip, string staging) => MacBundleCheck.Unpack(zip, staging);

    // ------------------------------------------------------------------ the release

    private static string PublicKey(ECDsa key) => Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());

    private static string Sign(ECDsa key, string text) =>
        Convert.ToBase64String(key.SignData(Encoding.UTF8.GetBytes(text), HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence)) + "\n";

    private static string SumsFor(byte[] bytes, string name) => $"{Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant()}  {name}\n";

    /// <summary>A Mac release: the zip (as listed, by default arm64), SHA256SUMS-mac and its signature by the publisher.</summary>
    private (Feed Feed, UpdateService Service, Tools Tools) Release(
        byte[]? zip = null, byte[]? served = null, string? signature = "publisher", string zipName = "", bool sumsFile = true,
        bool canInstall = true, string? installProblem = null, string arch = "arm64")
    {
        var bytes = zip ?? MakeZip(SoundApp());
        var name = zipName.Length > 0 ? zipName : Zip;
        var sums = SumsFor(bytes, name);
        var feed = new Feed();
        feed.Files[Base + name] = served ?? bytes;
        var assets = new List<ReleaseAsset> { new(name, Base + name, bytes.Length) };
        if (sumsFile)
        {
            feed.Files[Base + Sums] = Encoding.UTF8.GetBytes(sums);
            assets.Add(new(Sums, Base + Sums, 100));
        }
        if (signature is not null)
        {
            string sig;
            if (signature == "publisher") sig = Sign(_publisher, sums);
            else
            {
                using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
                sig = Sign(other, sums);
            }
            feed.Files[Base + Sums + ".sig"] = Encoding.UTF8.GetBytes(sig);
            assets.Add(new(Sums + ".sig", Base + Sums + ".sig", 100));
        }
        feed.Latest = new ReleaseInfo(Version, "v" + Version, UpdateService.ReleasesUrl + "/tag/v" + Version, assets);
        var tools = new Tools();
        var check = new MacBundleCheck(Path.Combine(_db.Dir, "updates", "mac-staging"), canInstall ? RunningApp : null, tools);
        var service = new UpdateService(_db.Dir, _db.ConnectionString, "2026.11.12.1", feed, check, canInstall, arch, os: "mac",
            sumsKeys: [PublicKey(_publisher)], installProblem: installProblem);
        return (feed, service, tools);
    }

    private static void AssertError(JsonObject s, string contains)
    {
        Assert.Equal("error", s["state"]!.GetValue<string>());
        Assert.Contains(contains, s["error"]!.GetValue<string>());
    }

    // ------------------------------------------------------------------ the whole path

    [Fact]
    public async Task ASoundSignedRelease_IsDownloaded_Staged_Verified_AndHandedToTheShell()
    {
        var (feed, updates, tools) = Release();
        Assert.Equal("SHA256SUMS-mac", updates.SumsName);
        Assert.Equal(Zip, updates.InstallerName(Version));
        var s = await updates.CheckAsync(download: true, Ct);
        Assert.Equal("ready", s["state"]!.GetValue<string>());
        Assert.True(s["checksPublisher"]!.GetValue<bool>());
        Assert.True(s["canInstall"]!.GetValue<bool>());
        Assert.Null(s["installProblem"]);
        Assert.Equal([Base + Zip], feed.Downloads);
        // Every check the card names ran on the staged bundle, and the running app's Team ID was read from it.
        var staged = Path.Combine(updates.Folder, "mac-staging", "Yawble.app");
        Assert.Contains($"{MacBundleCheck.Codesign} --verify --deep --strict {staged}", tools.Calls);
        Assert.Contains($"{MacBundleCheck.Spctl} -a -t exec {staged}", tools.Calls);
        Assert.Contains($"{MacBundleCheck.Codesign} -dv --verbose=2 {RunningApp}", tools.Calls);
        Assert.Contains($"{MacBundleCheck.Codesign} -dv --verbose=2 {staged}", tools.Calls);

        using (Actor.Use(Actor.Window))
        {
            var plan = (JsonObject)(await new UpdateRpc(updates).DispatchAsync("updates.installer", null, Ct))!;
            Assert.Equal(Path.Combine(updates.Folder, Zip), plan["path"]!.GetValue<string>());
            Assert.Equal(staged, plan["staged"]!.GetValue<string>());
            Assert.Equal(RunningApp, plan["target"]!.GetValue<string>());
            Assert.Equal(Path.Combine(staged, "Contents", "Resources", "apply-update-mac.sh"), plan["helper"]!.GetValue<string>());
        }
        Assert.Equal("a made-up program", File.ReadAllText(Path.Combine(staged, "Contents", "MacOS", "Yawble")));
        // Handing it over unpacked and verified it again: codesign ran once after the download, once for the shell.
        Assert.Equal(2,tools.Calls.Count(c => c.Contains("--verify")));
    }

    [Fact]
    public async Task AnX64App_TakesTheX64Zip_WhenTheReleaseListsIt()
    {
        var (feed, updates, _) = Release(zipName: $"Yawble-{Version}-mac-x64.zip", arch: "x64");
        Assert.Equal("ready", (await updates.CheckAsync(download: true, Ct))["state"]!.GetValue<string>());
        Assert.Equal([Base + $"Yawble-{Version}-mac-x64.zip"], feed.Downloads);
    }

    // ------------------------------------------------------------------ bypass inputs: the release's files

    [Fact]
    public async Task ATamperedZip_IsRefusedByItsHash_AndNothingIsStaged()
    {
        var sound = MakeZip(SoundApp());
        var tampered = MakeZip(SoundApp(("Yawble.app/Contents/MacOS/extra", File755, "planted")));
        var (_, updates, tools) = Release(zip: sound, served: tampered);
        AssertError(await updates.CheckAsync(download: true, Ct), "did not match its SHA-256 in SHA256SUMS-mac");
        Assert.Empty(tools.Calls);
        Assert.False(Directory.Exists(Path.Combine(updates.Folder, "mac-staging")));
        Assert.Throws<InvalidOperationException>(() => updates.InstallerToRun());
    }

    [Fact]
    public async Task SumsSignedByAnotherKey_AreRefused_AndNothingIsDownloaded()
    {
        var (feed, updates, _) = Release(signature: "other");
        AssertError(await updates.CheckAsync(download: true, Ct), "SHA256SUMS-mac is not signed by the publisher");
        Assert.Empty(feed.Downloads);
    }

    [Fact]
    public async Task AMissingSignature_IsNotOfferedForInstall_EvenWithoutDownloading()
    {
        var (feed, updates, _) = Release(signature: null);
        var s = await updates.CheckAsync(download: false, Ct);
        AssertError(s, "has no SHA256SUMS-mac.sig");
        Assert.Empty(feed.Downloads);
        Assert.Equal("error", (await updates.DownloadAsync(Ct))["state"]!.GetValue<string>());
        Assert.Empty(feed.Downloads);
    }

    [Fact]
    public async Task AMissingSumsFile_IsNotOfferedForInstall()
    {
        var (feed, updates, _) = Release(sumsFile: false, signature: null);
        AssertError(await updates.CheckAsync(download: false, Ct), "with a SHA256SUMS-mac");
        Assert.Empty(feed.Downloads);
    }

    [Fact]
    public async Task AWrongArchZipOnly_IsNotOfferedForInstall()
    {
        var (feed, updates, _) = Release(zipName: $"Yawble-{Version}-mac-x64.zip");
        AssertError(await updates.CheckAsync(download: true, Ct), $"has no {Zip}");
        Assert.Empty(feed.Downloads);
    }

    // ------------------------------------------------------------------ bypass inputs: the staged bundle

    [Fact]
    public async Task ACodesignFailure_IsRefused_TheZipDeleted_AndTheStagingFolderCleared()
    {
        var (_, updates, tools) = Release();
        tools.Verify = 1;
        AssertError(await updates.CheckAsync(download: true, Ct), "codesign does not accept its signature (");
        Assert.False(File.Exists(Path.Combine(updates.Folder, Zip)));
        Assert.False(Directory.Exists(Path.Combine(updates.Folder, "mac-staging")));
        Assert.Throws<InvalidOperationException>(() => updates.InstallerToRun());
    }

    [Fact]
    public async Task AGatekeeperRejection_IsRefused()
    {
        var (_, updates, tools) = Release();
        tools.Gatekeeper = 3;
        AssertError(await updates.CheckAsync(download: true, Ct), "Gatekeeper (spctl) rejects it");
        Assert.False(Directory.Exists(Path.Combine(updates.Folder, "mac-staging")));
    }

    [Fact]
    public async Task ADifferentTeamId_IsRefused()
    {
        var (_, updates, tools) = Release();
        tools.StagedTeam = "ZZZZZZZZZZ";
        AssertError(await updates.CheckAsync(download: true, Ct), "it is signed by Team ID ZZZZZZZZZZ, not JJJWHP3F52 as the running app");
    }

    [Fact]
    public async Task AnUnsignedStagedBundle_HasNoTeamId_AndIsRefused()
    {
        var (_, updates, tools) = Release();
        tools.StagedTeam = "not set";
        AssertError(await updates.CheckAsync(download: true, Ct), "signed by Team ID (none)");
    }

    [Fact]
    public async Task AnotherAppOfTheSameTeam_IsRefusedByItsIdentifier()
    {
        var (_, updates, tools) = Release();
        tools.StagedId = "com.djlsystems.other";
        AssertError(await updates.CheckAsync(download: true, Ct), "its bundle identifier is com.djlsystems.other");
    }

    [Fact]
    public async Task ARunningAppWithoutTheTeamId_OrAnotherTeam_CannotCheckAnUpdate()
    {
        // The expected Team ID is read from the running bundle: an ad-hoc or re-signed build has none to compare with.
        var (_, updates, tools) = Release();
        tools.RunningTeam = "not set";
        tools.StagedTeam = "not set";
        AssertError(await updates.CheckAsync(download: true, Ct), "the running app carries no Team ID");

        var (_, other, otherTools) = Release();
        otherTools.RunningTeam = otherTools.StagedTeam = "ZZZZZZZZZZ";
        AssertError(await other.CheckAsync(download: true, Ct), "the running app is signed by Team ID ZZZZZZZZZZ, not the publisher's");
    }

    [Fact]
    public async Task AZipWithoutTheHelper_IsRefused()
    {
        var zip = MakeZip(("Yawble.app/Contents/MacOS/Yawble", File755, "x"));
        var (_, updates, tools) = Release(zip: zip);
        AssertError(await updates.CheckAsync(download: true, Ct), "it has no Contents/Resources/apply-update-mac.sh");
        Assert.Empty(tools.Calls);
    }

    [Fact]
    public async Task AZipWithADotDotEntry_IsRefusedThroughTheService_AndNothingLandsOutside()
    {
        var zip = MakeZip(SoundApp(("Yawble.app/../../escaped.txt", File644, "planted")));
        var (_, updates, tools) = Release(zip: zip);
        AssertError(await updates.CheckAsync(download: true, Ct), "is not a plain relative path");
        Assert.Empty(tools.Calls);
        Assert.False(File.Exists(Path.Combine(updates.Folder, "escaped.txt")));
        Assert.False(File.Exists(Path.Combine(_db.Dir, "escaped.txt")));
    }

    // ------------------------------------------------------------------ unpacking

    [Theory]
    [InlineData("../escaped.txt")]
    [InlineData("Yawble.app/../../escaped.txt")]
    [InlineData("Yawble.app/Contents/../../escaped.txt")]
    [InlineData("/tmp/escaped.txt")]
    [InlineData("Yawble.app\\..\\..\\escaped.txt")]
    [InlineData("C:/escaped.txt")]
    [InlineData("Yawble.app//Contents/x")]
    [InlineData("Yawble.app/./Contents/x")]
    public void AnEntryThatIsNoPlainRelativePath_IsRefused(string name)
    {
        var problem = Unpack(WriteZip(MakeZip(SoundApp((name, File644, "planted")))), Staging);
        Assert.Contains("is not a plain relative path", problem);
        Assert.False(File.Exists(Path.Combine(_dir, "escaped.txt")));
    }

    [Fact]
    public void AnEntryOutsideYawbleApp_IsRefused()
    {
        Assert.Contains("is not inside Yawble.app", Unpack(WriteZip(MakeZip(SoundApp(("Other.app/Contents/x", File644, "x")))), Staging));
        Assert.Contains("is not inside Yawble.app", Unpack(WriteZip(MakeZip(("evil.sh", File755, "x"))), Staging));
    }

    [Theory]
    [InlineData("Yawble.app/Contents/out", "/etc/passwd")]
    [InlineData("Yawble.app/Contents/out", "../../outside")]
    [InlineData("Yawble.app/Contents/out", "../..")]
    [InlineData("Yawble.app/Contents/Frameworks/out", "../../../../../../Users")]
    [InlineData("Yawble.app/Contents/out", "Resources/../../../x")]
    [InlineData("Yawble.app/out", "..\\..\\x")]
    [InlineData("Yawble.app", "Yawble.app/Contents")]
    public void ALinkPointingOutsideTheApp_IsRefused_AndNoLinkIsMade(string name, string target)
    {
        var problem = Unpack(WriteZip(MakeZip(SoundApp((name, Link, target)))), Staging);
        Assert.NotNull(problem);
        Assert.Contains("Yawble.app", problem);
        Assert.Null(new FileInfo(Path.Combine(Staging, name.Replace('/', Path.DirectorySeparatorChar))).LinkTarget);
    }

    [Fact]
    public void ALinkWhoseTargetClimbsAfterAName_IsRefused_EvenWhenItLooksInside()
    {
        // L -> Yawble.app; M -> L/../../../x reads as Yawble.app/x, but the system follows L first and climbs out of the staging folder.
        Assert.Contains("points outside", MacBundleCheck.LinkProblem("Yawble.app/Contents/Deep/M", "L/../../../x"));
        Assert.Null(MacBundleCheck.LinkProblem("Yawble.app/Contents/Deep/L", "../../Contents"));
    }

    [Theory]
    [InlineData("Yawble.app/Contents/Frameworks/E.framework/Versions/Current", "A")]
    [InlineData("Yawble.app/Contents/Frameworks/E.framework/E", "Versions/Current/E")]
    [InlineData("Yawble.app/Contents/Frameworks/E.framework/Resources", "./Versions/Current/Resources")]
    [InlineData("Yawble.app/Contents/Frameworks/x", "../MacOS/Yawble")]
    public void AFrameworkLinkInsideTheApp_IsAllowed(string link, string target) => Assert.Null(MacBundleCheck.LinkProblem(link, target));

    [Fact]
    public void AnEntryWrittenThroughALink_IsRefused()
    {
        // A link inside the app (allowed), then a file given under it: written through the link, it is refused.
        var zip = WriteZip(MakeZip(SoundApp(
            ("Yawble.app/Contents/Frameworks/E.framework/Versions/A/", 0x41ED, ""),
            ("Yawble.app/Contents/Frameworks/E.framework/Versions/Current", Link, "A"),
            ("Yawble.app/Contents/Frameworks/E.framework/Versions/Current/planted", File644, "x"))));
        var probe = Path.Combine(_dir, "probe");
        try { File.CreateSymbolicLink(probe, "x"); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return; } // this computer makes no links
        Assert.Contains("is written through the link 'Yawble.app/Contents/Frameworks/E.framework/Versions/Current'", Unpack(zip, Staging));
    }

    [Fact]
    public void AnEntryGivenTwice_IsRefused()
    {
        var zip = WriteZip(MakeZip(SoundApp(("Yawble.app/Contents/Info.plist", File644, "again"))));
        Assert.Contains("is given twice", Unpack(zip, Staging));
    }

    [Theory]
    [InlineData(0x11A4)] // a pipe
    [InlineData(0x21A4)] // a character device
    [InlineData(0x61A4)] // a block device
    [InlineData(0xC1A4)] // a socket
    public void ADeviceOrPipe_IsRefused(int mode) =>
        Assert.Contains("is not a file, folder or link", Unpack(WriteZip(MakeZip(SoundApp(("Yawble.app/Contents/dev", mode, "")))), Staging));

    [Fact]
    public void NotAZip_OrAnEmptyOne_IsRefused()
    {
        Assert.Contains("could not be unpacked as a .zip", Unpack(WriteZip(Encoding.UTF8.GetBytes("not a zip")), Staging));
        Assert.Equal("it is empty", Unpack(WriteZip(MakeZip()), Staging));
    }

    [Fact]
    public void Unpacking_StartsFromAnEmptyStagingFolder_AndSkipsMacosxMetadata()
    {
        Directory.CreateDirectory(Path.Combine(Staging, "Yawble.app", "Contents"));
        File.WriteAllText(Path.Combine(Staging, "Yawble.app", "Contents", "left-over"), "old");
        Assert.Null(Unpack(WriteZip(MakeZip(SoundApp(("__MACOSX/Yawble.app/._Info.plist", File644, "meta")))), Staging));
        Assert.False(File.Exists(Path.Combine(Staging, "Yawble.app", "Contents", "left-over")));
        Assert.False(Directory.Exists(Path.Combine(Staging, "__MACOSX")));
        Assert.True(File.Exists(Path.Combine(Staging, "Yawble.app", "Contents", "Resources", "apply-update-mac.sh")));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(Staging));
            var program = File.GetUnixFileMode(Path.Combine(Staging, "Yawble.app", "Contents", "MacOS", "Yawble"));
            Assert.True(program.HasFlag(UnixFileMode.UserExecute));
            Assert.False(program.HasFlag(UnixFileMode.OtherWrite));
        }
    }

    [Fact]
    public void Codesign_TeamIdentifierNotSet_IsNoTeam()
    {
        Assert.Equal("JJJWHP3F52", MacBundleCheck.Field("Identifier=com.djlsystems.yawble\nTeamIdentifier=JJJWHP3F52\n", "TeamIdentifier"));
        Assert.Equal("com.djlsystems.yawble", MacBundleCheck.Field("Identifier=com.djlsystems.yawble\r\nTeamIdentifier=JJJWHP3F52\r\n", "Identifier"));
        Assert.Null(MacBundleCheck.Field("Identifier=x\nTeamIdentifier=not set\n", "TeamIdentifier"));
        Assert.Null(MacBundleCheck.Field("Identifier=x\n", "TeamIdentifier"));
    }

    // ------------------------------------------------------------------ where the app runs

    private const string Home = "/Users/someone";
    private const string Core = "/Contents/Resources/core";

    private static MacSelfUpdate.Answer Where(string app, Func<string, string?>? real = null, Func<string, bool>? writable = null, Func<string, bool>? readOnly = null) =>
        MacSelfUpdate.Target(app + Core, Home, real ?? (_ => null), writable ?? (_ => true), readOnly ?? (_ => false));

    [Theory]
    [InlineData("/Applications/Yawble.app")]
    [InlineData("/Users/someone/Applications/Yawble.app")]
    public void AnAppInApplications_TheFolderWritable_UpdatesItself(string app)
    {
        var a = Where(app);
        Assert.Equal(app, a.App);
        Assert.Null(a.Problem);
        Assert.Equal(app, MacSelfUpdate.Target(app + Core + "/", Home, _ => null, _ => true, _ => false).App);
    }

    [Fact]
    public void AnAppRunFromTheMountedDmg_GetsTheReleasePage()
    {
        var a = Where("/Volumes/Yawble/Yawble.app", readOnly: _ => true);
        Assert.Null(a.App);
        Assert.Contains("disk image", a.Problem);
    }

    [Fact]
    public void AnAppInApplicationsLinkedToAVolume_GetsTheReleasePage()
    {
        var a = Where("/Applications/Yawble.app", real: p => p == "/Applications/Yawble.app" ? "/Volumes/Yawble/Yawble.app" : null);
        Assert.Null(a.App);
        Assert.Contains("disk image", a.Problem);
    }

    [Fact]
    public void AnAppOnAReadOnlyVolume_GetsTheReleasePage()
    {
        var a = Where("/Applications/Yawble.app", readOnly: p => p == "/Applications/Yawble.app");
        Assert.Null(a.App);
        Assert.Contains("read-only volume", a.Problem);
    }

    [Theory]
    [InlineData("/Users/someone/Downloads/Yawble.app")]
    [InlineData("/private/var/folders/xy/T/AppTranslocation/ABC/d/Yawble.app")]
    [InlineData("/Applications/Utilities/Yawble.app")]
    [InlineData("/Users/other/Applications/Yawble.app")]
    [InlineData("/ApplicationsX/Yawble.app")]
    public void AnAppOutsideApplications_GetsTheReleasePage(string app)
    {
        var a = Where(app);
        Assert.Null(a.App);
        Assert.Contains("not in Applications", a.Problem);
    }

    [Fact]
    public void AnAppLinkedIntoApplicationsFromDownloads_IsJudgedByItsRealPlace()
    {
        var a = Where("/Applications/Yawble.app", real: p => p == "/Applications/Yawble.app" ? "/Users/someone/Downloads/Yawble.app" : null);
        Assert.Null(a.App);
        Assert.Contains("not in Applications", a.Problem);
    }

    [Theory]
    [InlineData("/Users/someone/Applications", "/Users/someone/Downloads")]
    [InlineData("/Users/someone/Applications", "/Volumes/Data/Apps")]
    [InlineData("/Applications", "/Users/someone/Downloads")]
    [InlineData("/Applications", "/private/tmp/Applications")]
    public void AnApplicationsFolderThatIsALink_DoesNotCount_ForTheAppsRealPlace(string folder, string realFolder)
    {
        string? Real(string p) => p == folder ? realFolder : p.StartsWith(folder + "/", StringComparison.Ordinal) ? realFolder + p[folder.Length..] : null;
        var a = Where(folder + "/Yawble.app", real: Real);
        Assert.Null(a.App);
        Assert.NotNull(a.Problem);
    }

    [Theory]
    [InlineData("/Applications/Yawble.app")]
    [InlineData("/Users/someone/Applications/Yawble.app")]
    public void AnApplicationsFolderWhoseRealFormIsItself_Counts(string app) =>
        Assert.Equal(app, Where(app, real: p => p + "/").App);

    [Theory]
    [InlineData("/applications/Yawble.app")]
    [InlineData("/Users/someone/applications/Yawble.app")]
    public void AnApplicationsFolderInAnotherCase_GetsTheReleasePage_AsTheShellRefusesIt(string app)
    {
        var a = Where(app);
        Assert.Null(a.App);
        Assert.Contains("not in Applications", a.Problem);
    }

    [Fact]
    public void AnUnwritableApplicationsFolder_GetsTheReleasePage()
    {
        var a = Where("/Applications/Yawble.app", writable: f => f != "/Applications");
        Assert.Null(a.App);
        Assert.Contains("may not change the Applications folder", a.Problem);
    }

    [Theory]
    [InlineData("/Users/someone/src/yawble/core/bin/Debug")]
    [InlineData("/Applications/Yawble.app/Contents/Resources")]
    [InlineData("relative/Yawble.app/Contents/Resources/core")]
    public void ADevelopmentRun_GetsTheReleasePage(string coreDir)
    {
        var a = MacSelfUpdate.Target(coreDir, Home, _ => null, _ => true, _ => false);
        Assert.Null(a.App);
        Assert.Contains("not a packaged Yawble.app", a.Problem);
    }

    [Fact]
    public async Task WhereTheAppCannotUpdateItself_TheStatusSaysWhy_AndInstallingIsRefusedWithTheReleasePage()
    {
        var problem = Where("/Users/someone/Downloads/Yawble.app").Problem!;
        var (feed, updates, tools) = Release(canInstall: false, installProblem: problem);
        var s = await updates.CheckAsync(download: true, Ct);
        Assert.Equal("available", s["state"]!.GetValue<string>());
        Assert.False(s["canInstall"]!.GetValue<bool>());
        Assert.Equal(problem, s["installProblem"]!.GetValue<string>());
        Assert.Equal(UpdateService.ReleasesUrl + "/tag/v" + Version, s["notesUrl"]!.GetValue<string>());
        Assert.Empty(feed.Downloads);
        var e = await Assert.ThrowsAsync<InvalidOperationException>(() => updates.DownloadAsync(Ct));
        Assert.Equal($"{problem}; updates are installed from the release page: {UpdateService.ReleasesUrl}", e.Message);
        Assert.Contains(UpdateService.ReleasesUrl, Assert.Throws<InvalidOperationException>(() => updates.InstallerToRun()).Message);
        Assert.Empty(tools.Calls);
        using (Actor.Use(Actor.Window))
            Assert.Equal("unavailable", (await Assert.ThrowsAsync<RpcException>(() => new UpdateRpc(updates).DispatchAsync("updates.installer", null, Ct))).Code);
    }

    [Fact]
    public void ACheckWithNoRunningApp_RefusesEveryFile()
    {
        var check = new MacBundleCheck(Staging, null, new Tools());
        Assert.Equal("this copy of the app cannot replace itself", check.Problem(WriteZip(MakeZip(SoundApp()))));
        Assert.False(Directory.Exists(Staging));
    }
}
