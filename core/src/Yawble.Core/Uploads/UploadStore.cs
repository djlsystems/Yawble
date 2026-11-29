using System.Security.Cryptography;
using Yawble.Core.Ipc;

namespace Yawble.Core.Uploads;

/// <summary>The limits of an <see cref="UploadStore"/>.</summary>
public sealed record UploadLimits
{
    /// <summary>The largest upload: the largest document a person may add (Teams.TeamDocuments.MaxUploadBytes).</summary>
    public long MaxBytes { get; init; } = Teams.TeamDocuments.MaxUploadBytes;

    /// <summary>The most bytes one piece may hold. As base64 inside its call, a piece of this size is about 700 KiB.</summary>
    public int MaxChunkBytes { get; init; } = 512 * 1024;

    /// <summary>Uploads open at once, every caller's together.</summary>
    public int MaxOpen { get; init; } = 32;

    /// <summary>Uploads one caller may have open at once (a message carries up to six images).</summary>
    public int MaxOpenPerOwner { get; init; } = 8;

    /// <summary>How long an upload may go without a piece before it is removed.</summary>
    public TimeSpan IdleFor { get; init; } = TimeSpan.FromMinutes(10);
}

/// <summary>
/// Files on their way into the core in pieces. A caller far away (a browser viewing this computer through the cloud
/// site) sends a file as several small calls instead of one large one: it begins an upload saying the size, sends
/// the pieces in order, and then makes the call the file is for, naming the upload instead of carrying the bytes
/// (<see cref="UploadRpc"/>).
/// <para>
/// The pieces go to a file in a folder of the app's data folder that no team, member or agent can reach. The file's
/// name is the upload's id, which the store makes from random bytes; nothing a caller sends is ever part of a path.
/// An upload belongs to the caller that began it: any other caller is told it does not exist. A piece out of order,
/// too large or past the size the upload began with ends the upload and removes its file, as does anything else
/// that goes wrong; an upload nobody adds to is removed after a while, and the folder is emptied when the store
/// starts (what an earlier run of the core left).
/// </para>
/// </summary>
public sealed class UploadStore
{
    private sealed class Upload(string owner, string path, long size, long touched)
    {
        public string Owner { get; } = owner;
        public string Path { get; } = path;
        public long Size { get; } = size;
        public long Received { get; set; }
        public long Next { get; set; }
        public long Touched { get; set; } = touched;
    }

    private const string Extension = ".part";
    private readonly Lock _lock = new();
    private readonly Dictionary<string, Upload> _open = new(StringComparer.Ordinal);
    private readonly string _folder;
    private readonly TimeProvider _clock;

    public UploadLimits Limits { get; }

    /// <param name="folder">Where the pieces are kept; made if missing (user-only), and emptied of earlier uploads.</param>
    public UploadStore(string folder, TimeProvider? clock = null, UploadLimits? limits = null)
    {
        _folder = Path.GetFullPath(folder);
        _clock = clock ?? TimeProvider.System;
        Limits = limits ?? new UploadLimits();
        Companion.UserOnlyFile.CreatePrivateDirectory(_folder);
        foreach (var left in Directory.EnumerateFiles(_folder, "*" + Extension)) TryDelete(left);
    }

    /// <summary>How many uploads are open.</summary>
    public int Open { get { lock (_lock) return _open.Count; } }

    /// <summary>Begins an upload of exactly <paramref name="size"/> bytes for <paramref name="owner"/>. Returns its id.</summary>
    public string Begin(string owner, long size)
    {
        if (size < 0) throw new RpcException("bad_params", "size is the file's size in bytes");
        if (size > Limits.MaxBytes) throw new RpcException("too_large", $"the file is larger than {Limits.MaxBytes / 1024 / 1024} MB");
        lock (_lock)
        {
            SweepLocked();
            if (_open.Values.Count(u => u.Owner == owner) >= Limits.MaxOpenPerOwner || _open.Count >= Limits.MaxOpen)
                throw new RpcException("busy", "too many files are being sent at once; try again in a moment");
            var id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
            var path = Path.Combine(_folder, id + Extension);
            try
            {
                // A new file only: an id never opens a file that is already there.
                using var made = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                TryDelete(path);
                throw new RpcException("io", e.Message);
            }
            _open[id] = new Upload(owner, path, size, _clock.GetTimestamp());
            return id;
        }
    }

    /// <summary>
    /// Adds the next piece (base64) of the owner's upload. <paramref name="index"/> counts from 0 and must be the
    /// next one. Returns the bytes received so far. A piece that is refused ends the upload.
    /// </summary>
    public long Chunk(string owner, string id, long index, string base64)
    {
        lock (_lock)
        {
            SweepLocked();
            var upload = Find(owner, id);
            try
            {
                if (index != upload.Next) throw new RpcException("bad_params", "the pieces of the file did not arrive in order");
                // Sizes are checked on the text, before anything is decoded or allocated.
                if (base64.Length == 0 || base64.Length % 4 != 0 || base64.Length > (Limits.MaxChunkBytes + 2L) / 3 * 4)
                    throw new RpcException("bad_params", $"a piece of the file is empty, cut short or larger than {Limits.MaxChunkBytes / 1024} KiB");
                var padding = base64[^1] != '=' ? 0 : base64[^2] != '=' ? 1 : 2;
                var length = base64.Length / 4 * 3 - padding;
                if (length <= 0 || length > Limits.MaxChunkBytes || upload.Received + length > upload.Size)
                    throw new RpcException("bad_params", "the pieces of the file hold more than the size it began with");
                var bytes = new byte[length];
                if (!Convert.TryFromBase64String(base64, bytes, out var written) || written != length)
                    throw new RpcException("bad_params", "a piece of the file did not arrive whole");
                using (var file = new FileStream(upload.Path, FileMode.Append, FileAccess.Write, FileShare.None))
                    file.Write(bytes);
                upload.Received += length;
                upload.Next++;
                upload.Touched = _clock.GetTimestamp();
                return upload.Received;
            }
            catch (Exception e)
            {
                Remove(id, upload);
                if (e is IOException or UnauthorizedAccessException) throw new RpcException("io", e.Message);
                throw;
            }
        }
    }

    /// <summary>
    /// The whole file of the owner's upload, which ends here: the upload and its file are gone when this returns or
    /// throws. An upload that has not received every byte it began with is refused.
    /// </summary>
    public byte[] Take(string owner, string id)
    {
        lock (_lock)
        {
            SweepLocked();
            var upload = Find(owner, id);
            try
            {
                if (upload.Received != upload.Size) throw new RpcException("bad_params", "the file's content did not arrive whole");
                var bytes = File.ReadAllBytes(upload.Path);
                if (bytes.LongLength != upload.Size) throw new RpcException("bad_params", "the file's content did not arrive whole");
                return bytes;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                throw new RpcException("io", e.Message);
            }
            finally
            {
                Remove(id, upload);
            }
        }
    }

    /// <summary>Ends the owner's upload and removes its file. False when there is no such upload of this owner's.</summary>
    public bool Cancel(string owner, string id)
    {
        lock (_lock)
        {
            if (!_open.TryGetValue(id, out var upload) || upload.Owner != owner) return false;
            Remove(id, upload);
            return true;
        }
    }

    /// <summary>Removes the uploads nobody added to for <see cref="UploadLimits.IdleFor"/>. Returns how many.</summary>
    public int Sweep()
    {
        lock (_lock) return SweepLocked();
    }

    /// <summary>Sweeps once a minute until cancelled, so an upload its caller walked away from does not stay on disk.</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        try
        {
            while (true)
            {
                await Task.Delay(TimeSpan.FromMinutes(1), _clock, ct).ConfigureAwait(false);
                Sweep();
            }
        }
        catch (OperationCanceledException) { }
    }

    private int SweepLocked()
    {
        var now = _clock.GetTimestamp();
        var idle = _open.Where(u => _clock.GetElapsedTime(u.Value.Touched, now) > Limits.IdleFor).ToList();
        foreach (var (id, upload) in idle) Remove(id, upload);
        return idle.Count;
    }

    /// <summary>The owner's open upload. Another caller's upload, an id that never existed and one that ended read the same.</summary>
    private Upload Find(string owner, string id) =>
        _open.TryGetValue(id, out var upload) && upload.Owner == owner
            ? upload
            : throw new RpcException("bad_params", "the file being sent is not there any more; send it again");

    private void Remove(string id, Upload upload)
    {
        _open.Remove(id);
        TryDelete(upload.Path);
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
