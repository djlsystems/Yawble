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
    /// <summary>Null when no Node.js is in <paramref name="toolFolders"/> (or, on Linux and macOS, the system folders every run reads).</summary>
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

    private static readonly ConcurrentDictionary<string, (DateTime Stamp, Version? Version)> Versions = new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<string, bool> _exists;
    private readonly Func<string, Version?> _version;

    public NodeProgram()
    {
        _exists = File.Exists;
        _version = VersionOf;
    }

    /// <summary>Tests: a fake disk and fake <c>node --version</c> answers; nothing is started.</summary>
    internal NodeProgram(Func<string, bool> exists, Func<string, Version?> version)
    {
        _exists = exists;
        _version = version;
    }

    /// <summary>
    /// Where a run's node is looked for: the run's host tool folders (on Linux a per-user Node.js's real bin folder when no
    /// system one is 22 or later, <see cref="HostTools.DetectLinuxTools"/>), then on Linux and macOS the system folders at
    /// the end of every run's PATH (<see cref="HostTools.LinuxRunPath"/>, <see cref="HostTools.MacRunPath"/>: a nodejs.org
    /// Node.js in /usr/local/bin).
    /// </summary>
    public static IReadOnlyList<string> SearchFolders(TargetOs os, IReadOnlyList<string> toolFolders) => os switch
    {
        TargetOs.Linux => [.. toolFolders, .. HostTools.LinuxRunPath],
        TargetOs.MacOS => [.. toolFolders, .. HostTools.MacRunPath],
        _ => toolFolders,
    };

    public NodeFound? Find(TargetOs os, IReadOnlyList<string> toolFolders)
    {
        foreach (var folder in SearchFolders(os, toolFolders))
        {
            var path = os == TargetOs.Windows ? System.IO.Path.Combine(folder, "node.exe") : folder.TrimEnd('/') + "/node";
            if (!_exists(path)) continue;
            if (_version(path) is { } version) return new NodeFound(path, version);
        }
        return null;
    }

    /// <summary>The one limit for a <c>node --version</c> answer: the exit and the reading of its output together.</summary>
    internal static readonly TimeSpan AskLimit = TimeSpan.FromSeconds(10);

    /// <summary>
    /// The version a node program reports (<c>node --version</c>), remembered until the file changes; null when it is
    /// not there or answers nothing a version (Linux's host tool detection, <see cref="HostTools.DetectLinuxTools"/>, asks it too).
    /// An answer that did not come in time is not remembered: the next ask starts node again.
    /// </summary>
    public static Version? VersionOf(string path) => VersionOf(path, AskLimit, p => new ProcessStartInfo(p, "--version"));

    /// <summary>Tests: a stand-in program and a short limit. <paramref name="start"/> gives what to start for <paramref name="path"/>.</summary>
    internal static Version? VersionOf(string path, TimeSpan limit, Func<string, ProcessStartInfo> start)
    {
        DateTime stamp;
        try { stamp = File.GetLastWriteTimeUtc(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
        if (Versions.TryGetValue(path, out var known) && known.Stamp == stamp) return known.Version;
        var (version, answered) = Ask(start(path), limit);
        if (answered) Versions[path] = (stamp, version);
        return version;
    }

    /// <summary>The version, and whether node answered at all (false: it did not finish within <paramref name="limit"/>).</summary>
    private static (Version? Version, bool Answered) Ask(ProcessStartInfo start, TimeSpan limit)
    {
        try
        {
            start.UseShellExecute = false;
            start.RedirectStandardInput = true;
            start.RedirectStandardOutput = true;
            start.RedirectStandardError = true;
            start.CreateNoWindow = true;
            var clock = Stopwatch.StartNew();
            using var p = Process.Start(start);
            if (p is null) return (null, true);
            // node gets an input of its own that is already closed, never the core's.
            try { p.StandardInput.Close(); } catch (IOException) { }
            var output = p.StandardOutput.ReadToEndAsync();
            var error = p.StandardError.ReadToEndAsync();
            var done = p.WaitForExit(limit) && Task.WaitAll([output, error], Remaining(limit, clock));
            if (!done)
            {
                try { p.Kill(entireProcessTree: true); } catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                return (null, false);
            }
            return (Parse(output.Result), true);
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            return (null, true);
        }
    }

    private static TimeSpan Remaining(TimeSpan limit, Stopwatch clock) => limit > clock.Elapsed ? limit - clock.Elapsed : TimeSpan.Zero;

    /// <summary>"v22.11.0" gives 22.11.0; null for anything else.</summary>
    public static Version? Parse(string text) => Version.TryParse(text.Trim().TrimStart('v', 'V'), out var v) ? v : null;
}
