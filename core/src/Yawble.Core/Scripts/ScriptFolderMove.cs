namespace Yawble.Core.Scripts;

/// <summary>
/// At the app's start, once after migration 0071: the scripts' folders move from <c>&lt;root&gt;/&lt;team id&gt;/&lt;key&gt;/</c>
/// (a script was a team's) to <c>&lt;root&gt;/&lt;key&gt;/</c> (a script stands alone), and what belongs to each script's own
/// Concierge (<c>&lt;root&gt;/.code/...</c>) moves the same way.
///
/// - First each script the migration marked (two teams had the same key) gets its key (<see cref="ScriptStore.FinishKeys"/>).
/// - A folder that cannot be moved (a file in it is open, another folder is in its place) stays where it is: the script
///   keeps its <see cref="ScriptRow.Folder"/>, the app reads it from there (<see cref="ScriptFolders.Elsewhere"/>),
///   and the move is tried again at the next start.
/// - A script whose folder is gone has nothing to move, and is recorded as moved.
/// - A team's folder left empty is removed.
/// </summary>
public static class ScriptFolderMove
{
    /// <summary>
    /// Moves what is not yet moved and sets <paramref name="folders"/>' <see cref="ScriptFolders.Elsewhere"/> to the
    /// scripts left where they were. Returns how many moved and the scripts that did not, each with the reason.
    /// </summary>
    public static (int Moved, IReadOnlyList<(ScriptRow Script, string Reason)> Left) Run(ScriptStore store, ScriptFolders folders, Action<string>? log = null)
    {
        foreach (var (script, old) in store.FinishKeys())
            log?.Invoke($"another script had the id '{old}': {script.Name} has the id '{script.Key}' now");
        var root = folders.Root;
        var moved = 0;
        var left = new List<(ScriptRow, string)>();
        var waiting = store.NotYetMoved().ToList();
        // Twice: a folder whose place was taken by a team's folder ("7") finds it free once that team's scripts moved.
        for (var pass = 0; pass < 2 && waiting.Count > 0; pass++)
        {
            left.Clear();
            foreach (var script in waiting)
            {
                if (MoveOne(root, script) is { } reason) left.Add((script, reason));
                else
                {
                    store.FolderMoved(script.Id);
                    moved++;
                }
            }
            RemoveEmptyTeamFolders(root, waiting);
            waiting = [.. left.Select(l => l.Item1)];
        }
        foreach (var (script, reason) in left)
            log?.Invoke($"the folder of the script {script.Name} stays at {script.Folder}: {reason}. It is read from there and moved at a later start.");
        var elsewhere = left.ToDictionary(l => l.Item1.Key, l => l.Item1.Folder!, StringComparer.Ordinal);
        folders.Elsewhere = elsewhere.Count == 0 ? null : key => elsewhere.GetValueOrDefault(key);
        return (moved, left);
    }

    /// <summary>Null when the script's files are in the folder of its key now; else why they are not.</summary>
    private static string? MoveOne(string root, ScriptRow script)
    {
        var place = script.Folder!.Replace('/', Path.DirectorySeparatorChar);
        var (from, to) = (Path.Combine(root, place), Path.Combine(root, script.Key));
        var (codeFrom, codeTo) = (Path.Combine(root, ScriptFolders.CodeFolder, place), Path.Combine(root, ScriptFolders.CodeFolder, script.Key));
        if (string.Equals(Path.GetFullPath(from), Path.GetFullPath(to), StringComparison.OrdinalIgnoreCase)) return null;
        if (!Directory.Exists(from)) return null;
        var codeMoved = false;
        try
        {
            if (Directory.Exists(codeFrom))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(codeTo)!);
                if (Move(codeFrom, codeTo) is { } codeReason) return codeReason;
                codeMoved = true;
            }
            if (Move(from, to) is not { } reason) return null;
            if (codeMoved) Move(codeTo, codeFrom); // both or neither: what the script's Concierge keeps is looked for beside the script's folder
            return reason;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            if (codeMoved)
            {
                try { Move(codeTo, codeFrom); }
                catch (Exception back) when (back is IOException or UnauthorizedAccessException) { }
            }
            return e.Message;
        }
    }

    /// <summary>
    /// Moves a folder; null when it moved, else why not. A folder that lies inside the place it moves to (the script
    /// "7" of team 7: 7/7 to 7) goes by way of a name beside it, when it was the only thing in there.
    /// </summary>
    private static string? Move(string from, string to)
    {
        if (File.Exists(to)) return $"there is a file {Path.GetFileName(to)} in its place";
        if (!Directory.Exists(to))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            Directory.Move(from, to);
            return null;
        }
        var inside = Path.GetFullPath(from).StartsWith(Path.GetFullPath(to) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        if (!inside || Directory.EnumerateFileSystemEntries(to).Count() != 1) return $"there is already a folder {Path.GetFileName(to)}";
        var aside = to + ".moving";
        if (Directory.Exists(aside) || File.Exists(aside)) return $"there is already a folder {Path.GetFileName(aside)}";
        Directory.Move(from, aside);
        try
        {
            Directory.Delete(to); // empty now, or a folder lay between the two: then it stays and so does the script
            Directory.Move(aside, to);
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(from)!);
            Directory.Move(aside, from);
            return e.Message;
        }
    }

    private static void RemoveEmptyTeamFolders(string root, IEnumerable<ScriptRow> scripts)
    {
        foreach (var team in scripts.Select(s => s.Folder!.Split('/')[0]).Distinct(StringComparer.Ordinal))
            foreach (var folder in new[] { Path.Combine(root, team), Path.Combine(root, ScriptFolders.CodeFolder, team) })
            {
                try
                {
                    if (Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
    }
}
