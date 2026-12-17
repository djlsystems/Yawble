using Yawble.Core.Policy;

namespace Yawble.Core.Teams;

/// <summary>
/// A path stored relative to a root (the team's folder or the data folder): segments joined with '/', never a drive, never
/// a leading '/', never '.' or '..'. The same text means the same place on every system; it is joined to the root with the
/// system's own separator when it is read.
/// </summary>
public static class RelativePaths
{
    public const char Separator = '/';

    /// <summary>True when <paramref name="relative"/> is a well-formed stored path (the empty text is the root itself).</summary>
    public static bool IsWellFormed(string? relative) => Segments(relative) is not null;

    /// <summary>The path to store for <paramref name="absolute"/> under <paramref name="root"/>, or null when it is not inside it.</summary>
    public static string? Relativize(string root, string absolute, StringComparison comparison)
    {
        var r = root.Replace('\\', Separator).TrimEnd(Separator);
        var a = absolute.Replace('\\', Separator).TrimEnd(Separator);
        if (r.Length == 0 || a.Length < r.Length || !a.StartsWith(r, comparison)) return null;
        if (a.Length == r.Length) return "";
        if (a[r.Length] != Separator) return null;
        var rest = a[(r.Length + 1)..];
        return Segments(rest) is null ? null : rest;
    }

    /// <summary>The place <paramref name="relative"/> names under <paramref name="root"/>, joined with this system's separator.</summary>
    public static string Resolve(string root, string relative) =>
        Path.Combine([root, .. Segments(relative) ?? throw Bad(relative)]);

    /// <summary>As <see cref="Resolve(string, string)"/>, for a path of another system (<paramref name="paths"/>' own rules).</summary>
    public static string Resolve(PolicyPaths paths, string root, string relative) =>
        paths.Combine(root, Segments(relative) ?? throw Bad(relative));

    private static ArgumentException Bad(string relative) =>
        new($"not a relative stored path: {relative}", nameof(relative));

    private static string[]? Segments(string? relative)
    {
        if (relative is null) return null;
        if (relative.Length == 0) return [];
        if (relative.Contains('\\') || relative.Contains('\0') || relative.Contains(':')) return null;
        var parts = relative.Split(Separator);
        return parts.Any(p => p.Length == 0 || p is "." or "..") ? null : parts;
    }
}
