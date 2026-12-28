using System.Globalization;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Yawble.Core.Storage;

namespace Yawble.Core.Updates;

/// <summary>A file of a release: its name, where it downloads from, its size.</summary>
public sealed record ReleaseAsset(string Name, string Url, long Size);

/// <summary>A published release: its version (yyyy.mm.dd.N), tag, page, and files.</summary>
public sealed record ReleaseInfo(string Version, string Tag, string PageUrl, IReadOnlyList<ReleaseAsset> Assets);

/// <summary>Where releases come from. Tests pass a fake: no test reaches the network.</summary>
public interface IReleaseFeed
{
    /// <summary>The newest published release (never a draft or a prerelease), or null when there is none.</summary>
    Task<ReleaseInfo?> LatestAsync(CancellationToken ct);

    Task<string> ReadTextAsync(string url, CancellationToken ct);

    /// <summary>Downloads to <paramref name="file"/>, reporting the bytes so far.</summary>
    Task DownloadAsync(string url, string file, Action<long>? progress, CancellationToken ct);
}

/// <summary>Whether a downloaded installer may run. Tests pass a fake.</summary>
public interface IInstallerCheck
{
    /// <summary>Null when the file may run (a valid signature by the app's publisher, or on Linux a sound tarball); otherwise why not.</summary>
    string? Problem(string file);

    /// <summary>Whether it checks the publisher's signature (Windows, macOS), or only what the file holds (Linux: no signature).</summary>
    bool ChecksPublisher => true;

    /// <summary>
    /// What else the shell needs to install the file just checked, added to updates.installer beside its path (macOS: the
    /// staged bundle, the app it replaces and the helper, <see cref="MacBundleCheck"/>); null when the path is enough.
    /// </summary>
    JsonObject? InstallPlan() => null;
}

/// <summary>The release versions (yyyy.mm.dd.N) and how a build's version compares with them.</summary>
public static class ReleaseVersion
{
    /// <summary>A release version, or a build's (its release part: "2026.11.12.1+dev.abc" is 2026.11.12.1; "0.0.0+dev..." is 0).</summary>
    public static Version? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var core = text.Trim().TrimStart('v').Split('+')[0];
        var parts = core.Split('.');
        if (parts.Length is < 3 or > 4 || !parts.All(p => int.TryParse(p, NumberStyles.None, CultureInfo.InvariantCulture, out _))) return null;
        var n = parts.Select(p => int.Parse(p, CultureInfo.InvariantCulture)).ToArray();
        return n.Length == 4 ? new Version(n[0], n[1], n[2], n[3]) : new Version(n[0], n[1], n[2]);
    }

    /// <summary>Whether <paramref name="latest"/> is a newer release than the build <paramref name="current"/>.</summary>
    public static bool IsNewer(string latest, string current)
    {
        var l = Parse(latest);
        var c = Parse(current) ?? new Version(0, 0, 0);
        return l is not null && l > c;
    }
}

/// <summary>
/// Updates to the app itself: GitHub Releases is checked about a minute after start and then every few hours (when
/// automatic checks are on, as they are by default) or when the person asks; while the newest release has no files for
/// this computer yet, every few minutes. A newer release's installer for this computer is downloaded to
/// &lt;data&gt;/updates/, then verified: its SHA-256 must match the release's SHA256SUMS, and it must carry a valid
/// signature by the publisher. Only then is it ready, and only the window installs it (the shell quits and runs it).
/// On Linux (os "linux") the file is the release's tarball, listed in SHA256SUMS-linux, and it has no signature: its
/// SHA-256 and its layout (<see cref="LinuxTarballCheck"/>) are checked, and the shell's apply-update.sh installs it over
/// an install.sh install. On macOS (os "mac") the file is the release's Yawble-&lt;version&gt;-mac-&lt;arch&gt;.zip, listed in
/// SHA256SUMS-mac (signed like SHA256SUMS-linux), unpacked to a private staging folder and verified there
/// (<see cref="MacBundleCheck"/>: codesign, Gatekeeper and the running app's Team ID) before anything changes; the shell
/// swaps the staged bundle in with its helper. Where the app cannot replace itself (canInstall false) the release's page
/// is offered, and installProblem (in the status) says why.
/// With publisher keys (sumsKeys, <see cref="ReleaseSignature"/>) the checksum file itself must carry the publisher's
/// signature, in the release's file of the same name ending in .sig, before anything is downloaded.
/// </summary>
public sealed class UpdateService(
    string dataDir, string connectionString, string currentVersion, IReleaseFeed feed, IInstallerCheck check,
    bool canInstall, string arch, TimeProvider? clock = null, Action<string>? log = null, Func<bool>? managed = null, string os = "win",
    IReadOnlyList<string>? sumsKeys = null, string? installProblem = null)
{
    private readonly IReadOnlyList<string> _sumsKeys = sumsKeys ?? [];

    /// <summary>Whether the release's checksum file must be signed by the publisher (publisher keys are given).</summary>
    public bool ChecksSumsSignature => _sumsKeys.Count > 0;

    public const string ManagedMessage = "updates to this app are managed by your organization";

    /// <summary>Set to 1 by the shell when it is not packaged (a development run); a packaged shell never passes it on.</summary>
    public const string DevRunVariable = "YAWBLE_DEV_RUN";

    /// <summary>Why a development run installs no release (its installProblem).</summary>
    public const string DevRunProblem = "this is a development run, started from its source, and it is updated by building the source again";

    /// <summary>Whether <see cref="DevRunVariable"/>'s value marks a development run.</summary>
    public static bool IsDevRun(string? value) => value == "1";

    /// <summary>Whether the organization manages updates (<see cref="UpdatePolicy"/>): then the app checks nothing.</summary>
    public bool Managed => managed?.Invoke() ?? false;

    public const string AutoSetting = "updates.auto";
    public const string ReleasesUrl = "https://github.com/djlsystems/Yawble/releases";
    public static readonly TimeSpan Every = TimeSpan.FromHours(6);

    /// <summary>How often the automatic check looks again while a release has no files for this computer yet (each system's files are uploaded in their own time).</summary>
    public static readonly TimeSpan RetryEvery = TimeSpan.FromMinutes(10);

    /// <summary>How long a release's missing files are expected to come; after that it is an error like any other.</summary>
    public static readonly TimeSpan WaitForFiles = TimeSpan.FromHours(6);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Lock _lock = new();
    private readonly SemaphoreSlim _work = new(1, 1);

    private string _state = "idle"; // idle, checking, upToDate, available, downloading, ready, error
    private ReleaseInfo? _latest;
    private string? _error;
    private string? _checkedAt;
    private long _downloaded;
    private long _size;
    private string? _installer;
    private string? _missingVersion;       // the newest release, while it lacks files for this computer
    private DateTimeOffset _missingSince;  // when that was first seen
    private bool _missingShown;            // the state shown is that one

    public string Folder => Path.Combine(dataDir, "updates");

    private bool Linux => os == "linux";

    private bool Mac => os == "mac";

    public string InstallerName(string version) =>
        Linux ? $"yawble-{version}-linux-{arch}.tar.gz" : Mac ? $"Yawble-{version}-mac-{arch}.zip" : $"Yawble-Setup-{version}-{arch}.exe";

    /// <summary>The release's checksum file for this computer's installer: Windows, Linux and macOS each have their own.</summary>
    public string SumsName => Linux ? "SHA256SUMS-linux" : Mac ? "SHA256SUMS-mac" : "SHA256SUMS";

    private string OldPattern => Linux ? "yawble-*-linux-*" : Mac ? "Yawble-*-mac-*" : "Yawble-Setup-*";

    /// <summary>The refusal where updates come from the release page, with why when it is known.</summary>
    private string ReleasePageOnly => installProblem is null
        ? $"updates are installed from the release page on this computer: {ReleasesUrl}"
        : $"{installProblem}; updates are installed from the release page: {ReleasesUrl}";

    public JsonObject Status()
    {
        lock (_lock)
        {
            return new JsonObject
            {
                ["current"] = currentVersion,
                ["state"] = _state,
                ["latest"] = _latest?.Version,
                ["available"] = _latest is not null && ReleaseVersion.IsNewer(_latest.Version, currentVersion),
                ["notesUrl"] = _latest?.PageUrl ?? ReleasesUrl,
                ["canInstall"] = canInstall,
                ["installProblem"] = canInstall ? null : installProblem,
                ["checksPublisher"] = check.ChecksPublisher || ChecksSumsSignature,
                ["auto"] = Auto(),
                ["managed"] = Managed,
                ["checkedAt"] = _checkedAt,
                ["error"] = _error,
                ["waitingForFiles"] = _missingShown && FilesExpected(),
                ["downloaded"] = _downloaded,
                ["size"] = _size,
            };
        }
    }

    private void Set(string state, string? error = null)
    {
        lock (_lock) { _state = state; _error = error; _missingShown = false; }
    }

    /// <summary>The release has no (or not all) files for this computer: an error that is waited out for <see cref="WaitForFiles"/>.</summary>
    private void SetMissing(string version, string why)
    {
        lock (_lock)
        {
            if (_missingVersion != version) { _missingVersion = version; _missingSince = _clock.GetUtcNow(); }
            _state = "error";
            _error = why;
            _missingShown = true;
        }
    }

    private void NothingMissing() { lock (_lock) _missingVersion = null; }

    /// <summary>Whether the newest release lacked files for this computer when it was last read, not longer ago than they are waited for.</summary>
    private bool FilesExpected() { lock (_lock) return _missingVersion is not null && _clock.GetUtcNow() - _missingSince < WaitForFiles; }

    // ------------------------------------------------------------------ the setting

    public bool Auto()
    {
        using var c = Storage.Db.Open(connectionString);
        return c.Scalar("SELECT value FROM app_meta WHERE key = @k;", ("@k", AutoSetting)) is not string v || v != "false";
    }

    public void SetAuto(bool on)
    {
        using var c = Storage.Db.Open(connectionString);
        c.Exec("INSERT INTO app_meta (key, value) VALUES (@k, @v) ON CONFLICT(key) DO UPDATE SET value = @v;", ("@k", AutoSetting), ("@v", on ? "true" : "false"));
    }

    // ------------------------------------------------------------------ check, download

    /// <summary>Asks for the newest release; with <paramref name="download"/>, a newer one is downloaded and verified too.</summary>
    public async Task<JsonObject> CheckAsync(bool download, CancellationToken ct)
    {
        if (Managed) { Set("managed"); return Status(); }
        if (!await _work.WaitAsync(0, ct).ConfigureAwait(false)) return Status(); // a check or download is under way
        try
        {
            // Looking again for missing files keeps what is shown, so the line about it does not blink every few minutes.
            if (!FilesExpected()) Set("checking");
            ReleaseInfo? latest;
            try { latest = await feed.LatestAsync(ct).ConfigureAwait(false); }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
            {
                Set("error", $"could not reach GitHub Releases: {e.Message}");
                return Status();
            }
            lock (_lock)
            {
                _latest = latest;
                _checkedAt = _clock.GetUtcNow().ToString("O", CultureInfo.InvariantCulture);
            }
            if (latest is null || !ReleaseVersion.IsNewer(latest.Version, currentVersion)) { NothingMissing(); Set("upToDate"); return Status(); }
            // Where this copy cannot install (a development run, say) an installer left from before is not "ready" either.
            if (canInstall && Ready(latest.Version)) { NothingMissing(); Set("ready"); return Status(); }
            // macOS: a release without this Mac's zip, SHA256SUMS-mac or its signature is not offered for install.
            if (Mac && canInstall && MissingFiles(latest) is { } missing) { SetMissing(latest.Version, missing); return Status(); }
            Set("available");
            if (download && canInstall) await DownloadLockedAsync(latest, ct).ConfigureAwait(false);
            return Status();
        }
        finally
        {
            _work.Release();
        }
    }

    /// <summary>Downloads and verifies the newest release's installer (after a check found it).</summary>
    public async Task<JsonObject> DownloadAsync(CancellationToken ct)
    {
        if (Managed) throw new InvalidOperationException(ManagedMessage);
        if (!canInstall) throw new InvalidOperationException(ReleasePageOnly);
        ReleaseInfo? latest;
        lock (_lock) latest = _latest;
        // A release read before this computer's files were uploaded is read again: they may be there now.
        if (latest is null || !ReleaseVersion.IsNewer(latest.Version, currentVersion) || MissingFiles(latest) is not null)
            return await CheckAsync(download: true, ct).ConfigureAwait(false);
        if (!await _work.WaitAsync(0, ct).ConfigureAwait(false)) return Status();
        try
        {
            if (!Ready(latest.Version)) await DownloadLockedAsync(latest, ct).ConfigureAwait(false);
            else Set("ready");
            return Status();
        }
        finally
        {
            _work.Release();
        }
    }

    private async Task DownloadLockedAsync(ReleaseInfo release, CancellationToken ct)
    {
        var name = InstallerName(release.Version);
        if (MissingFiles(release) is { } missing) { SetMissing(release.Version, missing); return; }
        NothingMissing();
        var asset = release.Assets.First(a => a.Name == name);
        var sums = release.Assets.First(a => a.Name == SumsName);
        var signature = release.Assets.FirstOrDefault(a => a.Name == SumsName + ReleaseSignature.Suffix);
        if (!FromThisRepository(asset.Url) || !FromThisRepository(sums.Url) || (ChecksSumsSignature && !FromThisRepository(signature!.Url)))
        {
            Set("error", "the release's files are not on this app's GitHub Releases");
            return;
        }
        Directory.CreateDirectory(Folder);
        var file = Path.Combine(Folder, name);
        var part = file + ".part";
        lock (_lock) { _downloaded = 0; _size = asset.Size; _state = "downloading"; _error = null; _missingShown = false; }
        try
        {
            var sumsText = await feed.ReadTextAsync(sums.Url, ct).ConfigureAwait(false);
            if (ChecksSumsSignature && !ReleaseSignature.Valid(sumsText, await feed.ReadTextAsync(signature!.Url, ct).ConfigureAwait(false), _sumsKeys))
            {
                Set("error", $"{SumsName} is not signed by the publisher; nothing was downloaded");
                return;
            }
            var expected = ExpectedHash(sumsText, name);
            if (expected is null) { Set("error", $"{SumsName} does not list {name}"); return; }
            File.Delete(part);
            await feed.DownloadAsync(asset.Url, part, n => { lock (_lock) _downloaded = n; }, ct).ConfigureAwait(false);
            if (!string.Equals(Hash(part), expected, StringComparison.OrdinalIgnoreCase))
            {
                File.Delete(part);
                Set("error", $"{name} did not match its SHA-256 in {SumsName}; it was deleted");
                return;
            }
            if (check.Problem(part) is { } problem)
            {
                File.Delete(part);
                Set("error", check.ChecksPublisher
                    ? $"{name} is not signed by the publisher ({problem}); it was deleted"
                    : $"{name} is not a sound Yawble tarball ({problem}); it was deleted");
                return;
            }
            File.Move(part, file, overwrite: true);
            File.WriteAllText(file + ".sha256", expected);
            foreach (var old in Directory.GetFiles(Folder, OldPattern).Where(f => !f.StartsWith(file, StringComparison.OrdinalIgnoreCase)))
                TryDelete(old);
            lock (_lock) _installer = file;
            Set("ready");
            log?.Invoke($"Update: {name} downloaded and verified");
        }
        catch (Exception e) when (e is HttpRequestException or IOException or TaskCanceledException or UnauthorizedAccessException)
        {
            TryDelete(part);
            Set("error", $"the download did not finish: {e.Message}");
        }
    }

    /// <summary>Why <paramref name="release"/> cannot be installed here for want of a file (this computer's installer, its checksum file, the signature), or null.</summary>
    private string? MissingFiles(ReleaseInfo release)
    {
        var name = InstallerName(release.Version);
        if (!release.Assets.Any(a => a.Name == name) || !release.Assets.Any(a => a.Name == SumsName))
            return $"release {release.Version} has no {name} with a {SumsName} for this computer";
        if (ChecksSumsSignature && !release.Assets.Any(a => a.Name == SumsName + ReleaseSignature.Suffix))
            return $"release {release.Version} has no {SumsName + ReleaseSignature.Suffix}: its {SumsName} is not signed by the publisher";
        return null;
    }

    /// <summary>Whether the installer for <paramref name="version"/> is already downloaded and still verifies.</summary>
    private bool Ready(string version)
    {
        var file = Path.Combine(Folder, InstallerName(version));
        if (!File.Exists(file) || !File.Exists(file + ".sha256")) return false;
        if (!string.Equals(Hash(file), File.ReadAllText(file + ".sha256").Trim(), StringComparison.OrdinalIgnoreCase) || check.Problem(file) is not null) return false;
        lock (_lock) _installer = file;
        return true;
    }

    /// <summary>
    /// The installer to run, verified again now (hash and signature): the window quits and runs it. Throws when no newer
    /// release is ready.
    /// </summary>
    public string InstallerToRun()
    {
        ReleaseInfo? latest;
        lock (_lock) latest = _latest;
        if (Managed) throw new InvalidOperationException(ManagedMessage);
        if (!canInstall) throw new InvalidOperationException(ReleasePageOnly);
        if (latest is null || !ReleaseVersion.IsNewer(latest.Version, currentVersion) || !Ready(latest.Version))
            throw new InvalidOperationException("no update is downloaded and verified yet");
        lock (_lock) return _installer!;
    }

    /// <summary>
    /// updates.installer: the installer to run (<see cref="InstallerToRun"/>, verified again now) as path, and on macOS
    /// what that check staged for the shell: staged (the verified Yawble.app), target (the running app it replaces) and
    /// helper (the staged bundle's apply-update-mac.sh).
    /// </summary>
    public JsonObject Installer()
    {
        var result = new JsonObject { ["path"] = InstallerToRun() };
        if (check.InstallPlan() is { } plan)
            foreach (var (key, value) in plan.ToList()) { plan.Remove(key); result[key] = value; }
        return result;
    }

    /// <summary>
    /// When automatic checks are on: a minute after start, then every <see cref="Every"/>, check and download; every
    /// <see cref="RetryEvery"/> while the newest release has no files for this computer yet.
    /// </summary>
    public async Task RunAsync(CancellationToken ct)
    {
        try { await Task.Delay(TimeSpan.FromMinutes(1), _clock, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { return; }
        DateTimeOffset? last = null;
        while (!ct.IsCancellationRequested)
        {
            var now = _clock.GetUtcNow();
            var due = last is null || now - last >= Every || FilesExpected();
            if (due) last = now;
            if (due && Auto() && !Managed)
            {
                try { await CheckAsync(download: true, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
                catch (Exception e) when (e is SqliteException or IOException) { log?.Invoke($"Update: the check failed: {e.Message}"); }
            }
            try { await Task.Delay(RetryEvery, _clock, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
        }
    }

    // ------------------------------------------------------------------ helpers

    public static bool FromThisRepository(string url) =>
        url.StartsWith(ReleasesUrl + "/download/", StringComparison.Ordinal);

    /// <summary>The SHA-256 SHA256SUMS gives a file ("&lt;hex&gt;  &lt;name&gt;" lines), or null.</summary>
    public static string? ExpectedHash(string sums, string name)
    {
        foreach (var line in sums.Replace("\r\n", "\n").Split('\n'))
        {
            var parts = line.Trim().Split((char[])[' ', '\t'], 2, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 2 && parts[1].TrimStart('*').Trim() == name && parts[0].Length == 64) return parts[0];
        }
        return null;
    }

    private static string Hash(string file)
    {
        using var s = File.OpenRead(file);
        return Convert.ToHexString(SHA256.HashData(s)).ToLowerInvariant();
    }

    private static void TryDelete(string file)
    {
        try { File.Delete(file); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}

/// <summary>
/// The organization's update policy (Group Policy, Intune or any tool that writes the registry): the DWORD
/// HKLM\SOFTWARE\Policies\DJL Systems\Yawble\UpdateChecks = 0 turns the app's own update checks off, because IT
/// deploys new versions itself. Any other value, or none, leaves them to the person (Settings > General > Updates).
/// </summary>
public static class UpdatePolicy
{
    public const string Key = @"SOFTWARE\Policies\DJL Systems\Yawble";
    public const string Value = "UpdateChecks";

    public static bool Managed()
    {
        if (!OperatingSystem.IsWindows()) return false;
        using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(Key);
        return key?.GetValue(Value) is int v && v == 0;
    }
}

/// <summary>GitHub Releases of the app's repository, over HTTPS.</summary>
public sealed class GitHubReleaseFeed(HttpClient http) : IReleaseFeed
{
    public const string LatestApi = "https://api.github.com/repos/djlsystems/Yawble/releases/latest";

    public async Task<ReleaseInfo?> LatestAsync(CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, LatestApi);
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        var json = await response.Content.ReadFromJsonAsync<JsonObject>(ct).ConfigureAwait(false);
        var tag = json?["tag_name"]?.GetValue<string>();
        if (tag is null || ReleaseVersion.Parse(tag) is null) return null;
        var assets = (json!["assets"] as JsonArray ?? [])
            .OfType<JsonObject>()
            .Where(a => a["state"]?.GetValue<string>() is null or "uploaded") // a file still being uploaded is listed too
            .Select(a => new ReleaseAsset(a["name"]?.GetValue<string>() ?? "", a["browser_download_url"]?.GetValue<string>() ?? "", a["size"]?.GetValue<long>() ?? 0))
            .Where(a => a.Name.Length > 0 && a.Url.Length > 0)
            .ToList();
        return new ReleaseInfo(tag.TrimStart('v'), tag, json["html_url"]?.GetValue<string>() ?? UpdateService.ReleasesUrl, assets);
    }

    public async Task<string> ReadTextAsync(string url, CancellationToken ct) => await http.GetStringAsync(url, ct).ConfigureAwait(false);

    public async Task DownloadAsync(string url, string file, Action<long>? progress, CancellationToken ct)
    {
        using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var target = File.Create(file);
        var buffer = new byte[1 << 16];
        long total = 0;
        int n;
        while ((n = await source.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            await target.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
            total += n;
            progress?.Invoke(total);
        }
    }
}

/// <summary>
/// Windows: the installer's Authenticode signature is valid and trusted (WinVerifyTrust, revocation checked against the
/// whole chain), and its signer is the publisher (O=<see cref="Publisher"/>).
/// </summary>
public sealed class AuthenticodeCheck : IInstallerCheck
{
    public const string Publisher = "DJL Systems, Inc.";

    public string? Problem(string file)
    {
        if (!OperatingSystem.IsWindows()) return "installers are verified on Windows only";
        var status = WinTrust.Verify(file);
        if (status != 0) return $"its signature is not valid (WinVerifyTrust 0x{status:X8})";
        try
        {
#pragma warning disable SYSLIB0057 // reading the signer of a signed file; there is no replacement API for this
            using var cert = System.Security.Cryptography.X509Certificates.X509Certificate.CreateFromSignedFile(file);
#pragma warning restore SYSLIB0057
            var subject = cert.Subject;
            return subject.Contains($"O=\"{Publisher}\"", StringComparison.Ordinal) || subject.Contains($"O={Publisher}", StringComparison.Ordinal)
                ? null
                : $"it is signed by {subject}, not {Publisher}";
        }
        catch (CryptographicException e)
        {
            return $"its signer could not be read: {e.Message}";
        }
    }

    private static class WinTrust
    {
        private static readonly Guid GenericVerifyV2 = new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct FileInfo
        {
            public uint cbStruct;
            public string pcwszFilePath;
            public IntPtr hFile;
            public IntPtr pgKnownSubject;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Data
        {
            public uint cbStruct;
            public IntPtr pPolicyCallbackData;
            public IntPtr pSIPClientData;
            public uint dwUIChoice;
            public uint fdwRevocationChecks;
            public uint dwUnionChoice;
            public IntPtr pFile;
            public uint dwStateAction;
            public IntPtr hWVTStateData;
            public IntPtr pwszURLReference;
            public uint dwProvFlags;
            public uint dwUIContext;
            public IntPtr pSignatureSettings;
        }

        [DllImport("wintrust.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
        private static extern int WinVerifyTrust(IntPtr hwnd, [MarshalAs(UnmanagedType.LPStruct)] Guid action, ref Data data);

        public static int Verify(string file)
        {
            var info = new FileInfo { cbStruct = (uint)Marshal.SizeOf<FileInfo>(), pcwszFilePath = file };
            var infoPtr = Marshal.AllocHGlobal(Marshal.SizeOf<FileInfo>());
            try
            {
                Marshal.StructureToPtr(info, infoPtr, false);
                var data = new Data
                {
                    cbStruct = (uint)Marshal.SizeOf<Data>(),
                    dwUIChoice = 2, // WTD_UI_NONE
                    fdwRevocationChecks = 1, // WTD_REVOKE_WHOLECHAIN
                    dwUnionChoice = 1, // WTD_CHOICE_FILE
                    pFile = infoPtr,
                    dwStateAction = 1, // WTD_STATEACTION_VERIFY
                    dwProvFlags = 0x80, // WTD_REVOCATION_CHECK_CHAIN_EXCLUDE_ROOT
                };
                var result = WinVerifyTrust(IntPtr.Zero, GenericVerifyV2, ref data);
                data.dwStateAction = 2; // WTD_STATEACTION_CLOSE
                WinVerifyTrust(IntPtr.Zero, GenericVerifyV2, ref data);
                return result;
            }
            finally
            {
                Marshal.DestroyStructure<FileInfo>(infoPtr);
                Marshal.FreeHGlobal(infoPtr);
            }
        }
    }
}
