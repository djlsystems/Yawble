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
        var outcome = TreeRemoval.Attempt(entry.Path, entry.IsDirectory);
        if (outcome.Complete) return;
        // Something in use is worth another try later; only a pure refusal is access denied.
        if (outcome.InUse) throw new IOException("in use");
        throw new UnauthorizedAccessException("access denied");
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

/// <summary>An entry a clean-up left, and why.</summary>
public sealed record CleanupSkip(string Path, string Reason);

/// <summary>What the person's clean-up of one member removed and what it left.</summary>
public sealed record MemberCleanup(long RemovedBytes, int RemovedEntries, IReadOnlyList<CleanupSkip> Skipped);

/// <summary>
/// Windows: each sandbox run gets its own profile folder, &lt;home&gt;\AppData\Local\Packages\sandbox.&lt;guid&gt;, which the
/// sandbox never removes; and the tests a member runs leave their temp files in &lt;home&gt;\yt. This removes both for a
/// member who has nothing going: the profiles (all of them) and the direct children of yt older than <see cref="TempAge"/>.
/// Nothing else is touched: not the member's CLI sign-in and state folders (.claude, .codex, .grok, .gemini, .yawble),
/// not t or wt*, not a link. A locked entry is left and counted, never an error; the next sweep retries it.
/// </summary>
public sealed class RunProfileCleanup(IProfileFiles files, TimeProvider clock, Func<string, string, bool> hasRun, MemberRunFlags flags, Action<string>? log = null, Action<TimeSpan>? wait = null)
{
    private readonly Action<TimeSpan> _wait = wait ?? Thread.Sleep;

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
        if (TryDelete(entry, files.Size(entry), ref bytes, null) is null) return true;
        skipped++;
        return false;
    }

    public const string ReasonInUse = "locked or in use", ReasonDenied = "access denied", ReasonLink = "a link; links are not followed";

    /// <summary>How long a clean-up waits before it tries what was in use once more.</summary>
    public static readonly TimeSpan RetryWait = TimeSpan.FromSeconds(1);

    private static string ReasonOf(Exception e) => e is UnauthorizedAccessException ? ReasonDenied : ReasonInUse;

    /// <summary>
    /// Removes the entry; null when it is gone, else why it is not. What a folder lost before it stopped counts as freed
    /// (<paramref name="size"/> is what it held before).
    /// </summary>
    private Exception? TryDelete(ProfileEntry entry, long size, ref long bytes, CleanupRun? run)
    {
        try
        {
            files.Delete(entry);
            bytes += size;
            run?.Add(1, size);
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            var freed = Math.Max(0, size - files.Size(entry));
            bytes += freed;
            run?.Add(0, freed);
            return e;
        }
    }

    /// <summary>The kinds <see cref="CleanKinds"/> removes, as the diagnostics name them.</summary>
    public const string KindTemp = "temp", KindProfiles = "profiles", KindWorktrees = "worktrees";

    /// <summary>The kinds a person may clean, in the order they are cleaned.</summary>
    public static readonly IReadOnlyList<string> CleanableKinds = [KindTemp, KindProfiles, KindWorktrees];

    /// <summary>The member's CLI sign-in and state folders: never removed, whatever is asked.</summary>
    public static readonly IReadOnlySet<string> ProtectedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".claude", ".codex", ".grok", ".gemini", ".yawble" };

    /// <summary>A worktree a member made in its home: <c>t</c> or <c>wt*</c>.</summary>
    public static bool IsWorktreeName(string name) =>
        name.Equals("t", StringComparison.OrdinalIgnoreCase) || name.StartsWith("wt", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The person's clean-up of one idle member (team Settings &gt; Data): every entry of the kinds asked, whatever its age.
    /// Null, removing nothing, while the member has anything going. A link is not followed and not removed; a locked entry,
    /// and anything left after a launch starts meanwhile, is skipped and listed.
    /// </summary>
    public MemberCleanup? CleanKinds(string team, string member, string home, IReadOnlyCollection<string> kinds, CleanupRun? run = null)
    {
        if (IsGoing(team, member)) return null;
        long bytes = 0;
        var removed = 0;
        var skipped = new List<CleanupSkip>();
        var inUse = new List<ProfileEntry>();
        foreach (var kind in CleanableKinds.Where(k => kinds.Contains(k, StringComparer.Ordinal)))
        {
            foreach (var entry in EntriesOf(kind, home))
            {
                if (ProtectedNames.Contains(entry.Name)) continue;
                if (entry.IsLink) { skipped.Add(new CleanupSkip(entry.Path, ReasonLink)); continue; }
                if (IsGoing(team, member)) { skipped.Add(new CleanupSkip(entry.Path, $"{member} started running")); continue; }
                if (TryDelete(entry, files.Size(entry), ref bytes, run) is not { } failure) removed++;
                else
                {
                    skipped.Add(new CleanupSkip(entry.Path, ReasonOf(failure)));
                    if (ReasonOf(failure) == ReasonInUse) inUse.Add(entry);
                }
            }
        }
        // What was in use is tried once more, together, when the member still has nothing going.
        if (inUse.Count > 0 && !IsGoing(team, member))
        {
            _wait(RetryWait);
            foreach (var entry in inUse)
            {
                if (IsGoing(team, member)) break;
                var at = skipped.FindIndex(s => s.Path == entry.Path);
                if (TryDelete(entry, files.Size(entry), ref bytes, run) is not { } failure)
                {
                    removed++;
                    skipped.RemoveAt(at);
                }
                else skipped[at] = skipped[at] with { Reason = ReasonOf(failure) };
            }
        }
        log?.Invoke($"{team}/{member}: cleaned {string.Join(", ", kinds)}: removed {removed} entries, "
            + $"{(bytes / 1048576.0).ToString("0.0", CultureInfo.InvariantCulture)} MB" + (skipped.Count > 0 ? $" ({skipped.Count} skipped)" : ""));
        return new MemberCleanup(bytes, removed, skipped);
    }

    /// <summary>
    /// Removes the whole folder of a member who is gone, file by file. Null, removing nothing, while the member has anything
    /// going. A link is not followed and not removed; a locked entry, and anything left after a launch starts meanwhile, is
    /// skipped and listed. The folder itself goes when nothing is left in it.
    /// </summary>
    public MemberCleanup? RemoveFolder(string team, string member, string folder, CleanupRun? run = null) =>
        RemoveTreeOf(team, member, new ProfileEntry(System.IO.Path.GetFileName(folder), folder, true, false, default), run, "removed the folder");

    /// <summary>The direct child of <paramref name="home"/> called <paramref name="name"/> (the exact spelling first, else any letter case); null when there is none.</summary>
    public ProfileEntry? FindHomeEntry(string home, string name)
    {
        var children = files.Children(home);
        return children.FirstOrDefault(e => e.Name.Equals(name, StringComparison.Ordinal)) ?? children.FirstOrDefault(e => e.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Removes one entry of a member's home, file by file. Null, removing nothing, while the member has anything going. A link
    /// inside it is not followed and not removed; a locked entry, and anything left after a launch starts meanwhile, is skipped
    /// and listed. The caller has checked the name against <see cref="HomeEntryRules"/>.
    /// </summary>
    public MemberCleanup? RemoveEntry(string team, string member, ProfileEntry entry, CleanupRun? run = null) =>
        RemoveTreeOf(team, member, entry, run, $"removed {entry.Name} from the home");

    private MemberCleanup? RemoveTreeOf(string team, string member, ProfileEntry root, CleanupRun? run, string what)
    {
        if (IsGoing(team, member)) return null;
        long bytes = 0;
        var removed = 0;
        var skipped = new List<CleanupSkip>();

        bool RemoveTree(ProfileEntry entry, List<CleanupSkip> left)
        {
            if (entry.IsLink) { left.Add(new CleanupSkip(entry.Path, ReasonLink)); return false; }
            if (IsGoing(team, member)) { left.Add(new CleanupSkip(entry.Path, $"{member} started running")); return false; }
            var clear = true;
            if (entry.IsDirectory)
                foreach (var child in files.Children(entry.Path))
                    if (!RemoveTree(child, left)) clear = false;
            if (!clear) return false;
            if (TryDelete(entry, entry.IsDirectory ? 0 : files.Size(entry), ref bytes, run) is not { } failure)
            {
                removed++;
                return true;
            }
            left.Add(new CleanupSkip(entry.Path, ReasonOf(failure)));
            return false;
        }

        RemoveTree(root, skipped);
        // What was in use is tried once more: the whole tree is walked again, and only what is still there is met.
        if (skipped.Any(s => s.Reason == ReasonInUse) && !IsGoing(team, member))
        {
            _wait(RetryWait);
            var again = new List<CleanupSkip>();
            RemoveTree(root, again);
            // What was refused another way keeps its place and reason; what was in use is what the second walk says of it.
            var kept = skipped.Where(s => s.Reason != ReasonInUse).ToList();
            var keptPaths = kept.Select(s => s.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var merged = new List<CleanupSkip>();
            foreach (var s in skipped)
            {
                if (s.Reason != ReasonInUse) merged.Add(s);
                else if (again.FirstOrDefault(a => a.Path.Equals(s.Path, StringComparison.OrdinalIgnoreCase)) is { } later) merged.Add(later);
            }
            merged.AddRange(again.Where(a => !keptPaths.Contains(a.Path) && !merged.Any(m => m.Path.Equals(a.Path, StringComparison.OrdinalIgnoreCase))));
            skipped = merged;
        }
        log?.Invoke($"{team}/{member}: {what}: {removed} entries, "
            + $"{(bytes / 1048576.0).ToString("0.0", CultureInfo.InvariantCulture)} MB" + (skipped.Count > 0 ? $" ({skipped.Count} skipped)" : ""));
        return new MemberCleanup(bytes, removed, skipped);
    }

    private IEnumerable<ProfileEntry> EntriesOf(string kind, string home) => kind switch
    {
        KindTemp => files.Children(Path.Combine(home, TempFolder)),
        KindProfiles => files.Children(Path.Combine(home, "AppData", "Local", "Packages"))
            .Where(e => e.IsDirectory && e.Name.StartsWith(ProfilePrefix, StringComparison.OrdinalIgnoreCase)),
        KindWorktrees => files.Children(home).Where(e => e.IsDirectory && IsWorktreeName(e.Name)),
        _ => [],
    };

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
