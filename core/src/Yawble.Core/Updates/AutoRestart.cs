using System.Globalization;
using System.Text.Json.Nodes;
using Yawble.Core.Ipc;
using Yawble.Core.Storage;

namespace Yawble.Core.Updates;

/// <summary>
/// What the quiet-moment check asks about this computer. Each answer is true when something is going on that a restart
/// would disturb. Tests pass fakes: nothing here reaches a real run or a real viewer.
/// </summary>
public sealed record QuietSources(
    Func<CancellationToken, Task<bool>> AgentRunsGoingOrQueued,
    Func<CancellationToken, Task<bool>> HostRunsRunningOrQueued,
    Func<bool> CloudViewersPresent,
    Func<bool> ConciergeTurnGoing,
    Func<bool> ScriptChatTurnGoing);

/// <summary>
/// "Update automatically": when a downloaded and verified update is ready, the app restarts to update by itself at a
/// quiet moment. This class only decides when; the window then runs the same install path as Restart to update
/// (updates.installer), because only the window can quit the app and run the installer.
/// A quiet moment is all of: no agent run going or queued, no host run running or queued, nobody else with the app open
/// (Cloud Link viewers, or other sessions on this computer as the window reports them), no input in the app window for
/// ten minutes (updates.windowInput, whatever the window's state), and no Concierge or script chat turn in progress.
/// While it waits nothing is held. It is checked again every minute. A quiet moment starts a two-minute countdown that
/// input in the window cancels; Not now skips this moment and the next try is at least an hour later; Restart now goes at
/// once. Without a quiet moment for 24 hours after the update was ready the status says so for the banner.
/// The setting (app_meta, default off) takes effect only while Check for updates automatically is on, never in a
/// development run or where the organization manages updates.
/// </summary>
public sealed class AutoRestart(UpdateService updates, string connectionString, TimeProvider? clock = null, Action<string>? log = null)
{
    public const string SettingKey = "updates.autoRestart";
    private const string PendingKey = "updates.autoRestartPending";
    private const string DoneKey = "updates.autoRestartDone";

    public static readonly TimeSpan QuietFor = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan Recheck = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan Countdown = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan NotNowBackoff = TimeSpan.FromHours(1);
    public static readonly TimeSpan LongWait = TimeSpan.FromHours(24);
    /// <summary>A restart handed to the window that never happened (the person cancelled it, say) is waited for this long, then tried again.</summary>
    public static readonly TimeSpan RestartingGrace = TimeSpan.FromMinutes(10);

    public const string LongWaitText = "Waiting for a quiet moment to restart (agents have been busy)";
    public const string LocalOnly = "the automatic restart is driven by the app's window on this computer";

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Lock _lock = new();
    private readonly SemaphoreSlim _tick = new(1, 1);
    private DateTimeOffset _lastInput = (clock ?? TimeProvider.System).GetUtcNow();
    private int _otherSessions;
    private DateTimeOffset? _readySince;
    private string _phase = "off"; // off, idle, waiting, countdown, due, restarting
    private DateTimeOffset? _countdownEnds;
    private DateTimeOffset? _notNowUntil;
    private DateTimeOffset? _restartingSince;
    private List<(string Id, string Text)> _blockers = [];
    private string _reason = "";
    private long _gen;

    /// <summary>What it asks about; bound once the other services exist. Until then nothing is quiet.</summary>
    public QuietSources? Sources { get; set; }

    private DateTimeOffset Now => _clock.GetUtcNow();

    private static string Iso(DateTimeOffset t) => t.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);

    // ------------------------------------------------------------------ the setting

    public bool On()
    {
        using var c = Db.Open(connectionString);
        return c.Scalar("SELECT value FROM app_meta WHERE key = @k;", ("@k", SettingKey)) is string v && v == "true";
    }

    /// <summary>Why the setting has no effect now (a development run, managed updates, automatic checks off), or null.</summary>
    public string? DisabledReason()
    {
        var s = updates.Status();
        if (s["managed"]!.GetValue<bool>()) return UpdateService.ManagedMessage;
        if (!s["canInstall"]!.GetValue<bool>()) return s["installProblem"]?.GetValue<string>() ?? "this copy cannot update itself";
        if (!s["auto"]!.GetValue<bool>()) return "Check for updates automatically is off";
        return null;
    }

    public JsonObject Set(bool on)
    {
        var s = updates.Status();
        if (s["managed"]!.GetValue<bool>()) throw new RpcException("unavailable", UpdateService.ManagedMessage);
        if (!s["canInstall"]!.GetValue<bool>())
            throw new RpcException("unavailable", s["installProblem"]?.GetValue<string>() ?? "this copy cannot update itself");
        using (var c = Db.Open(connectionString))
            c.Exec("INSERT INTO app_meta (key, value) VALUES (@k, @v) ON CONFLICT(key) DO UPDATE SET value = @v;", ("@k", SettingKey), ("@v", on ? "true" : "false"));
        lock (_lock)
        {
            _gen++;
            if (!on) { _phase = "off"; _countdownEnds = null; _notNowUntil = null; _blockers = []; _readySince = null; }
        }
        log?.Invoke($"Update: update automatically turned {(on ? "on" : "off")}");
        return Status();
    }

    // ------------------------------------------------------------------ what the window tells

    /// <summary>
    /// The window saw input (keyboard or mouse in it, shown, hidden or minimised) and how many other sessions have the app
    /// open on this computer. Input cancels a countdown: that window was not quiet after all.
    /// </summary>
    public JsonObject WindowInput(int? otherSessions)
    {
        lock (_lock)
        {
            _lastInput = Now;
            _otherSessions = Math.Max(0, otherSessions ?? _otherSessions);
            if (_phase == "countdown")
            {
                _phase = "waiting"; _countdownEnds = null; _gen++;
                _blockers = [("windowInput", "the window was used")];
                log?.Invoke("Update: automatic restart cancelled: the window was used during the countdown");
            }
        }
        return Status();
    }

    /// <summary>Not now: skip this quiet moment; the next try is at least an hour later.</summary>
    public JsonObject NotNow()
    {
        var live = LiveReady();
        lock (_lock)
        {
            if (!live) throw new RpcException("unavailable", "no automatic restart is waiting");
            _readySince ??= Now;
            _phase = "waiting"; _countdownEnds = null; _gen++;
            _notNowUntil = Now + NotNowBackoff;
            _blockers = [("notNow", $"Not now was chosen; the next try is after {Iso(_notNowUntil.Value)}")];
            log?.Invoke($"Update: automatic restart skipped (Not now); the next try is after {Iso(_notNowUntil.Value)}");
        }
        return Status();
    }

    /// <summary>Whether the setting is on and effective and an update is downloaded and verified, as of now (not as of the last look).</summary>
    private bool LiveReady()
    {
        var s = updates.Status();
        return On() && DisabledReason() is null && s["state"]!.GetValue<string>() == "ready" && s["available"]!.GetValue<bool>();
    }

    /// <summary>Restart now: the restart is due at once, whether or not a quiet moment came.</summary>
    public JsonObject RestartNow()
    {
        var live = LiveReady();
        lock (_lock)
        {
            if (!live) throw new RpcException("unavailable", "no update is ready to restart for");
            _readySince ??= Now;
            _phase = "due"; _countdownEnds = null; _gen++; _reason = "the person chose Restart now";
            log?.Invoke("Update: automatic restart now (the person chose Restart now)");
        }
        return Status();
    }

    /// <summary>
    /// The window took the due restart and runs the install path (updates.installer, as the button does). Remembers what
    /// to say after the restart. Refused unless a restart is due.
    /// </summary>
    public JsonObject Begin()
    {
        string version;
        lock (_lock)
        {
            if (_phase != "due") throw new RpcException("unavailable", "no automatic restart is due");
            version = updates.Status()["latest"]?.GetValue<string>() ?? "";
            _phase = "restarting"; _restartingSince = Now; _gen++;
            log?.Invoke($"Update: restarting to update to {version} by itself: {_reason}");
        }
        using (var c = Db.Open(connectionString))
            c.Exec("INSERT INTO app_meta (key, value) VALUES (@k, @v) ON CONFLICT(key) DO UPDATE SET value = @v;", ("@k", PendingKey), ("@v", version + "|" + Iso(Now)));
        return new JsonObject { ["version"] = version, ["reason"] = _reason };
    }

    /// <summary>The one-time "Yawble updated itself" line has been shown.</summary>
    public JsonObject DismissUpdatedItself()
    {
        using (var c = Db.Open(connectionString))
            c.Exec("DELETE FROM app_meta WHERE key = @k;", ("@k", DoneKey));
        return Status();
    }

    // ------------------------------------------------------------------ the check

    /// <summary>The blockers of a quiet moment now; empty when it is quiet.</summary>
    internal async Task<List<(string Id, string Text)>> BlockersAsync(CancellationToken ct)
    {
        var found = new List<(string, string)>();
        if (Sources is not { } src) return [("notReady", "the app is still starting")];
        if (await src.AgentRunsGoingOrQueued(ct).ConfigureAwait(false)) found.Add(("agents", "an agent run is going or queued"));
        if (await src.HostRunsRunningOrQueued(ct).ConfigureAwait(false)) found.Add(("hostRuns", "a task on this computer is running or queued"));
        int others;
        DateTimeOffset last;
        lock (_lock) { others = _otherSessions; last = _lastInput; }
        if (others > 0 || src.CloudViewersPresent()) found.Add(("viewers", "somebody else has the app open"));
        if (Now - last < QuietFor) found.Add(("windowInput", "the window was used in the last 10 minutes"));
        if (src.ConciergeTurnGoing()) found.Add(("concierge", "the Concierge is answering"));
        if (src.ScriptChatTurnGoing()) found.Add(("scriptChat", "a script's chat is answering"));
        return found;
    }

    /// <summary>Whether a countdown has run out and the window's read should settle it now (the loop may be seconds away).</summary>
    public bool NeedsLook()
    {
        lock (_lock) return _phase == "countdown" && _countdownEnds is { } e && Now >= e;
    }

    /// <summary>One look: the minute's re-check, or the end of a countdown. Quiet starts the countdown; a countdown that ends quiet is due.</summary>
    public async Task TickAsync(CancellationToken ct)
    {
        await _tick.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var s = updates.Status();
            var disabled = !On() || DisabledReason() is not null;
            var ready = s["state"]!.GetValue<string>() == "ready" && s["available"]!.GetValue<bool>();
            long gen;
            string phase;
            DateTimeOffset? ends;
            lock (_lock)
            {
                if (disabled) { _phase = "off"; _readySince = null; _countdownEnds = null; _blockers = []; return; }
                if (!ready)
                {
                    if (_phase != "restarting") { _phase = "idle"; _readySince = null; _countdownEnds = null; _blockers = []; }
                    return;
                }
                _readySince ??= Now;
                if (_phase is "off" or "idle") _phase = "waiting";
                if (_phase == "restarting")
                {
                    if (Now - _restartingSince < RestartingGrace) return;
                    _phase = "waiting"; _gen++;
                    log?.Invoke("Update: the automatic restart did not happen; waiting for a quiet moment again");
                }
                if (_phase == "due") return;
                if (_phase == "countdown" && Now < _countdownEnds) return;
                if (_phase == "waiting" && _notNowUntil is { } until && Now < until) return;
                gen = _gen; phase = _phase; ends = _countdownEnds;
            }
            var blockers = await BlockersAsync(ct).ConfigureAwait(false);
            lock (_lock)
            {
                if (_gen != gen) return; // the person acted meanwhile
                _notNowUntil = null;
                _blockers = blockers;
                if (blockers.Count > 0)
                {
                    if (phase == "countdown") log?.Invoke($"Update: automatic restart cancelled: {blockers[0].Text}");
                    _phase = "waiting"; _countdownEnds = null;
                }
                else if (phase == "countdown")
                {
                    _phase = "due"; _reason = "a quiet moment: no runs, nobody else here and the window unused";
                    log?.Invoke("Update: the countdown ended on a quiet moment; restarting to update");
                }
                else
                {
                    _phase = "countdown"; _countdownEnds = Now + Countdown;
                    log?.Invoke($"Update: a quiet moment; restarting to update at {Iso(_countdownEnds.Value)} unless the window is used");
                }
            }
        }
        finally { _tick.Release(); }
    }

    /// <summary>Re-checks every minute, and every few seconds while a countdown runs.</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await TickAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            catch (Exception e) when (e is IOException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException)
            {
                log?.Invoke($"Update: the quiet-moment check failed: {e.Message}");
            }
            string phase;
            lock (_lock) phase = _phase;
            try { await Task.Delay(phase == "countdown" ? TimeSpan.FromSeconds(5) : Recheck, _clock, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
        }
    }

    // ------------------------------------------------------------------ what the window reads

    /// <summary>
    /// updates.autoStatus: on (the setting), effective (it can act now), disabledReason, phase (off, idle, waiting,
    /// countdown, due, restarting), waitingFor (the blockers by id), readySince, longWait and its banner text, countdown
    /// (endsAt, secondsLeft), notNowUntil, and updatedItself (version, at) once after the restart it made.
    /// </summary>
    public JsonObject Status()
    {
        var on = On();
        var disabled = DisabledReason();
        JsonObject? updated = CollectUpdatedItself();
        lock (_lock)
        {
            var effective = on && disabled is null;
            var now = Now;
            var longWait = effective && _phase is "waiting" && _readySince is { } r && now - r >= LongWait;
            return new JsonObject
            {
                ["on"] = on,
                ["effective"] = effective,
                ["disabledReason"] = disabled,
                ["phase"] = effective ? _phase : "off",
                ["waitingFor"] = new JsonArray(_blockers.Select(b => (JsonNode?)new JsonObject { ["id"] = b.Id, ["text"] = b.Text }).ToArray()),
                ["readySince"] = effective && _readySince is { } rs ? Iso(rs) : null,
                ["longWait"] = longWait,
                ["longWaitText"] = longWait ? LongWaitText : null,
                ["countdown"] = _phase == "countdown" && _countdownEnds is { } e
                    ? new JsonObject { ["endsAt"] = Iso(e), ["secondsLeft"] = Math.Max(0, (int)Math.Ceiling((e - now).TotalSeconds)) }
                    : null,
                ["notNowUntil"] = _phase == "waiting" && _notNowUntil is { } nn && now < nn ? Iso(nn) : null,
                ["updatedItself"] = updated,
            };
        }
    }

    /// <summary>After the restart this made: { version, at } until the window dismisses it (the running version is the one it restarted for).</summary>
    private JsonObject? CollectUpdatedItself()
    {
        try
        {
            using var c = Db.Open(connectionString);
            if (c.Scalar("SELECT value FROM app_meta WHERE key = @k;", ("@k", PendingKey)) is string pending && Split(pending) is { } p
                && ReleaseVersion.Parse(p.Version) is { } wanted && ReleaseVersion.Parse(updates.Status()["current"]!.GetValue<string>()) is { } now && now >= wanted)
            {
                c.Exec("INSERT INTO app_meta (key, value) VALUES (@k, @v) ON CONFLICT(key) DO UPDATE SET value = @v;", ("@k", DoneKey), ("@v", pending));
                c.Exec("DELETE FROM app_meta WHERE key = @k;", ("@k", PendingKey));
            }
            if (c.Scalar("SELECT value FROM app_meta WHERE key = @k;", ("@k", DoneKey)) is string done && Split(done) is { } d)
                return new JsonObject { ["version"] = d.Version, ["at"] = d.At };
        }
        catch (Microsoft.Data.Sqlite.SqliteException) { }
        return null;
    }

    private static (string Version, string At)? Split(string text)
    {
        var i = text.IndexOf('|');
        return i <= 0 ? null : (text[..i], text[(i + 1)..]);
    }
}
