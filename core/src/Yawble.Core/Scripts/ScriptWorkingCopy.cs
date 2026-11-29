using Yawble.Core.Ops;

namespace Yawble.Core.Scripts;

/// <summary>A file a turn of the code concierge wrote that the script did not take, and why.</summary>
public sealed record ScriptLeftOut(string Path, string Why);

/// <summary>What one turn of the code concierge changed in a script's working files, by path.</summary>
public sealed record ScriptChanges(IReadOnlyList<string> Added, IReadOnlyList<string> Changed, IReadOnlyList<string> Deleted, IReadOnlyList<ScriptLeftOut> LeftOut)
{
    public static readonly ScriptChanges None = new([], [], [], []);

    public bool Any => Added.Count + Changed.Count + Deleted.Count > 0;
}

/// <summary>
/// A copy of a script's working files that an agent edits in its own sandbox folder, and the way back: only what the
/// agent changed in its copy is written to the script, each file through the script's own path rules
/// (<see cref="ScriptFolders"/>): inside the folder, no .git, no link, at most 1 MB a file and 500 files. What does not
/// pass is left out and named. The agent's run never has the script's folder itself.
/// </summary>
public static class ScriptWorkingCopy
{
    /// <summary>A copy is read up to this many files and folders; a copy that holds more is not read further, and nothing is deleted for it.</summary>
    public const int MaxEntries = ScriptFolders.MaxFiles * 4;

    /// <summary>Copies a folder's files and folders into <paramref name="to"/>, leaving out its own .git folder and every link.</summary>
    public static void CopyTree(string from, string to)
    {
        Directory.CreateDirectory(to);
        void Walk(string dir, string target, bool top)
        {
            foreach (var d in Directory.EnumerateDirectories(dir))
            {
                var name = Path.GetFileName(d);
                if (top && name.Equals(".git", StringComparison.OrdinalIgnoreCase)) continue;
                if (PathLinks.IsLink(d)) continue;
                Directory.CreateDirectory(Path.Combine(target, name));
                Walk(d, Path.Combine(target, name), false);
            }
            foreach (var f in Directory.EnumerateFiles(dir))
                if (!PathLinks.IsLink(f)) File.Copy(f, Path.Combine(target, Path.GetFileName(f)), overwrite: true);
        }
        if (Directory.Exists(from)) Walk(from, to, true);
    }

    /// <summary>Makes <paramref name="folder"/> an empty folder.</summary>
    public static void Empty(string folder)
    {
        Remove(folder);
        Directory.CreateDirectory(folder);
    }

    /// <summary>Removes a folder and what it holds (read-only files too). A link inside it is removed, never followed.</summary>
    public static void Remove(string folder)
    {
        if (!Directory.Exists(folder)) return;
        if (PathLinks.IsLink(folder)) { Directory.Delete(folder); return; }
        foreach (var f in Directory.EnumerateFiles(folder, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
            if ((File.GetAttributes(f) & FileAttributes.ReadOnly) != 0) File.SetAttributes(f, FileAttributes.Normal);
        Directory.Delete(folder, recursive: true);
    }

    /// <summary>
    /// Writes to the script what differs between <paramref name="before"/> (the working files as the agent was given
    /// them) and <paramref name="after"/> (the agent's copy when its run ended): new and changed files are written,
    /// files and folders the agent removed are deleted, new folders are made. A file the script's rules refuse is left
    /// out with the reason; the rest still lands.
    /// </summary>
    public static ScriptChanges Apply(ScriptFolders folders, long teamId, string key, string before, string after)
    {
        var was = Read(before, int.MaxValue);
        var now = Read(after, MaxEntries);
        var added = new List<string>();
        var changed = new List<string>();
        var deleted = new List<string>();
        var leftOut = new List<ScriptLeftOut>(now.LeftOut);

        // A path under something that was not read (a link, a .git folder, the part past the limit) is not known to be gone.
        bool Unread(string path) => now.Truncated || now.Skipped.Any(s => path == s || path.StartsWith(s + "/", StringComparison.Ordinal));

        void Try(string path, Action change, List<string>? into)
        {
            try
            {
                change();
                into?.Add(path);
            }
            catch (ScriptProblem e) { leftOut.Add(new ScriptLeftOut(path, e.Message)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { leftOut.Add(new ScriptLeftOut(path, e.Message)); }
        }

        foreach (var path in was.Files.Keys.Where(p => !now.Files.ContainsKey(p) && !Unread(p)).Order(StringComparer.Ordinal))
            Try(path, () => folders.DeleteFile(teamId, key, path), deleted);
        // Deepest first, so a folder is gone before the one it is in.
        foreach (var path in was.Folders.Where(p => !now.Folders.Contains(p) && !Unread(p)).OrderByDescending(p => p.Length))
            Try(path, () => folders.DeleteFile(teamId, key, path), null);
        foreach (var path in now.Folders.Where(p => !was.Folders.Contains(p)).Order(StringComparer.Ordinal))
            Try(path, () => folders.MakeFolder(teamId, key, path), null);
        // How many more files the script may hold, counted once: past it a new file is left out without another look at the folder.
        var room = ScriptFolders.MaxFiles - folders.Files(teamId, key).Count(f => !f.Folder);
        foreach (var (path, file) in now.Files.OrderBy(f => f.Key, StringComparer.Ordinal))
        {
            var existed = was.Files.TryGetValue(path, out var old);
            if (existed && Same(old!, file)) continue;
            if (new FileInfo(file).Length > ScriptFolders.MaxFileBytes)
            {
                leftOut.Add(new ScriptLeftOut(path, "it is larger than 1 MB"));
                continue;
            }
            if (!existed && room <= 0)
            {
                leftOut.Add(new ScriptLeftOut(path, $"a script holds at most {ScriptFolders.MaxFiles} files"));
                continue;
            }
            var count = added.Count;
            Try(path, () => folders.WriteBytes(teamId, key, path, File.ReadAllBytes(file)), existed ? changed : added);
            room -= added.Count - count;
        }
        if (now.Truncated)
            leftOut.Insert(0, new ScriptLeftOut("", $"the copy holds more than {MaxEntries} files and folders: the rest was not read, and nothing was deleted"));
        if (leftOut.Count > MaxLeftOutNamed)
        {
            var more = leftOut.Count - MaxLeftOutNamed;
            leftOut.RemoveRange(MaxLeftOutNamed, more);
            leftOut.Add(new ScriptLeftOut("", $"and {more} more were left out"));
        }
        return new ScriptChanges(added, changed, deleted, leftOut);
    }

    /// <summary>The left-out files are named up to this many; the rest are counted.</summary>
    public const int MaxLeftOutNamed = 50;

    private sealed record Tree(Dictionary<string, string> Files, HashSet<string> Folders, List<string> Skipped, List<ScriptLeftOut> LeftOut)
    {
        public bool Truncated { get; set; }
    }

    /// <summary>A folder's files (path to full path) and folders, by their paths with "/" between the parts; links and .git folders are not read.</summary>
    private static Tree Read(string root, int limit)
    {
        var tree = new Tree(new(StringComparer.Ordinal), new(StringComparer.Ordinal), [], []);
        var count = 0;
        void Walk(string dir, string prefix)
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(dir).Order(StringComparer.Ordinal))
            {
                if (tree.Truncated) return;
                if (++count > limit) { tree.Truncated = true; return; }
                var path = prefix + Path.GetFileName(entry);
                if (PathLinks.IsLink(entry))
                {
                    tree.Skipped.Add(path);
                    tree.LeftOut.Add(new ScriptLeftOut(path, "it is a link, which is not followed"));
                }
                else if (Directory.Exists(entry))
                {
                    if (Path.GetFileName(entry).Equals(".git", StringComparison.OrdinalIgnoreCase))
                    {
                        tree.Skipped.Add(path);
                        tree.LeftOut.Add(new ScriptLeftOut(path, "a script holds no .git folder"));
                        continue;
                    }
                    tree.Folders.Add(path);
                    Walk(entry, path + "/");
                }
                else tree.Files[path] = entry;
            }
        }
        if (Directory.Exists(root)) Walk(root, "");
        return tree;
    }

    private static bool Same(string a, string b)
    {
        var (x, y) = (new FileInfo(a), new FileInfo(b));
        if (x.Length != y.Length) return false;
        if (x.Length > 64L * 1024 * 1024) return false;
        return File.ReadAllBytes(a).AsSpan().SequenceEqual(File.ReadAllBytes(b));
    }
}
