using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;

namespace Yawble.Core.Updates;

/// <summary>What a signing tool (codesign, spctl) answered: its exit code and what it wrote (stdout and stderr).</summary>
public sealed record MacToolResult(int ExitCode, string Output);

/// <summary>Runs macOS's codesign and spctl. Tests pass a fake: no test runs a system program.</summary>
public interface IMacSigningTools
{
    MacToolResult Run(string program, IReadOnlyList<string> args);
}

/// <summary>The real /usr/bin/codesign and /usr/sbin/spctl, each argument passed as is (no shell), two minutes at most.</summary>
public sealed class MacSystemTools : IMacSigningTools
{
    public MacToolResult Run(string program, IReadOnlyList<string> args)
    {
        var start = new ProcessStartInfo(program)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var a in args) start.ArgumentList.Add(a);
        try
        {
            using var p = Process.Start(start) ?? throw new IOException($"{program} did not start");
            var stdout = p.StandardOutput.ReadToEndAsync();
            var stderr = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(TimeSpan.FromMinutes(2)))
            {
                try { p.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                return new MacToolResult(-1, $"{Path.GetFileName(program)} did not finish in two minutes");
            }
            return new MacToolResult(p.ExitCode, stdout.Result + stderr.Result);
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            return new MacToolResult(-1, $"{Path.GetFileName(program)} could not run: {e.Message}");
        }
    }
}

/// <summary>
/// macOS: a downloaded release zip (Yawble-&lt;version&gt;-mac-&lt;arch&gt;.zip, its SHA-256 already matched against the
/// release's signed SHA256SUMS-mac) may be installed when, unpacked into a private staging folder, it is one Yawble.app
/// that nothing in it leads out of, and that bundle passes, before anything of the installed app changes:
/// <c>codesign --verify --deep --strict</c>, Gatekeeper (<c>spctl -a -t exec</c>), and carries the same Team ID and bundle
/// identifier as the running app (read from the running bundle with <c>codesign -dv</c>; the Team ID must also be the
/// publisher's, <see cref="PublisherTeamId"/>). Every check unpacks afresh, so what the shell installs is what was just
/// verified. The shell then runs the staged bundle's own helper (<see cref="Helper"/>), which swaps it in for the
/// running app once the app and core have quit.
/// </summary>
public sealed class MacBundleCheck(string stagingDir, string? runningApp, IMacSigningTools tools) : IInstallerCheck
{
    public const string AppName = "Yawble.app";
    /// <summary>The install helper inside the bundle (sealed by its signature): the shell runs a copy of it.</summary>
    public const string Helper = "Contents/Resources/apply-update-mac.sh";
    /// <summary>The publisher's Apple Developer Team ID. The running app's own Team ID is what is compared; this must agree.</summary>
    public const string PublisherTeamId = "JJJWHP3F52";
    public const string Codesign = "/usr/bin/codesign";
    public const string Spctl = "/usr/sbin/spctl";
    public const long MaxBytes = 4L << 30;
    public const int MaxEntries = 200_000;

    private readonly Lock _lock = new();

    public bool ChecksPublisher => true;

    public string StagingDir => stagingDir;
    public string StagedApp => Path.Combine(stagingDir, AppName);
    public string StagedHelper => Path.Combine(StagedApp, Helper.Replace('/', Path.DirectorySeparatorChar));

    public string? Problem(string file)
    {
        lock (_lock)
        {
            var problem = UnpackAndVerify(file);
            if (problem is not null) Clear(stagingDir);
            return problem;
        }
    }

    /// <summary>What the shell needs to install the bundle just verified: the staged bundle, the app it replaces, the helper.</summary>
    public JsonObject? InstallPlan() => new()
    {
        ["staged"] = StagedApp,
        ["target"] = runningApp,
        ["helper"] = StagedHelper,
    };

    private string? UnpackAndVerify(string file)
    {
        if (runningApp is null) return "this copy of the app cannot replace itself";
        if (Unpack(file, stagingDir) is { } bad) return bad;
        var app = new DirectoryInfo(StagedApp);
        if (!app.Exists || app.LinkTarget is not null) return $"it holds no {AppName} folder";
        var helper = new FileInfo(StagedHelper);
        if (!helper.Exists || helper.LinkTarget is not null) return $"it has no {Helper}";

        var running = Identity(runningApp);
        if (running.Team is null) return "the running app carries no Team ID (it is not signed with a Developer ID), so no update can be checked against it";
        if (running.Team != PublisherTeamId) return $"the running app is signed by Team ID {running.Team}, not the publisher's";

        var verify = tools.Run(Codesign, ["--verify", "--deep", "--strict", StagedApp]);
        if (verify.ExitCode != 0) return $"codesign does not accept its signature ({Short(verify.Output)})";
        var gatekeeper = tools.Run(Spctl, ["-a", "-t", "exec", StagedApp]);
        if (gatekeeper.ExitCode != 0) return $"Gatekeeper (spctl) rejects it ({Short(gatekeeper.Output)})";
        var staged = Identity(StagedApp);
        if (staged.Team != running.Team) return $"it is signed by Team ID {staged.Team ?? "(none)"}, not {running.Team} as the running app";
        if (staged.Id is null || staged.Id != running.Id) return $"its bundle identifier is {staged.Id ?? "(none)"}, not {running.Id} as the running app";
        return null;
    }

    /// <summary>The Team ID and identifier codesign -dv reports for a bundle (null when it gives none).</summary>
    private (string? Team, string? Id) Identity(string bundle)
    {
        var r = tools.Run(Codesign, ["-dv", "--verbose=2", bundle]);
        if (r.ExitCode != 0) return (null, null);
        return (Field(r.Output, "TeamIdentifier"), Field(r.Output, "Identifier"));
    }

    internal static string? Field(string output, string name)
    {
        foreach (var line in output.Replace("\r\n", "\n").Split('\n'))
        {
            if (!line.StartsWith(name + "=", StringComparison.Ordinal)) continue;
            var value = line[(name.Length + 1)..].Trim();
            return value.Length == 0 || value == "not set" ? null : value;
        }
        return null;
    }

    private static string Short(string text)
    {
        var line = text.Replace("\r\n", "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "no output";
        return line.Length > 200 ? line[..200] : line;
    }

    // ------------------------------------------------------------------ unpacking

    /// <summary>
    /// Unpacks <paramref name="zip"/> into <paramref name="staging"/>, made afresh for its owner only. Refused (null when
    /// it is not): an entry that is not a plain relative path under Yawble.app/ (absolute, "..", a backslash), a link
    /// whose target is absolute, climbs back ("..") after a name, or leads outside Yawble.app, an entry written through
    /// a link or over another entry, a device or pipe, too many entries or bytes. The __MACOSX folder ditto adds is skipped.
    /// </summary>
    public static string? Unpack(string zip, string staging)
    {
        Clear(staging);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(staging))!);
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(staging);
        else Directory.CreateDirectory(staging, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(staging));
        try
        {
            using var archive = ZipFile.OpenRead(zip);
            if (archive.Entries.Count > MaxEntries) return "it has too many entries";
            long total = 0;
            var any = false;
            foreach (var entry in archive.Entries)
            {
                var name = entry.FullName;
                if (name.StartsWith("__MACOSX/", StringComparison.Ordinal)) continue;
                if (EntryProblem(name) is { } bad) return bad;
                var mode = (int)((uint)entry.ExternalAttributes >> 16);
                var kind = mode & 0xF000;
                var isDir = name.EndsWith('/') || kind == 0x4000;
                var clean = name.TrimEnd('/');
                if (clean.Split('/')[0] != AppName) return $"the entry '{name}' is not inside {AppName}";
                var dest = Path.GetFullPath(Path.Combine(root, clean.Replace('/', Path.DirectorySeparatorChar)));
                if (!dest.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal)) return $"the entry '{name}' leads outside the staging folder";
                if (ThroughLink(root, dest) is { } through) return $"the entry '{name}' is written through the link '{through}'";
                any = true;
                if (isDir)
                {
                    if (File.Exists(dest)) return $"the entry '{name}' is given twice";
                    MakeDir(dest);
                    continue;
                }
                if (File.Exists(dest) || Directory.Exists(dest)) return $"the entry '{name}' is given twice";
                MakeDir(Path.GetDirectoryName(dest)!);
                if (kind == 0xA000)
                {
                    if (clean == AppName) return $"{AppName} itself is a link";
                    if (entry.Length > 4096) return $"the link '{name}' is too long";
                    using var s = entry.Open();
                    using var reader = new StreamReader(s, Encoding.UTF8);
                    var target = reader.ReadToEnd();
                    if (LinkProblem(clean, target) is { } linkBad) return linkBad;
                    File.CreateSymbolicLink(dest, target);
                    continue;
                }
                if (kind is not (0 or 0x8000)) return $"the entry '{name}' is not a file, folder or link";
                total += entry.Length;
                if (total > MaxBytes) return "it unpacks to too many bytes";
                using (var source = entry.Open())
                using (var target = new FileStream(dest, FileMode.CreateNew, FileAccess.Write))
                {
                    var buffer = new byte[1 << 16];
                    long written = 0;
                    int n;
                    while ((n = source.Read(buffer)) > 0)
                    {
                        written += n;
                        if (written > entry.Length) return $"the entry '{name}' is larger than it says";
                        target.Write(buffer, 0, n);
                    }
                }
                if (!OperatingSystem.IsWindows())
                {
                    // The file's own permissions, never set-id or writable by others; always readable and writable by its owner.
                    var perms = ((mode & 0x1FF) == 0 ? 0x1A4 : mode & 0x1ED) | 0x180;
                    File.SetUnixFileMode(dest, (UnixFileMode)perms);
                }
            }
            return any ? null : "it is empty";
        }
        catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return $"it could not be unpacked as a .zip: {e.Message}";
        }
    }

    /// <summary>Why an entry's name is not a plain relative path, or null.</summary>
    internal static string? EntryProblem(string name)
    {
        if (name.Length == 0 || name.Contains('\\') || name.Contains('\0') || name.StartsWith('/') || (name.Length > 1 && name[1] == ':'))
            return $"the entry '{name}' is not a plain relative path";
        var parts = name.TrimEnd('/').Split('/');
        if (parts.Any(p => p.Length == 0 || p == "." || p == ".."))
            return $"the entry '{name}' is not a plain relative path";
        return null;
    }

    /// <summary>
    /// Why a link at <paramref name="link"/> (a clean entry name) to <paramref name="target"/> may not be made, or null:
    /// the target must be relative, may climb ("..") only before its first name (so no link it passes through can send
    /// a later ".." elsewhere), and must end inside Yawble.app.
    /// </summary>
    internal static string? LinkProblem(string link, string target)
    {
        if (target.Length == 0 || target.Contains('\0') || target.Contains('\\') || target.StartsWith('/'))
            return $"the link '{link}' points outside {AppName}";
        var parts = link.Split('/').ToList();
        parts.RemoveAt(parts.Count - 1);
        var named = false;
        foreach (var p in target.Split('/'))
        {
            if (p.Length == 0 || p == ".") continue;
            if (p == "..")
            {
                if (named || parts.Count == 0) return $"the link '{link}' points outside {AppName}";
                parts.RemoveAt(parts.Count - 1);
            }
            else
            {
                named = true;
                parts.Add(p);
            }
        }
        return parts.Count >= 2 && parts[0] == AppName ? null : $"the link '{link}' points outside {AppName}";
    }

    /// <summary>The first existing link on the way from <paramref name="root"/> down to <paramref name="dest"/>, or null.</summary>
    private static string? ThroughLink(string root, string dest)
    {
        var rel = dest[(root.Length + 1)..].Split(Path.DirectorySeparatorChar);
        var path = root;
        foreach (var part in rel)
        {
            path = Path.Combine(path, part);
            // A link (even a dangling one) has a target; past the first name not there yet, nothing further exists.
            if (new FileInfo(path).LinkTarget is not null) return path[(root.Length + 1)..].Replace(Path.DirectorySeparatorChar, '/');
            if (!File.Exists(path) && !Directory.Exists(path)) return null;
        }
        return null;
    }

    private static void MakeDir(string dir)
    {
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(dir);
        else Directory.CreateDirectory(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
    }

    /// <summary>Removes the staging folder (a link there is removed, never followed).</summary>
    internal static void Clear(string staging)
    {
        try
        {
            var info = new DirectoryInfo(staging);
            if (info.LinkTarget is not null) { File.Delete(staging); return; }
            if (info.Exists) info.Delete(recursive: true);
            else if (File.Exists(staging)) File.Delete(staging);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}

/// <summary>
/// macOS: whether this app can replace itself, and if not why. Only a packaged Yawble.app (the core runs from
/// &lt;app&gt;/Contents/Resources/core) whose real place is directly in /Applications or ~/Applications, not on another
/// volume (/Volumes/..., such as the mounted dmg) or a read-only one, and whose folder the person may write.
/// Anywhere else (~/Downloads, App Translocation, a dmg) the release page is offered instead.
/// </summary>
public static class MacSelfUpdate
{
    public sealed record Answer(string? App, string? Problem);

    public static Answer Target(string coreDir, string home, Func<string, string?> realPath, Func<string, bool> writable, Func<string, bool> readOnlyVolume)
    {
        var core = coreDir.TrimEnd('/');
        var parts = core.Split('/');
        if (!core.StartsWith('/') || parts.Length < 5 || parts[^1] != "core" || parts[^2] != "Resources" || parts[^3] != "Contents" || !parts[^4].EndsWith(".app", StringComparison.Ordinal))
            return new(null, "this is not a packaged Yawble.app (a development run updates from its source)");
        var given = string.Join('/', parts[..^3]);
        var app = (realPath(given) ?? given).TrimEnd('/');
        if (app.StartsWith("/Volumes/", StringComparison.OrdinalIgnoreCase))
            return new(null, "the app runs from a disk image or another volume; move Yawble to Applications to update it in the app");
        if (readOnlyVolume(app))
            return new(null, "the app is on a read-only volume; move Yawble to Applications to update it in the app");
        var parent = app[..app.LastIndexOf('/')];
        var homeApps = home.TrimEnd('/') + "/Applications";
        // An Applications folder counts only when its given and real form are the same (not a link, nor under one): a
        // ~/Applications linked to ~/Downloads must not make ~/Downloads count. The names match exactly, as the shell's
        // check of the target (mac-update.ts) does, so what the core offers the shell also accepts.
        bool NotALink(string folder) => realPath(folder) is not { } real || string.Equals(real.TrimEnd('/'), folder, StringComparison.Ordinal);
        var allowed = new[] { "/Applications", homeApps }.Where(NotALink);
        if (!allowed.Any(a => string.Equals(a, parent, StringComparison.Ordinal)))
            return new(null, "the app is not in Applications (or Applications in your home folder); move Yawble there to update it in the app");
        if (!writable(parent))
            return new(null, "you may not change the Applications folder the app is in; an administrator updates it");
        return new(app, null);
    }

    /// <summary>The real answer for the running core: realpath(3), access(2).</summary>
    public static Answer ForThisApp(string coreDir) =>
        Target(coreDir, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), Yawble.Core.Launch.UnixRealPath.Resolve, Writable, ReadOnlyVolume);

    private const int WOk = 2;
    private const int Erofs = 30;

    private static bool Writable(string folder) => OperatingSystem.IsMacOS() && access(folder, WOk) == 0;

    private static bool ReadOnlyVolume(string path) =>
        OperatingSystem.IsMacOS() && access(path, WOk) != 0 && Marshal.GetLastPInvokeError() == Erofs;

    [DllImport("libc", SetLastError = true)]
    private static extern int access(string path, int mode);
}
