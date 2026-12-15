using System.Globalization;
using System.Text.Json;

namespace Yawble.Core.Agents;

/// <summary>Where the catalog the picker knows came from.</summary>
public enum CatalogOrigin { Snapshot, Cache }

/// <summary>The catalog in use: the fetched copy when there is one, else the release's snapshot. Never a merge of the two.</summary>
public sealed record CatalogState(CatalogDocument Doc, CatalogOrigin Origin, string? ETag, string? Hash, DateTimeOffset? FetchedAt);

/// <summary>The release's catalog, built into the app (Agents/Catalog/catalog-snapshot.json, written by the release script).</summary>
public static class CatalogSnapshot
{
    public const string ResourceName = "Yawble.Core.CatalogSnapshot.json";

    private static readonly Lazy<CatalogDocument> Loaded = new(Read);

    public static CatalogDocument Document => Loaded.Value;

    private static CatalogDocument Read()
    {
        using var s = typeof(CatalogSnapshot).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException("the built-in catalog snapshot is missing");
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return CatalogParser.TryParse(ms.ToArray(), out var doc, out var problem) && doc is not null
            ? doc
            : throw new InvalidOperationException("the built-in catalog snapshot is invalid: " + problem);
    }
}

/// <summary>
/// The fetched catalog on disk: <c>catalog.json</c> (the body as served) and <c>catalog.meta.json</c> (etag, version, hash,
/// fetchedAt), both written to a temp file and moved into place. A file that is missing, corrupt or over the size cap is
/// ignored (never deleted, never an exception): the snapshot is used. <see cref="Current"/> is memory only, so a picker
/// never waits on the disk or the network.
/// </summary>
public sealed class CatalogStore
{
    public const string BodyFile = "catalog.json", MetaFile = "catalog.meta.json";

    /// <summary>A cache older than this is "stale": a note in Settings, never a block.</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromDays(7);

    private readonly string _dir;
    private readonly TimeProvider _clock;
    private readonly object _gate = new();
    private CatalogState? _current;

    public CatalogStore(string dir, TimeProvider? clock = null)
    {
        _dir = dir;
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>The default folder: %LOCALAPPDATA%\Yawble\catalog (the platform's local data folder elsewhere).</summary>
    public static string DefaultFolder() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Yawble", "catalog");

    /// <summary>Raised after a different catalog replaced the one in use (not when a fetch changed nothing).</summary>
    public event Action? Changed;

    public CatalogState Current
    {
        get { lock (_gate) return _current ??= LoadLocked(); }
    }

    /// <summary>True when the fetched copy is older than <see cref="StaleAfter"/>. The snapshot is never "stale" (it has no fetch time).</summary>
    public bool IsStale => Current is { Origin: CatalogOrigin.Cache, FetchedAt: { } at } && _clock.GetUtcNow() - at > StaleAfter;

    /// <summary>Re-reads the disk (a test, or after another process wrote).</summary>
    public CatalogState Reload()
    {
        lock (_gate) return _current = LoadLocked();
    }

    /// <summary>The fetched copy's ETag and fetch time, for If-None-Match and the refresh schedule; null with no usable copy.</summary>
    public (string? ETag, DateTimeOffset FetchedAt)? CacheInfo()
    {
        var c = Current;
        return c.Origin == CatalogOrigin.Cache && c.FetchedAt is { } at ? (c.ETag, at) : null;
    }

    /// <summary>
    /// A fetched body that already passed <see cref="CatalogParser"/>. It replaces the cache when its content differs (a
    /// different hash); the same content only moves the fetch time. Returns true when the catalog in use changed.
    /// </summary>
    public bool Save(byte[] body, CatalogDocument doc, string? etag)
    {
        var hash = CatalogParser.Hash(body);
        var now = _clock.GetUtcNow();
        bool changed;
        lock (_gate)
        {
            var cur = _current ??= LoadLocked();
            changed = cur.Origin != CatalogOrigin.Cache || cur.Hash != hash;
            if (changed) Write(Path.Combine(_dir, BodyFile), body);
            WriteMeta(etag, doc.Version, hash, now);
            _current = new(changed ? doc : cur.Doc, CatalogOrigin.Cache, etag, hash, now);
        }
        if (changed) Changed?.Invoke();
        return changed;
    }

    /// <summary>A 304: the cache is still current, so only its fetch time moves.</summary>
    public void Touch()
    {
        lock (_gate)
        {
            var cur = _current ??= LoadLocked();
            if (cur.Origin != CatalogOrigin.Cache || cur.Hash is null) return;
            var now = _clock.GetUtcNow();
            WriteMeta(cur.ETag, cur.Doc.Version, cur.Hash, now);
            _current = cur with { FetchedAt = now };
        }
    }

    private CatalogState LoadLocked()
    {
        try
        {
            var body = Path.Combine(_dir, BodyFile);
            var info = new FileInfo(body);
            if (info.Exists && info.Length is > 0 and <= CatalogParser.MaxBytes)
            {
                var bytes = File.ReadAllBytes(body);
                if (CatalogParser.TryParse(bytes, out var doc, out _) && doc is not null)
                {
                    var (etag, hash, at) = ReadMeta();
                    var actual = CatalogParser.Hash(bytes);
                    // A meta file that does not match the body (a crash between the two writes) gives no ETag, so the next fetch is a full one.
                    if (hash != actual) etag = null;
                    return new(doc, CatalogOrigin.Cache, etag, actual, at ?? new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero));
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
        return new(CatalogSnapshot.Document, CatalogOrigin.Snapshot, null, null, null);
    }

    private (string? ETag, string? Hash, DateTimeOffset? At) ReadMeta()
    {
        try
        {
            var meta = Path.Combine(_dir, MetaFile);
            if (!File.Exists(meta) || new FileInfo(meta).Length > 4096) return (null, null, null);
            using var j = JsonDocument.Parse(File.ReadAllBytes(meta));
            string? S(string n) => j.RootElement.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            DateTimeOffset? at = DateTimeOffset.TryParse(S("fetchedAt"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? t : null;
            return (S("etag"), S("hash"), at);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return (null, null, null); }
    }

    private void WriteMeta(string? etag, long version, string hash, DateTimeOffset at) =>
        Write(Path.Combine(_dir, MetaFile), JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object?>
        {
            ["etag"] = etag, ["version"] = version, ["hash"] = hash, ["fetchedAt"] = at.ToString("O", CultureInfo.InvariantCulture),
        }));

    private void Write(string path, byte[] bytes)
    {
        try
        {
            Directory.CreateDirectory(_dir);
            var temp = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
            File.WriteAllBytes(temp, bytes);
            try { File.Move(temp, path, overwrite: true); }
            catch { try { File.Delete(temp); } catch (IOException) { } throw; }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // A disk that cannot be written still leaves the in-memory catalog right; the next fetch tries again.
        }
    }
}
