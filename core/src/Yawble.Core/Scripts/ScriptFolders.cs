using System.Formats.Tar;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Yawble.Core.Ops;
using Yawble.Core.Teams;

namespace Yawble.Core.Scripts;

/// <summary>A file or folder of a script, by its path inside the script's folder ("lib/pipes.js").</summary>
public sealed record ScriptFile(string Path, long Size, bool Folder);

/// <summary>Who saved a version and from where: kind is person, cloud, concierge or import.</summary>
public sealed record ScriptSaver(string Kind, string Who)
{
    public static readonly IReadOnlyList<string> Kinds = ["person", "cloud", "concierge", "import"];
}

/// <summary>A saved version of a script.</summary>
public sealed record ScriptVersion(string Commit, string At, string SaverKind, string Who, string Summary);

/// <summary>
/// The scripts on disk: <c>&lt;root&gt;/&lt;key&gt;/</c>, each a git repository the app alone makes and uses (no
/// remote). The working files are what the designer edits; a Save is a commit, and the last one is what triggers, tells
/// and agents run. Paths from outside are relative to the script's folder, never leave it, never name its .git folder,
/// and never go through a link.
/// </summary>
public sealed partial class ScriptFolders(string root, HostGit git)
{
    public const int MaxFileBytes = 1024 * 1024;
    public const int MaxFiles = 500;

    /// <summary>
    /// The most files and folders together a script's folder is listed and copied with. A folder that holds more is not
    /// listed or copied in part: the listing, a run of the working files and a working copy are refused with the reason.
    /// </summary>
    public const int MaxEntries = 20_000;

    /// <summary>The limit in use: <see cref="MaxEntries"/>. A test sets a smaller one.</summary>
    internal int EntryLimit { get; init; } = MaxEntries;

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,62}$")]
    private static partial Regex KeyPattern();

    public static bool IsKey(string key) => KeyPattern().IsMatch(key);

    /// <summary>A key from a name: lowercase letters, digits and hyphens ("Build &amp; check" gives "build-check").</summary>
    public static string KeyFrom(string name)
    {
        var key = Regex.Replace(name.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        if (key.Length > 63) key = key[..63].Trim('-');
        return key.Length == 0 ? "script" : key;
    }

    /// <summary>
    /// Where a script's files are when that is not the folder of its key: the place, relative to the scripts' folder,
    /// of a script whose folder the app could not move at its start (<see cref="ScriptFolderMove"/>); null for every other.
    /// </summary>
    public Func<string, string?>? Elsewhere { get; set; }

    private string PlaceOf(string key)
    {
        if (!IsKey(key)) throw new ScriptProblem($"'{key}' is not a script id (lowercase letters, digits and hyphens)");
        return Elsewhere?.Invoke(key) is { Length: > 0 } place ? place.Replace('/', Path.DirectorySeparatorChar) : key;
    }

    public string FolderOf(string key) => Path.Combine(root, PlaceOf(key));

    /// <summary>The scripts' folder.</summary>
    public string Root => root;

    public bool Exists(string key) => Directory.Exists(Path.Combine(FolderOf(key), ".git"));

    /// <summary>Makes the folder with script.json and the main file as unsaved working files.</summary>
    public async Task CreateAsync(string key, ScriptManifest manifest, string mainSource, CancellationToken ct)
    {
        var folder = FolderOf(key);
        if (Directory.Exists(folder)) throw new ScriptProblem($"there is already a script '{key}'");
        Directory.CreateDirectory(folder);
        await Git(folder, ct, "init", "-q");
        await Git(folder, ct, "config", "core.autocrlf", "false");
        File.WriteAllText(Path.Combine(folder, ScriptManifest.File), manifest.ToJson());
        File.WriteAllText(Path.Combine(folder, manifest.Main), mainSource);
    }

    /// <summary>
    /// Every file and folder of the script, however many and however deep, folders first within each folder, without
    /// .git and without links. Throws <see cref="ScriptProblem"/> for a folder that holds more than <see cref="MaxEntries"/>:
    /// a part of a script is never given as the whole.
    /// </summary>
    public IReadOnlyList<ScriptFile> Files(string key)
    {
        var folder = FolderOf(key);
        var list = new List<ScriptFile>();
        void Add(ScriptFile entry)
        {
            if (list.Count >= EntryLimit)
                throw new ScriptProblem(string.Create(CultureInfo.InvariantCulture,
                    $"the script's folder holds more than {EntryLimit:N0} files and folders, which is more than a script is listed, run or copied with; delete the folders it does not need"));
            list.Add(entry);
        }
        void Walk(string dir, string prefix)
        {
            foreach (var d in Directory.EnumerateDirectories(dir).Order(StringComparer.OrdinalIgnoreCase))
            {
                var name = Path.GetFileName(d);
                if (prefix.Length == 0 && name.Equals(".git", StringComparison.OrdinalIgnoreCase)) continue;
                if (PathLinks.IsLink(d)) continue;
                Add(new ScriptFile(prefix + name, 0, true));
                Walk(d, prefix + name + "/");
            }
            foreach (var f in Directory.EnumerateFiles(dir).Order(StringComparer.OrdinalIgnoreCase))
                if (!PathLinks.IsLink(f)) Add(new ScriptFile(prefix + Path.GetFileName(f), new FileInfo(f).Length, false));
        }
        if (Directory.Exists(folder)) Walk(folder, "");
        return list;
    }

    public string Read(string key, string path)
    {
        var full = Resolve(key, path);
        if (!File.Exists(full)) throw new ScriptProblem($"there is no file {path}", path);
        if (new FileInfo(full).Length > MaxFileBytes) throw new ScriptProblem($"{path} is larger than 1 MB", path);
        return File.ReadAllText(full);
    }

    /// <summary>
    /// A working file changed: (script key, path, the file's <see cref="Hash"/> now). The path and the hash are null
    /// when more than one file's content may have changed (a rename, a delete, a new folder, a restore, an undo).
    /// </summary>
    public event Action<string, string?, string?>? WorkingFilesChanged;

    private readonly Lock _writing = new();

    private static string HashOf(byte[] content) => Convert.ToHexStringLower(SHA256.HashData(content));

    /// <summary>What names a working file's content as it is now (the SHA-256 of its bytes); "" when there is no such file.</summary>
    public string Hash(string key, string path)
    {
        var full = Resolve(key, path);
        return File.Exists(full) ? HashOf(File.ReadAllBytes(full)) : "";
    }

    /// <summary>A file's text as <see cref="Read"/> gives it, with its <see cref="Hash"/>.</summary>
    public (string Text, string Hash) ReadWithHash(string key, string path)
    {
        lock (_writing) return (Read(key, path), Hash(key, path));
    }

    public void Write(string key, string path, string text) => WriteBytes(key, path, new System.Text.UTF8Encoding(false).GetBytes(text));

    /// <summary>
    /// Writes a file only when it is still as its reader last saw it: <paramref name="baseHash"/> is the <see cref="Hash"/>
    /// the reader holds ("" for a file that was not there). False, and nothing written, when the file changed since;
    /// <paramref name="hash"/> is the file's hash afterwards either way.
    /// </summary>
    public bool WriteUnchanged(string key, string path, string text, string baseHash, out string hash)
    {
        lock (_writing)
        {
            hash = Hash(key, path);
            if (!string.Equals(hash, baseHash, StringComparison.OrdinalIgnoreCase)) return false;
            var content = new System.Text.UTF8Encoding(false).GetBytes(text);
            WriteBytes(key, path, content);
            hash = HashOf(content);
            return true;
        }
    }

    /// <summary>Writes a file's content as it is (a file that is not text too), under the same rules as <see cref="Write"/>.</summary>
    public void WriteBytes(string key, string path, byte[] content)
    {
        var full = Resolve(key, path);
        if (content.Length > MaxFileBytes) throw new ScriptProblem($"{path} would be larger than 1 MB", path);
        if (!File.Exists(full) && Files(key).Count(f => !f.Folder) >= MaxFiles) throw new ScriptProblem($"a script holds at most {MaxFiles} files");
        if (Directory.Exists(full)) throw new ScriptProblem($"{path} is a folder", path);
        lock (_writing)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllBytes(full, content);
        }
        WorkingFilesChanged?.Invoke(key, path, HashOf(content));
    }

    /// <summary>
    /// Where the app keeps what belongs to a script's code concierge (the working files as they were before a turn):
    /// beside the scripts, never inside a script's folder, so none of it is a file or a version of the script.
    /// </summary>
    public const string CodeFolder = ".code";

    public string CodeFolderOf(string key)
    {
        return Path.Combine(root, CodeFolder, PlaceOf(key));
    }

    /// <summary>
    /// Copies every working file and folder into <paramref name="to"/> (emptied first): no .git, no links. A folder over
    /// <see cref="MaxEntries"/> is refused (<see cref="ScriptProblem"/>) before anything is copied.
    /// </summary>
    public void CopyWorkingFiles(string key, string to)
    {
        Files(key);
        ScriptWorkingCopy.Empty(to);
        ScriptWorkingCopy.CopyTree(FolderOf(key), to);
    }

    /// <summary>
    /// Puts the working files back exactly as <paramref name="from"/> holds them (a copy <see cref="CopyWorkingFiles"/>
    /// made): what is there is removed, the saved versions stay. Nothing is saved.
    /// </summary>
    public void PutBackWorkingFiles(string key, string from)
    {
        var folder = FolderOf(key);
        if (!Directory.Exists(from)) throw new ScriptProblem("the earlier files are not kept any more");
        foreach (var entry in Directory.EnumerateFileSystemEntries(folder))
        {
            if (Path.GetFileName(entry).Equals(".git", StringComparison.OrdinalIgnoreCase)) continue;
            if (Directory.Exists(entry) && !PathLinks.IsLink(entry)) Directory.Delete(entry, recursive: true);
            else if (Directory.Exists(entry)) Directory.Delete(entry);
            else File.Delete(entry);
        }
        ScriptWorkingCopy.CopyTree(from, folder);
        WorkingFilesChanged?.Invoke(key, null, null);
    }

    public void MakeFolder(string key, string path)
    {
        Directory.CreateDirectory(Resolve(key, path));
        WorkingFilesChanged?.Invoke(key, null, null);
    }

    public void Rename(string key, string path, string to)
    {
        var from = Resolve(key, path);
        var target = Resolve(key, to);
        if (File.Exists(target) || Directory.Exists(target)) throw new ScriptProblem($"there is already a {to}", to);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        if (File.Exists(from)) File.Move(from, target);
        else if (Directory.Exists(from)) Directory.Move(from, target);
        else throw new ScriptProblem($"there is no {path}", path);
        WorkingFilesChanged?.Invoke(key, null, null);
    }

    public void DeleteFile(string key, string path)
    {
        var full = Resolve(key, path);
        if (File.Exists(full)) File.Delete(full);
        else if (Directory.Exists(full)) Directory.Delete(full, recursive: true);
        else return;
        WorkingFilesChanged?.Invoke(key, null, null);
    }

    /// <summary>Whether the working files differ from the last saved version (true before the first Save).</summary>
    public async Task<bool> HasUnsavedAsync(string key, CancellationToken ct)
    {
        var folder = FolderOf(key);
        if (await HeadAsync(folder, ct) is null) return true;
        return (await Git(folder, ct, "status", "--porcelain")).Stdout.Trim().Length > 0;
    }

    /// <summary>Saves the working files as a version and returns its commit. With nothing changed, the last version's commit.</summary>
    public async Task<string> SaveAsync(string key, ScriptSaver saver, CancellationToken ct)
    {
        if (!ScriptSaver.Kinds.Contains(saver.Kind)) throw new ArgumentException($"'{saver.Kind}' is not a kind of saver");
        var folder = FolderOf(key);
        await Git(folder, ct, "add", "-A");
        var head = await HeadAsync(folder, ct);
        var changed = (await Git(folder, ct, "diff", "--cached", "--name-only")).Stdout
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (head is not null && changed.Length == 0) return head;
        var summary = head is null ? "Created" : string.Join(", ", changed.Take(5)) + (changed.Length > 5 ? $" and {changed.Length - 5} more" : "") + " changed";
        var who = saver.Who.ReplaceLineEndings(" ").Replace('<', ' ').Replace('>', ' ').Trim();
        await Git(folder, ct, "-c", $"user.name={saver.Kind}: {(who.Length == 0 ? "-" : who)}", "-c", "user.email=saved@yawble.invalid",
            "commit", "-q", "--allow-empty", "-m", summary);
        return await HeadAsync(folder, ct) ?? throw new GitException("the save made no version");
    }

    public async Task<IReadOnlyList<ScriptVersion>> HistoryAsync(string key, int limit, CancellationToken ct)
    {
        var folder = FolderOf(key);
        if (await HeadAsync(folder, ct) is null) return [];
        var log = await Git(folder, ct, "log", "-n", limit.ToString(CultureInfo.InvariantCulture), "--format=%H%x1f%aI%x1f%an%x1f%s");
        var versions = new List<ScriptVersion>();
        foreach (var line in log.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.TrimEnd('\r').Split('\x1f');
            if (parts.Length < 4) continue;
            var at = parts[2].IndexOf(": ", StringComparison.Ordinal);
            versions.Add(new ScriptVersion(parts[0], parts[1], at < 0 ? "person" : parts[2][..at], at < 0 ? parts[2] : parts[2][(at + 2)..], parts[3]));
        }
        return versions;
    }

    /// <summary>The text of a file as a saved version holds it; throws <see cref="ScriptProblem"/> when that version has no such file.</summary>
    public async Task<string> ReadSavedAsync(string key, string commit, string path, CancellationToken ct)
    {
        var folder = FolderOf(key);
        Resolve(key, path);
        var sha = await CommitAsync(folder, commit, ct);
        var r = await git.TryRunAsync(folder, ["show", $"{sha}:{path}"], ct);
        return r.ExitCode == 0 ? r.Stdout : throw new ScriptProblem($"the saved version has no file {path}", path);
    }

    /// <summary>Puts the working files back as a saved version. Nothing is saved: the next Save makes it the saved version.</summary>
    public async Task RestoreAsync(string key, string commit, CancellationToken ct)
    {
        var folder = FolderOf(key);
        var sha = await CommitAsync(folder, commit, ct);
        foreach (var entry in Directory.EnumerateFileSystemEntries(folder))
        {
            if (Path.GetFileName(entry).Equals(".git", StringComparison.OrdinalIgnoreCase)) continue;
            if (Directory.Exists(entry) && !PathLinks.IsLink(entry)) Directory.Delete(entry, recursive: true);
            else File.Delete(entry);
        }
        await Git(folder, ct, "checkout", sha, "--", ".");
        WorkingFilesChanged?.Invoke(key, null, null);
    }

    /// <summary>
    /// Copies a version's files into <paramref name="to"/> (made if missing): the saved version <paramref name="commit"/>,
    /// or with null the working files as they are, every one of them (a folder over <see cref="MaxEntries"/> is refused
    /// with a <see cref="ScriptProblem"/> and nothing is copied). No .git, no links.
    /// </summary>
    public async Task ExportAsync(string key, string? commit, string to, CancellationToken ct)
    {
        var folder = FolderOf(key);
        if (commit is null)
        {
            var files = Files(key);
            Directory.CreateDirectory(to);
            foreach (var f in files)
            {
                var target = Path.Combine(to, f.Path.Replace('/', Path.DirectorySeparatorChar));
                if (f.Folder) Directory.CreateDirectory(target);
                else
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    File.Copy(Path.Combine(folder, f.Path.Replace('/', Path.DirectorySeparatorChar)), target, overwrite: true);
                }
            }
            return;
        }
        var sha = await CommitAsync(folder, commit, ct);
        Directory.CreateDirectory(to);
        var tar = Path.Combine(to, ".export.tar");
        try
        {
            await Git(folder, ct, "archive", "--format=tar", "-o", tar, sha);
            await TarFile.ExtractToDirectoryAsync(tar, to, overwriteFiles: true, ct);
        }
        finally { File.Delete(tar); }
    }

    /// <summary>Removes the script's folder with its versions.</summary>
    public void Delete(string key)
    {
        var folder = FolderOf(key);
        ScriptWorkingCopy.Remove(CodeFolderOf(key));
        if (!Directory.Exists(folder)) return;
        // git marks its object files read-only, which a plain recursive delete refuses on Windows.
        foreach (var f in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
            File.SetAttributes(f, FileAttributes.Normal);
        Directory.Delete(folder, recursive: true);
    }

    // ------------------------------------------------------------------ paths and git

    private string Resolve(string key, string path)
    {
        var folder = FolderOf(key);
        var parts = (path ?? "").Split('/', StringSplitOptions.RemoveEmptyEntries);
        var bad = string.IsNullOrWhiteSpace(path) || path.Length > 400 || path.StartsWith('/') || path.Contains('\\') || path.Contains(':')
            || path.Contains('\0') || parts.Length == 0
            || parts.Any(p => p is "." or ".." || p.Trim() != p || p.EndsWith('.') || p.Equals(".git", StringComparison.OrdinalIgnoreCase)
                || p.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0);
        if (bad) throw new ScriptProblem($"'{path}' is not a path inside the script");
        var relative = string.Join(Path.DirectorySeparatorChar, parts);
        if (PathLinks.FirstLink(folder, relative) is not null) throw new ScriptProblem($"'{path}' goes through a link, which is not followed");
        return Path.Combine(folder, relative);
    }

    private async Task<string?> HeadAsync(string folder, CancellationToken ct)
    {
        var r = await git.TryRunAsync(folder, ["rev-parse", "--verify", "-q", "HEAD"], ct);
        return r.ExitCode == 0 && r.Stdout.Trim() is { Length: > 0 } sha ? sha : null;
    }

    private async Task<string> CommitAsync(string folder, string commit, CancellationToken ct)
    {
        if (!Regex.IsMatch(commit, "^[0-9a-f]{7,64}$")) throw new ScriptProblem("that is not a saved version");
        var r = await git.TryRunAsync(folder, ["rev-parse", "--verify", "-q", commit + "^{commit}"], ct);
        return r.ExitCode == 0 && r.Stdout.Trim() is { Length: > 0 } sha ? sha : throw new ScriptProblem("that is not a saved version of this script");
    }

    private async Task<GitResult> Git(string folder, CancellationToken ct, params string[] args)
    {
        var r = await git.TryRunAsync(folder, args, ct);
        if (r.ExitCode != 0) throw new GitException($"git {args[0]} failed in the script's folder: {(r.Stderr.Trim() is { Length: > 0 } e ? e : r.Stdout.Trim())}");
        return r;
    }
}
