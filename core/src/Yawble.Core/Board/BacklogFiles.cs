using System.Text;
using Yawble.Core.Ipc;
using Yawble.Core.Ui;

namespace Yawble.Core.Board;

/// <summary>
/// The files the person attaches to a backlog item (any kind, a pasted screenshot too): kept in the app's data folder
/// under backlog/&lt;label&gt;/, each under a safe name made like <see cref="Attachments"/>' ("name-2.ext" on a clash), in
/// the order they were added. A dispatch copies them to the team's documents (attachments/&lt;label&gt;/), where every
/// member can read them, and the Manager's text lists their full paths.
/// </summary>
public static class BacklogFiles
{
    public const int MaxCount = 10;
    public const int MaxBytes = 10 * 1024 * 1024;

    /// <summary>The folder in the app's data folder that holds every item's files.</summary>
    public const string Folder = "backlog";

    /// <summary>
    /// The names in the order they were added, one a line. A safe name never starts with '.', so it is never an attachment.
    /// </summary>
    private const string OrderFile = ".order";

    public sealed record Attached(string Name, long Size, bool Image);

    /// <summary>An item's files, in the order they were added; none when it has none (or there is no data folder).</summary>
    public static IReadOnlyList<Attached> List(string? dataDir, string label)
    {
        if (dataDir is null) return [];
        var dir = ItemDir(dataDir, label);
        if (!Directory.Exists(dir) || Ops.PathLinks.FirstLink(dataDir, Relative(label)) is not null) return [];
        return [.. Ordered(dir).Select(name =>
        {
            var path = Path.Combine(dir, name);
            return new Attached(name, new FileInfo(path).Length, IsImage(path));
        })];
    }

    /// <summary>
    /// Adds a file to an item; returns its stored name. <paramref name="base64"/> may carry a data: prefix. Refused (bad_params)
    /// when it has no data, is larger than 10 MB, or the item holds 10 files already.
    /// </summary>
    public static string Attach(string dataDir, string label, string? name, string? base64)
    {
        var shown = string.IsNullOrWhiteSpace(name) ? "the file" : name.Trim();
        var data = base64 ?? "";
        var comma = data.IndexOf(',');
        if (data.StartsWith("data:", StringComparison.Ordinal) && comma > 0) data = data[(comma + 1)..];
        byte[] bytes;
        try { bytes = Convert.FromBase64String(data); }
        catch (FormatException) { throw new RpcException("bad_params", $"{shown} is not readable file data"); }
        if (bytes.Length == 0) throw new RpcException("bad_params", $"{shown} has no data");
        if (bytes.Length > MaxBytes) throw new RpcException("bad_params", $"{shown} is larger than {MaxBytes / 1024 / 1024} MB");

        var dir = CheckedDir(dataDir, label);
        var names = Directory.Exists(dir) ? Ordered(dir) : [];
        if (names.Count >= MaxCount) throw new RpcException("bad_params", $"an item holds at most {MaxCount} attachments");
        Directory.CreateDirectory(dir);
        var clean = Attachments.CleanFile(name ?? "");
        var stem = Path.GetFileNameWithoutExtension(clean);
        var ext = Path.GetExtension(clean);
        var stored = clean;
        for (var n = 2; Taken(dir, names, stored); n++) stored = $"{stem}-{n}{ext}";
        var path = Path.Combine(dir, stored);
        try
        {
            File.WriteAllBytes(path, bytes);
            WriteOrder(dir, [.. names, stored]);
        }
        catch
        {
            TryDelete(path);
            throw;
        }
        return stored;
    }

    /// <summary>Removes one of an item's files (by its stored name); the item's folder goes with its last file.</summary>
    public static void Detach(string dataDir, string label, string name)
    {
        var dir = CheckedDir(dataDir, label);
        var names = Directory.Exists(dir) ? Ordered(dir) : [];
        var stored = Find(names, label, name);
        File.Delete(Path.Combine(dir, stored));
        var rest = names.Where(n => n != stored).ToList();
        if (rest.Count == 0) Directory.Delete(dir, recursive: true);
        else WriteOrder(dir, rest);
    }

    /// <summary>One of an item's files: its stored name and bytes.</summary>
    public static (string Name, byte[] Bytes) Read(string dataDir, string label, string name)
    {
        var dir = CheckedDir(dataDir, label);
        var stored = Find(Directory.Exists(dir) ? Ordered(dir) : [], label, name);
        return (stored, File.ReadAllBytes(Path.Combine(dir, stored)));
    }

    /// <summary>Removes an item's folder (the item was deleted). A folder that is a link, or on a link, is left alone.</summary>
    public static void Remove(string? dataDir, string label)
    {
        if (dataDir is null) return;
        var dir = ItemDir(dataDir, label);
        if (!Directory.Exists(dir) || Ops.PathLinks.FirstLink(dataDir, Relative(label)) is not null) return;
        Directory.Delete(dir, recursive: true);
    }

    /// <summary>
    /// Removes the folder of each item that is gone (a prune deletes archived items in SQL): every folder directly under
    /// backlog/ named as an item's label (<see cref="BoardStore.Label"/>) whose item is not in <paramref name="items"/>
    /// and is at most <paramref name="newest"/> (an item made since the ids were read is newer, and keeps its folder).
    /// A folder named otherwise, and a link, are left alone, as is everything when backlog/ itself is or goes through a link.
    /// A folder that cannot be removed is logged and skipped. Returns how many went.
    /// </summary>
    public static int Sweep(string? dataDir, IReadOnlySet<long> items, long newest, Action<string>? log = null)
    {
        if (dataDir is null) return 0;
        var root = Path.Combine(dataDir, Folder);
        if (!Directory.Exists(root) || Ops.PathLinks.FirstLink(dataDir, Folder) is not null) return 0;
        var removed = 0;
        foreach (var dir in Directory.EnumerateDirectories(root))
        {
            if (LabelId(Path.GetFileName(dir)) is not { } id || id > newest || items.Contains(id)) continue;
            try
            {
                if (Ops.PathLinks.IsLink(dir)) continue;
                foreach (var f in Ops.FolderWalk.Files(dir))
                    if (f.Attributes.HasFlag(FileAttributes.ReadOnly)) f.Attributes &= ~FileAttributes.ReadOnly;
                Directory.Delete(dir, recursive: true);
                removed++;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                log?.Invoke($"Backlog: the files of deleted item {Path.GetFileName(dir)} were not removed from {dir}: {e.Message}");
            }
        }
        return removed;
    }

    /// <summary>The item id a folder name is the label of ("B007" is 7; "B7", "B0007" and "notes" are none).</summary>
    public static long? LabelId(string? name) =>
        name is { Length: > 1 } && name[0] == 'B' && name.AsSpan(1).IndexOfAnyExceptInRange('0', '9') < 0
        && long.TryParse(name.AsSpan(1), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var id)
        && BoardStore.Label(id) == name ? id : null;

    /// <summary>
    /// Puts an item's files in the team's documents, attachments/&lt;label&gt;/ (what was there goes first, files or not).
    /// Returns their full paths there, in the order they were added.
    /// </summary>
    public static IReadOnlyList<string> CopyTo(string? dataDir, string label, string documents)
    {
        var target = DocumentsDir(documents, label);
        if (Ops.PathLinks.FirstLink(documents, Path.Combine(Attachments.Folder, label)) is not null)
            throw new RpcException("bad_params", $"'{target}' goes through a link, which is not followed");
        if (Directory.Exists(target)) Directory.Delete(target, recursive: true);
        var files = List(dataDir, label);
        if (files.Count == 0) return [];
        Directory.CreateDirectory(target);
        var source = ItemDir(dataDir!, label);
        var paths = new List<string>();
        foreach (var f in files)
        {
            var path = Path.Combine(target, f.Name);
            File.Copy(Path.Combine(source, f.Name), path);
            paths.Add(path);
        }
        return paths;
    }

    /// <summary>
    /// The full paths of the item's files in the team's documents (what the last dispatch copied there), in the order
    /// they were added to the item; others found there come after, by name. None when there are none.
    /// </summary>
    public static IReadOnlyList<string> InDocuments(string? dataDir, string label, string documents)
    {
        var dir = DocumentsDir(documents, label);
        if (!Directory.Exists(dir) || Ops.PathLinks.FirstLink(documents, Path.Combine(Attachments.Folder, label)) is not null) return [];
        var there = Directory.EnumerateFiles(dir).Where(p => !Ops.PathLinks.IsLink(p)).Select(Path.GetFileName).OfType<string>()
            .Order(StringComparer.OrdinalIgnoreCase).ToList();
        var order = List(dataDir, label).Select(f => f.Name).ToList();
        return [.. there.OrderBy(n => order.FindIndex(o => string.Equals(o, n, StringComparison.OrdinalIgnoreCase)) is var i && i < 0 ? int.MaxValue : i)
            .Select(n => Path.Combine(dir, n))];
    }

    /// <summary>
    /// As <see cref="InDocuments"/>, for an item an import numbered anew and this computer has not sent: the team's documents
    /// came with their folders under the old numbers, and the folder of its new number may be another item's. So only the
    /// item's own files are listed, each from the first of <paramref name="earlier"/>'s folders that holds it byte for byte.
    /// </summary>
    public static IReadOnlyList<string> OwnInDocuments(string? dataDir, string label, IReadOnlyList<string> earlier, string documents) =>
        [.. List(dataDir, label).Select(f => earlier
                .Where(folder => Ops.PathLinks.FirstLink(documents, Path.Combine(Attachments.Folder, folder, f.Name)) is null)
                .Select(folder => Path.Combine(DocumentsDir(documents, folder), f.Name))
                .FirstOrDefault(path => Same(Path.Combine(ItemDir(dataDir!, label), f.Name), path)))
            .OfType<string>()];

    private static bool Same(string own, string there) =>
        File.Exists(there) && new FileInfo(there).Length == new FileInfo(own).Length && File.ReadAllBytes(own).AsSpan().SequenceEqual(File.ReadAllBytes(there));

    /// <summary>The text with the item's files named (as <see cref="Attachments.WithImages"/> names images): what the Manager reads.</summary>
    public static string WithFiles(string text, IReadOnlyList<string> paths)
    {
        if (paths.Count == 0) return text;
        var sb = new StringBuilder(text.TrimEnd());
        sb.Append("\n\n").Append(paths.Count == 1 ? "The person attached a file to this item" : $"The person attached {paths.Count} files to this item")
          .Append(". Open each with your file-reading tool to read it:");
        foreach (var p in paths) sb.Append("\n- ").Append(p);
        return sb.ToString();
    }

    /// <summary>Where an item's files are kept.</summary>
    public static string ItemDir(string dataDir, string label) => Path.Combine(dataDir, Relative(label));

    private static string Relative(string label) => Path.Combine(Folder, label);

    private static string DocumentsDir(string documents, string label) => Path.Combine(documents, Attachments.Folder, label);

    private static string CheckedDir(string dataDir, string label)
    {
        var dir = ItemDir(dataDir, label);
        // A folder that is a link could put the files anywhere.
        if (Ops.PathLinks.FirstLink(dataDir, Relative(label)) is not null) throw new RpcException("bad_params", $"'{dir}' goes through a link, which is not followed");
        return dir;
    }

    /// <summary>The files' names in the order they were added: the order file's that still exist, then any others by name.</summary>
    private static List<string> Ordered(string dir)
    {
        var present = Directory.EnumerateFiles(dir).Where(p => !Ops.PathLinks.IsLink(p)).Select(Path.GetFileName).OfType<string>()
            .Where(n => !n.StartsWith('.')).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var orderPath = Path.Combine(dir, OrderFile);
        var listed = File.Exists(orderPath) ? File.ReadAllLines(orderPath) : [];
        var names = listed.Where(present.Contains).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        names.AddRange(present.Where(n => !names.Contains(n, StringComparer.OrdinalIgnoreCase)).Order(StringComparer.OrdinalIgnoreCase));
        return names;
    }

    private static void WriteOrder(string dir, IEnumerable<string> names) =>
        File.WriteAllLines(Path.Combine(dir, OrderFile), names);

    private static bool Taken(string dir, IReadOnlyList<string> names, string name) =>
        names.Contains(name, StringComparer.OrdinalIgnoreCase) || Path.Exists(Path.Combine(dir, name));

    private static string Find(IReadOnlyList<string> names, string label, string name) =>
        names.FirstOrDefault(n => string.Equals(n, name?.Trim(), StringComparison.OrdinalIgnoreCase))
        ?? throw new RpcException("not_found", $"{label} has no attachment named {name}");

    /// <summary>Whether a file is a PNG, JPEG, GIF or WebP image, by its first bytes (never by its name).</summary>
    private static bool IsImage(string path)
    {
        var head = new byte[12];
        int read;
        using (var s = File.OpenRead(path)) read = s.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
        return Attachments.Kind(head[..read]) is not null;
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
