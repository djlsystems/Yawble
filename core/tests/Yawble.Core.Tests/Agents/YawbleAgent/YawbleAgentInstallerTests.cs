using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Yawble.Core.Agents;
using Xunit;

namespace Yawble.Core.Tests.Agents.YawbleAgent;

/// <summary>A fake Yawble Cloud: answers by URL, records every request. No network.</summary>
internal sealed class FakeAgentCloud : HttpMessageHandler
{
    public const string Site = "https://cloud.test/";
    public const string ManifestUrl = Site + YawbleAgentInstaller.ManifestPath;

    public Dictionary<string, Func<HttpResponseMessage>> Answers { get; } = new(StringComparer.Ordinal);
    public List<string> Requested { get; } = [];

    public void Json(string url, string json) => Answers[url] = () => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    public void Bytes(string url, byte[] body, bool withLength = true) => Answers[url] = () =>
    {
        var content = withLength ? (HttpContent)new ByteArrayContent(body) : new StreamContent(new UnknownLengthStream(body));
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    };

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var url = request.RequestUri!.ToString();
        lock (Requested) Requested.Add(url);
        var response = Answers.TryGetValue(url, out var answer) ? answer() : new HttpResponseMessage(HttpStatusCode.NotFound);
        response.RequestMessage ??= request;
        return Task.FromResult(response);
    }

    /// <summary>A body whose length is not known up front (no Content-Length), so the size check is the read's own.</summary>
    private sealed class UnknownLengthStream(byte[] data) : MemoryStream(data)
    {
        public override bool CanSeek => false;
    }
}

/// <summary>Records the file changes a downloaded binary is given off Windows.</summary>
internal sealed class RecordingAgentFiles : IYawbleAgentFiles
{
    public List<string> Executable { get; } = [];
    public List<string> Unquarantined { get; } = [];
    public void MakeExecutable(string path) => Executable.Add(path);
    public void DropQuarantine(string path) => Unquarantined.Add(path);
}

/// <summary>A test's release list: one binary per OS and architecture, each with its own content, SHA-256 and size.</summary>
internal static class AgentReleases
{
    public static readonly (string Os, string Arch)[] Platforms =
        [("windows", "x64"), ("windows", "arm64"), ("macos", "arm64"), ("macos", "x64"), ("linux", "x64"), ("linux", "arm64")];

    public static byte[] Binary(string os, string arch, string version) => Encoding.UTF8.GetBytes($"yawble-agent {version} for {os}/{arch}");

    public static string Url(string os, string arch, string version) => $"https://downloads.test/{version}/yawble-agent-{os}-{arch}";

    public static string Hex(byte[] b) => Convert.ToHexString(SHA256.HashData(b)).ToLowerInvariant();

    /// <summary>The release list for <paramref name="version"/> and every binary it names, served by <paramref name="cloud"/>.</summary>
    public static JsonObject Serve(FakeAgentCloud cloud, string version, Action<JsonObject>? change = null)
    {
        var assets = new JsonArray();
        foreach (var (os, arch) in Platforms)
        {
            var body = Binary(os, arch, version);
            cloud.Bytes(Url(os, arch, version), body);
            assets.Add(new JsonObject { ["os"] = os, ["arch"] = arch, ["url"] = Url(os, arch, version), ["sha256"] = Hex(body), ["size"] = body.Length });
        }
        var manifest = new JsonObject { ["version"] = version, ["assets"] = assets };
        change?.Invoke(manifest);
        cloud.Json(FakeAgentCloud.ManifestUrl, manifest.ToJsonString());
        return manifest;
    }

    public static JsonObject Asset(JsonObject manifest, string os, string arch) =>
        manifest["assets"]!.AsArray().Select(a => a!.AsObject()).First(a => a["os"]!.GetValue<string>() == os && a["arch"]!.GetValue<string>() == arch);
}

/// <summary>
/// Installing and updating yawble-agent from a fake Yawble Cloud release list: the platform pick, every refusal (nothing
/// written, no temporary file left), the update's version rule and the Windows rename-aside. No network, no real binary.
/// </summary>
public sealed class YawbleAgentInstallerTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _root = Directory.CreateTempSubdirectory("yai-").FullName;
    private readonly FakeAgentCloud _cloud = new();
    private readonly RecordingAgentFiles _files = new();

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private YawbleAgentPlatform Platform(string os = "windows", string? arch = "x64") =>
        new(os, arch, Path.Combine(_root, "home"), Path.Combine(_root, "local"));

    private YawbleAgentInstaller Installer(YawbleAgentPlatform? platform = null) =>
        new(_cloud, new Uri(FakeAgentCloud.Site), platform ?? Platform(), _files);

    private string WindowsTarget => Path.Combine(_root, "local", "Programs", "yawble-agent", "yawble-agent.exe");

    /// <summary>Every file under the test's folders (a leftover temporary download would show here).</summary>
    private List<string> AllFiles() => [.. Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)];

    private async Task<string> RefusedAsync(Func<Task> act) => (await Assert.ThrowsAsync<YawbleAgentInstallException>(act)).Message;

    [Theory]
    [InlineData("windows", "x64")]
    [InlineData("windows", "arm64")]
    [InlineData("macos", "arm64")]
    [InlineData("macos", "x64")]
    [InlineData("linux", "x64")]
    [InlineData("linux", "arm64")]
    public async Task Install_PutsThisPlatformsCheckedBinary_WhereTheDetectorLooks(string os, string arch)
    {
        AgentReleases.Serve(_cloud, "2026.12.09.1");
        var platform = Platform(os, arch);
        var done = await Installer(platform).InstallAsync(Ct);

        var expected = os == "windows" ? WindowsTarget : Path.Combine(_root, "home", ".local", "bin", "yawble-agent");
        Assert.Equal(new YawbleAgentInstallResult(true, "2026.12.09.1", expected), done);
        Assert.Equal(AgentReleases.Binary(os, arch, "2026.12.09.1"), File.ReadAllBytes(expected));
        Assert.Equal([expected], AllFiles());
        Assert.Equal([FakeAgentCloud.ManifestUrl, AgentReleases.Url(os, arch, "2026.12.09.1")], _cloud.Requested);
        // chmod 755 off Windows, before the move (the temporary file); the quarantine attribute only on macOS.
        Assert.Equal(os == "windows" ? 0 : 1, _files.Executable.Count);
        Assert.Equal(os == "macos" ? 1 : 0, _files.Unquarantined.Count);
        Assert.All(_files.Executable.Concat(_files.Unquarantined), p => Assert.EndsWith(".download", p, StringComparison.Ordinal));

        Assert.Equal(expected, platform.TargetPath);
    }

    private sealed class StepClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }

    [Fact]
    public async Task ABadChecksum_IsRefused_TheTemporaryFileIsDeleted_AndTheInstalledBinaryStays()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(WindowsTarget)!);
        File.WriteAllText(WindowsTarget, "old");
        AgentReleases.Serve(_cloud, "2026.12.09.1", m => AgentReleases.Asset(m, "windows", "x64")["sha256"] = new string('0', 64));

        Assert.Equal("The download did not match its checksum; nothing was installed.", await RefusedAsync(() => Installer().InstallAsync(Ct)));
        Assert.Equal("The download did not match its checksum; nothing was updated.", await RefusedAsync(() => Installer().UpdateAsync("2026.12.01.1", Ct)));
        Assert.Equal("old", File.ReadAllText(WindowsTarget));
        Assert.Equal([WindowsTarget], AllFiles());
    }

    [Fact]
    public async Task ABadChecksum_OnAFreshInstall_WritesNothing()
    {
        AgentReleases.Serve(_cloud, "2026.12.09.1", m => AgentReleases.Asset(m, "linux", "x64")["sha256"] = AgentReleases.Hex([1, 2, 3]));
        Assert.Equal("The download did not match its checksum; nothing was installed.", await RefusedAsync(() => Installer(Platform("linux")).InstallAsync(Ct)));
        Assert.Empty(AllFiles());
        Assert.Empty(_files.Executable);
    }

    [Theory]
    [InlineData(-1, true)]  // the release list says one byte fewer than the download has (Content-Length disagrees)
    [InlineData(1, true)]   // one byte more
    [InlineData(-1, false)] // the same, with no Content-Length: the read itself stops past the size
    [InlineData(1, false)]  // a short body found at its end
    public async Task ADownloadOfAnotherSize_IsRefused_AndNothingIsWritten(int off, bool withLength)
    {
        var body = AgentReleases.Binary("windows", "x64", "2026.12.09.1");
        AgentReleases.Serve(_cloud, "2026.12.09.1", m => AgentReleases.Asset(m, "windows", "x64")["size"] = body.Length + off);
        _cloud.Bytes(AgentReleases.Url("windows", "x64", "2026.12.09.1"), body, withLength);

        Assert.Equal("The download was not the size Yawble Cloud's release list gives; nothing was installed.", await RefusedAsync(() => Installer().InstallAsync(Ct)));
        Assert.Empty(AllFiles());
    }

    [Theory]
    [InlineData("http://downloads.test/yawble-agent.exe")]
    [InlineData("ftp://downloads.test/yawble-agent.exe")]
    [InlineData("file:///C:/yawble-agent.exe")]
    [InlineData("//downloads.test/yawble-agent.exe")]
    [InlineData("downloads/yawble-agent.exe")]
    [InlineData("")]
    [InlineData(null)]
    public async Task ADownloadAddressThatIsNotHttps_IsRefused_BeforeAnythingIsFetched(string? url)
    {
        AgentReleases.Serve(_cloud, "2026.12.09.1", m => AgentReleases.Asset(m, "windows", "x64")["url"] = url);
        Assert.Equal("Yawble Cloud's release list gives a download address that is not https; nothing was installed.",
            await RefusedAsync(() => Installer().InstallAsync(Ct)));
        Assert.Equal([FakeAgentCloud.ManifestUrl], _cloud.Requested);
        Assert.Empty(AllFiles());
    }

    [Fact]
    public async Task ARedirectToHttp_IsRefused()
    {
        AgentReleases.Serve(_cloud, "2026.12.09.1");
        var body = AgentReleases.Binary("windows", "x64", "2026.12.09.1");
        _cloud.Answers[AgentReleases.Url("windows", "x64", "2026.12.09.1")] = () => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(body),
            RequestMessage = new HttpRequestMessage(HttpMethod.Get, "http://downloads.test/plain"),
        };
        Assert.Equal("The download was sent to an address that is not https; nothing was installed.", await RefusedAsync(() => Installer().InstallAsync(Ct)));
        Assert.Empty(AllFiles());
    }

    [Theory]
    [InlineData("sha256", null, "gives no checksum")]
    [InlineData("sha256", "", "gives no checksum")]
    [InlineData("sha256", "abc123", "gives no checksum")]
    [InlineData("sha256", "zz00000000000000000000000000000000000000000000000000000000000000", "gives no checksum")]
    [InlineData("size", null, "gives no size")]
    [InlineData("size", "0", "gives no size")]
    [InlineData("size", "-5", "gives no size")]
    [InlineData("size", "\"12\"", "gives no size")]
    public async Task AnAssetWithoutAChecksumOrSize_IsRefused_BeforeAnythingIsFetched(string field, string? json, string says)
    {
        AgentReleases.Serve(_cloud, "2026.12.09.1", m =>
        {
            var a = AgentReleases.Asset(m, "windows", "x64");
            if (json is null) a.Remove(field);
            else a[field] = field == "sha256" ? json : JsonNode.Parse(json);
        });
        Assert.Contains(says, await RefusedAsync(() => Installer().InstallAsync(Ct)));
        Assert.Equal([FakeAgentCloud.ManifestUrl], _cloud.Requested);
        Assert.Empty(AllFiles());
    }

    [Fact]
    public async Task AnUppercaseChecksum_IsTheSameChecksum()
    {
        AgentReleases.Serve(_cloud, "2026.12.09.1", m =>
        {
            var a = AgentReleases.Asset(m, "windows", "x64");
            a["sha256"] = a["sha256"]!.GetValue<string>().ToUpperInvariant();
        });
        Assert.True((await Installer().InstallAsync(Ct)).Changed);
    }

    [Fact]
    public async Task NoBuildForThisComputer_IsRefused_WithItsOsAndArchitecture()
    {
        AgentReleases.Serve(_cloud, "2026.12.09.1", m =>
        {
            var assets = m["assets"]!.AsArray();
            assets.Remove(AgentReleases.Asset(m, "linux", "arm64"));
        });
        Assert.Equal("Yawble Cloud has no Yawble Agent build for this computer (linux arm64); nothing was installed.",
            await RefusedAsync(() => Installer(Platform("linux", "arm64")).InstallAsync(Ct)));
        // An architecture the release list has no name for (x86, for one).
        Assert.Equal("Yawble Cloud has no Yawble Agent build for this computer (windows unknown); nothing was installed.",
            await RefusedAsync(() => Installer(Platform("windows", null)).InstallAsync(Ct)));
        Assert.Empty(AllFiles());
    }

    [Theory]
    [InlineData("2026.12.09.1", true)]
    [InlineData("2026.12.10", true)]
    [InlineData("2027.1.1.0", true)]
    [InlineData("2026.12.08.1", false)] // the same
    [InlineData("2026.12.8.1", false)]  // the same, without the leading zero
    [InlineData("2026.12.08", false)]   // the same: a missing part is 0
    [InlineData("2026.12.01.9", false)] // older
    public void IsNewer_ComparesTheNumbersPartByPart(string offered, bool newer) =>
        Assert.Equal(newer, YawbleAgentInstaller.IsNewer(offered, "2026.12.08.1"));

    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("unknown", true)]
    [InlineData("2026.12.09.1+dev.abc1234", false)]
    [InlineData("v2026.12.09.1", false)]
    [InlineData("2026.12.09.2-beta", false)]
    public void IsNewer_ReadsTheInstalledVersionsNumbers_AndAnUnknownOneCountsAsOlder(string? installed, bool newer) =>
        Assert.Equal(newer, YawbleAgentInstaller.IsNewer("2026.12.09.1", installed));

    [Fact]
    public async Task Update_ReplacesTheBinary_OnlyWhenTheReleaseListIsNewer()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(WindowsTarget)!);
        File.WriteAllText(WindowsTarget, "old");
        AgentReleases.Serve(_cloud, "2026.12.09.1");

        foreach (var same in new[] { "2026.12.09.1", "2026.12.10.1" })
        {
            Assert.Equal(new YawbleAgentInstallResult(false, same, WindowsTarget), await Installer().UpdateAsync(same, Ct));
            Assert.Equal("old", File.ReadAllText(WindowsTarget));
        }
        // Neither looked at the download.
        Assert.All(_cloud.Requested, u => Assert.Equal(FakeAgentCloud.ManifestUrl, u));

        Assert.Equal(new YawbleAgentInstallResult(true, "2026.12.09.1", WindowsTarget), await Installer().UpdateAsync("2026.12.01.1", Ct));
        Assert.Equal(AgentReleases.Binary("windows", "x64", "2026.12.09.1"), File.ReadAllBytes(WindowsTarget));
        Assert.Equal([WindowsTarget], AllFiles());
    }

    [Fact]
    public async Task Update_OfARunningBinaryOnWindows_RenamesItAsideFirst_AndALaterInstallRemovesIt()
    {
        if (!OperatingSystem.IsWindows()) return; // the open-file rule is Windows'
        Directory.CreateDirectory(Path.GetDirectoryName(WindowsTarget)!);
        File.WriteAllText(WindowsTarget, "running");
        AgentReleases.Serve(_cloud, "2026.12.09.1");

        // Open as a running .exe is: it can be renamed while open, not overwritten in place.
        using (var running = new FileStream(WindowsTarget, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
        {
            Assert.ThrowsAny<IOException>(() => File.WriteAllText(WindowsTarget, "overwritten"));
            Assert.True((await Installer().UpdateAsync("2026.12.01.1", Ct)).Changed);
            Assert.Equal(AgentReleases.Binary("windows", "x64", "2026.12.09.1"), File.ReadAllBytes(WindowsTarget));
            // The renamed binary is removed at once when it can be; nothing but it may be left beside the new one.
            Assert.All(AllFiles().Where(f => f != WindowsTarget), f => Assert.StartsWith(WindowsTarget + ".old-", f, StringComparison.Ordinal));
        }

        // A renamed binary that could not be removed then (still running) is removed by the next install or update.
        var left = WindowsTarget + ".old-0123456789abcdef";
        File.WriteAllText(left, "was running");
        AgentReleases.Serve(_cloud, "2026.12.10.1");
        Assert.True((await Installer().UpdateAsync("2026.12.09.1", Ct)).Changed);
        Assert.Equal([WindowsTarget], AllFiles());
    }

    [Fact]
    public async Task Update_OnMacOsAndLinux_ReplacesTheFileInOneRename()
    {
        var target = Path.Combine(_root, "home", ".local", "bin", "yawble-agent");
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.WriteAllText(target, "old");
        AgentReleases.Serve(_cloud, "2026.12.09.1");
        Assert.True((await Installer(Platform("macos", "arm64")).UpdateAsync("2026.12.01.1", Ct)).Changed);
        Assert.Equal(AgentReleases.Binary("macos", "arm64", "2026.12.09.1"), File.ReadAllBytes(target));
        Assert.Equal([target], AllFiles());
    }

    [Theory]
    [InlineData(500, "{}")]
    [InlineData(404, "")]
    [InlineData(200, "not json")]
    [InlineData(200, "[]")]
    [InlineData(200, """{"assets":[]}""")]
    [InlineData(200, """{"version":"","assets":[]}""")]
    [InlineData(200, """{"version":"latest","assets":[]}""")]
    [InlineData(200, """{"version":2026,"assets":[]}""")]
    [InlineData(200, """{"version":"2026.12.09.1"}""")]
    [InlineData(200, """{"version":"2026.12.09.1","assets":{}}""")]
    public async Task AnUnreadableReleaseList_IsRefused_AndNothingIsFetchedOrWritten(int status, string body)
    {
        _cloud.Answers[FakeAgentCloud.ManifestUrl] = () => new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(body) };
        Assert.Equal("Yawble Cloud's release list for Yawble Agent could not be read; nothing was installed.", await RefusedAsync(() => Installer().InstallAsync(Ct)));
        Assert.Equal("Yawble Cloud's release list for Yawble Agent could not be read; nothing was updated.", await RefusedAsync(() => Installer().UpdateAsync("1.0.0", Ct)));
        Assert.Null(await Installer().LatestVersionAsync(Ct));
        Assert.All(_cloud.Requested, u => Assert.Equal(FakeAgentCloud.ManifestUrl, u));
        Assert.Empty(AllFiles());
    }

    [Fact]
    public async Task AReleaseListLargerThanTheLimit_IsUnreadable()
    {
        var big = "{\"version\":\"2026.12.09.1\",\"assets\":[],\"pad\":\"" + new string('x', YawbleAgentManifest.MaxBytes) + "\"}";
        _cloud.Answers[FakeAgentCloud.ManifestUrl] = () => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new MemoryStream(Encoding.UTF8.GetBytes(big))) };
        Assert.Contains("could not be read", await RefusedAsync(() => Installer().InstallAsync(Ct)));
    }

    [Fact]
    public async Task AFailedDownload_IsRefused_WithItsStatus()
    {
        AgentReleases.Serve(_cloud, "2026.12.09.1");
        _cloud.Answers.Remove(AgentReleases.Url("windows", "x64", "2026.12.09.1"));
        Assert.Equal("The download failed (HTTP 404); nothing was installed.", await RefusedAsync(() => Installer().InstallAsync(Ct)));
        _cloud.Answers[AgentReleases.Url("windows", "x64", "2026.12.09.1")] = () => throw new HttpRequestException("connection reset");
        Assert.Equal("The download failed; nothing was installed.", await RefusedAsync(() => Installer().InstallAsync(Ct)));
        Assert.Empty(AllFiles());
    }

    [Fact]
    public async Task LatestVersion_IsReusedForAFewMinutes()
    {
        var clock = new StepClock(new DateTimeOffset(2026, 12, 8, 10, 0, 0, TimeSpan.Zero));
        var installer = new YawbleAgentInstaller(_cloud, new Uri(FakeAgentCloud.Site), Platform(), _files, clock);
        AgentReleases.Serve(_cloud, "2026.12.09.1");
        Assert.Equal("2026.12.09.1", await installer.LatestVersionAsync(Ct));
        AgentReleases.Serve(_cloud, "2026.12.10.1");
        clock.Advance(TimeSpan.FromMinutes(9));
        Assert.Equal("2026.12.09.1", await installer.LatestVersionAsync(Ct));
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal("2026.12.10.1", await installer.LatestVersionAsync(Ct));
        Assert.Equal(2, _cloud.Requested.Count);
    }

    [Fact]
    public void TheParser_ReadsTheAssumedShape_AndSkipsWhatItCannotUse()
    {
        var m = YawbleAgentManifest.Parse("\uFEFF" + """
            { "version": " 2026.12.09.1 ", "notes": "ignored",
              "assets": [
                "not an object",
                { "os": "windows" },
                { "os": " Windows ", "arch": "X64", "url": " https://a.test/w ", "sha256": "AB", "size": 1.2e3, "extra": true },
                { "os": "linux", "arch": "arm64", "url": 5, "sha256": null, "size": 2.5 },
                { "os": "windows", "arch": "x64", "url": "https://a.test/second" }
              ] }
            """);
        Assert.Equal("2026.12.09.1", m.Version);
        Assert.Equal([new YawbleAgentAsset("windows", "x64", "https://a.test/w", "AB", 1200), new YawbleAgentAsset("linux", "arm64", null, null, null),
            new YawbleAgentAsset("windows", "x64", "https://a.test/second", null, null)], m.Assets);
        Assert.Equal("https://a.test/w", m.For("windows", "x64")!.Url);
        Assert.Null(m.For("macos", "x64"));
        Assert.Null(m.For("windows", null));
    }

    /// <summary>The release list exactly as yawble-agent's first release published it (Go's names, a file, no url).</summary>
    private const string PublishedList = """
        { "version": "2026.12.09.4", "date": "2026-12-09",
          "assets": [
            { "os": "windows", "arch": "amd64", "file": "yawble-agent-2026.12.09.4-windows-amd64.exe",
              "sha256": "7fca8a20c5e7fddb4d315051fc2b3f91d152d67106a5eb6061931d9ef040dc72", "size": 20572480 },
            { "os": "linux", "arch": "amd64", "file": "yawble-agent-2026.12.09.4-linux-amd64",
              "sha256": "9e7939a4be8ea4f0a51f4b71413bfdde0c58b92abb8b5620e2a198d15786ddf7", "size": 19964064 },
            { "os": "darwin", "arch": "arm64", "file": "yawble-agent-2026.12.09.4-darwin-arm64",
              "sha256": "aedaa6fd958143e0f453e153c18fcfd1f7573fd5d934258a7bf6c51e9477e720", "size": 19009456 }
          ] }
        """;

    [Fact]
    public void TheParser_ReadsThePublishedShape_GosNamesAndAFileUnderTheSitesDownloads()
    {
        var m = YawbleAgentManifest.Parse(PublishedList, new Uri("https://cloud.yawble.ai/"));
        Assert.Equal("2026.12.09.4", m.Version);
        Assert.Equal(new YawbleAgentAsset("windows", "x64", "https://cloud.yawble.ai/agent/download/yawble-agent-2026.12.09.4-windows-amd64.exe",
            "7fca8a20c5e7fddb4d315051fc2b3f91d152d67106a5eb6061931d9ef040dc72", 20572480), m.For("windows", "x64"));
        Assert.Equal("https://cloud.yawble.ai/agent/download/yawble-agent-2026.12.09.4-linux-amd64", m.For("linux", "x64")!.Url);
        Assert.Equal("https://cloud.yawble.ai/agent/download/yawble-agent-2026.12.09.4-darwin-arm64", m.For("macos", "arm64")!.Url);
        Assert.Null(m.For("windows", "arm64"));
        // Without a site a file gives no download (the installer then refuses the asset).
        Assert.Null(YawbleAgentManifest.Parse(PublishedList).For("windows", "x64")!.Url);
    }

    [Theory]
    [InlineData("x86_64", "x64")]
    [InlineData("AARCH64", "arm64")]
    [InlineData("Amd64", "x64")]
    public void TheParser_ReadsOtherArchitectureNames_AsTheApps(string given, string read) =>
        Assert.Equal(read, YawbleAgentManifest.Parse($$"""{ "version": "1.2", "assets": [ { "os": "linux", "arch": "{{given}}" } ] }""").Assets.Single().Arch);

    [Theory]
    [InlineData("../evil")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("..")]
    [InlineData("a?b=1")]
    [InlineData("a%2fb")]
    [InlineData("a b")]
    [InlineData("https://elsewhere.test/x")]
    public void TheParser_GivesNoDownload_ForAFileThatIsNotAPlainName(string file)
    {
        var json = new JsonObject { ["version"] = "1.2", ["assets"] = new JsonArray(new JsonObject { ["os"] = "windows", ["arch"] = "amd64", ["file"] = file }) };
        Assert.Null(YawbleAgentManifest.Parse(json.ToJsonString(), new Uri(FakeAgentCloud.Site)).Assets.Single().Url);
    }

    [Fact]
    public void TheParser_KeepsAnAssetsUrl_OverItsFile()
    {
        var m = YawbleAgentManifest.Parse("""{ "version": "1.2", "assets": [ { "os": "windows", "arch": "amd64", "url": "https://a.test/w", "file": "x.exe" } ] }""",
            new Uri(FakeAgentCloud.Site));
        Assert.Equal("https://a.test/w", m.For("windows", "x64")!.Url);
    }

    [Theory]
    [InlineData("windows", "x64", "windows", "amd64", "yawble-agent-2026.12.09.4-windows-amd64.exe")]
    [InlineData("macos", "arm64", "darwin", "arm64", "yawble-agent-2026.12.09.4-darwin-arm64")]
    [InlineData("linux", "x64", "linux", "amd64", "yawble-agent-2026.12.09.4-linux-amd64")]
    public async Task Install_FromThePublishedShape_DownloadsTheFileFromTheSite(string os, string arch, string goOs, string goArch, string file)
    {
        var body = AgentReleases.Binary(os, arch, "2026.12.09.4");
        var download = FakeAgentCloud.Site + YawbleAgentManifest.DownloadPath + file;
        _cloud.Bytes(download, body);
        var list = new JsonObject
        {
            ["version"] = "2026.12.09.4", ["date"] = "2026-12-09",
            ["assets"] = new JsonArray(new JsonObject { ["os"] = goOs, ["arch"] = goArch, ["file"] = file, ["sha256"] = AgentReleases.Hex(body), ["size"] = body.Length }),
        };
        _cloud.Json(FakeAgentCloud.ManifestUrl, list.ToJsonString());

        var done = await Installer(Platform(os, arch)).InstallAsync(Ct);

        var expected = os == "windows" ? WindowsTarget : Path.Combine(_root, "home", ".local", "bin", "yawble-agent");
        Assert.Equal(new YawbleAgentInstallResult(true, "2026.12.09.4", expected), done);
        Assert.Equal(body, File.ReadAllBytes(expected));
        Assert.Equal([FakeAgentCloud.ManifestUrl, download], _cloud.Requested);
    }
}
