using Yawble.Core.Ops;

namespace Yawble.Core.Tests.Ops;

/// <summary>
/// Sets <see cref="PathLinks.SeenWithReparseTag"/> for the guards that ask <see cref="PathLinks.IsLink(string)"/>: a path is
/// seen as one of the kinds in <see cref="Names"/> (with that kind's reparse tag, or as one whose tag cannot be read), or
/// left to the real file system. Disposing clears the seam.
/// </summary>
internal sealed class ReparseTagSeam : IDisposable
{
    public const uint Symlink = 0xA000000C;
    public const uint Junction = 0xA0000003;
    public const uint Cloud = 0x9000001A;
    public const uint Dedup = 0x80000013;

    /// <summary>The kinds seen as links: a symbolic link, a junction, and a reparse point whose tag cannot be read.</summary>
    public static readonly string[] Links = ["symlink", "junction", "unreadable"];

    /// <summary>The kinds seen as plain files or folders: a cloud placeholder and a deduplicated file.</summary>
    public static readonly string[] Plain = ["cloud", "dedup"];

    public static IEnumerable<string> Names => Links.Concat(Plain);

    private ReparseTagSeam(Func<string, string?> kindOfPath) =>
        PathLinks.SeenWithReparseTag.Value = path => kindOfPath(path) switch
        {
            "symlink" => Symlink,
            "junction" => Junction,
            "cloud" => Cloud,
            "dedup" => Dedup,
            "unreadable" => throw new IOException("the reparse tag cannot be read"),
            _ => null,
        };

    /// <summary>
    /// Sees a path as the kind <paramref name="kindOfName"/> gives for its leaf name, or leaves it to the file system when
    /// that is null. Default: the leaf name itself is the kind (a file or folder named "junction" is a junction).
    /// </summary>
    public static ReparseTagSeam ByName(Func<string, string?>? kindOfName = null)
    {
        kindOfName ??= name => name;
        return new ReparseTagSeam(path => kindOfName(Path.GetFileName(Path.TrimEndingDirectorySeparator(path))));
    }

    /// <summary>Sees exactly <paramref name="at"/> as <paramref name="kind"/>; every other path is left to the file system.</summary>
    public static ReparseTagSeam At(string at, string kind)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(at));
        return new ReparseTagSeam(path =>
            string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)), full, StringComparison.OrdinalIgnoreCase) ? kind : null);
    }

    public void Dispose() => PathLinks.SeenWithReparseTag.Value = null;
}
