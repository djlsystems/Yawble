namespace Yawble.Core.Integrations;

public enum CliLookupOs { Windows, Mac, Linux }

/// <summary>
/// What the lookup reads from the computer: the OS, the PATH, the PATHEXT, a file's lines, a folder's files, and whether a
/// file or folder is there. Tests pass their own, so every case runs on any OS.
/// </summary>
public sealed record CliLookupHost(
    CliLookupOs Os,
    Func<string?> PathVariable,
    Func<string?> PathExt,
    Func<string, IReadOnlyList<string>> ReadLines,
    Func<string, IReadOnlyList<string>> FilesIn,
    Func<string, bool> FileExists,
    Func<string, bool> FolderExists,
    Func<string, bool>? CanRun = null)
{
    /// <summary>Whether a file can be run (macOS and Linux: an execute permission). A host that gives none runs any file it has.</summary>
    public bool IsExecutable(string file) => CanRun?.Invoke(file) ?? true;

    public static CliLookupHost ForThisComputer { get; } = new(
        OperatingSystem.IsWindows() ? CliLookupOs.Windows : OperatingSystem.IsMacOS() ? CliLookupOs.Mac : CliLookupOs.Linux,
        () => Environment.GetEnvironmentVariable("PATH"),
        () => Environment.GetEnvironmentVariable("PATHEXT"),
        CliLookup.ReadLinesOrEmpty,
        CliLookup.FilesInOrEmpty,
        File.Exists,
        Directory.Exists,
        CliLookup.CanRunOnThisComputer);
}

/// <summary>
/// Finds a CLI the way the person's terminal does. macOS and Linux: the app's PATH first (a Dock-started app has a short
/// one), then /etc/paths, /etc/paths.d/* (sorted), then the known folders (Homebrew's). Windows: the folders on PATH, with
/// the PATHEXT extensions. A found path is returned as it is, links not resolved. No shell is started.
/// </summary>
public static class CliLookup
{
    /// <summary>Homebrew's folders on Apple silicon and Intel, and the folder the nodejs.org installer and many tools use.</summary>
    public static IReadOnlyList<string> MacKnownFolders { get; } = ["/opt/homebrew/bin", "/usr/local/bin"];

    public static IReadOnlyList<string> LinuxKnownFolders { get; } = ["/home/linuxbrew/.linuxbrew/bin", "/usr/local/bin"];

    public static string? Find(string name) => Find(name, CliLookupHost.ForThisComputer);

    /// <summary>The executable for a name, or null. A name that is a full path is returned when the file is there.</summary>
    public static string? Find(string name, CliLookupHost host)
    {
        if (IsFullPath(name, host.Os)) return host.FileExists(name) ? name : null;
        if (host.Os == CliLookupOs.Windows)
        {
            var exts = (host.PathExt() ?? ".COM;.EXE;.BAT;.CMD").Split(';', StringSplitOptions.RemoveEmptyEntries);
            foreach (var dir in (host.PathVariable() ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                foreach (var ext in exts)
                {
                    try
                    {
                        var candidate = CombineWindows(dir.Trim('"'), name + ext.ToLowerInvariant());
                        if (host.FileExists(candidate)) return candidate;
                    }
                    catch (ArgumentException) { }
                }
            }
            return null;
        }
        foreach (var dir in Folders(host))
        {
            try
            {
                var candidate = dir.TrimEnd('/') + "/" + name;
                if (host.FileExists(candidate)) return candidate;
            }
            catch (ArgumentException) { }
        }
        return null;
    }

    /// <summary>
    /// The folders the lookup searches, in order, each once. Windows: the folders on PATH. macOS and Linux: PATH,
    /// /etc/paths, /etc/paths.d/*, then the known folders. Relative entries from the /etc files are left out.
    /// </summary>
    public static IReadOnlyList<string> Folders(CliLookupHost host)
    {
        var seen = new HashSet<string>(host.Os == CliLookupOs.Windows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var list = new List<string>();
        void Add(string? folder)
        {
            var f = folder?.Trim().Trim('"');
            if (string.IsNullOrEmpty(f)) return;
            var key = f.Length > 1 ? f.TrimEnd('/', '\\') : f;
            if (seen.Add(key)) list.Add(f);
        }
        foreach (var d in (host.PathVariable() ?? "").Split(host.Os == CliLookupOs.Windows ? ';' : ':', StringSplitOptions.RemoveEmptyEntries)) Add(d);
        if (host.Os == CliLookupOs.Windows) return list;
        foreach (var d in EtcPathsFolders(host.ReadLines, host.FilesIn)) if (d.TrimStart().StartsWith('/')) Add(d);
        foreach (var d in KnownFolders(host.Os)) Add(d);
        return list;
    }

    /// <summary>The known folders searched last on macOS and Linux (none on Windows).</summary>
    public static IReadOnlyList<string> KnownFolders(CliLookupOs os) =>
        os == CliLookupOs.Mac ? MacKnownFolders : os == CliLookupOs.Linux ? LinuxKnownFolders : [];

    /// <summary>
    /// What a person reads when a CLI is not found, built from the same folder lists <see cref="Folders"/> searches: on macOS and
    /// Linux the PATH the app started with (its folders are not printed), /etc/paths, /etc/paths.d and the known folders by
    /// name; on Windows the folders on PATH. It says the file can be chosen in the Yawble window on this computer.
    /// </summary>
    public static string NotFoundSentence(string name, CliLookupHost host)
    {
        string where;
        if (host.Os == CliLookupOs.Windows)
            where = Folders(host).Count == 0 ? "PATH, which lists no folders" : "the folders on PATH";
        else where = "the PATH Yawble started with, in /etc/paths and /etc/paths.d, and in " + string.Join(" and ", KnownFolders(host.Os));
        return $"{NotFoundStart}{name}. It looked in {where}. {ChooseOffer}.";
    }

    public static string NotFoundSentence(string name) => NotFoundSentence(name, CliLookupHost.ForThisComputer);

    /// <summary>What a person can do about a CLI that was not found, without the full stop: every such sentence says it in these words.</summary>
    public const string ChooseOffer = "You can choose its file in the Yawble window on this computer";

    /// <summary>How <see cref="NotFoundSentence(string, CliLookupHost)"/> begins; <see cref="IsNotFoundSentence"/> recognises it.</summary>
    public const string NotFoundStart = "Yawble did not find ";

    /// <summary>Whether a text is the sentence for a CLI that was not found.</summary>
    public static bool IsNotFoundSentence(string? text) => text is not null && text.StartsWith(NotFoundStart, StringComparison.Ordinal);

    /// <summary>
    /// Why a file the person chose cannot be the CLI <paramref name="name"/>, or null when it can: not a full path, a folder,
    /// no file there, a file of another name (any letter case; on Windows the name with a PATHEXT ending), or on macOS and
    /// Linux a file that is not executable. Reads only through <paramref name="host"/>.
    /// </summary>
    public static string? ChosenProblem(string name, string path, CliLookupHost host)
    {
        var windows = host.Os == CliLookupOs.Windows;
        if (!IsFullPath(path, host.Os))
            return $"{path} is not a full path: give the whole path of the file, from the top of the drive or from /";
        if (host.FolderExists(path)) return $"{path} is a folder: choose the program file inside it";
        if (!host.FileExists(path)) return $"There is no file at {path}";
        var file = path[(path.LastIndexOfAny(windows ? ['/', '\\'] : ['/']) + 1)..];
        var named = windows
            ? (host.PathExt() ?? ".COM;.EXE;.BAT;.CMD").Split(';', StringSplitOptions.RemoveEmptyEntries)
                .Any(ext => string.Equals(file, name + ext.Trim(), StringComparison.OrdinalIgnoreCase))
            : string.Equals(file, name, StringComparison.OrdinalIgnoreCase);
        if (!named) return $"The file is named {file}, which is not {name}: choose the file that is {name}" + (windows ? " (its name with an ending such as .exe or .cmd)" : "");
        if (!windows && !host.IsExecutable(path)) return $"{path} is not an executable file";
        return null;
    }

    /// <summary>The lines of /etc/paths, then of each file of /etc/paths.d (sorted by name), as they are written.</summary>
    public static IEnumerable<string> EtcPathsFolders(Func<string, IReadOnlyList<string>> readLines, Func<string, IReadOnlyList<string>> filesIn)
    {
        foreach (var d in readLines("/etc/paths")) yield return d;
        foreach (var f in filesIn("/etc/paths.d").Order(StringComparer.Ordinal))
            foreach (var d in readLines(f)) yield return d;
    }

    /// <summary>
    /// A child's PATH on macOS and Linux: <paramref name="current"/> as it is, then the program's own folder and the
    /// lookup's folders that exist and are not on it yet, appended (never put first). Windows, or nothing to add: unchanged.
    /// </summary>
    public static string? ChildPath(string? current, string program, CliLookupHost host)
    {
        if (host.Os == CliLookupOs.Windows || current is null) return current;
        var have = new HashSet<string>(
            current.Split(':', StringSplitOptions.RemoveEmptyEntries).Select(Normal), StringComparer.Ordinal);
        var add = new List<string>();
        void Add(string? folder)
        {
            if (string.IsNullOrEmpty(folder) || !folder.StartsWith('/')) return;
            if (have.Add(Normal(folder)) && host.FolderExists(folder)) add.Add(folder);
        }
        if (IsFullPath(program, host.Os) && program.LastIndexOf('/') is > 0 and var slash) Add(program[..slash]);
        foreach (var f in Folders(host)) Add(f);
        return add.Count == 0 ? current : (current.Length == 0 ? "" : current.TrimEnd(':') + ":") + string.Join(':', add);
    }

    /// <summary>Appends to the PATH of a child about to start (<see cref="ChildPath"/>); no PATH there: nothing is added.</summary>
    public static void ExtendChildPath(IDictionary<string, string?> environment, string program) =>
        ExtendChildPath(environment, program, CliLookupHost.ForThisComputer);

    public static void ExtendChildPath(IDictionary<string, string?> environment, string program, CliLookupHost host)
    {
        if (host.Os == CliLookupOs.Windows || !environment.TryGetValue("PATH", out var current)) return;
        if (ChildPath(current, program, host) is { } path) environment["PATH"] = path;
    }

    /// <summary>
    /// The name to start for a CLI: on macOS and Linux the file the lookup found, else the name; on Windows the name, but for
    /// az the az.cmd the lookup found: Windows starts only an .exe by its name, and the Azure CLI installs an az.cmd.
    /// </summary>
    public static string StartName(string name, CliLookupHost host)
    {
        if (host.Os != CliLookupOs.Windows) return Find(name, host) ?? name;
        return string.Equals(name, "az", StringComparison.OrdinalIgnoreCase) && Find(name, host) is { } found
            && (found.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) || found.EndsWith(".bat", StringComparison.OrdinalIgnoreCase)) ? found : name;
    }

    /// <summary>Whether a path is a full one on that OS (macOS and Linux: from /), whatever OS runs the code.</summary>
    private static bool IsFullPath(string path, CliLookupOs os) => os == CliLookupOs.Windows ? IsFullWindowsPath(path) : path.StartsWith('/');

    private static bool IsWindowsSeparator(char c) => c is '\\' or '/';

    /// <summary>
    /// Whether a path is a full one by the Windows rules, whatever OS runs the code: a drive letter, a colon and a separator, or
    /// two separators, or \?. Not C:gh.exe, \t\gh.exe, /t/gh.exe or t\gh.exe.
    /// </summary>
    public static bool IsFullWindowsPath(string path)
    {
        if (path.Length < 2) return false;
        if (IsWindowsSeparator(path[0])) return path[1] == '?' || IsWindowsSeparator(path[1]);
        return path.Length >= 3 && path[1] == ':' && IsWindowsSeparator(path[2]) && char.IsAsciiLetter(path[0]);
    }

    /// <summary>
    /// Joins a folder and a name by the Windows rules, whatever OS runs the code: a rooted name (starts with a separator, or has
    /// a colon second) is returned alone, an empty folder gives the name, a folder ending in \ or / gets no second separator.
    /// </summary>
    public static string CombineWindows(string folder, string name)
    {
        if (folder.Length == 0) return name;
        if (name.Length == 0) return folder;
        if (IsWindowsSeparator(name[0]) || (name.Length >= 2 && name[1] == ':')) return name;
        return IsWindowsSeparator(folder[^1]) ? folder + name : folder + "\\" + name;
    }
    private static string Normal(string folder) => folder.Length > 1 ? folder.TrimEnd('/') : folder;

    internal static bool CanRunOnThisComputer(string file)
    {
        if (OperatingSystem.IsWindows()) return true;
        try { return (File.GetUnixFileMode(file) & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    internal static IReadOnlyList<string> ReadLinesOrEmpty(string file)
    {
        try { return File.Exists(file) ? File.ReadAllLines(file) : []; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }

    internal static IReadOnlyList<string> FilesInOrEmpty(string folder)
    {
        try { return Directory.Exists(folder) ? Directory.GetFiles(folder) : []; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }
}
