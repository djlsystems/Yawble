using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Updates;
using Xunit;

namespace Yawble.Core.Tests.Updates;

/// <summary>
/// Linux updates: the release's tarball is found by its name and its own SHA256SUMS-linux, checked for what it holds
/// (one app folder, nothing leading outside it), and offered only to an install.sh install the person may change. The
/// feed is a fake and the tarballs are made here: nothing reaches the network and nothing is unpacked or run.
/// </summary>
public sealed class LinuxUpdateTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private const string Version = "2026.11.20.1";
    private const string Base = UpdateService.ReleasesUrl + "/download/v2026.11.20.1/";
    private static readonly string Tarball = $"yawble-{Version}-linux-x64.tar.gz";
    private readonly TempDb _db = new();
    private readonly string _dir = Directory.CreateTempSubdirectory("yawble-linux-update-").FullName;

    public void Dispose()
    {
        _db.Dispose();
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private sealed class Feed : IReleaseFeed
    {
        public ReleaseInfo? Latest { get; set; }
        public Dictionary<string, byte[]> Files { get; } = [];
        public List<string> Downloads { get; } = [];
        public int Asked { get; private set; }
        public bool Offline { get; set; }
        public Task<ReleaseInfo?> LatestAsync(CancellationToken ct)
        {
            Asked++;
            return Offline ? Task.FromException<ReleaseInfo?>(new HttpRequestException("no such host")) : Task.FromResult(Latest);
        }
        public Task<string> ReadTextAsync(string url, CancellationToken ct) => Task.FromResult(Encoding.UTF8.GetString(Files[url]));
        public async Task DownloadAsync(string url, string file, Action<long>? progress, CancellationToken ct)
        {
            Downloads.Add(url);
            await File.WriteAllBytesAsync(file, Files[url], ct);
        }
    }

    /// <summary>A gzipped tar of these entries: (name, kind, link target).</summary>
    private static byte[] Tar(params (string Name, TarEntryType Type, string? Link)[] entries)
    {
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
        using (var tar = new TarWriter(gz, TarEntryFormat.Pax, leaveOpen: true))
        {
            foreach (var (name, type, link) in entries)
            {
                var e = new PaxTarEntry(type, name);
                if (link is not null) e.LinkName = link;
                if (type == TarEntryType.RegularFile) e.DataStream = new MemoryStream(Encoding.UTF8.GetBytes("x"));
                tar.WriteEntry(e);
            }
        }
        return ms.ToArray();
    }

    private static (string, TarEntryType, string?) F(string name) => (name, TarEntryType.RegularFile, null);

    private static byte[] GoodTarball(string root = "yawble-2026.11.20.1-linux-x64") => Tar(
        (root + "/", TarEntryType.Directory, null), F($"{root}/yawble"), F($"{root}/install.sh"), F($"{root}/apply-update.sh"),
        F($"{root}/yawble-launch.sh"), (root + "/resources/core/", TarEntryType.Directory, null), F($"{root}/resources/core/yawble-core"),
        ($"{root}/libffmpeg-link.so", TarEntryType.SymbolicLink, "libffmpeg.so"), F($"{root}/libffmpeg.so"));

    private string Write(byte[] bytes)
    {
        var path = Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".tar.gz");
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static string? Check(string file) => new LinuxTarballCheck().Problem(file);

    [Fact]
    public void ASoundTarball_Passes_AndTheCheckSaysItIsNotASignature()
    {
        Assert.Null(Check(Write(GoodTarball())));
        Assert.False(new LinuxTarballCheck().ChecksPublisher);
    }

    [Fact]
    public void ATarballThatLeadsOutside_OrIsNotTheApp_IsRefused()
    {
        const string r = "yawble-x";
        Assert.Contains("not a plain relative path", Check(Write(Tar(F($"{r}/yawble"), F($"{r}/../evil")))));
        Assert.Contains("not a plain relative path", Check(Write(Tar(F("/etc/evil")))));
        Assert.Contains("points outside", Check(Write(Tar(F($"{r}/yawble"), ($"{r}/link", TarEntryType.SymbolicLink, "../../.bashrc")))));
        Assert.Contains("points outside", Check(Write(Tar(F($"{r}/yawble"), ($"{r}/link", TarEntryType.SymbolicLink, "/home/someone/.ssh")))));
        Assert.Contains("more than one top folder", Check(Write(Tar(F($"{r}/yawble"), F("other/file")))));
        Assert.Contains("is a CharacterDevice", Check(Write(Tar(F($"{r}/yawble"), ($"{r}/dev", TarEntryType.CharacterDevice, null)))));
        Assert.Contains("it has no install.sh, apply-update.sh", Check(Write(Tar(F($"{r}/yawble"), F($"{r}/yawble-launch.sh"), F($"{r}/resources/core/yawble-core")))));
        Assert.Contains("could not be read", Check(Write(Encoding.UTF8.GetBytes("not a tarball"))));
    }

    private (Feed Feed, UpdateService Service) LinuxRelease(byte[] tarball, string? sumsName = null, string? listed = null)
    {
        var feed = new Feed();
        var hash = Convert.ToHexString(SHA256.HashData(tarball)).ToLowerInvariant();
        var sums = sumsName ?? "SHA256SUMS-linux";
        feed.Files[Base + Tarball] = tarball;
        feed.Files[Base + sums] = Encoding.UTF8.GetBytes($"{hash}  {listed ?? Tarball}\n");
        feed.Files[Base + "SHA256SUMS"] = Encoding.UTF8.GetBytes($"{new string('0', 64)}  Yawble-Setup-{Version}-x64.exe\n");
        feed.Latest = new ReleaseInfo(Version, "v" + Version, UpdateService.ReleasesUrl + "/tag/v" + Version,
        [
            new ReleaseAsset($"Yawble-Setup-{Version}-x64.exe", Base + $"Yawble-Setup-{Version}-x64.exe", 10),
            new ReleaseAsset("SHA256SUMS", Base + "SHA256SUMS", 100),
            new ReleaseAsset(Tarball, Base + Tarball, tarball.Length),
            new ReleaseAsset(sums, Base + sums, 100),
        ]);
        return (feed, new UpdateService(_db.Dir, _db.ConnectionString, "2026.11.12.1", feed, new LinuxTarballCheck(), canInstall: true, "x64", os: "linux"));
    }

    [Fact]
    public async Task OnLinux_TheReleasesTarball_IsDownloaded_CheckedAgainstSha256SumsLinux_AndReady()
    {
        var (feed, updates) = LinuxRelease(GoodTarball());
        var s = await updates.CheckAsync(download: true, Ct);
        Assert.Equal("ready", s["state"]!.GetValue<string>());
        Assert.False(s["checksPublisher"]!.GetValue<bool>());
        Assert.Equal(Path.Combine(updates.Folder, Tarball), updates.InstallerToRun());
        Assert.Equal([Base + Tarball], feed.Downloads);
        Assert.Equal("SHA256SUMS-linux", updates.SumsName);
    }

    [Fact]
    public async Task OnLinux_ATarballOnlyInTheWindowsSums_OrNotSound_IsRefusedAndDeleted()
    {
        var (_, noLinuxSums) = LinuxRelease(GoodTarball(), sumsName: "SHA256SUMS-other");
        var a = await noLinuxSums.CheckAsync(download: true, Ct);
        Assert.Contains("has no yawble-2026.11.20.1-linux-x64.tar.gz with a SHA256SUMS-linux", a["error"]!.GetValue<string>());

        var (_, bad) = LinuxRelease(Tar(F("yawble-x/yawble"), ("yawble-x/l", TarEntryType.SymbolicLink, "../../x")));
        var b = await bad.CheckAsync(download: true, Ct);
        Assert.Contains("is not a sound Yawble tarball", b["error"]!.GetValue<string>());
        Assert.Empty(Directory.GetFiles(bad.Folder));
        Assert.Throws<InvalidOperationException>(() => bad.InstallerToRun());
    }

    /// <summary>A clock the test moves; <see cref="Task.Delay(TimeSpan, TimeProvider, CancellationToken)"/> goes by it.</summary>
    private sealed class Clock : TimeProvider
    {
        private readonly Lock _lock = new();
        private readonly List<Timer> _timers = [];
        private DateTimeOffset _now = new(2026, 11, 20, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() { lock (_lock) return _now; }
        public int Waiting { get { lock (_lock) return _timers.Count; } }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var t = new Timer(this, () => callback(state));
            t.Change(dueTime, period);
            return t;
        }

        public void Move(TimeSpan by)
        {
            List<Timer> due;
            lock (_lock) { _now += by; due = [.. _timers.Where(t => t.At <= _now)]; foreach (var t in due) _timers.Remove(t); }
            foreach (var t in due) t.Fire();
        }

        private sealed class Timer(Clock clock, Action fire) : ITimer
        {
            public DateTimeOffset At { get; private set; }
            public void Fire() => fire();
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (clock._lock)
                {
                    clock._timers.Remove(this);
                    if (dueTime != Timeout.InfiniteTimeSpan) { At = clock._now + dueTime; clock._timers.Add(this); }
                }
                return true;
            }
            public void Dispose() { lock (clock._lock) clock._timers.Remove(this); }
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }

    /// <summary>A release as it stands before this computer's files are uploaded (Windows only), and the whole one.</summary>
    private (Feed Feed, UpdateService Service, ReleaseInfo Whole) ReleaseWithoutLinuxFiles(Clock clock)
    {
        var (feed, _) = LinuxRelease(GoodTarball());
        var whole = feed.Latest!;
        feed.Latest = whole with { Assets = [.. whole.Assets.Where(a => !a.Name.Contains("linux", StringComparison.Ordinal))] };
        return (feed, new UpdateService(_db.Dir, _db.ConnectionString, "2026.11.12.1", feed, new LinuxTarballCheck(), canInstall: true, "x64", clock, os: "linux"), whole);
    }

    private static (string State, bool Waiting) Said(System.Text.Json.Nodes.JsonObject s) => (s["state"]!.GetValue<string>(), s["waitingForFiles"]!.GetValue<bool>());

    [Fact]
    public async Task Download_AsksGitHubAgain_WhenTheLastCheckSawNoFilesForThisComputer()
    {
        var (feed, updates, whole) = ReleaseWithoutLinuxFiles(new Clock());
        Assert.Equal(("error", true), Said(await updates.CheckAsync(download: true, Ct)));
        // Still not there: asked again, the same answer.
        Assert.Equal(("error", true), Said(await updates.DownloadAsync(Ct)));
        Assert.Equal(2, feed.Asked);

        feed.Latest = whole;
        Assert.Equal(("ready", false), Said(await updates.DownloadAsync(Ct)));
        Assert.Equal([Base + Tarball], feed.Downloads);
    }

    [Fact]
    public async Task MissingFiles_AreWaitedForSixHours_ThenItIsAPlainError_AndANewReleaseStartsOver()
    {
        var clock = new Clock();
        var (feed, updates, _) = ReleaseWithoutLinuxFiles(clock);
        Assert.True(Said(await updates.CheckAsync(download: true, Ct)).Waiting);
        clock.Move(TimeSpan.FromHours(5.9));
        Assert.True(Said(await updates.CheckAsync(download: true, Ct)).Waiting);
        clock.Move(TimeSpan.FromMinutes(7));
        var late = await updates.CheckAsync(download: true, Ct);
        Assert.Equal(("error", false), Said(late));
        Assert.Contains("has no yawble-2026.11.20.1-linux-x64.tar.gz", late["error"]!.GetValue<string>());

        feed.Latest = feed.Latest! with { Version = "2026.11.21.1", Tag = "v2026.11.21.1" };
        Assert.True(Said(await updates.CheckAsync(download: true, Ct)).Waiting);
    }

    [Fact]
    public async Task TheAutomaticCheck_LooksAgainEveryTenMinutes_WhileTheFilesAreMissing_AlsoAfterAnOutage()
    {
        var clock = new Clock();
        var (feed, updates, whole) = ReleaseWithoutLinuxFiles(clock);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var run = updates.RunAsync(stop.Token);
        async Task Pass(TimeSpan by, int asked)
        {
            await Wait.UntilAsync(() => clock.Waiting == 1, "the loop waits");
            clock.Move(by);
            await Wait.UntilAsync(() => feed.Asked >= asked && clock.Waiting == 1, $"{asked} checks");
            Assert.Equal(asked, feed.Asked);
        }
        await Pass(TimeSpan.FromMinutes(1), 1);
        await Pass(UpdateService.RetryEvery, 2);
        feed.Offline = true;
        await Pass(UpdateService.RetryEvery, 3);
        Assert.Equal("error", updates.Status()["state"]!.GetValue<string>());
        feed.Offline = false;
        feed.Latest = whole;
        await Pass(UpdateService.RetryEvery, 4);
        await Wait.UntilAsync(() => updates.Status()["state"]!.GetValue<string>() == "ready", "downloaded");
        // Nothing is missing any more: the next check is hours away.
        for (var i = 0; i < 35; i++) await Pass(UpdateService.RetryEvery, 4);
        await Pass(UpdateService.RetryEvery, 5);
        await stop.CancelAsync();
        await run;
    }

    private sealed class Answer(string json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
    }

    [Fact]
    public async Task AFileGitHubIsStillReceiving_IsNotAFileOfTheRelease()
    {
        using var http = new HttpClient(new Answer("""
            {"tag_name":"v2026.11.20.1","html_url":"https://example.test/r","assets":[
             {"name":"whole","browser_download_url":"https://example.test/whole","size":5,"state":"uploaded"},
             {"name":"half","browser_download_url":"https://example.test/half","size":5,"state":"starter"},
             {"name":"unsaid","browser_download_url":"https://example.test/unsaid","size":5}]}
            """));
        var release = await new GitHubReleaseFeed(http).LatestAsync(Ct);
        Assert.Equal(["whole", "unsaid"], release!.Assets.Select(x => x.Name));
    }

    [Fact]
    public void OnWindows_TheNamesAreUnchanged()
    {
        var w = new UpdateService(_db.Dir, _db.ConnectionString, "2026.11.12.1", new Feed(), new LinuxTarballCheck(), canInstall: true, "x64");
        Assert.Equal($"Yawble-Setup-{Version}-x64.exe", w.InstallerName(Version));
        Assert.Equal("SHA256SUMS", w.SumsName);
    }

    private string Install(params string[] files)
    {
        var prefix = Path.Combine(_dir, "opt", "yawble");
        Directory.CreateDirectory(Path.Combine(prefix, "resources", "core"));
        foreach (var f in files) File.WriteAllText(Path.Combine(prefix, f), "x");
        return prefix;
    }

    [Fact]
    public void OnlyAnInstallShInstallThePersonMayChange_UpdatesItself()
    {
        var prefix = Install("yawble", "install.sh", "apply-update.sh");
        var core = Path.Combine(prefix, "resources", "core") + Path.DirectorySeparatorChar;
        Assert.Equal(Path.GetFullPath(prefix), LinuxSelfUpdate.InstallFolder(core, _ => true));
        // Not writable (a system-wide install in /opt): the release page instead.
        Assert.Null(LinuxSelfUpdate.InstallFolder(core, f => f != Path.GetFullPath(prefix)));
        Assert.Null(LinuxSelfUpdate.InstallFolder(core, f => f == Path.GetFullPath(prefix)));
        // A development run: the core is not in <install>/resources/core.
        Assert.Null(LinuxSelfUpdate.InstallFolder(Path.Combine(_dir, "bin", "Debug"), _ => true));
    }

    [Fact]
    public void AnInstallWithoutTheUpdateScript_DoesNotUpdateItself()
    {
        var prefix = Install("yawble", "install.sh");
        Assert.Null(LinuxSelfUpdate.InstallFolder(Path.Combine(prefix, "resources", "core"), _ => true));
    }
}
