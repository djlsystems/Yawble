using System.IO.Enumeration;

namespace Yawble.Core.Ops;

/// <summary>
/// Walks a folder's files without following links. Agents' sandboxes can hold symbolic links and junctions (a test that
/// links a folder into itself, a tool's cache): following them could loop for ever, or reach files outside the folder.
/// A link itself is never entered or listed; unreadable folders are skipped. A reparse point that is not a link (a cloud
/// placeholder such as OneDrive Files On-Demand, a deduplicated file) is a plain file or folder: listed and entered.
/// Whether an entry is a link is decided by <see cref="PathLinks"/> from its attributes and reparse tag, never its contents.
/// </summary>
public static class FolderWalk
{
    /// <summary>The files under <paramref name="folder"/> matching <paramref name="pattern"/>, links not followed.</summary>
    public static IEnumerable<FileInfo> Files(string folder, string pattern = "*") =>
        new FileSystemEnumerable<FileInfo>(folder, (ref FileSystemEntry entry) => (FileInfo)entry.ToFileSystemInfo(),
            new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = 0 })
        {
            ShouldRecursePredicate = (ref FileSystemEntry entry) => !PathLinks.IsLink(ref entry),
            ShouldIncludePredicate = (ref FileSystemEntry entry) =>
                !entry.IsDirectory && FileSystemName.MatchesSimpleExpression(pattern, entry.FileName, ignoreCase: true)
                && !PathLinks.IsLink(ref entry),
        };

    /// <summary>The total size of the files under <paramref name="folder"/>, links not followed.</summary>
    public static long Size(string folder, string pattern = "*") => Files(folder, pattern).Sum(f => f.Length);
}
