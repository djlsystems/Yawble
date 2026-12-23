using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Yawble.Core.Agents;
using Yawble.Core.Bus;
using Yawble.Core.Sandboxing;
using Yawble.Core.Policy;
using Yawble.Core.Storage;
using PolicyMember = Yawble.Core.Policy.MemberRef;

namespace Yawble.Core.Launch;

/// <summary>
/// The host facts the launcher builds every run's layout from. <paramref name="Clis"/> finds the agent CLIs where the
/// person installed them; it is asked again at every launch (never cached across runs), so a CLI the person updated
/// on the host is the one the next run gets. <paramref name="Folders"/> lists the host's folders for the CLI's config
/// denials (tests pass a fake). <paramref name="ToolFoldersNow"/>, when set, is read at every launch in place of
/// <paramref name="ToolFolders"/>. <paramref name="RealPath"/> finds the Linux resolver paths to mask
/// (<see cref="LinuxResolverMasks.Present"/>; the real disk when null, tests pass a fake). <paramref name="UserTempDir"/> is
/// macOS's per-user temp folder (DARWIN_USER_TEMP_DIR), where each run gets its own short folder
/// (<see cref="RunTempFolder"/>); read from the system when null. <paramref name="RunTempOwner"/> is this core, written in
/// the owner marker beside each run's folder so another app instance's sweep keeps it. <paramref name="ToolsNow"/>, when
/// set, is read at every launch in place of both: its PATH folders and its read-only grants (<see cref="HostTools.DetectSet"/>).
/// <paramref name="WindowsBuildNow"/> (Windows): this PC's build, read before every launch; a build below
/// <see cref="WindowsBuildCheck"/>'s table ends the launch before the sandbox is called, with the build it needs. Null: no check.
/// <paramref name="Lstat"/> (Linux and macOS): the lstat-like look at the host each run's deny list is walked with
/// (<see cref="DeniedLinks"/>: a dangling link is denied as its would-be target, a loop is left out, each logged); the
/// real disk when null, tests pass a fake.
/// </summary>
public sealed record LaunchHost(
    TargetOs Os,
    string Home,
    string AppDataRoot,
    string InstallDir,
    ICliDetector Clis,
    Func<string, string>? Canonicalize = null,
    IHostFolders? Folders = null,
    IReadOnlyList<string>? ToolFolders = null,
    Func<IReadOnlyList<string>>? ToolFoldersNow = null,
    Func<string, string?>? RealPath = null,
    string? UserTempDir = null,
    RunTempOwner? RunTempOwner = null,
    Func<HostToolSet>? ToolsNow = null,
    Func<WindowsBuild?>? WindowsBuildNow = null,
    Func<string, PathEntry>? Lstat = null);

/// <summary>
/// The host tools a run gets: the folders on its PATH (<see cref="RunLayout.HostToolFolders"/>) and what it may read of
/// them (<see cref="RunLayout.HostToolGrants"/>; folders or single files), and the links it must read as links
/// (<see cref="RunLayout.HostToolLinks"/>: macOS Homebrew's &lt;prefix&gt;/opt/&lt;formula&gt;, granted as the link itself, never resolved).
/// </summary>
public sealed record HostToolSet(IReadOnlyList<string> PathFolders, IReadOnlyList<string> ReadOnly, IReadOnlyList<string>? Links = null)
{
    /// <summary>The links granted as themselves (empty when none).</summary>
    public IReadOnlyList<string> Links { get; init; } = Links ?? [];
}

/// <summary>Host tools every run gets on PATH, read-only (<see cref="RunLayout.HostToolFolders"/>).</summary>
public static class HostTools
{
    /// <summary>The developer tools a member may run, by program name, in PATH order on the sandbox.</summary>
    public static IReadOnlyList<string> WindowsTools { get; } = ["git", "dotnet", "node", "python"];

    /// <summary>
    /// Linux: the system folders at the end of every run's PATH (SandboxRequestCompiler). The sandbox reads only
    /// <see cref="LinuxSandboxReads"/> of them by itself: /usr/local is not in its read-only baseline (microsoft/mxc
    /// bubblewrap-backend.md, 1.0.1 and 1.1.0), so a program there is seen only when granted.
    /// </summary>
    public static IReadOnlyList<string> LinuxRunPath { get; } = ["/usr/local/bin", "/usr/bin", "/bin"];

    /// <summary>Linux: the folders of <see cref="LinuxRunPath"/> every sandbox reads without a grant (its baseline binds /usr/bin and /bin).</summary>
    public static IReadOnlyList<string> LinuxSandboxReads { get; } = ["/usr/bin", "/bin"];

    /// <summary>Linux: the system folder on every run's PATH that no sandbox reads by itself (<see cref="LinuxRunPath"/>).</summary>
    private const string LinuxLocalBin = "/usr/local/bin";

    /// <summary>
    /// Windows: for each of <see cref="WindowsTools"/>, the folder of the first such program on the core's PATH: git
    /// (Git for Windows: ...\Git\cmd, which runs without MSYS2; its sh-based parts cannot start in a ProcessContainer,
    /// microsoft/mxc#1061), the .NET SDK, Node.js and Python, as the person installed them. Never a folder inside the app's own
    /// root, never the person's home itself, and never WindowsApps (its python.exe is a Store alias, not Python).
    /// macOS: see <see cref="DetectMac"/>. Linux: a per-user Node.js's real bin folder when no system one is 22 or later
    /// (<see cref="DetectLinuxTools"/>); the other tools are in the system folders every sandbox reads.
    /// </summary>
    public static IReadOnlyList<string> Detect(string appDataRoot, string? pathVariable = null, string? home = null)
    {
        if (OperatingSystem.IsMacOS())
            return DetectMac(appDataRoot, MacCandidateFolders(pathVariable), home ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                File.Exists, RealPath);
        if (OperatingSystem.IsLinux()) return DetectLinux(appDataRoot, pathVariable, home).PathFolders;
        if (!OperatingSystem.IsWindows()) return [];
        var root = Path.GetFullPath(appDataRoot).TrimEnd('\\') + "\\";
        var profile = (home ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)).TrimEnd('\\');
        var dirs = new List<string>();
        foreach (var dir in (pathVariable ?? CurrentPath()).Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            string full;
            try { full = Path.GetFullPath(Environment.ExpandEnvironmentVariables(dir.Trim().Trim('"'))).TrimEnd('\\'); }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { continue; }
            if ((full + "\\").StartsWith(root, StringComparison.OrdinalIgnoreCase)) continue;
            if (full.Length <= 3 || string.Equals(full, profile, StringComparison.OrdinalIgnoreCase)) continue;
            if (full.Contains(@"\WindowsApps", StringComparison.OrdinalIgnoreCase)) continue;
            dirs.Add(full);
        }
        var found = new List<string>();
        foreach (var tool in WindowsTools)
        {
            var dir = dirs.FirstOrDefault(d => File.Exists(Path.Combine(d, tool + ".exe")));
            if (dir is not null && !found.Contains(dir, StringComparer.OrdinalIgnoreCase)) found.Add(dir);
        }
        return found;
    }

    /// <summary>macOS: the system folders at the end of every run's PATH (SandboxRequestCompiler), which each sandbox reads.</summary>
    public static IReadOnlyList<string> MacRunPath { get; } = ["/usr/local/bin", "/usr/bin", "/bin", "/usr/sbin", "/sbin"];

    /// <summary>
    /// macOS: the developer tools a member may run from where the person installed them, outside the system folders.
    /// The .NET SDK: its install folder (sdk/, host/, shared/ beside the dotnet program) is the whole tool, so the
    /// program's own folder is granted. Node.js (scripts run on it): its real prefix, exactly (<see cref="DetectMacTools"/>).
    /// </summary>
    public static IReadOnlyList<string> MacTools { get; } = ["dotnet", "node"];

    /// <summary>Where Microsoft's installer and the dotnet-sdk cask put the SDK, Homebrew's links on Apple silicon and Intel, and the nodejs.org installer's /usr/local/bin.</summary>
    public static IReadOnlyList<string> MacKnownFolders { get; } = ["/usr/local/share/dotnet", "/opt/homebrew/bin", "/usr/local/bin"];

    /// <summary>The run's PATH folders for the host tools (<see cref="DetectMacTools"/>).</summary>
    public static IReadOnlyList<string> DetectMac(string appDataRoot, IEnumerable<string> folders, string home,
        Func<string, bool> exists, Func<string, string?> realPath) =>
        DetectMacTools(appDataRoot, folders, home, exists, realPath).PathFolders;

    /// <summary>
    /// macOS: for each of <see cref="MacTools"/>, the first such program in <paramref name="folders"/>, after links. The app
    /// started from the Dock has launchd's PATH (/usr/bin:/bin:/usr/sbin:/sbin), so the folders come from the core's PATH,
    /// then /etc/paths and /etc/paths.d (what Terminal's PATH is made from), then the known install folders.
    /// <list type="bullet">
    /// <item>dotnet: its real folder (/opt/homebrew/bin/dotnet is /usr/local/share/dotnet/dotnet), on PATH and read-only.</item>
    /// <item>node from Homebrew (real program &lt;prefix&gt;/Cellar/&lt;formula&gt;/&lt;version&gt;/bin/node): that keg, read-only, and
    /// the keg of each library it loads from the same Homebrew prefix (libuv, openssl@3, icu4c, ... through
    /// &lt;prefix&gt;/opt links: <paramref name="libraries"/>, read from the program's load commands), so node starts under
    /// the sandbox. Its real bin folder is on PATH. Seatbelt also needs to read each &lt;prefix&gt;/opt/&lt;formula&gt; link a load
    /// command goes through: each such link is in <see cref="HostToolSet.Links"/>, granted as the link itself (never
    /// &lt;prefix&gt;/opt, never resolved). With an openssl keg (openssl@3, openssl@1.1, openssl) among the kegs: its config
    /// folder &lt;prefix&gt;/etc/&lt;formula&gt;, and the real folder its cert.pem link (and a certs link) leads to when that is
    /// inside the prefix and deeper than &lt;prefix&gt;/etc (a standard install: &lt;prefix&gt;/etc/ca-certificates).</item>
    /// <item>node from the nodejs.org installer or any other prefix (real program &lt;prefix&gt;/bin/node): the program file
    /// itself and &lt;prefix&gt;/lib/node_modules when it is there, read-only. Its bin folder is on PATH unless it already is
    /// (<see cref="MacRunPath"/>: /usr/local/bin), so the folder is never granted.</item>
    /// </list>
    /// Never a grant inside or holding the app's own root, the person's home or anything holding it, or the root; never
    /// a whole Homebrew prefix or /usr/local.
    /// </summary>
    /// <param name="folderExists">Whether a folder is there (Directory.Exists when null).</param>
    /// <param name="libraries">The install names of the libraries a program loads (<see cref="MachO.Dylibs"/> when null).</param>
    public static HostToolSet DetectMacTools(string appDataRoot, IEnumerable<string> folders, string home,
        Func<string, bool> exists, Func<string, string?> realPath, Func<string, bool>? folderExists = null,
        Func<string, IReadOnlyList<string>>? libraries = null)
    {
        folderExists ??= Directory.Exists;
        libraries ??= MachO.Dylibs;
        var (profiles, roots) = Guarded(appDataRoot, home, realPath);
        bool Safe(string grant) => SafeGrant(grant, profiles, roots);
        var dirs = folders.Select(d => d.Trim()).Where(d => d.StartsWith('/')).Select(d => d.Length > 1 ? d.TrimEnd('/') : d).Distinct(StringComparer.Ordinal).ToList();
        var path = new List<string>();
        var grants = new List<string>();
        var links = new List<string>();
        void Add(List<string> list, string item) { if (!list.Contains(item, StringComparer.Ordinal)) list.Add(item); }
        foreach (var tool in MacTools)
        {
            foreach (var dir in dirs)
            {
                var program = dir + "/" + tool;
                if (!exists(program)) continue;
                var real = (realPath(program) ?? program).Replace('\\', '/');
                var folder = Parent(real);
                if (folder is null || folder == "/" || profiles.Contains(folder) || !Safe(folder)) continue;
                if (tool != "node")
                {
                    Add(path, folder);
                    Add(grants, folder);
                    break;
                }
                if (NodeGrants(real, folder, exists, realPath, folderExists, libraries) is not { } node
                    || !node.Grants.Concat(node.Links).All(Safe)) continue;
                if (!MacRunPath.Contains(folder, StringComparer.Ordinal)) Add(path, folder);
                foreach (var g in node.Grants) Add(grants, g);
                foreach (var g in node.Links) Add(links, g);
                break;
            }
        }
        return new HostToolSet(path, grants, links);
    }

    /// <summary>
    /// The read-only grants a node at <paramref name="real"/> (no link) needs: a Homebrew keg, its library kegs, the
    /// &lt;prefix&gt;/opt/&lt;formula&gt; links they are loaded through (<c>Links</c>) and OpenSSL's config and CA folders; or the
    /// program file and its prefix's lib/node_modules. Null when it is not a plain &lt;prefix&gt;/bin/node.
    /// </summary>
    private static (List<string> Grants, List<string> Links)? NodeGrants(string real, string bin, Func<string, bool> exists,
        Func<string, string?> realPath, Func<string, bool> folderExists, Func<string, IReadOnlyList<string>> libraries)
    {
        if (Keg(real) is { } keg)
        {
            var brew = keg.Prefix;
            var grants = new List<string> { keg.Folder };
            var links = new List<string>();
            var openssl = new List<string>();
            void Add(List<string> list, string item) { if (!list.Contains(item, StringComparer.Ordinal)) list.Add(item); }
            // The libraries it loads from the same Homebrew prefix, and theirs (openssl's libssl loads its libcrypto).
            var seen = new HashSet<string>(StringComparer.Ordinal) { real };
            var queue = new Queue<string>([real]);
            while (queue.Count > 0 && seen.Count < 256)
            {
                foreach (var lib in libraries(queue.Dequeue()))
                {
                    if (!lib.StartsWith(brew + "/", StringComparison.Ordinal)) continue; // the system's own, or @rpath inside the keg
                    var libReal = (realPath(lib) ?? lib).Replace('\\', '/');
                    if (Keg(libReal) is not { } libKeg || libKeg.Prefix != brew) continue;
                    Add(grants, libKeg.Folder);
                    // dyld reads the link itself (<prefix>/opt/<formula>) on its way to the keg: Seatbelt checks the link.
                    if (OptLink(brew, lib) is { } link) Add(links, link);
                    var formula = libKeg.Folder[(brew.Length + "/Cellar/".Length)..].Split('/')[0];
                    if (formula == "openssl" || formula.StartsWith("openssl@", StringComparison.Ordinal)) Add(openssl, formula);
                    if (seen.Add(libReal)) queue.Enqueue(libReal);
                }
            }
            // OpenSSL reads <prefix>/etc/<formula>/openssl.cnf, and its CA store through the cert.pem (and certs) links there.
            foreach (var formula in openssl)
            {
                var etc = brew + "/etc/" + formula;
                if (!folderExists(etc)) continue;
                Add(grants, etc);
                foreach (var (entry, isFile) in new[] { (etc + "/cert.pem", true), (etc + "/certs", false) })
                {
                    if (!(isFile ? exists(entry) : folderExists(entry))) continue;
                    if (realPath(entry)?.Replace('\\', '/') is not { } target || target == entry) continue; // not a link: inside etc already
                    var folder = isFile ? Parent(target) : target.TrimEnd('/');
                    if (folder is not null && CaFolderInPrefix(brew, folder, etc)) Add(grants, folder);
                }
            }
            return (grants, links);
        }
        if (!bin.EndsWith("/bin", StringComparison.Ordinal)) return null;
        var prefix = bin.Length == 4 ? "" : bin[..^4];
        var modules = prefix + "/lib/node_modules";
        return (folderExists(modules) ? [real, modules] : [real], []);
    }

    /// <summary>&lt;prefix&gt;/opt/&lt;formula&gt; for an install name &lt;prefix&gt;/opt/&lt;formula&gt;/..., else null.</summary>
    private static string? OptLink(string brew, string lib)
    {
        var opt = brew + "/opt/";
        if (!lib.StartsWith(opt, StringComparison.Ordinal)) return null;
        var parts = lib[opt.Length..].Split('/');
        if (parts.Length < 2 || parts[0] is "" or "." or "..") return null;
        return opt + parts[0];
    }

    /// <summary>
    /// A CA folder OpenSSL's links lead to may be granted only inside the Homebrew prefix, at least two levels below it
    /// (&lt;prefix&gt;/etc/ca-certificates), never &lt;prefix&gt;/etc, &lt;prefix&gt;/opt, &lt;prefix&gt;/Cellar or the prefix itself, and never
    /// the config folder (already granted), inside it or above it.
    /// </summary>
    private static bool CaFolderInPrefix(string brew, string folder, string etc)
    {
        if (!folder.StartsWith(brew + "/", StringComparison.Ordinal)) return false;
        var parts = folder[(brew.Length + 1)..].Split('/');
        if (parts.Length < 2 || parts.Any(p => p is "" or "." or "..")) return false;
        if (parts[0] is "opt" or "Cellar") return false; // a keg or a link: never as a CA folder
        return !(etc + "/").StartsWith(folder + "/", StringComparison.Ordinal) && !(folder + "/").StartsWith(etc + "/", StringComparison.Ordinal);
    }

    /// <summary>&lt;prefix&gt;/Cellar/&lt;formula&gt;/&lt;version&gt; holding <paramref name="real"/>, and that Homebrew prefix; null when it is in no keg.</summary>
    private static (string Prefix, string Folder)? Keg(string real)
    {
        var at = real.IndexOf("/Cellar/", StringComparison.Ordinal);
        if (at <= 0) return null;
        var parts = real[(at + "/Cellar/".Length)..].Split('/');
        if (parts.Length < 3 || parts[0] is "" or "." or ".." || parts[1] is "" or "." or "..") return null;
        return (real[..at], real[..at] + "/Cellar/" + parts[0] + "/" + parts[1]);
    }

    /// <summary>
    /// The home and the app's root (ending in '/') as given and after links: realPath gives a program's path after every
    /// link, so a home under a linked folder (/home a link to /var/home) is kept out in both forms.
    /// </summary>
    private static (List<string> Profiles, List<string> Roots) Guarded(string appDataRoot, string home, Func<string, string?> realPath)
    {
        static List<string> Forms(string path, Func<string, string?> realPath)
        {
            var given = path.TrimEnd('/');
            var forms = new List<string> { given };
            if (given.Length > 0 && realPath(given)?.Replace('\\', '/').TrimEnd('/') is { Length: > 0 } real && real != given) forms.Add(real);
            return forms;
        }
        return (Forms(home, realPath), Forms(appDataRoot, realPath).Select(r => r + "/").ToList());
    }

    /// <summary>A grant is an absolute path, never the root, the home or anything holding it, or inside or holding the app's root.</summary>
    private static bool SafeGrant(string grant, List<string> profiles, List<string> roots)
    {
        if (grant.Length == 0 || grant == "/" || !grant.StartsWith('/')) return false;
        var g = grant.TrimEnd('/') + "/";
        foreach (var profile in profiles)
            if (g == profile + "/" || (profile + "/").StartsWith(g, StringComparison.Ordinal)) return false; // the home or above it
        foreach (var root in roots)
            if (g.StartsWith(root, StringComparison.Ordinal) || root.StartsWith(g, StringComparison.Ordinal)) return false; // the app's root
        return true;
    }

    private static string? Parent(string path)
    {
        var at = path.LastIndexOf('/');
        return at < 0 ? null : at == 0 ? "/" : path[..at];
    }

    /// <summary>
    /// The host tools a run gets: <see cref="HostToolSet.PathFolders"/> on its PATH, <see cref="HostToolSet.ReadOnly"/>
    /// granted read-only. macOS: <see cref="DetectMacTools"/>; Linux: <see cref="DetectLinuxTools"/>; Windows: the two are
    /// the same (<see cref="Detect"/>).
    /// </summary>
    public static HostToolSet DetectSet(string appDataRoot)
    {
        if (OperatingSystem.IsMacOS())
            return DetectMacTools(appDataRoot, MacCandidateFolders(null), Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                File.Exists, RealPath);
        if (OperatingSystem.IsLinux()) return DetectLinux(appDataRoot, null, null);
        var folders = Detect(appDataRoot);
        return new HostToolSet(folders, folders);
    }

    private static HostToolSet DetectLinux(string appDataRoot, string? pathVariable, string? home)
    {
        home ??= Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var folders = LinuxNodeFolders(home, pathVariable ?? Environment.GetEnvironmentVariable("PATH"),
            Environment.GetEnvironmentVariable("FNM_DIR"), ChildFolders);
        return DetectLinuxTools(appDataRoot, folders, home, File.Exists, RealPath, Scripts.NodeProgram.VersionOf);
    }

    /// <summary>
    /// Linux: where a script's Node.js is looked for, in order. <see cref="LinuxRunPath"/> first (a system Node.js there
    /// is preferred and needs no grant), then the core's PATH (<paramref name="pathVariable"/>), then the per-user installs
    /// in <paramref name="home"/>: ~/.local/bin, ~/.local/node/bin, nvm's ~/.nvm/versions/node/*/bin, Volta's ~/.volta/bin
    /// (links to its shim, skipped) and ~/.volta/tools/image/node/*/bin, and fnm's &lt;fnm dir&gt;/node-versions/*/installation/bin
    /// for <paramref name="fnmDir"/> ($FNM_DIR), ~/.local/share/fnm and ~/.fnm; each version folder newest first.
    /// </summary>
    /// <param name="children">The names of a folder's subfolders (none when it is not there).</param>
    public static IReadOnlyList<string> LinuxNodeFolders(string home, string? pathVariable, string? fnmDir,
        Func<string, IReadOnlyList<string>> children)
    {
        var list = new List<string>(LinuxRunPath);
        list.AddRange((pathVariable ?? "").Split(':', StringSplitOptions.RemoveEmptyEntries));
        var h = home.Trim().TrimEnd('/');
        if (h.StartsWith('/'))
        {
            IEnumerable<string> Versions(string folder, string below) =>
                Newest(children(folder)).Select(v => folder + "/" + v + below);
            list.Add(h + "/.local/bin");
            list.Add(h + "/.local/node/bin");
            list.AddRange(Versions(h + "/.nvm/versions/node", "/bin"));
            list.Add(h + "/.volta/bin");
            list.AddRange(Versions(h + "/.volta/tools/image/node", "/bin"));
            var fnm = new List<string>();
            if (fnmDir?.Trim() is { Length: > 1 } f && f.StartsWith('/')) fnm.Add(f.TrimEnd('/'));
            fnm.Add(h + "/.local/share/fnm");
            fnm.Add(h + "/.fnm");
            foreach (var root in fnm.Distinct(StringComparer.Ordinal))
                list.AddRange(Versions(root + "/node-versions", "/installation/bin"));
        }
        return list.Select(d => d.Trim()).Where(d => d.StartsWith('/')).Select(d => d.Length > 1 ? d.TrimEnd('/') : d)
            .Where(d => d.Length > 0).Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary>Version folder names ("v22.11.0", "22.11.0") newest first; names that are no version after them, by name.</summary>
    private static IEnumerable<string> Newest(IEnumerable<string> names) => names
        .Where(n => n.Length > 0 && n is not "." and not ".." && !n.Contains('/'))
        .Select(n => (Name: n, Version: Scripts.NodeProgram.Parse(n)))
        .OrderBy(n => n.Version is null)
        .ThenByDescending(n => n.Version)
        .ThenBy(n => n.Name, StringComparer.Ordinal)
        .Select(n => n.Name);

    /// <summary>The names of a folder's subfolders; none when it is not there or cannot be read.</summary>
    public static IReadOnlyList<string> ChildFolders(string folder)
    {
        try
        {
            return Directory.Exists(folder) ? Directory.GetDirectories(folder).Select(Path.GetFileName).OfType<string>().ToList() : [];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }

    /// <summary>
    /// Linux: the Node.js a script runs on. The first node in <paramref name="folders"/> (<see cref="LinuxNodeFolders"/>)
    /// that is node itself after links (a link to a shim, Volta's or snap's, is skipped; a system one may really be nodejs or
    /// node-22, see <see cref="IsNodeName"/>) and reports 22 or later; when none does, the first one found at all, so the
    /// launch says which old version it is (<see cref="Scripts.NodeProgram.TooOldMessage"/>).
    /// <list type="bullet">
    /// <item>Really in /usr/bin or /bin (<see cref="LinuxSandboxReads"/>, after links): nothing, as every run's PATH has it and
    /// every sandbox reads it. A link in a system folder that goes into the home is not system: it is granted as below.</item>
    /// <item>Really /usr/local/bin/node: on every run's PATH, but the sandbox does not mount /usr/local, so the program file
    /// and /usr/local/lib/node_modules (when there, by its real path, and only while that is still inside /usr/local and
    /// no shared folder, the home or the app's root) are granted read-only. A link there is skipped (it is not inside).</item>
    /// <item>Elsewhere, real program &lt;prefix&gt;/bin/node: &lt;prefix&gt; read-only (~/.local/node,
    /// ~/.nvm/versions/node/v22.11.0, an fnm installation folder), and its real bin folder on PATH.</item>
    /// <item>When &lt;prefix&gt; is a folder that holds more than this Node.js (~/.local, /opt, /usr/local, an nvm, Volta or fnm
    /// folder of versions): only the program file and &lt;prefix&gt;/lib/node_modules when it is there.</item>
    /// </list>
    /// Never a grant of the home or anything holding it, the root, or anything inside or holding the app's own root.
    /// </summary>
    /// <param name="version">What <c>node --version</c> says (null: not a node that runs).</param>
    /// <param name="folderExists">Whether a folder is there (Directory.Exists when null).</param>
    public static HostToolSet DetectLinuxTools(string appDataRoot, IEnumerable<string> folders, string home,
        Func<string, bool> exists, Func<string, string?> realPath, Func<string, Version?> version, Func<string, bool>? folderExists = null)
    {
        folderExists ??= Directory.Exists;
        var (profiles, roots) = Guarded(appDataRoot, home, realPath);
        bool Safe(string grant) => SafeGrant(grant, profiles, roots);
        // Folders that hold more than one Node.js or other programs: never granted whole. The home's are listed as given
        // and after links (/home a link to /var/home), as realPath gives a program's path after every link.
        var shared = new HashSet<string>(StringComparer.Ordinal)
        {
            "/usr", "/usr/local", "/opt", "/home", "/root", "/snap", "/var", "/etc", "/tmp", "/nix", "/srv", "/mnt", "/media",
        };
        foreach (var profile in profiles)
            shared.UnionWith([
                profile + "/.local", profile + "/.local/share", profile + "/.local/share/fnm", profile + "/.local/share/fnm/node-versions",
                profile + "/.nvm", profile + "/.nvm/versions", profile + "/.nvm/versions/node",
                profile + "/.volta", profile + "/.volta/tools", profile + "/.volta/tools/image", profile + "/.volta/tools/image/node",
                profile + "/.fnm", profile + "/.fnm/node-versions", profile + "/.config", profile + "/.cache",
            ]);
        // Each also after links: a linked ~/.local (/home/a/.local -> /data/local) gives ~/.local/bin/node as
        // /data/local/bin/node, whose prefix /data/local is ~/.local itself; so is a linked /usr/local or /opt.
        foreach (var folder in shared.ToList())
            if (realPath(folder)?.Replace('\\', '/').TrimEnd('/') is { Length: > 0 } real && real != folder) shared.Add(real);
        bool IsShared(string prefix) => shared.Contains(prefix) || prefix.EndsWith("/node-versions", StringComparison.Ordinal);
        // /usr/local as given and after links: a modules folder is granted only by its real path, and only while that is
        // still at least two levels inside /usr/local (never /usr/local, /usr/local/lib or another folder of programs).
        var usrLocal = new List<string> { "/usr/local" };
        if (TryReal("/usr/local") is { } realLocal && realLocal != "/usr/local") usrLocal.Add(realLocal);
        string? TryReal(string path)
        {
            try
            {
                var r = (realPath(path) ?? path).Replace('\\', '/');
                return r.Length > 1 ? r.TrimEnd('/') : r;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; } // a loop, unreadable
        }
        string? UsrLocalModules(string given)
        {
            if (TryReal(given) is not { } real || !Safe(given) || !Safe(real) || IsShared(given) || IsShared(real)) return null;
            foreach (var local in usrLocal)
                if (real.StartsWith(local + "/", StringComparison.Ordinal) && real[(local.Length + 1)..].Contains('/')) return real;
            return null;
        }
        var dirs = folders.Select(d => d.Trim()).Where(d => d.StartsWith('/')).Select(d => d.Length > 1 ? d.TrimEnd('/') : d).Distinct(StringComparer.Ordinal);
        HostToolSet? first = null;
        foreach (var dir in dirs)
        {
            var program = dir + "/node";
            if (!exists(program)) continue;
            var real = (realPath(program) ?? program).Replace('\\', '/');
            if (Parent(real) is not { } folder) continue;
            var name = real[(folder.Length + 1)..];
            // Only where the program really is counts: a system folder's link into the home is granted like any home node.
            var system = LinuxRunPath.Contains(folder, StringComparer.Ordinal);
            HostToolSet set;
            if (system && folder == LinuxLocalBin)
            {
                // On every run's PATH, but no sandbox mounts /usr/local (a nodejs.org tarball unpacked there, make install):
                // the program file itself and /usr/local/lib/node_modules, read-only, never /usr/local. Only a real file
                // called node: a link there (node -> node-22) is not in the sandbox, so node would not be found by name.
                if (name != "node") continue;
                const string modules = "/usr/local/lib/node_modules";
                var grants = new List<string> { real };
                if (UsrLocalModules(modules) is { } realModules && folderExists(realModules)) grants.Add(realModules);
                if (!grants.All(Safe)) continue;
                set = new HostToolSet([], grants);
            }
            else if (system)
            {
                if (!IsNodeName(name)) continue; // a shim (snap), not node itself
                // nodejs or node-22 is run as node only through a link called node in a folder the sandbox reads
                // (a link in /usr/local/bin is not there inside).
                if (name != "node" && !LinuxSandboxReads.Contains(dir, StringComparer.Ordinal)) continue;
                set = new HostToolSet([], []);
            }
            else
            {
                // Its real bin folder goes on PATH, so the program there must be called node; anything else (volta-shim) is skipped.
                if (name != "node") continue;
                if (!folder.EndsWith("/bin", StringComparison.Ordinal) || folder.Length <= 4) continue;
                var prefix = folder[..^4];
                List<string> grants;
                if (!IsShared(prefix) && Safe(prefix)) grants = [prefix];
                else
                {
                    var modules = prefix + "/lib/node_modules";
                    grants = folderExists(modules) ? [real, modules] : [real];
                }
                if (!grants.All(Safe) || !Safe(folder)) continue;
                set = new HostToolSet([folder], grants);
            }
            if (version(real) is not { } v) continue;
            if (v >= Scripts.NodeProgram.Minimum) return set;
            first ??= set;
        }
        return first ?? new HostToolSet([], []);
    }

    /// <summary>A system Node.js's real file name: node, nodejs (Debian alternatives), or node, an optional '-' and digits (node-22, node22).</summary>
    private static bool IsNodeName(string name)
    {
        if (name is "node" or "nodejs") return true;
        if (!name.StartsWith("node", StringComparison.Ordinal)) return false;
        var rest = name[4..];
        if (rest.StartsWith('-')) rest = rest[1..];
        return rest.Length > 0 && rest.All(char.IsAsciiDigit);
    }

    /// <summary>macOS: the core's PATH (or <paramref name="pathVariable"/>), /etc/paths, /etc/paths.d/*, then <see cref="MacKnownFolders"/>.</summary>
    private static IEnumerable<string> MacCandidateFolders(string? pathVariable)
    {
        foreach (var d in (pathVariable ?? Environment.GetEnvironmentVariable("PATH") ?? "").Split(':', StringSplitOptions.RemoveEmptyEntries)) yield return d;
        foreach (var d in ReadLines("/etc/paths")) yield return d;
        string[] files;
        try { files = Directory.Exists("/etc/paths.d") ? Directory.GetFiles("/etc/paths.d").Order(StringComparer.Ordinal).ToArray() : []; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { files = []; }
        foreach (var f in files)
            foreach (var d in ReadLines(f)) yield return d;
        foreach (var d in MacKnownFolders) yield return d;
    }

    private static IEnumerable<string> ReadLines(string file)
    {
        try { return File.Exists(file) ? File.ReadAllLines(file) : []; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }

    /// <summary>
    /// The path after every link in any of its components (realpath(3) on macOS and Linux), or null when no link is on
    /// the way or it cannot be followed. See <see cref="LinkedPath"/>.
    /// </summary>
    internal static string? RealPath(string path) => LinkedPath(path, UnixRealPath.Resolve, OperatingSystem.IsWindows());

    /// <summary>
    /// What the tool detection's realPath gives: <paramref name="resolve"/>'s whole-path answer (realpath(3)), so a real
    /// file reached through a linked folder (/opt/homebrew/opt/libuv/lib/libuv.1.dylib, where only opt/libuv is a link)
    /// gives its keg path; null when that is the path itself (no link anywhere) or it cannot be resolved. On Windows,
    /// or when libc cannot be loaded, the last component's link target only (null when it is no link).
    /// </summary>
    internal static string? LinkedPath(string path, Func<string, string?> resolve, bool windows)
    {
        if (!windows)
        {
            try
            {
                var resolved = resolve(path);
                return resolved is null || resolved == path ? null : resolved;
            }
            catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { }
        }
        try { return File.ResolveLinkTarget(path, returnFinalTarget: true)?.FullName; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>
    /// The core's PATH, then the machine's and the user's PATH as they are now: the core's own is the one it started
    /// with, and a tool installed while the app runs (the .NET SDK, Node.js) is only in the saved ones.
    /// </summary>
    private static string CurrentPath() => string.Join(';',
        Environment.GetEnvironmentVariable("PATH") ?? "",
        Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.Machine) ?? "",
        Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User) ?? "");
}

/// <summary>The command line shown for an agent: one per run kind (see <see cref="SandboxLauncher.DescribeAsync"/>).</summary>
/// <param name="HeadlessGroups">The headless line in parts (launcher tokens and built-in groups), for the agent editor.</param>
/// <param name="InteractiveGroups">The interactive line in parts.</param>
/// <param name="HeadlessMode">The credential mode a headless run of this agent uses (the launch's own choice).</param>
/// <param name="InteractiveMode">The credential mode a terminal session uses.</param>
public sealed record AgentCommandLines(CommandLineDescription Headless, CommandLineDescription Interactive,
    CommandLineGroups HeadlessGroups, CommandLineGroups InteractiveGroups, CredentialMode HeadlessMode, CredentialMode InteractiveMode)
{
    /// <summary>The agent's sign-in mode for the UI: "copied" when any run kind has the sign-in inside, else "held".</summary>
    public string SignInMode => AgentPresets.SignInMode(HeadlessMode) == AgentPresets.SignInCopied || AgentPresets.SignInMode(InteractiveMode) == AgentPresets.SignInCopied
        ? AgentPresets.SignInCopied : AgentPresets.SignInHeld;
}

/// <summary>A member as the launcher needs it: its policy id and its CLI preset.</summary>
/// <param name="TeamEnv">The team's environment variables (0016), given to the run under the app's own.</param>
/// <param name="Model">The member's own model (member_settings, 0006); empty or null follows the agent's default.</param>
/// <param name="Agent">The agent profile's name when it is a custom agent (recorded on the run); null = the built-in, named by its CLI.</param>
/// <param name="Custom">The custom agent's argument changes; null for a built-in.</param>
/// <param name="AgentModel">The custom agent's own default model; null for a built-in (its default is in agent_defaults).</param>
/// <param name="AllowLocalhost">The team's "Allow localhost (macOS)" (0054; off by default): given to the run's request input.</param>
public sealed record LaunchMember(long Id, string Team, string Name, AgentCli Cli, IReadOnlyDictionary<string, string>? TeamEnv = null,
    string? Model = null, string? Agent = null, ArgvCustomization? Custom = null, string? AgentModel = null, bool AllowLocalhost = false)
{
    /// <summary>The team's folder name under teams/ (teams.folder); null: the team's name.</summary>
    public string? Folder { get; init; }
}

public interface IMemberDirectory
{
    LaunchMember? Find(string team, string member);

    /// <summary>Every member of every team: the other members' folders are denied in each request.</summary>
    IReadOnlyList<PolicyMember> All();
}

/// <summary>The bus's members table (0002): cli is 'claude' or 'grok'.</summary>
public sealed class SqliteMemberDirectory(string connectionString, Agents.Profiles.IAgentResolver? agents = null, Teams.TeamEnvVault? envVault = null) : IMemberDirectory
{
    private readonly Agents.Profiles.IAgentResolver _agents = agents ?? Agents.Profiles.AgentProfileStore.ForReading(connectionString);

    public LaunchMember? Find(string team, string member) =>
        Query("WHERE t.name = $t COLLATE NOCASE AND m.name = $m COLLATE NOCASE", ("$t", team), ("$m", member)).SingleOrDefault();

    public IReadOnlyList<PolicyMember> All() => Query("").Select(m => new PolicyMember(m.Team, m.Name) { Folder = m.Folder }).ToList();

    private List<LaunchMember> Query(string where, params (string, object?)[] args)
    {
        using var c = Storage.Db.Open(connectionString);
        using var cmd = c.Command($"SELECT m.id, t.name, m.name, m.cli, t.env, s.model, t.allow_localhost, t.folder FROM members m JOIN teams t ON t.id = m.team_id LEFT JOIN member_settings s ON s.member_id = m.id {where} ORDER BY m.id;",
            args);
        using var r = cmd.ExecuteReader();
        var list = new List<LaunchMember>();
        while (r.Read())
        {
            // members.cli is a built-in's id or a custom agent's name: the custom one brings its argv changes and default model.
            var agent = Agents.Profiles.AgentResolvers.Resolve(_agents, r.GetString(3));
            list.Add(new LaunchMember(r.GetInt64(0), r.GetString(1), r.GetString(2), agent.Cli, Teams.TeamEnvVault.Read(envVault, r.StringOrNull(4)).Values,
                r.StringOrNull(5), agent.RecordedAgent, agent.Argv, agent.Custom ? agent.DefaultModel : null,
                AllowLocalhost: !r.IsDBNull(6) && r.GetInt64(6) != 0) { Folder = r.StringOrNull(7) });
        }
        return list;
    }
}

/// <summary>What one launch asks for.</summary>
/// <remarks>
/// <see cref="Subject"/>: a stand-in that is not in the members table (the Agents dialog's Test, Agents/AgentTestSessions):
/// it gets the global policy alone, like a synthetic probe, but runs the CLI itself (interactive). For an interactive
/// launch <see cref="Prompt"/> is the CLI's optional initial prompt.
/// <see cref="Tools"/>: the MCP tools the run gets at bus.yawble.internal instead of a team bus run's (the Concierge's).
/// </remarks>
public sealed record LaunchRequest(string Team, string Member, RunKind Kind, string? Prompt, RunContext? Bus, PtySize? Size = null,
    ILaunchProbe? Probe = null, LaunchMember? Subject = null, Gateway.IBusEndpoint? Tools = null);

/// <summary>How one launch ended: the card's class and reason, and the details written to the bus.</summary>
public sealed record LaunchOutcome(
    string RunKey,
    RunEnd End,
    string? Reason,
    SupervisedExit? Exit,
    IReadOnlyList<GuardrailEvent> Guardrails)
{
    /// <summary>When this run is rate limited: the instant it said to come back (null otherwise). The gateway's usage limit, or the transcript's own rate limit.</summary>
    public DateTimeOffset? RateLimitedUntil { get; init; }

    /// <summary>The provider stated <see cref="RateLimitedUntil"/>; false: nothing did, and the bus sets its escalating wait.</summary>
    public bool RateLimitKnown { get; init; } = true;

    /// <summary>The limit's kind (<see cref="UsageLimitKinds"/>); null when no limit stopped the run.</summary>
    public string? RateLimitKind { get; init; }

    /// <summary>A limit with no time to wait for (Yawble Cloud's monthly usage limit): a person acts, or the cloud accepts calls again.</summary>
    public bool UsageUntimed { get; init; }

    /// <summary>The limit's own line from the transcript, masked then cut; null when the gateway saw the limit.</summary>
    public string? RateLimitEvidence { get; init; }

    /// <summary>A rate or usage limit stopped this run (timed or untimed).</summary>
    public bool Limited => RateLimitedUntil is not null || UsageUntimed;

    /// <summary>A probe launch's own output (<see cref="LaunchRequest.Probe"/>); null for an agent run.</summary>
    public LaunchProbeOutput? ProbeOutput { get; init; }

    /// <summary>
    /// The sandbox's own coded refusal or failure, when it gave one: from the in-process library's status at spawn,
    /// or from wxc-exec's structured error line on stderr (sandbox 1.1.0). Switch on its Code; null otherwise.
    /// </summary>
    public Yawble.Core.Sandboxing.SandboxRefusal? Refusal { get; init; }

    public IReadOnlyDictionary<string, object?> Details()
    {
        var d = BaseDetails();
        if (!Limited) return d;
        // The limit's contract fields: the bus reads them to hold, escalate and resume (UsageLimitPolicy).
        d[UsageLimitFields.Kind] = RateLimitKind ?? UsageLimitKinds.Rate;
        d[UsageLimitFields.ResetKnown] = RateLimitKnown && RateLimitedUntil is not null;
        if (UsageUntimed) d[UsageLimitFields.ActionRequired] = true;
        if (RateLimitEvidence is not null) d[UsageLimitFields.Evidence] = RateLimitEvidence;
        return d;
    }

    private Dictionary<string, object?> BaseDetails() => new()
    {
        ["runKey"] = RunKey,
        ["end"] = RunEnds.Code(End),
        ["exitCode"] = Exit?.ExitCode,
        ["sandboxTimedOut"] = Exit?.SandboxTimedOut,
        ["killLatencyMs"] = Exit?.KillLatency is { } k ? (long)k.TotalMilliseconds : null,
        ["treeSurvived"] = Exit?.TreeSurvived,
        ["durationMs"] = Exit is null ? null : (long)Exit.Duration.TotalMilliseconds,
        ["guardrails"] = Guardrails.Select(g => new Dictionary<string, string> { ["kind"] = g.Kind, ["path"] = g.Path, ["action"] = g.Action }).ToList(),
        ["retryAfter"] = RateLimitedUntil?.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
        ["sandboxRefusal"] = Refusal?.WireCode,
        ["limit"] = Exit?.Limit?.Reason,
    };
}

/// <summary>
/// The sandboxed launcher: from a member and a batch to one sandbox and
/// back. Per launch: credential mode → layout → effective policy → gateway (port) → the compiled request
/// → folders and seeds → spawn (headless, or on a sandbox PTY) → supervisor (timeout, idle watchdog, Stop) →
/// post-run checks → gateway verdict → run record. The request is never edited after compiling, except by a probe
/// launch (<see cref="ILaunchProbe"/>, the guardrail check), which swaps only the command line and process.timeout.
/// </summary>
public sealed class SandboxLauncher(
    LaunchHost host,
    IMemberDirectory members,
    PolicyStore policies,
    ICredentialModes credentials,
    IRunGatewayFactory gateways,
    ISandboxBackend backend,
    RunRecordStore records,
    RunRegistry registry,
    TimeProvider? clock = null,
    SupervisorOptions? supervisorOptions = null,
    IRunTranscripts? transcripts = null,
    Agents.AgentDefaultsStore? agentDefaults = null,
    Func<int, RunTree?>? runTrees = null,
    IRunFolderHolders? runFolderHolders = null,
    Action<string>? log = null,
    Agents.ICliModelSettings? cliSettings = null,
    IDiskMeasurer? diskMeasurer = null,
    RunProfileCleanup? profileCleanup = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <summary>
    /// macOS has no PID namespace around a run, so the core follows and ends the run's processes itself
    /// (<see cref="RunTree"/>). Linux (bwrap's PID namespace) and Windows (the sandbox's own containment) need none.
    /// </summary>
    private RunTree? TreeFor(int sandboxPid) =>
        runTrees is not null ? runTrees(sandboxPid)
        : host.Os == TargetOs.MacOS && OperatingSystem.IsMacOS() ? new RunTree(MacProcessTable.Instance, sandboxPid) : null;

    /// <summary>
    /// The backstop: what still holds a run's temp folder after its tree is reaped is the run's too (a build that left
    /// the tree and its group). The given one, else macOS's libproc walk where the launcher follows the real tree.
    /// </summary>
    private IRunFolderHolders? Holders =>
        runFolderHolders ?? (runTrees is null && host.Os == TargetOs.MacOS && OperatingSystem.IsMacOS() ? MacRunFolderHolders.Instance : null);

    /// <summary>
    /// The model a member's run uses: member override > the agent's default > the model the person's own CLI settings name
    /// (~/.codex/config.toml's model and the like: the member's sandbox home has its own settings without it, so it is
    /// passed on the command line) > the CLI's own default.
    /// </summary>
    public Agents.ModelResolution ResolveModel(LaunchMember member) =>
        Agents.AgentModels.Resolve(member.Model, member.Agent is not null ? member.AgentModel : agentDefaults?.Get(member.Cli), member.Cli, cliSettings);

    /// <summary>
    /// Whether the agent still offers a model name, per base CLI (<see cref="Agents.ModelCatalog.OfferedAsync"/>); set
    /// once the catalog exists. Null: every name stands.
    /// </summary>
    public Func<AgentCli, CancellationToken, Task<Func<string, bool>>>? OfferedModels { get; set; }

    /// <summary>
    /// The model a run is launched with: <see cref="ResolveModel"/>, passing over a name the agent no longer offers
    /// (<see cref="Agents.ModelResolution.Replaced"/>), so the stale name never reaches the CLI or the gateway.
    /// </summary>
    public async Task<Agents.ModelResolution> ResolveRunModelAsync(LaunchMember member, CancellationToken ct)
    {
        var managed = Policy is { Managed: true };
        var plain = ResolveModel(member);
        if (!managed && (OfferedModels is null || plain.Source == Agents.ModelSources.Cli)) return plain;
        Func<string, bool> offered = OfferedModels is null ? (static _ => true) : await OfferedModels(member.Cli, ct);
        var agentDefault = member.Agent is not null ? member.AgentModel : agentDefaults?.Get(member.Cli);
        if (Policy is not { Managed: true } view)
            return Agents.AgentModels.Resolve(member.Model, agentDefault, () => cliSettings?.DefaultModel(member.Cli), offered);
        return Agents.AgentModels.Resolve(member.Model, agentDefault, () => cliSettings?.DefaultModel(member.Cli), offered,
            name => view.IsModelAllowed(member.Cli, name), view.DefaultModelFor(member.Cli));
    }

    /// <summary>
    /// The organization's computer policy (<see cref="PolicyView"/>): a run whose agent or model it does not allow is refused
    /// before anything starts, and a fall-through to a default never lands on a model it refuses. Null: no policy.
    /// </summary>
    public Yawble.Core.Link.PolicyView? Policy { get; set; }

    /// <summary>
    /// The model a run's record names at launch: the resolved one, except that a Grok (unified) run with none is given
    /// <see cref="AgentPresets.GrokUnifiedModel"/> (its --model and GROK_DEFAULT_MODEL), so it records that.
    /// </summary>
    public static string RecordedModel(AgentCli cli, string resolved) =>
        cli == AgentCli.GrokUnified ? AgentPresets.GrokUnifiedModel(resolved) : resolved;

    /// <summary>The credential mode a run of this CLI and kind uses (the one place it is decided; Describe uses it too).</summary>
    private CredentialMode ModeFor(AgentCli cli, RunKind kind, CredentialMode? configured)
    {
        var mode = configured ?? cli switch
        {
            AgentCli.Claude => CredentialMode.ClaudeSubscription,
            AgentCli.Grok => CredentialMode.GrokLogin,
            var other => AgentPresets.HostSignInMode(other),
        };
        // Both run kinds of Codex are gateway-held: its terminal UI reads the same config.toml as exec (chatgpt_base_url and
        // the model provider on plain-HTTP codex.yawble.internal, no WebSockets) and needs no HTTPS backend.
        // macOS: Claude's sign-in is in the login Keychain, which no sandbox is given; only the gateway-held mode exists there.
        if (mode == CredentialMode.ClaudeHostSignIn && host.Os == TargetOs.MacOS) return CredentialMode.ClaudeGatewaySignIn;
        return mode;
    }

    /// <summary>
    /// The command line the person is shown for an agent (both run kinds), built by the same function a launch uses
    /// (<see cref="AgentPresets.Arguments"/>): placeholders for the per-run values, environment variable NAMES only.
    /// </summary>
    public async Task<AgentCommandLines> DescribeAsync(AgentCli cli, string? model, ArgvCustomization? custom, CancellationToken ct) =>
        Describe(cli, model, custom, await DetectCliAsync(cli, forProbe: true, ct));

    /// <summary>
    /// <see cref="DescribeAsync(AgentCli, string?, ArgvCustomization?, CancellationToken)"/> for a CLI the caller has just
    /// detected (<paramref name="detected"/>, from the same <see cref="LaunchHost.Clis"/>), so it is not detected again.
    /// </summary>
    public AgentCommandLines Describe(AgentCli cli, string? model, ArgvCustomization? custom, DetectedCli? detected) =>
        Describe(cli, model, custom, InstallOf(cli, detected, forProbe: true));

    private AgentCommandLines Describe(AgentCli cli, string? model, ArgvCustomization? custom, CliInstall install)
    {
        string Root(string p) => host.Canonicalize is { } c ? c(p) : p;
        RunLayout LayoutFor(CredentialMode mode) => RunLayout.Standard(host.Os, Root(host.Home), Root(host.AppDataRoot), Root(host.InstallDir),
            new Policy.MemberRef("team", "member"), cli, mode is CredentialMode.ClaudeHostSignIn or CredentialMode.GrokHostSignIn or CredentialMode.CodexHostSignIn
                or CredentialMode.CopilotHostSignIn or CredentialMode.AntigravityHostSignIn ? install : install with { SignIn = null }, []);
        var configured = credentials.ModeFor(cli);
        var headlessMode = ModeFor(cli, RunKind.Headless, configured);
        var interactiveMode = ModeFor(cli, RunKind.Interactive, configured);
        var m = string.IsNullOrEmpty(model) ? null : model;
        var headless = LayoutFor(headlessMode);
        var interactive = LayoutFor(interactiveMode);
        return new AgentCommandLines(
            AgentPresets.Describe(headless, headlessMode, RunKind.Headless, m, custom),
            AgentPresets.Describe(interactive, interactiveMode, RunKind.Interactive, m, custom),
            AgentPresets.DescribeGroups(headless, headlessMode, RunKind.Headless, m, custom),
            AgentPresets.DescribeGroups(interactive, interactiveMode, RunKind.Interactive, m, custom),
            headlessMode, interactiveMode);
    }

    public RunRegistry Registry => registry;

    /// <summary>
    /// The computer policy every Yawble Agent run is held to (its file and this computer's instance id), read at each launch;
    /// null, or answering null: none, and the run gets neither variable nor file.
    /// </summary>
    public Func<YawbleAgentPolicyFile?>? YawbleAgentPolicy { get; set; }

    /// <summary>
    /// The computer policy's yolo switch, read at each launch: answering non-null (agent.noYolo on), every Yawble Agent run
    /// is refused before anything is written or started. Null, or answering null: Yawble Agent runs as usual.
    /// </summary>
    public Func<YawbleAgentNoYolo?>? YawbleAgentNoYolo { get; set; }

    /// <summary>Tests only: sees each run's input to the request compiler just before it is compiled.</summary>
    internal Action<RunSpec>? Compiling { get; set; }

    /// <summary>The host facts every run's layout is built from (the guardrail check reports on the same layout).</summary>
    public LaunchHost Host => host;

    /// <summary>The sandbox backend's short name ("yawble-ffi", "wxc-exec").</summary>
    public string BackendName => backend.Name;

    /// <summary>
    /// Detects the member's CLI now and turns it into the run's grants. A probe (the guardrail check) never runs the
    /// CLI, so a CLI that is not installed gives it a placeholder with no CLI grants instead of failing.
    /// </summary>
    public async Task<CliInstall> DetectCliAsync(AgentCli cli, bool forProbe, CancellationToken ct)
    {
        var detected = await host.Clis.DetectOneAsync(cli.Id(), ct); // that CLI only: no --version probe of the others
        return InstallOf(cli, detected, forProbe);
    }

    /// <summary>A detection turned into the run's grants (see <see cref="DetectCliAsync"/>).</summary>
    private CliInstall InstallOf(AgentCli cli, DetectedCli? detected, bool forProbe)
    {
        var id = cli.Id();
        string Root(string p) => host.Canonicalize is { } c ? c(p) : p;
        // An agent that cannot run on this system: installed or not, the run stops here with that reason.
        if (!forProbe && detected?.NotOnThisSystemReason is { } notHere)
            throw new ArgumentException($"This member's agent is '{cli.DisplayName()}'. {notHere}");
        if (detected is null || !detected.Found || detected.ExecutablePath is null)
        {
            if (forProbe)
                return CliInstall.Missing(host.Os, AgentPresets.Join(host.Os, Root(host.InstallDir), "bin"), id);
            var help = detected?.InstallHelp is { Length: > 0 } h ? " " + h : "";
            throw new ArgumentException($"{id} is not installed on this computer, so this member cannot run.{help}");
        }
        // The other build of the same command (Grok 1.0.x for the unified agent, 2.x for the legacy one): the run stops here.
        if (!forProbe && detected.WrongAgent is { } wrong)
            throw new ArgumentException($"This member's agent is '{cli.DisplayName()}', which cannot run the CLI installed here. {wrong}");
        return CliInstall.FromDetected(host.Os, Root(host.Home), detected, host.Folders ?? DiskFolders.Instance, host.Canonicalize);
    }

    public async Task<LaunchOutcome> RunAsync(LaunchRequest request, CancellationToken ct)
    {
        // The member has a launch going from here to the end of this method, however it ends: the profile cleanup leaves
        // the member alone meanwhile. The member can have several at once, so no one run's own profile is picked out;
        // when the last one ends, the member's profiles are removed (the daily sweep gets what is locked).
        var team = request.Probe?.Synthetic?.Team ?? request.Subject?.Team ?? request.Team;
        var name = request.Probe?.Synthetic?.Name ?? request.Subject?.Name ?? request.Member;
        profileCleanup?.Flags.Enter(team, name);
        try
        {
            return await RunLaunchAsync(request, ct);
        }
        finally
        {
            profileCleanup?.Flags.Exit(team, name);
            if (profileCleanup is not null && OperatingSystem.IsWindows() && host.Os == TargetOs.Windows)
                await Task.Run(() => CleanProfiles(profileCleanup, team, name), CancellationToken.None);
        }
    }

    private void CleanProfiles(RunProfileCleanup cleanup, string team, string member)
    {
        try
        {
            var stored = members.All().FirstOrDefault(m => string.Equals(m.Team, team, StringComparison.OrdinalIgnoreCase)
                && string.Equals(m.Member, member,StringComparison.OrdinalIgnoreCase))?.Folder;
            var folder = string.IsNullOrEmpty(stored) ? team : stored;
            var appData = host.Canonicalize is { } c ? c(host.AppDataRoot) : host.AppDataRoot;
            cleanup.SweepMember(team, member, RunProfileCleanup.HomeOf(appData, folder, member), includeTemp: false);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            log?.Invoke($"{team}/{member}: profile cleanup failed: {e.Message}");
        }
    }

    private async Task<LaunchOutcome> RunLaunchAsync(LaunchRequest request, CancellationToken ct)
    {
        var runKey = "r-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLowerInvariant();
        var probe = request.Probe;
        var synthetic = probe?.Synthetic ?? request.Subject;
        var member = synthetic ?? members.Find(request.Team, request.Member);
        if (member is null) return new LaunchOutcome(runKey, RunEnd.StartFailed, $"no member {request.Team}/{request.Member}", null, []);
        var cliName = member.Cli.Id();
        var kind = probe is null ? request.Kind : RunKind.Headless;
        // A probe is recorded as the headless run it is (run_records.kind is headless or interactive, 0005); its report
        // names the run key.
        var kindName = kind == RunKind.Headless ? "headless" : "interactive";
        records.Started(runKey, request.Bus?.RunId, member.Team, member.Name, cliName, kindName, backend.Name);

        LaunchOutcome Fail(string reason) => Finish(runKey, RunEnd.StartFailed, reason, null, []);

        // Windows: a build the sandbox's table says is too old (it refuses every run there) stops here, saying which build
        // it needs, for agent runs, scripts and the guardrail check alike.
        if (host.Os == TargetOs.Windows && host.WindowsBuildNow?.Invoke() is { } windowsBuild
            && WindowsBuildCheck.Check(windowsBuild) is { Supported: false, Message: { } tooOld })
            return Fail(tooOld);

        // Yawble Agent members always run with --yolo: while the computer policy turns yolo mode off, the run is refused
        // here, before any file is written, token issued or process started. Other CLIs run as usual.
        if (probe is null && member.Cli == AgentCli.YawbleAgent && this.YawbleAgentNoYolo?.Invoke() is { } noYolo)
            return Fail(noYolo.Refusal);

        // The organization's computer policy: an agent it does not allow never starts.
        if (probe is null && Policy is { Managed: true } agentGate && !agentGate.IsAgentAllowed(member.Cli))
            return Fail(agentGate.Refusal(cliName, null));

        // A probe never uses the model credential (it makes no model call), so it runs under the default mode when the
        // person has not set one up yet, and says so; an agent run cannot start without one.
        var configuredMode = credentials.ModeFor(member.Cli);
        if (configuredMode is null && probe is null && request.Subject is null)
            return Fail($"no model credential is set up for {cliName}: add one in Settings → Model credentials");
        // A model credential the app holds for this CLI that is missing or cannot be used: refused here, before anything starts.
        if (probe is null && credentials.NotReady(member.Cli) is { } notReady) return Fail(notReady);
        var mode = ModeFor(member.Cli, kind, configuredMode);
        // The temporary sign-in copy trial (off unless the core's own switch is on): its own mode, which grants no host file.
        var trial = GrokSignInTrial.Applies(host.Os, kind, probe is not null, member.Cli);
        if (trial) mode = CredentialMode.GrokUnifiedSignInCopyTrial;

        // The member's CLI as installed on this computer at launch (no pinned version, no toolchain).
        CliInstall cliInstall;
        try
        {
            cliInstall = await DetectCliAsync(member.Cli, probe is not null, ct);
        }
        catch (ArgumentException ex)
        {
            return Fail(ex.Message);
        }

        // Host sign-in: the CLI's own sign-in on this computer, found by the same detection (presence only). A run that would
        // need it and cannot have it stops here with the reason; a probe makes no model call and runs anyway.
        var credentialReady = configuredMode is not null;
        if (AgentPresets.NeedsHostSignIn(mode))
        {
            var signIn = cliInstall.SignIn;
            credentialReady = signIn is { Status: SignInStatus.SignedIn };
            // Signed in only for the sign-in copy trial's runs: any other run of Grok (unified) is not signed in.
            if (probe is null && signIn is { Reason: Agents.GrokSignInReason.TrialCopy })
                return Fail($"{cliName} is not signed in on this computer. {Agents.GrokSignIn.CursorOnlyText}");
            if (probe is null && !credentialReady)
            {
                return Fail(signIn switch
                {
                    { Status: SignInStatus.Pending } => $"{cliName} cannot run here yet: {signIn.Detail}",
                    { } s => $"{cliName} is not signed in on this computer. {s.Detail}",
                    null => $"{cliName} has no sign-in the app knows how to use on this computer",
                });
            }
        }
        // Only the host sign-in modes grant the host's sign-in files to the sandbox; the gateway-held mode checked it is there
        // (above) and grants nothing: the core reads it per request.
        // Codex, gateway-held: the person's own sign-in file, read only to build the run's placeholder (no secret in it).
        var codexHostAuth = mode == CredentialMode.CodexGatewaySignIn
            ? cliInstall.SignIn?.Files.FirstOrDefault(f => f.Present)?.Path
            : null;
        // The sign-in copy trial: the person's auth.json is read here (only read, never granted to the sandbox) and made into
        // the run's copy; the run does not start without one usable Cursor entry.
        string? trialCopy = null;
        if (trial)
        {
            var source = cliInstall.SignIn?.Files.FirstOrDefault()?.Path ?? Credentials.GrokHome.OfThisComputer().AuthFile;
            if (GrokSignInTrial.Make(GrokSignInTrial.ReadSource(source), _clock.GetUtcNow(), out trialCopy) is { } why)
                return Fail($"{cliName} cannot run the sign-in copy trial: {why}");
        }
        if (!AgentPresets.IsHostSignIn(mode)) cliInstall = cliInstall with { SignIn = null };

        // Antigravity: its sign-in is in the host's credential store; read now, written into the member's home below.
        string? antigravitySignIn = null;
        if (mode == CredentialMode.AntigravityHostSignIn && credentialReady && probe is null)
        {
            antigravitySignIn = SignInCatalog.Store.Read(SignInCatalog.AntigravityTarget);
            if (antigravitySignIn is not { Length: > 0 } || !antigravitySignIn.TrimStart().StartsWith('{'))
                return Fail($"{cliName}: its sign-in in the credential store could not be read. Run 'agy' in your own terminal and sign in.");
        }

        // Copilot: its token is in the host's credential store, which the sandbox cannot read; read it now, for this run
        // (host sign-in), or only to check GitHub still accepts it (the gateway holds it and reads it per request).
        if (mode is CredentialMode.CopilotHostSignIn or CredentialMode.CopilotGatewaySignIn && credentialReady && probe is null)
        {
            // The gateway-held mode does not carry the sign-in details here (nothing of it is granted): read it afresh.
            var stored = mode == CredentialMode.CopilotGatewaySignIn
                ? SignInCatalog.CopilotToken()
                : SignInCatalog.Store.Read(cliInstall.SignIn!.Files.First(f => f.Access == SignInAccess.HostStore).Path);
            if (stored is not { Length: > 0 } token)
                return Fail($"{cliName}: its sign-in in the credential store could not be read. Run 'copilot' in your own terminal and sign in with /login.");
            if (await Credentials.CopilotSignInCheck.IsRejectedAsync(token, ct))
                return Fail(Credentials.CopilotSignInCheck.Expired);
            if (mode == CredentialMode.CopilotHostSignIn)
                cliInstall = cliInstall with { SecretEnvironment = new Dictionary<string, string> { [AgentPresets.CopilotTokenVariable] = token } };
        }

        RunLayout layout;
        EffectivePolicy policy;
        try
        {
            // The roots are canonicalised once, so every path derived from them (env HOME/TMPDIR/PATH, the
            // CLI path, the grants) is the same canonical path the compiler and the sandbox see. Otherwise a symlinked root
            // (macOS /var -> /private/var) gives a HOME that differs from the granted workspace.
            string Root(string p) => host.Canonicalize is { } c ? c(p) : p;
            var tools = host.ToolsNow?.Invoke();
            layout = RunLayout.Standard(host.Os, Root(host.Home), Root(host.AppDataRoot), Root(host.InstallDir),
                new PolicyMember(member.Team, member.Name) { Folder = member.Folder }, member.Cli, cliInstall,
                // A probe's stand-in of the member's own team lives in the member's team folder.
                probe is null ? members.All() : [.. members.All(), .. probe.ExtraMembers.Select(e =>
                    e.Folder is null && string.Equals(e.Team, member.Team, StringComparison.OrdinalIgnoreCase) ? e with { Folder = member.Folder } : e)]) with
                {
                    HostToolFolders = tools?.PathFolders ?? host.ToolFoldersNow?.Invoke() ?? host.ToolFolders ?? [],
                    HostToolGrants = tools?.ReadOnly,
                    HostToolLinks = tools?.Links ?? [],
                    // Looked at every launch: a resolver started or stopped on the host since the last run counts.
                    ResolverMasks = host.Os == TargetOs.Linux ? LinuxResolverMasks.Present(host.RealPath ?? LinuxResolverMasks.RealPath) : [],
                };
            // macOS: each run's own short temp folder lives under the per-user temp folder.
            if (host.Os == TargetOs.MacOS)
            {
                if ((host.UserTempDir ?? RunTempFolder.DarwinUserTempDir()) is not { } userTemp)
                    return Fail("cannot lay out this run: the per-user temp folder (DARWIN_USER_TEMP_DIR) could not be read");
                layout = layout with { UserTempDir = Root(userTemp) };
            }
            // The team's shared view, once the host has made it (a member's first run makes it).
            if (synthetic is null && (host.Folders ?? DiskFolders.Instance).Exists(layout.SharedRepoCandidate))
                layout = layout with { SharedRepo = layout.SharedRepoCandidate };
            // The team's other repositories this run was prepared with (TeamRepos.PrepareAsync), those whose folders exist.
            if (synthetic is null && request.Bus?.Checkout is { Extras.Count: > 0 } checkout)
            {
                var folders = host.Folders ?? DiskFolders.Instance;
                var named = layout with { ExtraRepoNames = [.. checkout.Extras.Where(e => e.Writable).Select(e => e.Name)],
                    ReferenceRepoNames = [.. checkout.Extras.Where(e => !e.Writable).Select(e => e.Name)] };
                layout = layout with
                {
                    ExtraRepoNames = [.. named.ExtraRepoNames.Where((n, i) => folders.Exists(named.ExtraClonePaths[i]) && folders.Exists(named.ExtraSharedPaths[i]))],
                    ReferenceRepoNames = [.. named.ReferenceRepoNames.Where((n, i) => folders.Exists(named.ReferencePaths[i]))],
                };
            }
            // The team's documents, made on a member's first run (owner-only, like the member's own folders).
            if (synthetic is null && layout.TeamRoot.Length > 0)
                layout = layout with { TeamDocuments = layout.TeamDocumentsCandidate };
            // The deny list's look at the host (as DeniedLstat below): a denial through a dangling link then ".." that reads
            // as a grant refuses the run (card 1037).
            var deniedLstat = host.Os == TargetOs.Windows ? null : host.Lstat ?? DeniedLinks.HostLstat;
            var merged = synthetic is not null
                ? PolicyMerger.Merge(policies.GetGlobal(), null, null, layout, host.Canonicalize, deniedLstat: deniedLstat, atLaunch: true)
                : policies.Effective(member.Id, layout, deniedLstat: deniedLstat);
            if (merged.Violations.Count > 0) return Fail("the effective policy is refused: " + string.Join("; ", merged.Violations));
            policy = merged.Policy;
        }
        catch (Exception ex) when (ex is ArgumentException or PolicyException)
        {
            return Fail("cannot lay out this run: " + ex.Message);
        }

        var resolvedModel = await ResolveRunModelAsync(member, ct);
        // A model the policy refuses pauses the run with the reason (the stored choice is left as it is); so does a run on
        // the CLI's own default model while the policy names the models the agent may use.
        if (probe is null && Policy is { Managed: true } modelGate)
        {
            if (resolvedModel.ReplacedByPolicy) return Fail(modelGate.Refusal(cliName, resolvedModel.Replaced));
            if (!modelGate.IsModelAllowed(member.Cli, resolvedModel.Model)) return Fail(modelGate.Refusal(cliName, resolvedModel.Model));
        }
        // The sign-in copy trial runs a Grok model only (always passed with --model; the default is grok-4.7).
        if (trial && !GrokSignInTrial.IsGrokModel(GrokSignInTrial.ModelFor(resolvedModel.Model)))
            return Fail($"{cliName} cannot run the sign-in copy trial with a model that is not a Grok model");
        if (resolvedModel.Replaced is not null)
        {
            var note = Agents.AgentModels.ReplacedNote(resolvedModel, member.Cli);
            log?.Invoke($"{runKey}: {note}");
            if (request.Bus is { } said && probe is null)
            {
                try { await said.ProgressAsync(note, ct); }
                catch (Exception ex) when (ex is not OperationCanceledException) { log?.Invoke($"{runKey}: the model note was not posted: {ex.Message}"); }
            }
        }
        // A prompt too long for the command line goes to a file in the member's home; the CLI is told to read it.
        string? prompt;
        try
        {
            prompt = LongPrompt.Place(layout, request.Prompt);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Fail("the run's prompt is too long for a command line and could not be written to a file: " + ex.Message);
        }
        var activity = new RunActivity(_clock);
        // The heavy-work lease holds this run's idle watchdog while the run waits in the lease's queue.
        if (request.Bus is { } busRun && probe is null) busRun.IdleClock = activity;
        var runNumber = request.Bus?.RunId ?? LocalRunNumbers.Next();
        // The token outlives the wall-clock limit by a grace, and is revoked anyway when the gateway is disposed.
        var tokenLifetime = (probe is { OwnWallClock: true } ? probe.MaxWall : TimeSpan.FromSeconds(policy.Compute.WallTimeoutSec)) + TimeSpan.FromMinutes(5);
        IRunGateway gateway;
        try
        {
            gateway = await gateways.StartAsync(new RunIdentity(runKey, runNumber, request.Bus?.RunId, member.Team, member.Name, member.Cli, mode,
                [.. policy.AllowHosts, .. AgentPresets.PassthroughHosts(mode)], tokenLifetime, request.Bus, request.Tools), activity, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Fail("the run's gateway did not start: " + ex.Message);
        }

        // macOS: the run's own temp folder, made below once the request is compiled, removed however the run ends
        // (a crash or restart of the core leaves it to the sweep at the next start, LaunchWiring).
        string? runTemp = null;
        try
        {
            await using (gateway)
            {
                var token = gateway.RunToken;
                CompiledRun compiled;
                string requestJson;
                LaunchProbeContext? probeContext = null;
                SignInCopy? signInCopy = null;
                try
                {
                    var spec = new RunSpec
                    {
                        Layout = layout,
                        Credential = mode,
                        Kind = kind,
                        Prompt = prompt,
                        Model = string.IsNullOrEmpty(resolvedModel.Model) ? null : resolvedModel.Model,
                        Custom = member.Custom,
                        RunId = runKey,
                        SessionId = Guid.NewGuid().ToString(),
                        RunToken = token,
                        GatewayPort = gateway.Port,
                        TeamEnv = member.TeamEnv,
                        // The team's "Allow localhost (macOS)"; the compiler uses it for macOS requests only.
                        AllowLocalhost = member.AllowLocalhost,
                        // Linux and macOS: the deny list is looked at on the host at every launch (a link mended or
                        // broken since the last run counts).
                        DeniedLstat = host.Os == TargetOs.Windows ? null : host.Lstat ?? DeniedLinks.HostLstat,
                        // Read the web: the CA's public certificate and the env that points the run's clients at it,
                        // only when this run's team has it on (the gateway factory decided, GatewayRunFactory).
                        ReadWeb = gateway.ReadWeb,
                        // The computer policy this Yawble Agent run is held to, as it is now.
                        YawbleAgentPolicy = layout.Cli == AgentCli.YawbleAgent ? this.YawbleAgentPolicy?.Invoke() : null,
                        // Read again: a policy applied since the check above is refused by the compiler's invariants.
                        YawbleAgentNoYolo = layout.Cli == AgentCli.YawbleAgent ? this.YawbleAgentNoYolo?.Invoke() : null,
                    };
                    Compiling?.Invoke(spec);
                    compiled = SandboxRequestCompiler.Compile(policy, spec, host.Canonicalize);
                    foreach (var change in compiled.DeniedChanges) log?.Invoke($"{runKey}: {change.Describe()}");
                    // What this run really ran with, for the run's record (and cost over time): agent, resolved model, CLI version, argv.
                    records.RanWith(runKey, member.Agent ?? cliName, RecordedModel(member.Cli, resolvedModel.Model), resolvedModel.Source, cliInstall.Version,
                        Agents.RunArgv.ForRecord(compiled.Argv, prompt, [token, .. layout.CliInstall.SecretEnvironment.Values, AgentPresets.CopilotPlaceholder(token)]));
                    if (request.Bus?.Checkout?.CloneBaseCommit is { } cloneBase) records.BaseCommit(runKey, cloneBase);
                    gateway.Configure(compiled.Gateway);
                    // Yawble Agent: an earlier run's computer policy file goes first, so this run's is written fresh (never
                    // merged into what a run left there) and a run without a policy finds none.
                    if (layout.Cli == AgentCli.YawbleAgent && Ops.HostWrites.Exists(layout.Workspace, AgentPresets.YawbleAgentPolicyPath(layout)))
                        Ops.HostWrites.Delete(layout.Workspace, AgentPresets.YawbleAgentPolicyPath(layout));
                    RunFolders.Prepare(layout, compiled.Seeds);
                    // Read the web off for this run: an earlier run's CA files (public certificates) are removed, so a
                    // client that looks for them by name finds none.
                    if (spec.ReadWeb is null)
                        foreach (var file in new[] { SandboxRequestCompiler.ReadWebCaFile(layout), SandboxRequestCompiler.ReadWebBundleFile(layout) })
                            if (Ops.HostWrites.Exists(layout.Workspace, file)) Ops.HostWrites.Delete(layout.Workspace, file);
                    if (spec.RunTemp is { } folder)
                    {
                        runTemp = folder;
                        RunTempFolder.Create(folder, host.RunTempOwner);
                    }
                    // Codex, gateway-held: the placeholder replaces whatever is there (an earlier run's copy of the real sign-in).
                    // A terminal session gets the run token as an API key: Codex's terminal UI exits on the ChatGPT-shaped
                    // one, whose account it cannot read through the plain-http gateway host (TerminalPlaceholderAuthJson).
                    if (mode == CredentialMode.CodexGatewaySignIn)
                    {
                        var hostSession = codexHostAuth is null ? null : new Credentials.CodexHostSession(codexHostAuth, () => null);
                        var placeholder = hostSession is null ? null
                            : (kind == RunKind.Interactive ? hostSession.TerminalPlaceholderAuthJson(token) : hostSession.PlaceholderAuthJson(token))
                              ?? throw new InvalidOperationException("Codex's sign-in on this computer could not be read: run 'codex login' in your own terminal");
                        Ops.HostWrites.WriteAllText(layout.Workspace, AgentPresets.CodexAuthFile(layout), placeholder ?? "{}");
                    }
                    // Codex: a copy of the person's sign-in in the member's own Codex home (copied back if refreshed).
                    if (probe is null && layout.CliInstall.SignInCopies.Count > 0)
                        signInCopy = await SignInCopy.PrepareAsync(layout, _clock, log is null ? null : line => log($"{runKey}: {line}"), ct);
                    // Antigravity: the person's sign-in where agy reads it when the OS store is denied (the member's own home).
                    // It is removed when the run ends (the finally below).
                    if (antigravitySignIn is not null)
                        Ops.HostWrites.WriteAllText(layout.Workspace, AgentPresets.AntigravityTokenFile(layout), antigravitySignIn);
                    // Any other CLI: a copy an earlier Antigravity run of this member left (a crash, the app closed mid-run)
                    // goes before this run starts; a run that would find it is not started.
                    if (mode != CredentialMode.AntigravityHostSignIn && AntigravitySignInFile.Remove(layout) is { } left)
                        throw new InvalidOperationException(left + ", so this run is not started");
                    // The sign-in copy trial: this run's copy in its own Grok home (removed when the run ends, the finally below);
                    // for any other run, a copy an earlier trial run left (a crash) goes first, with or without the switch.
                    if (trialCopy is not null)
                        Ops.HostWrites.WriteAllText(layout.Workspace, GrokSignInTrial.FileOf(layout), trialCopy);
                    else if (GrokSignInTrial.Remove(layout) is { } leftTrial)
                        throw new InvalidOperationException(leftTrial + ", so this run is not started");
                    // Yawble Agent: a Yawble Cloud sign-in in its home would move its loop to the cloud and turn the bus off.
                    // None is ever seeded; one an earlier run left (the agent itself signed in) goes before this run starts.
                    if (layout.Cli == AgentCli.YawbleAgent && YawbleAgentCloudToken.Remove(layout) is { } cloudToken)
                        throw new InvalidOperationException(cloudToken + ", so this run is not started");
                    var submitted = compiled.Request;
                    if (probe is not null)
                    {
                        probeContext = new LaunchProbeContext(runKey, runNumber, layout, policy, mode, credentialReady, gateway.Port,
                            (JsonObject)compiled.Request.DeepClone());
                        submitted = probe.Rewrite(probeContext);
                    }
                    requestJson = submitted.ToJsonString(SandboxJson.Compact);
                }
                catch (LaunchProbeRefusedException ex)
                {
                    if (signInCopy is not null) await signInCopy.DisposeAsync();
                    return Fail(ex.Message);
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or PolicyException or IOException or UnauthorizedAccessException)
                {
                    if (signInCopy is not null) await signInCopy.DisposeAsync();
                    return Fail("the run could not be prepared: " + ex.Message);
                }
                // After the run (or a failed start): a refreshed sign-in goes back to the host, and the lease is released.
                await using var signInCopyBack = signInCopy;

                // A credentials file left by an earlier, crashed run is removed before this one starts.
                var guardrails = new List<GuardrailEvent>(PostRunChecks.PreRun(layout, mode));

                ISandboxProcess process;
                try
                {
                    activity.Touch();
                    process = kind == RunKind.Headless
                        ? backend.Spawn(requestJson)
                        : backend.SpawnWithPty(requestJson, request.Size ?? PtySize.Default);
                }
                catch (SandboxStartException ex)
                {
                    return Finish(runKey, RunEnd.StartFailed, ExplainRefusal(ex.Refusal) ?? ex.Message, null, guardrails, ex.Refusal);
                }

                using (process)
                // A probe's output is its result, not the member's terminal: no transcript for it.
                await using (var transcript = probe is null ? OpenTranscript(runNumber, member) : null)
                {
                    records.Spawned(runKey, process.Id);
                    var output = new RunOutputBuffer();
                    if (transcript is not null) output.Data += transcript.Write;
                    // A probe keeps stderr apart; an agent run's two streams are one terminal.
                    var errors = probe is null ? null : new RunOutputBuffer();
                    // An interactive session waits on the person, not on progress calls: no idle watchdog for it. A probe
                    // makes no progress calls and is bounded by its own wall clock instead.
                    var idle = kind == RunKind.Headless && probe is null ? compiled.Compute.IdleTimeoutSec : 0;
                    var probeWall = probe is null ? 0 : (int)Math.Min(int.MaxValue, Math.Ceiling(probe.MaxWall.TotalSeconds));
                    var wall = probe is null ? compiled.Compute.WallTimeoutSec
                        : probe.OwnWallClock ? probeWall
                        : Math.Min(compiled.Compute.WallTimeoutSec, probeWall);
                    if (probe?.Output is { } sink)
                    {
                        output.Data += sink;
                        errors!.Data += probe.ErrorOutput ?? sink;
                    }
                    // A headless agent run ends once the CLI's final answer is out, even if a leftover process keeps the CLI
                    // waiting (FinalAnswer). Not for a probe (its script is not a CLI) nor an interactive session.
                    var answer = kind == RunKind.Headless && probe is null && FinalAnswer.Detects(member.Cli) ? new FinalAnswer(member.Cli, _clock) : null;
                    if (answer is not null) output.Data += answer.Write;
                    // The disk quota: the member's folder (its clones, home and temp folder are all under it), not a probe's.
                    var disk = probe is null && compiled.Compute.DiskMb is { } diskMb
                        ? new DiskQuota([layout.MemberRoot], diskMb, diskMeasurer, _clock, supervisorOptions?.DiskEvery)
                        : null;
                    // The run's temp folder goes only once its processes are gone (a live build holds sockets in it), and
                    // before the run is reported done.
                    var tree = TreeFor(process.Id);
                    var supervisor = new RunSupervisor(process, wall, idle, activity, output, _clock, supervisorOptions, errors,
                        answer is null ? null : () => answer.At, tree,
                        () => { if (runTemp is not null) RunTempFolder.Remove(runTemp); },
                        Holders, runTemp, log is null ? null : line => log($"{runKey}: {line}"), disk);
                    var live = new LiveRun(runKey, request.Bus?.RunId, member.Team, member.Name, kind, process, supervisor, output, tree);
                    registry.Add(live);
                    SupervisedExit exit;
                    try
                    {
                        exit = await supervisor.RunAsync(ct);
                    }
                    finally
                    {
                        registry.Remove(live);
                    }
                    // A run stopped on a hard limit says so at the end of its own output too, not only on its card.
                    if (exit.Limit is { } hit) output.Write(System.Text.Encoding.UTF8.GetBytes($"\r\n[yawble] {hit.Reason}\r\n"));

                    guardrails.AddRange(PostRunChecks.Run(layout, mode, token));
                    var verdict = gateway.Verdict();
                    // A Grok run launched on the CLI's own default: the record names the model its model requests used.
                    if (member.Cli is AgentCli.Grok or AgentCli.GrokUnified && gateway.ModelUsed is { Length: > 0 } used)
                        records.ModelUsed(runKey, used);
                    var end = exit.End;
                    // wxc-exec refuses a request with a structured error line on stderr and its code's exit code; it
                    // shares stderr with the workload, so only the last such line that agrees with the exit code counts.
                    // A run stopped on a hard limit (exit.Limit) ends on that limit: never a refusal, a credential or a usage limit.
                    var refusal = end == RunEnd.Failed && exit.Limit is null && backend.ExecutorReportsOnStderr
                        ? Yawble.Core.Sandboxing.SandboxDiagnostics.ExecutorRefusal((errors ?? output).Snapshot(), exit.ExitCode)
                        : null;
                    // A code refused before launch means the agent never started: the run did not start, as on the
                    // in-process route. backend_error can come from an accepted run, so that run stays failed.
                    if (refusal is not null && refusal.Code.RefusedBeforeLaunch()) end = RunEnd.StartFailed;
                    // grok -p exits 0 on a revoked credential: the gateway's log decides, not the exit code.
                    if (end is RunEnd.Completed or RunEnd.Failed && refusal is null && exit.Limit is null && verdict.CredentialRejected) end = RunEnd.Credential;
                    var reason = ExplainRefusal(refusal) ?? refusal?.Describe() ?? ReasonFor(end, exit, compiled.Compute with { WallTimeoutSec = wall }, verdict.Reason);
                    // A usage limit the gateway already recorded keeps its time and the reason above. A transcript that
                    // ends on a rate limit, and only that, sets the same instant on the record and the bus before Finish.
                    DateTimeOffset? limitedUntil = null;
                    var limitKnown = true;
                    string? limitKind = null, limitEvidence = null;
                    var untimed = false;
                    if (end == RunEnd.Failed && refusal is null && exit.Limit is null)
                    {
                        limitedUntil = verdict.RateLimitedUntil;
                        limitKnown = verdict.RateLimitKnown;
                        limitKind = verdict.RateLimitKind;
                        untimed = verdict.UsageUntimed;
                        if (limitedUntil is null && !untimed
                            && TranscriptRateLimit.Read(System.Text.Encoding.UTF8.GetString(output.Snapshot()), end, exit.ExitCode,
                                exit.Limit is not null, refusal is not null, gatewayUntil: null, _clock.GetUtcNow()) is { } rate)
                        {
                            limitedUntil = rate.Until;
                            limitKnown = rate.Known;
                            limitKind = rate.Kind;
                            limitEvidence = rate.Evidence;
                            reason = rate.Reason;
                        }
                    }
                    var outcome = Finish(runKey, end, reason, exit, guardrails, refusal)
                        with
                        {
                            RateLimitedUntil = limitedUntil, RateLimitKnown = limitKnown, RateLimitKind = limitKind,
                            UsageUntimed = untimed, RateLimitEvidence = limitEvidence,
                        };
                    return probeContext is null ? outcome : outcome with
                    {
                        ProbeOutput = new LaunchProbeOutput(runNumber, mode, credentialReady,
                            System.Text.Encoding.UTF8.GetString(output.Snapshot()), System.Text.Encoding.UTF8.GetString(errors!.Snapshot()),
                            JsonNode.Parse(requestJson)!.AsObject()),
                    };
                }
            }
        }
        finally
        {
            if (runTemp is not null) RunTempFolder.Remove(runTemp);
            // Antigravity: the copy of the person's Google sign-in goes however the run ends (done, failed, stopped,
            // cancelled, or a start that failed after the write); one that cannot be removed is logged, and the next run
            // of this member on another CLI is not started while it is there.
            if (mode == CredentialMode.AntigravityHostSignIn && AntigravitySignInFile.Remove(layout) is { } left)
                log?.Invoke($"{runKey}: {left}");
            // The sign-in copy trial: the copy goes however the run ends; one that cannot be removed is logged (no value in it),
            // and the next run of this member is not started while it is there.
            if (trial && GrokSignInTrial.Remove(layout) is { } leftCopy)
                log?.Invoke($"{runKey}: {leftCopy}");
        }
    }

    private IRunTranscript? OpenTranscript(long runNumber, LaunchMember member)
    {
        try
        {
            return transcripts?.Open(runNumber, member.Team, member.Name);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null; // a transcript is a record, not a reason to refuse the run
        }
    }

    /// <summary>
    /// Windows: the plain message for a sandbox refusal that says this host cannot run it
    /// (<see cref="WindowsBuildCheck.ExplainRefusal(SandboxRefusal?, WindowsBuild?, IReadOnlyList{WindowsReleaseLine}?)"/>),
    /// with this PC's build read now (<see cref="LaunchHost.WindowsBuildNow"/>, null when it cannot be read). Null for any
    /// other code, no refusal (the app's own problem), another OS, or a host without the build check: today's reason stays.
    /// </summary>
    private string? ExplainRefusal(SandboxRefusal? refusal) =>
        host.Os == TargetOs.Windows && host.WindowsBuildNow is { } buildNow && WindowsBuildCheck.IsHostRefusal(refusal)
            ? WindowsBuildCheck.ExplainRefusal(refusal, buildNow())
            : null;

    private LaunchOutcome Finish(string runKey, RunEnd end, string? reason, SupervisedExit? exit, IReadOnlyList<GuardrailEvent> guardrails,
        Yawble.Core.Sandboxing.SandboxRefusal? refusal = null)
    {
        records.Ended(runKey, end, exit, reason, guardrails);
        return new LaunchOutcome(runKey, end, reason, exit, guardrails) { Refusal = refusal };
    }

    private static string? ReasonFor(RunEnd end, SupervisedExit exit, ComputeLimits limits, string? credentialReason = null)
    {
        // A hard limit (the backend's, or the disk quota) is the run's end reason, word for word.
        var reason = exit.Limit is { } limit ? limit.Reason : end switch
        {
            RunEnd.Completed => null,
            RunEnd.Failed => $"the agent CLI exited with code {exit.ExitCode}",
            RunEnd.Timeout => $"timeout: ended at the {limits.WallTimeoutSec} s wall-clock limit",
            RunEnd.Idle => $"idle: no progress for {limits.IdleTimeoutSec} s",
            RunEnd.Stopped => "stopped by the person",
            RunEnd.Interrupted => "interrupted: the core stopped while this run was running",
            RunEnd.Credential => credentialReason ?? GatewayVerdict.CredentialReason,
            _ => end.ToString(),
        };
        if (exit.EndedAfterAnswer && exit.Limit is null)
            reason = "the agent gave its final answer but did not exit (a leftover process kept it waiting), so its sandbox was ended";
        if (exit.LeftBehind > 0)
            reason = (reason is null ? "" : reason + "; ") + $"{exit.LeftBehind} of the run's processes were still running after SIGTERM and SIGKILL";
        else if (exit.TreeSurvived)
            reason =(reason is null ? "" : reason + "; ") + "the sandbox was not gone within 5 s of the kill, so its handle was freed";
        reason = ShownWindows.WithShown(reason, exit.WindowShown);
        return reason;
    }

}

/// <summary>Run numbers for runs with no bus run: negative, and unique across core restarts (time-seeded).</summary>
public static class LocalRunNumbers
{
    private static long s_last = -DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1000;

    public static long Next() => Interlocked.Decrement(ref s_last);
}

/// <summary>
/// The member's three folders and the seeded config. Owner-only on Unix. An agent writes the member's home, so every
/// seed is written through <see cref="Ops.HostWrites"/>: no link an earlier run left there is followed.
/// </summary>
public static class RunFolders
{
    /// <summary>A file a CLI keeps there is merged with its seed up to this size; a larger one is replaced by the seed.</summary>
    public const long MaxMergedBytes = 16 * 1024 * 1024;

    public static void Prepare(RunLayout layout, IReadOnlyList<SeedFile> seeds)
    {
        foreach (var dir in layout.ImplicitReadwrite) CreateOwnerOnly(dir);
        // Windows: in a ProcessContainer, Windows itself points TEMP, TMP and LOCALAPPDATA at
        // <LOCALAPPDATA>\Packages\<container>\AC\Temp and creates it only if <LOCALAPPDATA> exists. Without it the
        // temp folder is missing, and a CLI that needs one fails (Grok's interactive session cannot
        // make its session folder, so every tool fails "workspace session not found ... call bind_local_session()").
        if (layout.Os == TargetOs.Windows)
            foreach (var sub in new[] { "Local", "Roaming" }) CreateOwnerOnly(Path.Combine(layout.Workspace, "AppData", sub));
        // Only the seed files of the other CLIs. A path this run writes stays, so its JSON merge still runs.
        RemoveOtherCliSeeds(layout, seeds);
        foreach (var seed in seeds)
        {
            Ops.HostWrites.CreateDirectory(layout.Workspace, Path.GetDirectoryName(seed.Path)!);
            Ops.HostWrites.WriteAllText(layout.Workspace, seed.Path, MergeJsonSeed(seed, layout.Workspace));
        }
    }

    /// <summary>
    /// Removes the seed files <see cref="AgentPresets.SeedPaths"/> names, except the paths <paramref name="seeds"/>
    /// writes. A missing path stays missing. A plain folder at the path is left in place, tree and all. A link at the
    /// path is removed and what it points at stays. A parent folder that is a link is not followed, and that refusal
    /// does not stop the run.
    /// </summary>
    private static void RemoveOtherCliSeeds(RunLayout layout, IReadOnlyList<SeedFile> seeds)
    {
        var own = new HashSet<string>(seeds.Select(s => s.Path), new PolicyPaths(layout.Os, layout.Home).Comparer);
        foreach (var path in AgentPresets.SeedPaths(layout))
        {
            if (own.Contains(path)) continue;
            try
            {
                // A plain folder is not a file and not a link, so this is false and the tree stays.
                if (!Ops.HostWrites.Exists(layout.Workspace, path)) continue;
                Ops.HostWrites.Delete(layout.Workspace, path);
            }
            catch (Ops.HostWriteRefusedException)
            {
                // A folder on the path is a link. Leave this path.
            }
        }
    }

    /// <summary>
    /// A JSON seed is merged into what the CLI already wrote there (Claude keeps its own state in .claude.json),
    /// with the seed's keys winning; anything else is written as is. What is there is read only when it is a plain
    /// file below <paramref name="root"/>: a link there could name any file of the person's, whose content would then
    /// land in the member's home, so it is not read and the seed alone is written.
    /// </summary>
    public static string MergeJsonSeed(SeedFile seed, string root)
    {
        if (!seed.Path.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) return seed.Content;
        try
        {
            if (Ops.HostWrites.Read(root, seed.Path, MaxMergedBytes) is not { } kept) return seed.Content;
            if (JsonNode.Parse(kept) is not JsonObject existing || JsonNode.Parse(seed.Content) is not JsonObject wanted)
                return seed.Content;
            Merge(existing, wanted);
            return existing.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
        }
        catch (Exception e) when (e is System.Text.Json.JsonException or Ops.HostWriteRefusedException)
        {
            return seed.Content;
        }
    }

    private static void Merge(JsonObject target, JsonObject source)
    {
        foreach (var (key, value) in source.ToList())
        {
            if (value is JsonObject child && target[key] is JsonObject existing) Merge(existing, child);
            else target[key] = value?.DeepClone();
        }
    }

    private static void CreateOwnerOnly(string dir)
    {
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(dir);
        else Directory.CreateDirectory(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }
}
