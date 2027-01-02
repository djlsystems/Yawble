using System.Text.RegularExpressions;

namespace Yawble.Core.Teams;

/// <summary>What a team move does with a kind of file or folder.</summary>
public enum TeamFileMove
{
    /// <summary>It moves with the team as it is.</summary>
    Yes,
    /// <summary>It moves as a git bundle.</summary>
    Bundle,
    /// <summary>It is made again on the target.</summary>
    Rebuilt,
    /// <summary>It is bound to this computer (a folder the person picked, a local source).</summary>
    Binding,
    /// <summary>It moves only with what refers to it (a dispatched backlog item, the scripts a team uses).</summary>
    WithReferrer,
    /// <summary>It stays: it belongs to the computer or is a leftover.</summary>
    No,
}

/// <summary>One kind of file or folder under the app root or its data folder.</summary>
/// <param name="Name">A short name.</param>
/// <param name="Pattern">
/// A path below the app root with <c>/</c> separators. <c>*</c> stands for any part of one name, <c>**</c> for anything
/// below. The data folder is <c>data/</c>, wherever it is.
/// </param>
/// <param name="Move">What a team move does with it.</param>
/// <param name="Example">A path the pattern matches; the tests check it.</param>
public sealed record TeamFileKind(string Name, string Pattern, TeamFileMove Move, string Example)
{
    private readonly Regex _regex = ToRegex(Pattern);

    /// <summary>Whether <paramref name="relative"/> (below the app root, <c>/</c> separators) is of this kind.</summary>
    public bool Matches(string relative) => _regex.IsMatch(relative);

    /// <summary>Whether everything below the folder <paramref name="relativeFolder"/> is of this kind.</summary>
    public bool CoversFolder(string relativeFolder) => Pattern.EndsWith("/**", StringComparison.Ordinal) && _regex.IsMatch(relativeFolder + "/x");

    private static Regex ToRegex(string pattern)
    {
        var text = Regex.Escape(pattern).Replace(@"\*\*", "\u0001").Replace(@"\*", "[^/]*").Replace("\u0001", ".*");
        return new Regex("^" + text + "$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    }
}

/// <summary>
/// Every kind of file and folder the app keeps under its root and its data folder. A file that matches no kind is a
/// drift the tests report. The first kind that matches a path names it, so a narrower kind comes before a wider one.
/// </summary>
public static class TeamDataFiles
{
    /// <summary>The name of the data folder below the app root in a pattern.</summary>
    public const string DataPrefix = "data/";

    /// <summary>Every kind, narrower first.</summary>
    public static IReadOnlyList<TeamFileKind> Kinds { get; } =
    [
        new("reserved-concierge", "teams/_concierge/**", TeamFileMove.No, "teams/_concierge/home/x"),
        new("reserved-agent-test", "teams/_agent-test/**", TeamFileMove.No, "teams/_agent-test/x"),
        new("team-marker", "teams/*/team.json", TeamFileMove.Yes, "teams/ENG/team.json"),
        new("main-repo", "teams/*/repo/**", TeamFileMove.Bundle, "teams/ENG/repo/a.txt"),
        new("shared-repo", "teams/*/shared.git/**", TeamFileMove.Rebuilt, "teams/ENG/shared.git/HEAD"),
        new("extra-shared-repo", "teams/*/shared/**", TeamFileMove.Bundle, "teams/ENG/shared/lib.git/HEAD"),
        new("extra-reference", "teams/*/reference/**", TeamFileMove.Rebuilt, "teams/ENG/reference/lib/a.txt"),
        new("attachments", "teams/*/documents/attachments/**", TeamFileMove.Yes, "teams/ENG/documents/attachments/B1/a.png"),
        new("task-run-log", "teams/*/documents/task-runs/*.log", TeamFileMove.Yes, "teams/ENG/documents/task-runs/build-1-0.log"),
        new("documents", "teams/*/documents/**", TeamFileMove.Yes, "teams/ENG/documents/plan.md"),
        new("member-clone", "teams/*/members/*/repo/**", TeamFileMove.Rebuilt, "teams/ENG/members/Ann/repo/a.txt"),
        new("member-extra-clone", "teams/*/members/*/repos/**", TeamFileMove.Rebuilt, "teams/ENG/members/Ann/repos/lib/a.txt"),
        new("member-leftover-clone", "teams/*/members/*/repo.before-make-main-*/**", TeamFileMove.No, "teams/ENG/members/Ann/repo.before-make-main-1/a.txt"),
        new("member-home", "teams/*/members/*/home/**", TeamFileMove.Yes, "teams/ENG/members/Ann/home/.claude.json"),
        new("member-temp", "teams/*/members/*/tmp/**", TeamFileMove.No, "teams/ENG/members/Ann/tmp/a"),
        new("cloned-repo", "repos/**", TeamFileMove.Bundle, "repos/ENG/a.txt"),
        new("grok-home", "grok-home/**", TeamFileMove.No, "grok-home/auth.json"),

        new("database", "data/yawble.db*", TeamFileMove.No, "data/yawble.db-wal"),
        new("transcript", "data/transcripts/*/*/run-*.log", TeamFileMove.Yes, "data/transcripts/ENG/Ann/run-1.log"),
        new("backlog-files", "data/backlog/**", TeamFileMove.WithReferrer, "data/backlog/B1/a.png"),
        new("scripts", "data/scripts/**", TeamFileMove.WithReferrer, "data/scripts/build/run.js"),
        // A file on its way in, in pieces; the folder is emptied when the core starts and no stored row names an upload.
        new("uploads", "data/uploads/*", TeamFileMove.No, "data/uploads/0a1b.part"),
        new("logs", "data/logs/**", TeamFileMove.No, "data/logs/core.log"),
        new("backups", "data/backups/**", TeamFileMove.No, "data/backups/b.zip"),
        new("credentials", "data/credentials.json", TeamFileMove.No, "data/credentials.json"),
        new("cloud-link", "data/cloud-link*.json", TeamFileMove.No, "data/cloud-link.json"),
        new("move-identity", "data/move-*.json*", TeamFileMove.No, "data/move-peers.json"),
        new("git-config", "data/git/**", TeamFileMove.No, "data/git/empty.gitconfig"),
    ];

    /// <summary>The first kind that matches <paramref name="relative"/> (below the app root, <c>/</c> separators), or null.</summary>
    public static TeamFileKind? Match(string relative) => Kinds.FirstOrDefault(k => k.Matches(relative));

    /// <summary>
    /// The files under <paramref name="appRoot"/> and <paramref name="dataDir"/> that match no kind, as paths below the
    /// app root (the data folder as <c>data/</c>). A folder that a kind covers entirely is not read; a link is a file.
    /// </summary>
    public static IReadOnlyList<string> Unmatched(string appRoot, string dataDir)
    {
        var found = new List<string>();
        var root = Path.GetFullPath(appRoot);
        var data = Path.GetFullPath(dataDir);
        Walk(root, "", data, found);
        if (!IsInside(root, data)) Walk(data, "data", null, found);
        found.Sort(StringComparer.Ordinal);
        return found;
    }

    private static bool IsInside(string root, string path) =>
        path.StartsWith(Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private static void Walk(string folder, string relative, string? dataFolder, List<string> found)
    {
        if (!Directory.Exists(folder)) return;
        foreach (var entry in new DirectoryInfo(folder).EnumerateFileSystemInfos())
        {
            var rel = relative.Length == 0 ? entry.Name : relative + "/" + entry.Name;
            var isFolder = entry is DirectoryInfo && !entry.Attributes.HasFlag(FileAttributes.ReparsePoint);
            if (dataFolder is not null && isFolder && string.Equals(entry.FullName, dataFolder, StringComparison.OrdinalIgnoreCase))
            {
                Walk(entry.FullName, "data", null, found);
                continue;
            }
            if (isFolder)
            {
                if (Kinds.Any(k => k.CoversFolder(rel))) continue;
                Walk(entry.FullName, rel, dataFolder, found);
            }
            else if (Match(rel) is null) found.Add(rel);
        }
    }
}
