using System.Buffers.Binary;
using System.Text;

namespace Yawble.Core.Launch;

/// <summary>
/// The libraries a macOS program loads, read from its Mach-O load commands (never by running it). A Homebrew Node.js
/// loads its dependencies from other kegs (/opt/homebrew/opt/libuv/lib/libuv.1.dylib, openssl@3, icu4c, ...), which a
/// run must be able to read for node to start under the sandbox (<see cref="HostTools.DetectMacTools"/>).
/// </summary>
public static class MachO
{
    private const uint Magic32 = 0xfeedface, Magic64 = 0xfeedfacf;
    private const uint FatMagic = 0xcafebabe, FatMagic64 = 0xcafebabf;

    // LC_LOAD_DYLIB, LC_LOAD_WEAK_DYLIB, LC_REEXPORT_DYLIB, LC_LAZY_LOAD_DYLIB, LC_LOAD_UPWARD_DYLIB.
    private static readonly HashSet<uint> DylibCommands = [0xc, 0x80000018, 0x8000001f, 0x20, 0x80000023];

    /// <summary>More than any real program's load commands: a file claiming more is not read.</summary>
    private const int MaxCommandBytes = 4 * 1024 * 1024;

    /// <summary>The install names of the libraries <paramref name="path"/> loads, in order, every slice of a universal file; empty when it is not a Mach-O file or cannot be read.</summary>
    public static IReadOnlyList<string> Dylibs(string path)
    {
        try
        {
            using var file = File.OpenRead(path);
            return Read(file);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return [];
        }
    }

    /// <summary>As <see cref="Dylibs(string)"/>, from a stream that can seek.</summary>
    public static IReadOnlyList<string> Read(Stream file)
    {
        var found = new List<string>();
        var head = ReadAt(file, 0, 8);
        if (head is null) return found;
        var magicBe = BinaryPrimitives.ReadUInt32BigEndian(head);
        if (magicBe is FatMagic or FatMagic64)
        {
            var count = BinaryPrimitives.ReadUInt32BigEndian(head.AsSpan(4));
            if (count is 0 or > 32) return found; // not a universal file (a Java class file has the same magic and a large count)
            var entry = magicBe == FatMagic ? 20 : 32;
            var table = ReadAt(file, 8, (int)count * entry);
            if (table is null) return found;
            for (var i = 0; i < count; i++)
            {
                var e = table.AsSpan(i * entry);
                var offset = magicBe == FatMagic ? BinaryPrimitives.ReadUInt32BigEndian(e[8..]) : (long)BinaryPrimitives.ReadUInt64BigEndian(e[8..]);
                foreach (var lib in Thin(file, offset))
                    if (!found.Contains(lib, StringComparer.Ordinal)) found.Add(lib);
            }
            return found;
        }
        found.AddRange(Thin(file, 0));
        return found;
    }

    private static List<string> Thin(Stream file, long start)
    {
        var libs = new List<string>();
        var header = ReadAt(file, start, 32);
        if (header is null) return libs;
        var magic = BinaryPrimitives.ReadUInt32LittleEndian(header);
        if (magic is not (Magic32 or Magic64)) return libs; // Apple's programs are little-endian
        var commands = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(16));
        var size = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(20));
        if (size > MaxCommandBytes) return libs;
        var body = ReadAt(file, start + (magic == Magic64 ? 32 : 28), (int)size);
        if (body is null) return libs;
        var at = 0;
        for (var i = 0; i < commands && at + 8 <= body.Length; i++)
        {
            var cmd = BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(at));
            var cmdSize = (int)Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(at + 4)), int.MaxValue);
            if (cmdSize < 8 || at + cmdSize > body.Length) break;
            if (DylibCommands.Contains(cmd) && cmdSize >= 24)
            {
                var nameAt = (int)BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(at + 8));
                if (nameAt >= 24 && nameAt < cmdSize)
                {
                    var name = body.AsSpan(at + nameAt, cmdSize - nameAt);
                    var end = name.IndexOf((byte)0);
                    var text = Encoding.UTF8.GetString(end < 0 ? name : name[..end]);
                    if (text.Length > 0) libs.Add(text);
                }
            }
            at += cmdSize;
        }
        return libs;
    }

    private static byte[]? ReadAt(Stream file, long offset, int count)
    {
        if (offset < 0 || count < 0 || offset + count > file.Length) return null;
        file.Position = offset;
        var buffer = new byte[count];
        file.ReadExactly(buffer);
        return buffer;
    }
}
