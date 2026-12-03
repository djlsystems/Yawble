using System.Text;
using System.Text.Json.Nodes;

namespace Yawble.Core.Teams;

/// <summary>
/// A team's shared documents folder:&lt;team root&gt;/documents, where the team writes what
/// the person should read (reports, specs, plans) and keeps what it needs between runs. Every member reads and writes it
/// as plain files ($YAWBLE_TEAM_DOCS); the person browses, reads, edits, uploads, renames and deletes here. Paths are always
/// relative to the folder: anything that would leave it, or pass through a link, is refused.
/// </summary>
public sealed class TeamDocuments(TeamRepos repos)
{
    public const string Folder = "documents";
    public const long MaxUploadBytes = 25L * 1024 * 1024;
    public const long MaxInlineBytes = 2L * 1024 * 1024;

    private static readonly HashSet<string> TextKinds = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".log", ".csv", ".tsv", ".json", ".yaml", ".yml", ".xml", ".toml", ".ini", ".cfg", ".conf", ".sh", ".ps1",
        ".bat", ".cmd", ".py", ".js", ".ts", ".tsx", ".jsx", ".vue", ".cs", ".csproj", ".sln", ".java", ".go", ".rs", ".rb",
        ".php", ".c", ".h", ".cpp", ".hpp", ".css", ".scss", ".sql", ".html", ".htm", ".env", ".gitignore",
    };

    private static readonly Dictionary<string, string> ImageKinds = new(StringComparer.OrdinalIgnoreCase)
    {
        [".png"] = "image/png", [".jpg"] = "image/jpeg", [".jpeg"] = "image/jpeg", [".gif"] = "image/gif", [".webp"] = "image/webp",
        [".svg"] = "image/svg+xml", [".bmp"] = "image/bmp",
    };

    /// <summary>The team's documents folder (made when first asked for).</summary>
    public string Root(string team)
    {
        var root = Path.GetFullPath(Path.Combine(repos.TeamRoot(team), Folder));
        Directory.CreateDirectory(root);
        return root;
    }

    public JsonObject List(string team, string? path)
    {
        var root = Root(team);
        var dir = Resolve(root, path, mustExist: true);
        if (!Directory.Exists(N(dir))) throw new DocumentsException("not_a_folder", $"'{path}' is not a folder");
        var entries = new JsonArray();
        var at = Relative(root, dir);
        // Each entry's path is built from its own listed name (never made full, which would drop a trailing dot or space).
        foreach (var info in new DirectoryInfo(N(dir)).EnumerateFileSystemInfos()
                     .Where(i => !Ops.PathLinks.IsLink(Path.Combine(dir, i.Name), N(Path.Combine(dir, i.Name))))
                     .OrderBy(i => i is FileInfo).ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase))
        {
            entries.Add(new JsonObject
            {
                ["name"] = info.Name,
                ["path"] = at.Length == 0 ? info.Name : at + "/" + info.Name,
                ["folder"] = info is DirectoryInfo,
                ["size"] = info is FileInfo f ? f.Length : null,
                ["modified"] = info.LastWriteTimeUtc.ToString("O"),
            });
        }
        return new JsonObject { ["path"] = at, ["entries"] = entries };
    }

    /// <summary>A file as the viewer shows it: markdown and text inline, images as a data URL, anything else described.</summary>
    public JsonObject Read(string team, string path)
    {
        var root = Root(team);
        var file = Resolve(root, path, mustExist: true);
        if (!File.Exists(N(file))) throw new DocumentsException("not_a_file", $"'{path}' is not a file");
        var info = new FileInfo(N(file));
        var ext = Path.GetExtension(file);
        var result = new JsonObject { ["path"] = Relative(root, file), ["name"] = Path.GetFileName(file),["size"] = info.Length, ["modified"] = info.LastWriteTimeUtc.ToString("O") };
        if (info.Length > MaxInlineBytes)
        {
            result["kind"] = "large";
            return result;
        }
        if (ext.Equals(".md", StringComparison.OrdinalIgnoreCase) || ext.Equals(".markdown", StringComparison.OrdinalIgnoreCase))
        {
            result["kind"] = "markdown";
            result["text"] = File.ReadAllText(N(file));
        }
        else if (ImageKinds.TryGetValue(ext, out var mime))
        {
            result["kind"] = "image";
            result["dataUrl"] = $"data:{mime};base64,{Convert.ToBase64String(File.ReadAllBytes(N(file)))}";
        }
        else if (TextKinds.Contains(ext) || ext.Length == 0 || LooksLikeText(N(file)))
        {
            result["kind"] = "text";
            result["text"] = File.ReadAllText(N(file));
        }
        else
        {
            result["kind"] = "binary";
        }
        return result;
    }

    /// <summary>Writes a text file (a new one, or an edit), creating its folder.</summary>
    public JsonObject Write(string team, string path, string text)
    {
        var root = Root(team);
        var file = Resolve(root, path, mustExist: false);
        if (Directory.Exists(N(file))) throw new DocumentsException("is_a_folder", $"'{path}' is a folder");
        NewNamesUsable(root, file, path);
        if (Encoding.UTF8.GetByteCount(text) > MaxUploadBytes) throw new DocumentsException("too_large", "at most 25 MB");
        // Agents write this folder: the file is written below plain folders only, and replaces a link at its own name.
        // The \\?\ form: an existing "notes." is written by its own name, never "notes" beside it.
        Ops.HostWrites.WriteAllText(root, Ops.WindowsDelete.Extended(file), text);
        return Read(team, Relative(root, file));
    }

    /// <summary>Adds a file the person uploaded into a folder; a name already there gets " (2)", " (3)"... unless replacing.</summary>
    public JsonObject Upload(string team, string? folder, string name, string base64, bool replace)
    {
        var root = Root(team);
        var dir = Resolve(root, folder, mustExist: true);
        if (!Directory.Exists(N(dir))) throw new DocumentsException("not_a_folder", $"'{folder}' is not a folder");
        var clean = CleanName(name);
        byte[] bytes;
        try { bytes = Convert.FromBase64String(base64); }
        catch (FormatException) { throw new DocumentsException("bad_params", "the file's content did not arrive whole"); }
        if (bytes.LongLength > MaxUploadBytes) throw new DocumentsException("too_large", $"'{clean}' is larger than 25 MB");
        var target = Path.Combine(dir, clean);
        if (!replace)
        {
            var stem = Path.GetFileNameWithoutExtension(clean);
            var ext = Path.GetExtension(clean);
            // A link counts as a name already there (a dangling one too): the upload gets the next free name.
            for (var i = 2; File.Exists(N(target)) || Directory.Exists(N(target)) || Ops.PathLinks.IsLink(target, N(target)); i++) target = Path.Combine(dir, $"{stem} ({i}){ext}");
        }
        else if (Directory.Exists(N(target)) && !Ops.PathLinks.IsLink(target, N(target)))
        {
            throw new DocumentsException("is_a_folder", $"'{clean}' is a folder");
        }
        // Replacing a name that is a link replaces the link itself; what it points at is not written.
        Ops.HostWrites.WriteAllBytes(root, Ops.WindowsDelete.Extended(target), bytes);
        return new JsonObject { ["path"] = Relative(root, target) };
    }

    public JsonObject MakeFolder(string team, string? parent, string name)
    {
        var root = Root(team);
        var dir = Resolve(root, parent, mustExist: true);
        var target = Path.Combine(dir, CleanName(name));
        if (File.Exists(N(target)) || Directory.Exists(N(target))) throw new DocumentsException("exists", $"'{name}' is already there");
        Directory.CreateDirectory(N(target));
        return new JsonObject { ["path"] = Relative(root, target) };
    }

    public JsonObject Rename(string team, string path, string newName)
    {
        var root = Root(team);
        var from = Resolve(root, path, mustExist: true);
        if (PathsEqual(from, root)) throw new DocumentsException("not_allowed", "the documents folder itself cannot be renamed");
        var to = Path.Combine(Path.GetDirectoryName(from)!, CleanName(newName));
        if (PathsEqual(from, to)) return new JsonObject { ["path"] = Relative(root, to) };
        if (File.Exists(N(to)) || Directory.Exists(N(to)) || Ops.PathLinks.IsLink(to, N(to)))
            throw new DocumentsException("exists", $"'{newName}' is already there");
        if (Directory.Exists(N(from))) Directory.Move(N(from), N(to));
        else File.Move(N(from), N(to));
        return new JsonObject { ["path"] = Relative(root, to) };
    }

    public void Delete(string team, string path)
    {
        var root = Root(team);
        var target = Resolve(root, path, mustExist: true);
        if (PathsEqual(target, root)) throw new DocumentsException("not_allowed", "the documents folder itself cannot be deleted");
        // Never through the file's attributes: a hard link in the documents shares them with a file outside. The \\?\ form:
        // "notes." is removed by its own name, never "notes" beside it.
        if (Directory.Exists(N(target))) Ops.TreeRemoval.Delete(Ops.WindowsDelete.Extended(target));
        else Ops.TreeRemoval.DeleteFile(Ops.WindowsDelete.Extended(target));
    }

    // ------------------------------------------------------------------ path safety

    /// <summary>
    /// A path inside the documents folder: relative, with / or \, never leaving the folder, and never passing through a link
    /// or junction (which could point anywhere). Each name is kept exactly as given, never made full or trimmed: on Windows
    /// "notes." is its own entry, and normalising it would reach "notes" beside it. So containment is by the text alone:
    /// refused are a "." or ".." name, an empty name ("a//b"), a drive or UNC start ("C:x", "//srv/s"), a ':' (a drive or
    /// a stream) and a NUL. Only a leading or trailing '/' (or '\') is dropped. The answer is the root joined with the names
    /// (its file system calls go with the \\?\ form, <see cref="N"/>).
    /// </summary>
    internal static string Resolve(string root, string? relative, bool mustExist)
    {
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var given = (relative ?? "").Replace('\\', '/');
        var rel = given.Trim('/');
        if (rel.Length == 0) return root;
        if (given.StartsWith("//", StringComparison.Ordinal) || Path.IsPathRooted(rel) || rel.Contains(':') || rel.Contains('\0'))
            throw new DocumentsException("bad_path", $"'{relative}' must be a path inside the team's documents");
        var parts = rel.Split('/');
        if (parts.Any(p => p is "" or "." or ".."))
            throw new DocumentsException("bad_path", $"'{relative}' must be a path inside the team's documents");
        var at = root;
        foreach (var part in parts)
        {
            at = Path.Combine(at, part);
            if (Ops.PathLinks.IsLink(at, N(at)))
                throw new DocumentsException("bad_path", $"'{relative}' goes through a link, which is not followed");
        }
        if (mustExist && !File.Exists(N(at)) && !Directory.Exists(N(at)))
            throw new DocumentsException("not_found", $"'{relative}' is not there");
        return at;
    }

    /// <summary>
    /// The form a file system call is made with: on Windows the \\?\ form, which keeps a name ending in a dot or a space
    /// ("notes.", "plan ") as it is; a plain path would lose the dot or space and reach "notes" or "plan" beside it.
    /// </summary>
    private static string N(string path) => Ops.WindowsDelete.Extended(path);

    /// <summary>
    /// A file being written may make new names (the file, folders above it). A new name may not end in a dot or a space on
    /// Windows: Windows tools cannot open such a name, and a plain path would write its neighbour without the dot. An existing
    /// entry with such a name (an agent made it) is written by its own name.
    /// </summary>
    private static void NewNamesUsable(string root, string file, string path)
    {
        if (!OperatingSystem.IsWindows()) return;
        var at = root;
        foreach (var part in Relative(root, file).Split('/'))
        {
            at = Path.Combine(at, part);
            if (File.Exists(N(at)) || Directory.Exists(N(at))) continue;
            if (part.EndsWith('.') || part.EndsWith(' '))
                throw new DocumentsException("bad_name", $"'{path}': a new name cannot end in a dot or a space");
            if (TeamRepos.IsWindowsDeviceName(part))
                throw new DocumentsException("bad_name", $"'{path}': '{part}' is a Windows device name");
        }
    }

    /// <summary>
    /// A new name (Upload, MakeFolder, Rename's new name) exactly as given, never changed: a name with white space at either end
    /// (space, tab, no-break space, ideographic space, ...) is refused on every OS, never trimmed onto its neighbour ("notes "
    /// is not "notes"). An existing entry with such a name is still reached by its own path (<see cref="Resolve"/>).
    /// </summary>
    private static string CleanName(string name)
    {
        var n = name ?? "";
        if (n.Length == 0 || n is "." or ".." || n.IndexOfAny(['/', '\\', ':', '*', '?', '"', '<', '>', '|', '\0']) >= 0 || n.Length > 200)
            throw new DocumentsException("bad_name", $"'{name}' is not a usable name (no / \\ : * ? \" < > |)");
        if (char.IsWhiteSpace(n[0]) || char.IsWhiteSpace(n[^1]))
            throw new DocumentsException("bad_name", $"'{name}' is not a usable name (it cannot start or end with a space)");
        // A new name ending in a dot is refused on Windows, never made into the name without it (a neighbour, perhaps).
        if (OperatingSystem.IsWindows() && n.EndsWith('.'))
            throw new DocumentsException("bad_name", $"'{name}' is not a usable name (it cannot end in a dot)");
        // A new device name (NUL, CON, COM1, NUL.txt...) is refused on Windows: writing it reaches the device, not a file.
        if (OperatingSystem.IsWindows() && TeamRepos.IsWindowsDeviceName(n))
            throw new DocumentsException("bad_name", $"'{name}' is a Windows device name");
        return n;
    }

    /// <summary>The path of <paramref name="full"/> (the root joined with names, as <see cref="Resolve"/> makes it) with /, as given: never made full.</summary>
    private static string Relative(string root, string full)
    {
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        if (string.Equals(full, root, StringComparison.OrdinalIgnoreCase)) return "";
        if (!full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new DocumentsException("bad_path", "a path outside the team's documents");
        return full[(root.Length + 1)..].Replace('\\', '/');
    }

    private static bool PathsEqual(string a, string b) =>
        string.Equals(Path.TrimEndingDirectorySeparator(a), Path.TrimEndingDirectorySeparator(b), StringComparison.OrdinalIgnoreCase);

    /// <summary>No NUL in the first 8 KB: shown as text.</summary>
    private static bool LooksLikeText(string file)
    {
        using var s = File.OpenRead(file);
        var buffer = new byte[Math.Min(8192, s.Length)];
        var n = s.Read(buffer, 0, buffer.Length);
        return Array.IndexOf(buffer, (byte)0, 0, n) < 0;
    }
}

public sealed class DocumentsException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}
