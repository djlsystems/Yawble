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
    Func<string, bool> FolderExists)
{
    public static CliLookupHost ForThisComputer { get; } = new(
        OperatingSystem.IsWindows() ? CliLookupOs.Windows : OperatingSystem.IsMacOS() ? CliLookupOs.Mac : CliLookupOs.Linux,
        () => Environment.GetEnvironmentVariable("PATH"),
        () => Environment.GetEnvironmentVariable("PATHEXT"),
        CliLookup.ReadLinesOrEmpty,
        CliLookup.FilesInOrEmpty,
        File.Exists,
        Directory.Exists);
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
        if (Path.IsPathFullyQualified(name)) return host.FileExists(name) ? name : null;
        if (host.Os == CliLookupOs.Windows)
        {
            var exts = (host.PathExt() ?? ".COM;.EXE;.BAT;.CMD").Split(';', StringSplitOptions.RemoveEmptyEntries);
            foreach (var dir in (host.PathVariable() ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                foreach (var ext in exts)
                {
                    try
                    {
                        var candidate = Path.Combine(dir.Trim('"'), name + ext.ToLowerInvariant());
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
                var candidate = Path.Combine(dir, name);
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
        foreach (var d in (host.PathVariable() ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)) Add(d);
        if (host.Os == CliLookupOs.Windows) return list;
        foreach (var d in EtcPathsFolders(host.ReadLines, host.FilesIn)) if (d.TrimStart().StartsWith('/')) Add(d);
        foreach (var d in host.Os == CliLookupOs.Mac ? MacKnownFolders : LinuxKnownFolders) Add(d);
        return list;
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
        if (Path.IsPathFullyQualified(program)) Add(Path.GetDirectoryName(program));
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

    /// <summary>The name to start for a CLI: on macOS and Linux the file the lookup found, else the name; on Windows the name.</summary>
    public static string StartName(string name) => StartName(name, CliLookupHost.ForThisComputer);

    public static string StartName(string name, CliLookupHost host) =>
        host.Os == CliLookupOs.Windows ? name : Find(name, host) ?? name;

    private static string Normal(string folder) => folder.Length > 1 ? folder.TrimEnd('/') : folder;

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
