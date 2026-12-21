using System.Globalization;
using Yawble.Core.Ops;

namespace Yawble.Core.Sandboxing;

/// <summary>One entry of a folder the cleanup looks at.</summary>
public sealed record ProfileEntry(string Name, string Path, bool IsDirectory, bool IsLink, DateTime LastWriteUtc);

/// <summary>The file system the cleanup works on: a seam, so tests use a fake.</summary>
public interface IProfileFiles
{
    /// <summary>The direct children of <paramref name="folder"/>; empty when it is missing or cannot be read.</summary>
    IReadOnlyList<ProfileEntry> Children(string folder);

    /// <summary>The bytes under <paramref name="entry"/>, best effort (what cannot be read counts 0).</summary>
    long Size(ProfileEntry entry);

    /// <summary>Removes the entry and what is in it; throws <see cref="IOException"/> or <see cref="UnauthorizedAccessException"/> when something is locked.</summary>
    void Delete(ProfileEntry entry);
}

/// <summary>The real file system.</summary>
public sealed class DiskProfileFiles : IProfileFiles
{
    public IReadOnlyList<ProfileEntry> Children(string folder)
    {
        try
        {
            var dir = new DirectoryInfo(folder);
            if (!dir.Exists || PathLinks.IsLink(folder)) return [];
            return [.. dir.EnumerateFileSystemInfos().Select(i =>
                new ProfileEntry(i.Name, i.FullName, i is DirectoryInfo, PathLinks.IsLink(i.FullName), i.LastWriteTimeUtc))];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }

    public long Size(ProfileEntry entry)
    {
        try
        {
            if (!entry.IsDirectory) return new FileInfo(entry.Path).Length;
            long total = 0;
            var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
            foreach (var file in new DirectoryInfo(entry.Path).EnumerateFiles("*", options))
            {
                try { total += file.Length; } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
            return total;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return 0; }
    }

    public void Delete(ProfileEntry entry)
    {
        if (entry.IsDirectory) Directory.Delete(entry.Path, recursive: true);
        else File.Delete(entry.Path);
    }
}

/// <summary>
/// The members that have a launch or a run going in this core, counted: set at the top of a launch, cleared when it ends.
/// A member can have several at once (an interactive session beside a bus run, a script, a check).
/// </summary>
public sealed class MemberRunFlags
{
    private readonly object _lock = new();
    private readonly Dictionary<string, int> _counts = new(StringComparer.OrdinalIgnoreCase);

    private static string Key(string team, string member) => team + "/" + member;

    public void Enter(string team, string member)
    {
        lock (_lock) _counts[Key(team, member)] = _counts.GetValueOrDefault(Key(team, member)) + 1;
    }

    public void Exit(string team, string member)
    {
        lock (_lock)
        {
            var n = _counts.GetValueOrDefault(Key(team, member)) - 1;
            if (n <= 0) _counts.Remove(Key(team, member));
            else _counts[Key(team, member)] = n;
        }
    }

    public bool IsSet(string team, string member)
    {
        lock (_lock) return _counts.ContainsKey(Key(team, member));
    }
}

/// <summary>What one member's cleanup removed.</summary>
public sealed record ProfileCleanupResult(string Team, string Member, int Profiles, int TempEntries, long Bytes, int Skipped)
{
    public bool Acted => Profiles + TempEntries + Skipped > 0;

    /// <summary>The log line: <c>team/member: removed N profiles, M temp entries, X MB</c>, with the locked ones counted.</summary>
    public string Line =>
        $"{Team}/{Member}: removed {Profiles} profiles, {TempEntries} temp entries, {(Bytes / 1048576.0).ToString("0.0", CultureInfo.InvariantCulture)} MB"
        + (Skipped > 0 ? $" ({Skipped} locked, skipped)" : "");
}

/// <summary>
/// Windows: each sandbox run gets its own profile folder, &lt;home&gt;\AppData\Local\Packages\sandbox.&lt;guid&gt;, which the
/// sandbox never removes; and the tests a member runs leave their temp files in &lt;home&gt;\yt. This removes both for a
/// member who has nothing going: the profiles (all of them) and the direct children of yt older than <see cref="TempAge"/>.
/// Nothing else is touched: not the member's CLI sign-in and state folders (.claude, .codex, .grok, .gemini, .yawble),
/// not t or wt*, not a link. A locked entry is left and counted, never an error; the next sweep retries it.
/// </summary>
public sealed class RunProfileCleanup(IProfileFiles files, TimeProvider clock, Func<string, string, bool> hasRun, MemberRunFlags flags, Action<string>? log = null)
{
    public const string ProfilePrefix = "sandbox.";
    public const string TempFolder = "yt";
    public static readonly TimeSpan TempAge = TimeSpan.FromDays(2);

    /// <summary>The member's workspace (HOME) in the app's folder layout.</summary>
    public static string HomeOf(string appDataRoot, string teamFolder, string member)
    {
        foreach (var segment in new[] { teamFolder, member })
            if (string.IsNullOrWhiteSpace(segment) || segment is "." or ".." || segment.IndexOfAny(['/', '\\', ':', '\0']) >= 0)
                throw new ArgumentException($"'{segment}' cannot be a folder name in the app's layout");
        return Path.Combine(appDataRoot, "teams", teamFolder, "members", member, "home");
    }

    /// <summary>The counts of launches going, which the launcher sets and clears.</summary>
    public MemberRunFlags Flags => flags;

    /// <summary>A launch is starting or running, or the registry has a run, for the member.</summary>
    public bool IsGoing(string team, string member) => flags.IsSet(team, member) || hasRun(team, member);

    /// <summary>
    /// One member's cleanup; nothing is done while the member has anything going (checked again before each removal, as a
    /// launch may start meanwhile). <paramref name="includeTemp"/> false leaves yt alone (a run's end only removes profiles).
    /// </summary>
    public ProfileCleanupResult SweepMember(string team, string member, string home, bool includeTemp = true)
    {
        int profiles = 0, temps = 0, skipped = 0;
        long bytes = 0;
        if (!IsGoing(team, member))
        {
            var packages = Path.Combine(home, "AppData", "Local", "Packages");
            foreach (var entry in files.Children(packages))
            {
                if (!entry.IsDirectory || entry.IsLink || !entry.Name.StartsWith(ProfilePrefix, StringComparison.OrdinalIgnoreCase)) continue;
                if (Remove(entry, team, member, ref bytes, ref skipped)) profiles++;
            }
            if (includeTemp)
            {
                var cutoff = clock.GetUtcNow().UtcDateTime - TempAge;
                foreach (var entry in files.Children(Path.Combine(home, TempFolder)))
                {
                    if (entry.IsLink || entry.LastWriteUtc >= cutoff) continue;
                    if (Remove(entry, team, member, ref bytes, ref skipped)) temps++;
                }
            }
        }
        var result = new ProfileCleanupResult(team, member, profiles, temps, bytes, skipped);
        if (result.Acted) log?.Invoke(result.Line);
        return result;
    }

    private bool Remove(ProfileEntry entry, string team, string member, ref long bytes, ref int skipped)
    {
        if (IsGoing(team, member)) return false;
        var size = files.Size(entry);
        try
        {
            files.Delete(entry);
            bytes += size;
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            skipped++;
            return false;
        }
    }

    /// <summary>Every member's sweep; one that fails does not stop the others.</summary>
    public void SweepAll(string appDataRoot, IEnumerable<(string Team, string TeamFolder, string Member)> members)
    {
        foreach (var (team, folder, member) in members)
        {
            try { SweepMember(team, member, HomeOf(appDataRoot, folder, member)); }
            catch (Exception e) when (e is not OutOfMemoryException) { log?.Invoke($"{team}/{member}: profile cleanup failed: {e.Message}"); }
        }
    }
}
