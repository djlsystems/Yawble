using Yawble.Core.Ipc;

namespace Yawble.Core.Ui.Routes;

/// <summary>
/// What bus.openPath may open: a file or folder inside one of the team's own folders (its documents folder, its repository
/// folders), never one reached through "..", a drive or device form, or a link, and never a program or script (opening
/// one runs it, and the call can come over the Cloud Link).
/// </summary>
internal static class OpenPathRules
{
    private static readonly HashSet<string> Programs = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".com", ".scr", ".msi", ".msp", ".bat", ".cmd", ".ps1", ".psm1", ".vbs", ".vbe", ".js", ".jse", ".wsf", ".wsh",
        ".hta", ".cpl", ".reg", ".lnk", ".url", ".jar", ".sh", ".app", ".command", ".appref-ms", ".gadget", ".pif", ".msc", ".dll",
    };

    /// <summary>
    /// The full path of <paramref name="given"/> when it names something that exists inside one of <paramref name="roots"/>.
    /// A relative path is taken from the first root (the documents folder). Refused with a named error: bad_path (empty,
    /// "..", a device or stream form, outside the folders, through a link), not_found, not_allowed (a program or script).
    /// </summary>
    public static string Resolve(string? given, IReadOnlyList<string> roots)
    {
        if (string.IsNullOrWhiteSpace(given) || given.Contains('\0'))
            throw new RpcException("bad_path", "give the path of a file or folder in the team's documents or repository");
        var text = given.Trim();
        var segments = text.Replace('\\', '/').Split('/');
        if (segments.Any(s => s == ".."))
            throw new RpcException("bad_path", $"'{given}' goes up with '..'; give the path itself");
        if (text.StartsWith(@"\\", StringComparison.Ordinal) || text.StartsWith("//", StringComparison.Ordinal) || text.IndexOf(':', Math.Min(2, text.Length)) >= 0)
            throw new RpcException("bad_path", $"'{given}' is not a plain path in the team's folders");
        var full = Path.IsPathRooted(text) ? Path.GetFullPath(text) : Path.GetFullPath(Path.Combine(roots[0], text));

        var root = roots.Select(Normal).FirstOrDefault(r => Inside(r, full)) ?? throw new RpcException("bad_path", $"'{given}' is outside the team's documents and repository folders");
        for (var at = full; !PathEqual(at, root); at = Path.GetDirectoryName(at)!)
        {
            if (Ops.PathLinks.IsLink(at))
                throw new RpcException("bad_path", $"'{given}' goes through a link, which is not followed");
        }
        if (!File.Exists(full) && !Directory.Exists(full)) throw new RpcException("not_found", $"'{given}' is not there");
        if (File.Exists(full) && Programs.Contains(Path.GetExtension(full)))
            throw new RpcException("not_allowed", $"'{Path.GetFileName(full)}' is a program or script; it is not opened from here");
        return full;
    }

    private static string Normal(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static StringComparison Comparison => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static bool PathEqual(string a, string b) => string.Equals(Path.TrimEndingDirectorySeparator(a), Path.TrimEndingDirectorySeparator(b), Comparison);

    /// <summary>Whether <paramref name="full"/> is below <paramref name="root"/> (the folder itself does not count).</summary>
    private static bool Inside(string root, string full) => full.StartsWith(root + Path.DirectorySeparatorChar, Comparison);

    /// <summary>The program's default way to open: the shell opens a file with its application and a folder in the file manager.</summary>
    public static Task OpenWithShell(string path, CancellationToken ct)
    {
        var psi = OperatingSystem.IsWindows()
            ? new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true }
            : new System.Diagnostics.ProcessStartInfo(OperatingSystem.IsMacOS() ? "open" : "xdg-open") { ArgumentList = { path }, UseShellExecute = false };
        System.Diagnostics.Process.Start(psi)?.Dispose();
        return Task.CompletedTask;
    }
}
