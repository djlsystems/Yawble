using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Yawble.Core.Link;

/// <summary>
/// A method this computer journals by itself when an org action runs it: it reads the state the call changes (before,
/// to restore it; after, to hash it) and puts a before-state back. The state is whatever the method needs, as JSON.
/// </summary>
public interface IJournalledMethod
{
    /// <summary>The state the call with <paramref name="parameters"/> changes, as it is now (null: there is none, e.g.
    /// the file does not exist).</summary>
    Task<JsonNode?> ReadStateAsync(JsonObject parameters, CancellationToken ct);

    /// <summary>Puts <paramref name="before"/> back (null: what the call made is removed).</summary>
    Task RestoreAsync(JsonObject parameters, JsonNode? before, CancellationToken ct);
}

/// <summary>One step an org action ran on this computer, as the journal keeps it for 30 days.</summary>
public sealed class OrgUndoEntry
{
    public string BundleId { get; set; } = "";
    public int N { get; set; }
    public string Method { get; set; } = "";
    public JsonObject Params { get; set; } = new();
    /// <summary>The step's declared undo (<c>{method, params}</c>), kept as it came.</summary>
    public JsonObject? Undo { get; set; }
    /// <summary>The state before the step, for a method journalled here (<see cref="HasBefore"/>).</summary>
    public JsonNode? Before { get; set; }
    public bool HasBefore { get; set; }
    /// <summary>The hash of the state the step left (a method journalled here); null when it cannot be read.</summary>
    public string? AfterHash { get; set; }
    /// <summary>A yawble-agent task: the agent keeps its own journal under the id <c>&lt;bundleId&gt;.&lt;n&gt;</c>.</summary>
    public bool Agent { get; set; }
    public bool Undoable { get; set; }
    public DateTimeOffset Ran { get; set; }
    /// <summary>The end of its 30-day window.</summary>
    public DateTimeOffset Until { get; set; }
    /// <summary>Set once a rollback undid it: it is never undone twice.</summary>
    public DateTimeOffset? Undone { get; set; }
}

/// <summary>
/// The desktop's undo journal for org actions, in org-action-journal.json next to org-actions.json: per bundle and step,
/// the method and params, the declared undo, the before-state of a method journalled here, the after-state's hash, the
/// run time and the end of its 30-day window. It never leaves this computer (the cloud keeps only which steps can be
/// undone, and until when). Entries past their window are pruned at every read and write; a detach forgets them all.
/// </summary>
public sealed class OrgUndoJournal
{
    public const string FileName = "org-action-journal.json";

    /// <summary>How long a step can be undone after it ran.</summary>
    public static readonly TimeSpan KeptFor = TimeSpan.FromDays(30);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly string _file;
    private readonly Action<string>? _log;
    private readonly Lock _gate = new();
    private Dictionary<string, OrgUndoEntry> _entries = new(StringComparer.Ordinal);

    public OrgUndoJournal(string dataDir, TimeProvider clock, Action<string>? log = null)
    {
        _file = Path.Combine(dataDir, FileName);
        _log = log;
        Clock = clock;
        try
        {
            if (File.Exists(_file))
                _entries = new(JsonSerializer.Deserialize<Dictionary<string, OrgUndoEntry>>(File.ReadAllText(_file), Json) ?? new(), StringComparer.Ordinal);
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            _log?.Invoke($"Cloud Link: {FileName} unreadable, ignored: {e.Message}");
        }
        lock (_gate)
        {
            if (PruneLocked()) Save();
        }
    }

    /// <summary>The journal kept beside <paramref name="store"/>: same folder and clock, and a detach forgets it.</summary>
    public OrgUndoJournal(string dataDir, OrgActionsStore store, Action<string>? log = null) : this(dataDir, store.Clock, log)
    {
        store.Forgotten += Forget;
    }

    public TimeProvider Clock { get; }

    public static string Key(string bundleId, int n) => $"{bundleId}.{n}";

    /// <summary>Moves on at every <see cref="Forget"/>: a run takes it when it starts and passes it to <see cref="Add"/>.</summary>
    public long Epoch
    {
        get { lock (_gate) return _epoch; }
    }

    private long _epoch;

    /// <summary>Keeps a step that ran (its window starts at <see cref="OrgUndoEntry.Ran"/>). With <paramref name="epoch"/>
    /// from before a detach nothing is kept: the step belonged to the attachment that went.</summary>
    public void Add(OrgUndoEntry entry, long? epoch = null)
    {
        entry.Until = entry.Ran + KeptFor;
        lock (_gate)
        {
            if (epoch is { } e && e != _epoch)
            {
                _log?.Invoke($"Cloud Link: step {Key(entry.BundleId, entry.N)} ended after a detach; not journalled");
                return;
            }
            PruneLocked();
            _entries[Key(entry.BundleId, entry.N)] = entry;
            Save();
        }
    }

    /// <summary>The entry of step <paramref name="n"/> of <paramref name="bundleId"/>; null when it is missing, past its
    /// window, or already undone.</summary>
    public OrgUndoEntry? Get(string bundleId, int n)
    {
        lock (_gate)
        {
            if (PruneLocked()) Save();
            return _entries.GetValueOrDefault(Key(bundleId, n)) is { Undone: null } e ? e : null;
        }
    }

    /// <summary>A rollback undid the step: it stays (for the Activity) but is never undone again.</summary>
    public void MarkUndone(string bundleId, int n)
    {
        lock (_gate)
        {
            if (_entries.GetValueOrDefault(Key(bundleId, n)) is { } e)
            {
                e.Undone = Clock.GetUtcNow();
                Save();
            }
        }
    }

    /// <summary>How many entries are kept (tests).</summary>
    public int Count
    {
        get { lock (_gate) return _entries.Count; }
    }

    /// <summary>Drops the entries past their window now (also done at every read and write).</summary>
    public void Prune()
    {
        lock (_gate)
        {
            if (PruneLocked()) Save();
        }
    }

    /// <summary>The detach: every entry goes.</summary>
    public void Forget()
    {
        lock (_gate)
        {
            _entries = new(StringComparer.Ordinal);
            _epoch++;
            Save();
        }
    }

    private bool PruneLocked()
    {
        var now = Clock.GetUtcNow();
        var gone = _entries.Where(e => now > e.Value.Until).Select(e => e.Key).ToList();
        foreach (var k in gone) _entries.Remove(k);
        return gone.Count > 0;
    }

    private void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
            var temp = _file + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(_entries, Json));
            File.Move(temp, _file, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _log?.Invoke($"Cloud Link: {FileName} not written: {e.Message}");
        }
    }

    /// <summary>The hash of a state as the journal compares it: SHA-256 of its JSON text ("null" for none), lowercase hex.</summary>
    public static string Hash(JsonNode? state) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(state?.ToJsonString() ?? "null")));
}
