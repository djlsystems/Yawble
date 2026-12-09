using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace Yawble.Core.Agents;

/// <summary>
/// Installs and updates yawble-agent from Yawble Cloud's release list (<see cref="YawbleAgentManifest"/>), in the core,
/// with no terminal: the release list names a download for this computer's OS and architecture; it must be https, with
/// a SHA-256 and a size. The download goes to a temporary file in the target folder and is moved into place only when
/// its size and SHA-256 match; otherwise the temporary file is deleted and nothing is replaced. The place is the layout
/// <see cref="YawbleAgentDetector"/> finds: Windows %LOCALAPPDATA%\Programs\yawble-agent\yawble-agent.exe, macOS and
/// Linux ~/.local/bin/yawble-agent (mode 755; macOS: the quarantine attribute dropped). An update replaces the binary
/// only when the release list's version is newer than the installed one. On Windows the binary there (it may be
/// running) is renamed aside first and removed when it can be.
/// </summary>
public sealed partial class YawbleAgentInstaller
{
    /// <summary>Yawble Cloud's site, where the release list is read from.</summary>
    public const string DefaultBaseUrl = "https://cloud.yawble.ai/";

    /// <summary>The release list's path on the site.</summary>
    public const string ManifestPath = "api/agent/releases/latest";

    /// <summary>The most a download may take before it is given up.</summary>
    public static readonly TimeSpan DownloadTimeout = TimeSpan.FromMinutes(10);

    /// <summary>The most reading the release list may take.</summary>
    public static readonly TimeSpan ManifestTimeout = TimeSpan.FromSeconds(30);

    /// <summary>How long a release list read for a version check is reused (an install or update always reads it again).</summary>
    public static readonly TimeSpan LatestCacheFor = TimeSpan.FromMinutes(10);

    private readonly HttpClient _http;
    private readonly Uri _site;
    private readonly Uri _manifestUrl;
    private readonly YawbleAgentPlatform _platform;
    private readonly IYawbleAgentFiles _files;
    private readonly TimeProvider _clock;
    private readonly SemaphoreSlim _one = new(1, 1);
    private (string Version, DateTimeOffset At)? _latest;

    /// <param name="handler">The HTTP stack (a test's fake Yawble Cloud); null: the app's own.</param>
    /// <param name="baseUrl">The site (default <see cref="DefaultBaseUrl"/>).</param>
    /// <param name="platform">This computer's OS, architecture and folders (a test's own); null: this computer's.</param>
    /// <param name="files">Marks the file executable and drops macOS's quarantine (a test's recorder); null: the real ones.</param>
    public YawbleAgentInstaller(HttpMessageHandler? handler = null, Uri? baseUrl = null, YawbleAgentPlatform? platform = null,
        IYawbleAgentFiles? files = null, TimeProvider? clock = null)
    {
        _http = handler is null
            ? new HttpClient { Timeout = Timeout.InfiniteTimeSpan }
            : new HttpClient(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("Yawble-AgentInstaller/1");
        _site = baseUrl ?? new Uri(DefaultBaseUrl);
        _manifestUrl = new Uri(_site, ManifestPath);
        _platform = platform ?? YawbleAgentPlatform.Current();
        _files = files ?? new YawbleAgentFiles();
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>Where the app installs yawble-agent on this computer.</summary>
    public string TargetPath => _platform.TargetPath;

    /// <summary>The release list as Yawble Cloud gives it now; <see cref="YawbleAgentInstallException"/> when it cannot be read.</summary>
    public async Task<YawbleAgentManifest> ReadManifestAsync(string nothingDone, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(ManifestTimeout);
        try
        {
            using var response = await _http.GetAsync(_manifestUrl, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            if (!response.IsSuccessStatusCode) throw new FormatException($"HTTP {(int)response.StatusCode}");
            if (response.Content.Headers.ContentLength > YawbleAgentManifest.MaxBytes) throw new FormatException("too large");
            await using var body = await response.Content.ReadAsStreamAsync(cts.Token);
            using var buffer = new MemoryStream();
            var chunk = new byte[81920];
            int n;
            while ((n = await body.ReadAsync(chunk, cts.Token)) > 0)
            {
                if (buffer.Length + n > YawbleAgentManifest.MaxBytes) throw new FormatException("too large");
                buffer.Write(chunk, 0, n);
            }
            var manifest = YawbleAgentManifest.Parse(System.Text.Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length), _site);
            _latest = (manifest.Version, _clock.GetUtcNow());
            return manifest;
        }
        catch (Exception e) when (e is FormatException or HttpRequestException or IOException
            || e is OperationCanceledException && !ct.IsCancellationRequested)
        {
            Logs.Diag.Debug("agents", $"yawble-agent's release list could not be read: {e.GetType().Name}: {e.Message}");
            throw new YawbleAgentInstallException($"Yawble Cloud's release list for Yawble Agent could not be read; {nothingDone}.");
        }
    }

    /// <summary>The newest version Yawble Cloud offers, reused for <see cref="LatestCacheFor"/>; null when the release list cannot be read.</summary>
    public async Task<string?> LatestVersionAsync(CancellationToken ct)
    {
        if (_latest is { } l && _clock.GetUtcNow() - l.At < LatestCacheFor) return l.Version;
        try { return (await ReadManifestAsync("nothing was read", ct)).Version; }
        catch (YawbleAgentInstallException) { return null; }
    }

    /// <summary>Installs the release list's build at <see cref="TargetPath"/>.</summary>
    public async Task<YawbleAgentInstallResult> InstallAsync(CancellationToken ct)
    {
        await _one.WaitAsync(ct);
        try
        {
            const string nothing = "nothing was installed";
            var manifest = await ReadManifestAsync(nothing, ct);
            await PlaceAsync(manifest, nothing, ct);
            return new YawbleAgentInstallResult(true, manifest.Version, TargetPath);
        }
        finally { _one.Release(); }
    }

    /// <summary>
    /// Replaces the binary at <see cref="TargetPath"/> with the release list's build when that is newer than
    /// <paramref name="installedVersion"/> (an unknown installed version counts as older); otherwise changes nothing.
    /// </summary>
    public async Task<YawbleAgentInstallResult> UpdateAsync(string? installedVersion, CancellationToken ct)
    {
        await _one.WaitAsync(ct);
        try
        {
            const string nothing = "nothing was updated";
            var manifest = await ReadManifestAsync(nothing, ct);
            if (!IsNewer(manifest.Version, installedVersion))
                return new YawbleAgentInstallResult(false, installedVersion ?? manifest.Version, TargetPath);
            await PlaceAsync(manifest, nothing, ct);
            return new YawbleAgentInstallResult(true, manifest.Version, TargetPath);
        }
        finally { _one.Release(); }
    }

    /// <summary>
    /// Whether <paramref name="offered"/> is newer than <paramref name="installed"/>: their numbers (the first run of
    /// digits and dots, so "yawble-agent 2026.12.09.1+dev.abc" reads 2026.12.09.1) compared part by part, a missing part
    /// as 0. An installed version with no numbers counts as older; an offered one with none is never newer.
    /// </summary>
    public static bool IsNewer(string offered, string? installed)
    {
        var o = Numbers(offered);
        if (o is null) return false;
        var i = Numbers(installed);
        if (i is null) return true;
        for (var k = 0; k < Math.Max(o.Length, i.Length); k++)
        {
            var a = k < o.Length ? o[k] : 0;
            var b = k < i.Length ? i[k] : 0;
            if (a != b) return a > b;
        }
        return false;
    }

    private static long[]? Numbers(string? version)
    {
        var m = version is null ? null : NumberRun().Match(version);
        if (m is not { Success: true }) return null;
        var parts = m.Value.Split('.');
        var result = new long[parts.Length];
        for (var k = 0; k < parts.Length; k++)
            if (!long.TryParse(parts[k], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out result[k])) return null;
        return result;
    }

    [GeneratedRegex(@"[0-9]+(?:\.[0-9]+)+")]
    private static partial Regex NumberRun();

    [GeneratedRegex("^[0-9a-fA-F]{64}$")]
    private static partial Regex Sha256Hex();

    /// <summary>Checks the asset, downloads it beside the target, checks it, and moves it into place.</summary>
    private async Task PlaceAsync(YawbleAgentManifest manifest, string nothing, CancellationToken ct)
    {
        var asset = manifest.For(_platform.Os, _platform.Arch)
            ?? throw new YawbleAgentInstallException($"Yawble Cloud has no Yawble Agent build for this computer ({_platform.Os} {_platform.Arch ?? "unknown"}); {nothing}.");
        if (asset.Url is null || !Uri.TryCreate(asset.Url, UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps)
            throw new YawbleAgentInstallException($"Yawble Cloud's release list gives a download address that is not https; {nothing}.");
        if (asset.Sha256 is null || !Sha256Hex().IsMatch(asset.Sha256))
            throw new YawbleAgentInstallException($"Yawble Cloud's release list gives no checksum for the download; {nothing}.");
        if (asset.Size is not > 0)
            throw new YawbleAgentInstallException($"Yawble Cloud's release list gives no size for the download; {nothing}.");
        var size = asset.Size.Value;
        var expected = Convert.FromHexString(asset.Sha256);

        var target = TargetPath;
        var folder = Path.GetDirectoryName(target)!;
        try { Directory.CreateDirectory(folder); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new YawbleAgentInstallException($"The folder {folder} could not be made ({e.Message}); {nothing}.");
        }
        RemoveAsideCopies(target);
        var temp = Path.Combine(folder, $".yawble-agent-{Guid.NewGuid():N}.download");
        var placed = false;
        try
        {
            await DownloadAsync(url, temp, size, expected, nothing, ct);
            if (_platform.Os != YawbleAgentPlatform.Windows)
            {
                _files.MakeExecutable(temp);
                if (_platform.Os == YawbleAgentPlatform.MacOs) _files.DropQuarantine(temp);
            }
            MoveIntoPlace(temp, target, nothing);
            placed = true;
        }
        finally
        {
            if (!placed) TryDelete(temp);
        }
    }

    private async Task DownloadAsync(Uri url, string temp, long size, byte[] expected, string nothing, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(DownloadTimeout);
        try
        {
            using var response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            if (!response.IsSuccessStatusCode)
                throw new YawbleAgentInstallException($"The download failed (HTTP {(int)response.StatusCode}); {nothing}.");
            // A redirect may only lead to another https address.
            if (response.RequestMessage?.RequestUri is { } final && final.Scheme != Uri.UriSchemeHttps)
                throw new YawbleAgentInstallException($"The download was sent to an address that is not https; {nothing}.");
            if (response.Content.Headers.ContentLength is { } length && length != size)
                throw new YawbleAgentInstallException($"The download was not the size Yawble Cloud's release list gives; {nothing}.");
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long total = 0;
            await using (var body = await response.Content.ReadAsStreamAsync(cts.Token))
            await using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                var chunk = new byte[81920];
                int n;
                while ((n = await body.ReadAsync(chunk, cts.Token)) > 0)
                {
                    total += n;
                    if (total > size)
                        throw new YawbleAgentInstallException($"The download was not the size Yawble Cloud's release list gives; {nothing}.");
                    hash.AppendData(chunk, 0, n);
                    await file.WriteAsync(chunk.AsMemory(0, n), cts.Token);
                }
                await file.FlushAsync(cts.Token);
            }
            if (total != size)
                throw new YawbleAgentInstallException($"The download was not the size Yawble Cloud's release list gives; {nothing}.");
            if (!CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(), expected))
                throw new YawbleAgentInstallException($"The download did not match its checksum; {nothing}.");
        }
        catch (Exception e) when (e is HttpRequestException or IOException or UnauthorizedAccessException
            || e is OperationCanceledException && !ct.IsCancellationRequested)
        {
            Logs.Diag.Debug("agents", $"yawble-agent's download failed: {e.GetType().Name}: {e.Message}");
            throw new YawbleAgentInstallException($"The download failed; {nothing}.");
        }
    }

    /// <summary>
    /// The checked download replaces the target in one rename. On Windows the binary there is renamed aside first (a
    /// running .exe can be renamed but not replaced) and put back if the rename fails.
    /// </summary>
    private void MoveIntoPlace(string temp, string target, string nothing)
    {
        try
        {
            if (_platform.Os == YawbleAgentPlatform.Windows && File.Exists(target))
            {
                var aside = $"{target}.old-{Guid.NewGuid():N}";
                File.Move(target, aside);
                try { File.Move(temp, target); }
                catch
                {
                    try { File.Move(aside, target); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                    throw;
                }
                TryDelete(aside);
                return;
            }
            File.Move(temp, target, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new YawbleAgentInstallException($"The new Yawble Agent could not be put at {target} ({e.Message}); {nothing}.");
        }
    }

    /// <summary>Earlier binaries renamed aside (still running then): removed when they no longer are.</summary>
    private static void RemoveAsideCopies(string target)
    {
        var folder = Path.GetDirectoryName(target)!;
        try
        {
            foreach (var old in Directory.EnumerateFiles(folder, Path.GetFileName(target) + ".old-*")) TryDelete(old);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}

/// <summary>What an install or update did: whether the binary changed, the version now there and where.</summary>
public sealed record YawbleAgentInstallResult(bool Changed, string Version, string Path);

/// <summary>An install or update refused or failed; the message is one plain sentence for the person.</summary>
public sealed class YawbleAgentInstallException(string message) : Exception(message);

/// <summary>This computer as the installer sees it: the release list's OS and architecture names, and the folders it installs under.</summary>
public sealed record YawbleAgentPlatform(string Os, string? Arch, string Home, string? LocalAppData)
{
    public const string Windows = "windows";
    public const string MacOs = "macos";
    public const string Linux = "linux";

    public static YawbleAgentPlatform Current() => new(
        OperatingSystem.IsWindows() ? Windows : OperatingSystem.IsMacOS() ? MacOs : Linux,
        RuntimeInformation.OSArchitecture switch { Architecture.X64 => "x64", Architecture.Arm64 => "arm64", _ => null },
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));

    /// <summary>Where the app installs yawble-agent: the layout <see cref="YawbleAgentDetector"/> looks in first.</summary>
    public string TargetPath => Os == Windows
        ? Path.Combine(string.IsNullOrEmpty(LocalAppData) ? Path.Combine(Home, "AppData", "Local") : LocalAppData, "Programs", "yawble-agent", "yawble-agent.exe")
        : Path.Combine(Home, ".local", "bin", "yawble-agent");
}

/// <summary>The file changes a downloaded binary needs on macOS and Linux. A recorder in tests.</summary>
public interface IYawbleAgentFiles
{
    /// <summary>Mode 755.</summary>
    void MakeExecutable(string path);

    /// <summary>Drops macOS's com.apple.quarantine attribute (none is fine).</summary>
    void DropQuarantine(string path);
}

/// <summary>The real ones: chmod 755 off Windows, removexattr on macOS.</summary>
public sealed partial class YawbleAgentFiles : IYawbleAgentFiles
{
    public void MakeExecutable(string path)
    {
        if (OperatingSystem.IsWindows()) return;
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
    }

    public void DropQuarantine(string path)
    {
        if (!OperatingSystem.IsMacOS()) return;
        // Fails with ENOATTR when the file has no quarantine attribute, which is what is wanted.
        _ = RemoveXattr(path, "com.apple.quarantine", 0);
    }

    [LibraryImport("libc", EntryPoint = "removexattr", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int RemoveXattr(string path, string name, int options);
}
