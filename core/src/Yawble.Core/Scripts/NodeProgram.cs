using System.Collections.Concurrent;
using System.Diagnostics;
using Yawble.Core.Launch;
using Yawble.Core.Policy;

namespace Yawble.Core.Scripts;

/// <summary>Node.js as found on this computer.</summary>
public sealed record NodeFound(string Path, Version Version);

/// <summary>Finds the person's Node.js among the folders a run's PATH has. Tests fake it.</summary>
public interface INodeProgram
{
    /// <summary>Null when no Node.js is in <paramref name="toolFolders"/> (or, on Linux, the system folders every run reads).</summary>
    NodeFound? Find(TargetOs os, IReadOnlyList<string> toolFolders);
}

/// <summary>
/// The person's own Node.js, treated like git: scripts need it, the app does not ship it, and nothing asks for it until
/// a script is created or run.
/// </summary>
public sealed class NodeProgram : INodeProgram
{
    public static readonly Version Minimum = new(22, 0);

    public const string DownloadUrl = "https://nodejs.org/en/download";

    public static readonly string MissingMessage =
        $"Scripts need Node.js {Minimum.Major} or later, and it is not installed on this computer (or not on PATH). Get it from {DownloadUrl}";

    public static string TooOldMessage(Version found) =>
        $"Scripts need Node.js {Minimum.Major} or later; this computer has {found}. Get a newer one from {DownloadUrl}";

    private readonly ConcurrentDictionary<string, (DateTime Stamp, Version? Version)> _versions = new(StringComparer.OrdinalIgnoreCase);

    public NodeFound? Find(TargetOs os, IReadOnlyList<string> toolFolders)
    {
        var name = os == TargetOs.Windows ? "node.exe" : "node";
        IEnumerable<string> folders = os == TargetOs.Linux ? [.. toolFolders, .. HostTools.LinuxRunPath] : toolFolders;
        foreach (var folder in folders)
        {
            var path = System.IO.Path.Combine(folder, name);
            if (!File.Exists(path)) continue;
            if (VersionOf(path) is { } version) return new NodeFound(path, version);
        }
        return null;
    }

    /// <summary>The version a node program reports, remembered until the file changes.</summary>
    private Version? VersionOf(string path)
    {
        var stamp = File.GetLastWriteTimeUtc(path);
        if (_versions.TryGetValue(path, out var known) && known.Stamp == stamp) return known.Version;
        var version = Ask(path);
        _versions[path] = (stamp, version);
        return version;
    }

    private static Version? Ask(string path)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo(path, "--version")
            {
                UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true,
            });
            if (p is null) return null;
            var text = p.StandardOutput.ReadToEnd();
            if (!p.WaitForExit(10_000)) { try { p.Kill(true); } catch (InvalidOperationException) { } return null; }
            return Parse(text);
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>"v22.11.0" gives 22.11.0; null for anything else.</summary>
    public static Version? Parse(string text) => Version.TryParse(text.Trim().TrimStart('v', 'V'), out var v) ? v : null;
}
