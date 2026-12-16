using System.Text.Json;

namespace Yawble.Core.Agents;

/// <summary>The catalog and what is known about it, as read from disk or the built-in snapshot.</summary>
public sealed record CatalogState(CatalogDocument Document, CatalogMeta? Meta, bool FromSnapshot)
{
    /// <summary>The cache is older than <paramref name="days"/> days (a snapshot never counts as a cache: it has no date).</summary>
    public bool IsStale(DateTimeOffset now, int days = CatalogStore.StaleDays) =>
        Meta is { } m && now - m.FetchedAt > TimeSpan.FromDays(days);
}

/// <summary>
/// The catalog on disk: <c>catalog.json</c> (the body as served) and <c>catalog.meta.json</c> (etag, version, fetch time,
/// hash) in one folder. Written atomically (temp file, then move). A file that is missing, corrupt, too large, or whose
/// meta does not match it is ignored (never deleted), so a bad cache only means the snapshot is used.
/// </summary>
public sealed class CatalogStore(string folder)
{
    public const int StaleDays = 7;
    private const string CatalogFile = "catalog.json";
    private const string MetaFile = "catalog.meta.json";
    private readonly object _gate = new();

    public string Folder => folder;

    /// <summary>The cached catalog, or null when there is none that passes the checks.</summary>
    public CatalogState? Load()
    {
        lock (_gate)
        {
            try
            {
                var file = new FileInfo(Path.Combine(folder, CatalogFile));
                var metaFile = new FileInfo(Path.Combine(folder, MetaFile));
                if (!file.Exists || !metaFile.Exists || file.Length is 0 or > CatalogJson.MaxBytes || metaFile.Length > 16 * 1024) return null;
                var bytes = File.ReadAllBytes(file.FullName);
                var document = CatalogJson.Parse(bytes, out _);
                if (document is null) return null;
                var meta = ReadMeta(File.ReadAllBytes(metaFile.FullName));
                if (meta is null || meta.Hash != CatalogJson.Hash(bytes)) return null;
                return new CatalogState(document, meta, FromSnapshot: false);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
        }
    }

    /// <summary>Stores a catalog already checked by <see cref="CatalogJson.Parse"/>. The catalog goes in first, then its meta.</summary>
    public void Save(byte[] body, CatalogDocument document, string? etag, DateTimeOffset fetchedAt)
    {
        lock (_gate)
        {
            Directory.CreateDirectory(folder);
            var meta = new CatalogMeta(etag, document.Version, fetchedAt, CatalogJson.Hash(body));
            Replace(Path.Combine(folder, CatalogFile), body);
            Replace(Path.Combine(folder, MetaFile), JsonSerializer.SerializeToUtf8Bytes(new
            {
                etag = meta.ETag,
                version = meta.Version,
                fetchedAt = meta.FetchedAt.UtcDateTime.ToString("O"),
                hash = meta.Hash,
            }));
        }
    }

    /// <summary>The cached copy was checked against the server and is still current: only the time moves.</summary>
    public void Touch(DateTimeOffset fetchedAt)
    {
        lock (_gate)
        {
            if (Load() is not { Meta: { } m }) return;
            Replace(Path.Combine(folder, MetaFile), JsonSerializer.SerializeToUtf8Bytes(new
            {
                etag = m.ETag, version = m.Version, fetchedAt = fetchedAt.UtcDateTime.ToString("O"), hash = m.Hash,
            }));
        }
    }

    private static CatalogMeta? ReadMeta(byte[] bytes)
    {
        try
        {
            using var doc = JsonDocument.Parse(bytes);
            var r = doc.RootElement;
            if (r.ValueKind != JsonValueKind.Object) return null;
            var hash = r.TryGetProperty("hash", out var h) && h.ValueKind == JsonValueKind.String ? h.GetString() : null;
            var at = r.TryGetProperty("fetchedAt", out var f) && f.ValueKind == JsonValueKind.String
                && DateTimeOffset.TryParse(f.GetString(), null, System.Globalization.DateTimeStyles.RoundtripKind, out var when) ? when : (DateTimeOffset?)null;
            if (hash is null || at is null) return null;
            var etag = r.TryGetProperty("etag", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;
            var version = r.TryGetProperty("version", out var v) && v.TryGetInt64(out var n) ? n : 0;
            return new CatalogMeta(etag, version, at.Value, hash);
        }
        catch (JsonException) { return null; }
    }

    private static void Replace(string path, byte[] content)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        try
        {
            File.WriteAllBytes(temp, content);
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}

/// <summary>The catalog built into the app: the last release's, so a first run and an offline run have one.</summary>
public static class CatalogSnapshot
{
    public const string ResourceName = "Yawble.Core.Agents.catalog-snapshot.json";
    private static readonly Lazy<CatalogDocument> Built = new(Load);

    public static CatalogDocument Document => Built.Value;

    private static CatalogDocument Load()
    {
        using var s = typeof(CatalogSnapshot).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException("the built-in model catalog is missing from the app");
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return CatalogJson.Parse(ms.ToArray(), out var error)
            ?? throw new InvalidOperationException("the built-in model catalog is not valid: " + error);
    }
}
