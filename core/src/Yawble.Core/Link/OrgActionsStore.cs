using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Yawble.Core.Link;

/// <summary>
/// "Actions from my organization" (Settings, organization section): run and tell me, ask me first, or never. Kept with
/// the org actions (<see cref="OrgActionsStore"/>); a computer policy may lock it to run and tell me.
/// </summary>
public static class OrgActionsSetting
{
    public const string RunAndTell = "runAndTell";
    public const string AskFirst = "askFirst";
    public const string Never = "never";

    public static readonly string[] Values = [RunAndTell, AskFirst, Never];

    /// <summary>The value when the person never chose one: run and tell me on Enterprise, ask me first on Pro and when
    /// the plan is not known.</summary>
    public static string DefaultFor(string? plan) =>
        string.Equals(plan, "enterprise", StringComparison.OrdinalIgnoreCase) ? RunAndTell : AskFirst;
}

/// <summary>The org's key as this computer pins it: the org id, the key, its fingerprint and when the org made it.</summary>
public sealed class PinnedActionKey
{
    public string Kid { get; set; } = "";
    public string PublicKey { get; set; } = "";
    public string Fingerprint { get; set; } = "";
    public string? Created { get; set; }
}

/// <summary>The trust record of one attachment (one org at a time).</summary>
public sealed class ActionKeyRecord
{
    public string Org { get; set; } = "";
    public PinnedActionKey Current { get; set; } = new();
    /// <summary>The key before <see cref="Current"/>, kept for grace after a rotation; null after a first pin or a re-pin.</summary>
    public PinnedActionKey? Previous { get; set; }
    public DateTimeOffset PinnedAt { get; set; }
    /// <summary>True when the person trusted it in the window (a re-pin), false when it came by first use or a chain.</summary>
    public bool ByUser { get; set; }
}

/// <summary>A key the site asked this computer to re-pin (<c>repin: true</c>): waits for the person's Trust or Not now.</summary>
public sealed class PendingActionKey
{
    public string Org { get; set; } = "";
    public PinnedActionKey Key { get; set; } = new();
    public DateTimeOffset Since { get; set; }
    /// <summary>Not now: hidden until the next <c>action.key</c> that asks again.</summary>
    public bool Hidden { get; set; }
}

/// <summary>A key change this computer could not verify: every action is refused until a detach and a fresh attach.</summary>
public sealed class BrokenActionKey
{
    public DateTimeOffset At { get; set; }
    public string Why { get; set; } = "";
}

/// <summary>The one-time notice after a first pin ("Org can now send actions to this computer"), until OK.</summary>
public sealed class ActionKeyNotice
{
    public string Org { get; set; } = "";
    public string Fingerprint { get; set; } = "";
    public DateTimeOffset At { get; set; }
}

/// <summary>A bundle this computer took (or refused after taking it): the replay record and its state.</summary>
public sealed class OrgActionEntry
{
    public string BundleId { get; set; } = "";
    public string Kind { get; set; } = "";
    /// <summary>The hash of what a re-sign keeps (run, instance, kind, steps, policy): another payload under the same id is a replay.</summary>
    public string Same { get; set; } = "";
    public DateTimeOffset Issued { get; set; }
    public DateTimeOffset Expires { get; set; }
    /// <summary>asking | queued | running | ended.</summary>
    public string State { get; set; } = "queued";
    /// <summary>A step has started: <c>action.cancel</c> no longer stops it.</summary>
    public bool Started { get; set; }
    /// <summary>For a rollback: the bundle it undoes.</summary>
    public string? RollbackOf { get; set; }
    /// <summary>The final status once ended (done, failed, refused, cancelled, undone, undo_failed).</summary>
    public string? Status { get; set; }
    /// <summary>The <c>action.result</c> sent, answered again when the same bundle comes back.</summary>
    public JsonObject? Result { get; set; }
    /// <summary>The verified payload while the bundle is not ended (the prompt shows it); dropped once it ends.</summary>
    public JsonObject? Payload { get; set; }
}

/// <summary>An <c>action.result</c> the site has not acknowledged: sent again after each hello until then, or until <see cref="Until"/>.</summary>
public sealed class UnackedResult
{
    public JsonObject Result { get; set; } = new();
    public DateTimeOffset Until { get; set; }
}

/// <summary>One line of the org actions' Activity list (dim: for support, nothing the person needs to do).</summary>
public sealed class OrgActionActivity
{
    public DateTimeOffset At { get; set; }
    public string Text { get; set; } = "";
    public bool Dim { get; set; }
    /// <summary>A step's output, kept on this computer and shown under the line; null for most lines.</summary>
    public string? Detail { get; set; }
    /// <summary>Until when the organization can undo what the line names; the screen shows it in the viewer's zone. Null for most lines.</summary>
    public DateTimeOffset? UndoUntil { get; set; }
}

/// <summary>Everything in org-actions.json.</summary>
public sealed class OrgActionsFile
{
    public ActionKeyRecord? Trust { get; set; }
    public PendingActionKey? Repin { get; set; }
    public BrokenActionKey? Broken { get; set; }
    public ActionKeyNotice? Notice { get; set; }
    /// <summary>The person's choice; null: the default (<see cref="OrgActionsSetting.DefaultFor"/>).</summary>
    public string? Setting { get; set; }
    public bool Locked { get; set; }
    public string? LockedBy { get; set; }
    public Dictionary<string, OrgActionEntry> Journal { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, UnackedResult> Results { get; set; } = new(StringComparer.Ordinal);
    public List<OrgActionActivity> Activity { get; set; } = [];
}

/// <summary>
/// The org actions' state on this computer, in org-actions.json next to cloud-link.json: the key trust record
/// (<see cref="ActionKeyTrust"/>), the "Actions from my organization" setting and its lock, the journal of bundles
/// (the replay record, kept to <c>expires</c> + 1 day), the results not acknowledged yet (30 days) and the Activity
/// lines. One lock guards it; every change is written at once.
/// </summary>
public sealed class OrgActionsStore
{
    public const string FileName = "org-actions.json";

    /// <summary>How long a bundle's record is kept after it expires.</summary>
    public static readonly TimeSpan ReplayAfterExpiry = TimeSpan.FromDays(1);

    /// <summary>How long a result is sent again while the site does not acknowledge it.</summary>
    public static readonly TimeSpan ResultsKeptFor = TimeSpan.FromDays(30);

    public const int MaxActivity = 200;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly string _file;
    private readonly Action<string>? _log;
    internal readonly Lock Gate = new();
    private OrgActionsFile _data = new();

    public OrgActionsStore(string dataDir, TimeProvider clock, Action<string>? log = null)
    {
        _file = Path.Combine(dataDir, FileName);
        _log = log;
        Clock = clock;
        try
        {
            if (File.Exists(_file))
                _data = JsonSerializer.Deserialize<OrgActionsFile>(File.ReadAllText(_file), Json) ?? new OrgActionsFile();
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            _log?.Invoke($"Cloud Link: {FileName} unreadable, ignored: {e.Message}");
        }
        _data.Journal = new Dictionary<string, OrgActionEntry>(_data.Journal ?? new(), StringComparer.Ordinal);
        _data.Results = new Dictionary<string, UnackedResult>(_data.Results ?? new(), StringComparer.Ordinal);
        _data.Activity ??= [];
        if (_data.Setting is not null && !OrgActionsSetting.Values.Contains(_data.Setting)) _data.Setting = null;
    }

    public TimeProvider Clock { get; }

    /// <summary>The state, read or changed under <see cref="Gate"/> only.</summary>
    internal OrgActionsFile Data => _data;

    /// <summary>Writes the state (call under <see cref="Gate"/>).</summary>
    internal void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
            var temp = _file + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(_data, Json));
            File.Move(temp, _file, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _log?.Invoke($"Cloud Link: {FileName} not written: {e.Message}");
        }
    }

    /// <summary>Adds an Activity line (call under <see cref="Gate"/>); the oldest go past <see cref="MaxActivity"/>.</summary>
    internal void Note(string text, bool dim = false, string? detail = null, DateTimeOffset? undoUntil = null)
    {
        _data.Activity.Add(new OrgActionActivity { At = Clock.GetUtcNow(), Text = text, Dim = dim, Detail = detail, UndoUntil = undoUntil });
        if (_data.Activity.Count > MaxActivity) _data.Activity.RemoveRange(0, _data.Activity.Count - MaxActivity);
    }

    /// <summary>The attachment the state belongs to (read under <see cref="Gate"/>): every <see cref="Forget"/> moves it
    /// on, so work begun before a detach can tell that the state it would write to is gone.</summary>
    internal long Epoch { get; private set; }

    /// <summary>Cancelled by the next <see cref="Forget"/>: what runs for this attachment stops there.</summary>
    internal CancellationToken Attachment
    {
        get { lock (Gate) return _attachment.Token; }
    }

    private CancellationTokenSource _attachment = new();

    /// <summary>The detach: the trust record, the journal, the results and the lock go; the Activity lines stay. A
    /// bundle still running for the attachment before is cancelled and its end is never written here.</summary>
    public void Forget()
    {
        CancellationTokenSource ended;
        lock (Gate)
        {
            var activity = _data.Activity;
            _data = new OrgActionsFile { Activity = activity };
            Epoch++;
            ended = _attachment;
            _attachment = new CancellationTokenSource();
            Save();
        }
        ended.Cancel();
        Forgotten?.Invoke();
    }

    /// <summary>After a detach (<see cref="Forget"/>): what is kept beside this store goes too (the undo journal).</summary>
    public event Action? Forgotten;

    // ---------- the setting ----------

    /// <summary>The plan of the org this computer is attached to ("enterprise", "pro"), when known; null: ask me first.</summary>
    public Func<string?> Plan { get; set; } = () => null;

    /// <summary>The value the checks use: run and tell me when locked, else the person's choice or the default.</summary>
    public string Effective
    {
        get
        {
            lock (Gate) return _data.Locked ? OrgActionsSetting.RunAndTell : _data.Setting ?? OrgActionsSetting.DefaultFor(Plan());
        }
    }

    public bool Locked
    {
        get { lock (Gate) return _data.Locked; }
    }

    public string? LockedBy
    {
        get { lock (Gate) return _data.LockedBy; }
    }

    /// <summary>The person's choice. Refused while a policy locks the setting.</summary>
    public void SetValue(string value)
    {
        if (!OrgActionsSetting.Values.Contains(value))
            throw new Ipc.RpcException("bad_params", "value is runAndTell, askFirst or never");
        lock (Gate)
        {
            if (_data.Locked) throw new Ipc.RpcException("bad_state", $"this setting is set by {_data.LockedBy ?? "your organization's policy"}");
            _data.Setting = value;
            Save();
        }
    }

    /// <summary>The computer policy's lock: locked makes the setting run and tell me, with who set it
    /// (for example "Acme's policy (version 7)"); unlocked gives the person's choice back.</summary>
    public void SetLock(bool locked, string? lockedBy)
    {
        lock (Gate)
        {
            _data.Locked = locked;
            _data.LockedBy = locked ? lockedBy : null;
            Save();
        }
    }

    /// <summary>The setting as the window shows it.</summary>
    public JsonObject SettingJson()
    {
        lock (Gate)
        {
            return new JsonObject
            {
                ["value"] = _data.Locked ? OrgActionsSetting.RunAndTell : _data.Setting ?? OrgActionsSetting.DefaultFor(Plan()),
                ["chosen"] = _data.Setting,
                ["default"] = OrgActionsSetting.DefaultFor(Plan()),
                ["locked"] = _data.Locked,
                ["lockedBy"] = _data.LockedBy,
            };
        }
    }
}
