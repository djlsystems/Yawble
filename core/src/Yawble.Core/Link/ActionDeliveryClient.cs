using System.Net.WebSockets;
using System.Text.Json.Nodes;
using Yawble.Core.Ipc;

namespace Yawble.Core.Link;

/// <summary>
/// The org actions on the Cloud Link, this computer's side: the messages
/// <c>action.key</c>, <c>action</c>, <c>action.cancel</c> and <c>action.result.ack</c> from the site, and
/// <c>action.ack</c> and <c>action.result</c> back.
/// <list type="bullet">
/// <item><b><c>action</c></b>: <see cref="ActionBundleVerifier"/>'s checks, then the replay record, then the setting:
///   Never refuses <c>disabled</c>, Ask me first answers <c>action.ack asking</c> and waits for <see cref="AnswerAsync"/>,
///   Run and tell me answers <c>action.ack running</c> and runs. A <c>policy</c> bundle is never asked about and never
///   disabled. A refusal is an <c>action.result</c> with no ack before it. The same bundle again (a re-sign) is answered
///   with its state, never run twice.</item>
/// <item><b>Running</b>: one bundle at a time, through the handler of its kind (<see cref="SetHandler"/>; a kind with
///   none answers <see cref="NotBuiltOrgActionHandler"/>'s result).</item>
/// <item><b><c>action.cancel</c></b> stops a bundle none of whose steps has started (asking or queued): <c>cancelled</c>.
///   After a step started it is ignored.</item>
/// <item><b>Results</b>: one per bundle, kept until <c>action.result.ack</c> and sent again after each hello, for 30
///   days. The replay record of a bundle is kept to its <c>expires</c> + 1 day.</item>
/// </list>
/// </summary>
public sealed class ActionDeliveryClient : IDisposable
{
    /// <summary>The window's push on every change: the link.orgActions answer. Never sent up to the cloud.</summary>
    public const string ChangedEvent = "link.orgActionsChanged";

    /// <summary>The longest summary or step error message sent, and the longest step error code.</summary>
    public const int MaxText = 400, MaxErrorCode = 64;

    public static readonly TimeSpan SweepEvery = TimeSpan.FromMinutes(1);

    private readonly OrgActionsStore _store;
    private readonly Func<string?> _instanceId;
    private readonly Action<string>? _log;
    private readonly Dictionary<string, IOrgActionHandler> _handlers = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _one = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private readonly List<Task> _runs = [];
    private readonly ITimer _sweep;

    public ActionDeliveryClient(OrgActionsStore store, Func<string?> instanceId, Action<string>? log = null)
    {
        _store = store;
        _instanceId = instanceId;
        _log = log;
        Trust = new ActionKeyTrust(store, log) { Changed = () => Changed?.Invoke() };
        foreach (var kind in OrgActionKind.All) _handlers[kind] = new NotBuiltOrgActionHandler(kind);
        EndInterrupted();
        _sweep = store.Clock.CreateTimer(_ => Sweep(), null, SweepEvery, SweepEvery);
    }

    public OrgActionsStore Store => _store;

    public ActionKeyTrust Trust { get; }

    /// <summary>The computer policy version applied here (hello <c>policy.version</c>, and the policy replay check); null: none.</summary>
    public Func<int?> PolicyVersion { get; set; } = () => null;

    /// <summary>The computer policy that manages this computer, for the window's "Managed by &lt;Org&gt; (version n)"
    /// (<c>{ org, version }</c>); null when none manages anything. Shown with or without the setting's lock.</summary>
    public Func<JsonObject?> ManagedBy { get; set; } = () => null;

    /// <summary>Called after every change the window shows.</summary>
    public Action? Changed { get; set; }

    /// <summary>The handler of one kind of bundle (run, rollback, policy).</summary>
    public void SetHandler(string kind, IOrgActionHandler handler)
    {
        if (!OrgActionKind.All.Contains(kind)) throw new ArgumentException($"no bundle kind named '{kind}'", nameof(kind));
        lock (_handlers) _handlers[kind] = handler;
    }

    private IOrgActionHandler HandlerOf(string kind)
    {
        lock (_handlers) return _handlers[kind];
    }

    private DateTimeOffset Now() => _store.Clock.GetUtcNow();

    // ---------- the connection ----------

    /// <summary>One connection: its send and the attachment it was made in. Nothing of another attachment goes through
    /// it, and nothing taken for it goes through another connection.</summary>
    private sealed class Connection(Func<JsonObject, Task> send, long epoch)
    {
        public Func<JsonObject, Task> Send { get; } = send;
        public long Epoch { get; } = epoch;
    }

    /// <summary>The open connection (read and written under the store's gate); null while there is none.</summary>
    private Connection? _link;

    /// <summary>The link is connected and its hello went: results not acknowledged yet are sent again, now through <paramref name="send"/>.
    /// Each one is checked right before it goes: still kept, and this connection still the open one of the same attachment.</summary>
    public async Task ConnectedAsync(Func<JsonObject, Task> send)
    {
        Connection link;
        lock (_store.Gate) _link = link = new Connection(send, _store.Epoch);
        Sweep();
        KeyValuePair<string, UnackedResult>[] again;
        lock (_store.Gate) again = [.. _store.Data.Results];
        foreach (var (id, kept) in again)
        {
            JsonObject m;
            lock (_store.Gate)
            {
                // Disconnected, detached or connected again since: the rest is not this connection's to send.
                if (!ReferenceEquals(_link, link) || _store.Epoch != link.Epoch) return;
                // Acknowledged meanwhile, or replaced (that one was sent when it was kept).
                if (!ReferenceEquals(_store.Data.Results.GetValueOrDefault(id), kept)) continue;
                m = (JsonObject)kept.Result.DeepClone();
            }
            await SendThroughAsync(link, m).ConfigureAwait(false);
        }
    }

    /// <summary>The link closed: what is answered from now on waits for the next hello.</summary>
    public void Disconnected()
    {
        lock (_store.Gate) _link = null;
    }

    /// <summary>Sends <paramref name="m"/>, made for the attachment <paramref name="epoch"/>, through the open connection when
    /// that connection was made in the same attachment and no detach came since; otherwise it is dropped (a result is
    /// kept and goes after the next hello of its own attachment, or was forgotten with it).</summary>
    private async Task SendAsync(JsonObject m, long epoch)
    {
        Connection? link;
        lock (_store.Gate) link = _link is { } l && l.Epoch == epoch && _store.Epoch == epoch ? l : null;
        if (link is null) return;
        await SendThroughAsync(link, m).ConfigureAwait(false);
    }

    private async Task SendThroughAsync(Connection link, JsonObject m)
    {
        try { await link.Send(m).ConfigureAwait(false); }
        catch (Exception e) when (e is WebSocketException or ObjectDisposedException or OperationCanceledException or IOException)
        {
            _log?.Invoke($"Cloud Link: {m["type"]} not sent ({e.GetType().Name}); it goes again after the next hello");
        }
    }

    /// <summary>One message from the site whose type starts with "action"; false when it is not one of them.</summary>
    public async Task<bool> HandleAsync(JsonObject m)
    {
        switch (Text(m["type"]))
        {
            case "action.key":
                var outcome = Trust.Receive(m);
                _log?.Invoke($"Cloud Link: action.key: {outcome}");
                return true;
            case "action":
                await ActionAsync(m).ConfigureAwait(false);
                return true;
            case "action.cancel":
                await CancelAsync(Text(m["bundleId"])).ConfigureAwait(false);
                return true;
            case "action.result.ack":
                if (Text(m["bundleId"]) is { } id)
                {
                    lock (_store.Gate)
                    {
                        // Only an ack on a connection of this attachment: one from a link made before a detach is
                        // about that attachment's result, never a new attachment's result with the same id.
                        if (_link is { } link && link.Epoch == _store.Epoch && _store.Data.Results.Remove(id)) _store.Save();
                    }
                }
                return true;
            default:
                return false;
        }
    }

    // ---------- an action ----------

    private async Task ActionAsync(JsonObject m)
    {
        Sweep();
        long epoch;
        lock (_store.Gate) epoch = _store.Epoch;
        var check = ActionBundleVerifier.Check(m, kid => (Trust.KeyFor(kid, out var why), why), Trust.Org, _instanceId(), Now());
        if (check.Code is { } code)
        {
            await RefuseAsync(check.BundleId, check.Run, code, check.Summary!, null, epoch: epoch).ConfigureAwait(false);
            return;
        }
        var action = check.Action!;
        JsonObject? answer = null;
        string? replayed = null;
        string? disabled = null;
        OrgActionEntry? start = null;
        lock (_store.Gate)
        {
            // Checked against the attachment before a detach: nothing of it goes into the state after.
            if (_store.Epoch != epoch) return;
            var d = _store.Data;
            var known = d.Journal.GetValueOrDefault(action.BundleId);
            var undone = action.RollbackOfBundle is { } of && d.Journal.Values.Any(e =>
                e.Kind == OrgActionKind.Rollback && e.RollbackOf == of && e.Status == OrgActionStatus.Undone);
            replayed = ActionBundleVerifier.Replay(action, check.Same!, known, PolicyVersion(), undone);
            if (replayed is null && known is not null)
            {
                // The same bundle again (a re-sign, or the site sending it once more): its state, never a second run.
                answer = known.Result is { } r ? (JsonObject)r.DeepClone() : Ack(known.BundleId, known.State == "asking" ? "asking" : "running");
            }
            else if (replayed is null)
            {
                var setting = action.Kind == OrgActionKind.Policy ? OrgActionsSetting.RunAndTell : _store.Effective;
                if (setting == OrgActionsSetting.Never) disabled = "Refused (the setting is Never)";
                else
                {
                    var asking = setting == OrgActionsSetting.AskFirst;
                    var entry = d.Journal[action.BundleId] = new OrgActionEntry
                    {
                        BundleId = action.BundleId, Kind = action.Kind, Same = check.Same!, Issued = action.Issued, Expires = action.Expires,
                        State = asking ? "asking" : "queued", RollbackOf = action.RollbackOfBundle, Payload = action.Payload,
                    };
                    _store.Note(asking ? $"{Title(action)} is waiting for your answer" : $"{Title(action)} started");
                    _store.Save();
                    answer = Ack(action.BundleId, asking ? "asking" : "running");
                    if (!asking) start = entry;
                }
            }
        }
        if (replayed is not null)
        {
            await RefuseAsync(action.BundleId, action.Run, OrgActionCode.Replayed, replayed, null, epoch: epoch).ConfigureAwait(false);
            return;
        }
        if (disabled is not null)
        {
            lock (_store.Gate) _store.Note($"Refused {Title(action)} (your setting is Never)");
            await RefuseAsync(action.BundleId, action.Run, OrgActionCode.Disabled, disabled, null, quiet: true, epoch: epoch).ConfigureAwait(false);
            return;
        }
        await SendAsync(answer!, epoch).ConfigureAwait(false);
        Changed?.Invoke();
        if (start is not null) Start(action, start);
    }

    /// <summary>The window's answer to an asking bundle: run it (now <c>running</c>), or not (<c>declined</c>). Answered
    /// after its <c>expires</c>: <c>expired</c>.</summary>
    public async Task AnswerAsync(string? bundleId, bool run)
    {
        OrgActionEntry entry;
        lock (_store.Gate)
        {
            if (bundleId is null || _store.Data.Journal.GetValueOrDefault(bundleId) is not { State: "asking" } e)
                throw new RpcException("not_found", "no organization action with that id waits for your answer");
            entry = e;
        }
        if (!run)
        {
            await RefuseAsync(entry.BundleId, Text(entry.Payload?["run"]), OrgActionCode.Declined, "The computer's user said no", entry,
                activity: $"You declined {TitleOf(entry.Payload)}").ConfigureAwait(false);
            return;
        }
        if (Now() > entry.Expires)
        {
            await RefuseAsync(entry.BundleId, Text(entry.Payload?["run"]), OrgActionCode.Expired, "Answered after the request ended", entry,
                activity: $"{TitleOf(entry.Payload)} ended before you answered").ConfigureAwait(false);
            return;
        }
        OrgAction? action;
        long epoch;
        lock (_store.Gate)
        {
            if (entry.State != "asking" || !Live(entry)) throw new RpcException("not_found", "no organization action with that id waits for your answer");
            action = entry.Payload is { } p ? ActionBundleVerifier.Read(p, Text(p["kid"]) ?? "") : null;
            entry.State = "queued";
            _store.Note($"You let {TitleOf(entry.Payload)} run");
            _store.Save();
            epoch = _store.Epoch;
        }
        await SendAsync(Ack(entry.BundleId, "running"), epoch).ConfigureAwait(false);
        Changed?.Invoke();
        if (action is not null) Start(action, entry);
        else await EndAsync(entry, OrgActionOutcome.Failed(0, [], "The action could not be read again")).ConfigureAwait(false);
    }

    private async Task CancelAsync(string? bundleId)
    {
        OrgActionEntry? entry;
        lock (_store.Gate)
        {
            entry = bundleId is null ? null : _store.Data.Journal.GetValueOrDefault(bundleId);
            // A step has started, or it ended: the run goes on and reports as usual.
            if (entry is null || entry.Started || entry.State == "ended") return;
            // Ended here, under the gate, so a handler's next StepStarting sees it.
            entry.State = "ended";
        }
        await EndAsync(entry, new OrgActionOutcome(OrgActionStatus.Cancelled, null, 0, [], "Cancelled before it started"), force: true,
            activity: $"The organization cancelled {TitleOf(entry.Payload)}").ConfigureAwait(false);
    }

    // ---------- running ----------

    private void Start(OrgAction action, OrgActionEntry entry)
    {
        var task = Task.Run(() => RunAsync(action, entry));
        lock (_runs)
        {
            _runs.RemoveAll(t => t.IsCompleted);
            _runs.Add(task);
        }
    }

    /// <summary>Every bundle started so far has ended (tests).</summary>
    internal Task IdleAsync()
    {
        Task[] runs;
        lock (_runs) runs = [.. _runs];
        return Task.WhenAll(runs);
    }

    private sealed class RunGate(ActionDeliveryClient client, OrgActionEntry entry) : IOrgActionRun
    {
        public bool StepStarting(int n)
        {
            lock (client._store.Gate)
            {
                if (entry.State == "ended" || !client.Live(entry)) return false;
                if (!entry.Started)
                {
                    entry.Started = true;
                    client._store.Save();
                }
                return true;
            }
        }
    }

    /// <summary>Runs the bundle of <paramref name="entry"/>, the one queued when it was started: after a detach it is not
    /// in the journal any more and nothing runs, even when a new attachment queued the same id meanwhile.</summary>
    private async Task RunAsync(OrgAction action, OrgActionEntry entry)
    {
        try { await _one.WaitAsync(_stop.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { return; }
        try
        {
            // Taken before the entry's check: a detach after this cancels the run.
            var attachment = _store.Attachment;
            lock (_store.Gate)
            {
                if (entry.State != "queued" || !Live(entry)) return;
                entry.State = "running";
                _store.Save();
            }
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, attachment);
            OrgActionOutcome outcome;
            try { outcome = await HandlerOf(action.Kind).RunAsync(action, new RunGate(this, entry), cancel.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested)
            {
                if (attachment.IsCancellationRequested) _log?.Invoke($"Cloud Link: the action {action.BundleId} stopped at a detach");
                return;
            }
            catch (Exception e)
            {
                _log?.Invoke($"Cloud Link: the {action.Kind} handler failed on {action.BundleId}: {e}");
                outcome = action.Kind == OrgActionKind.Rollback
                    ? new OrgActionOutcome(OrgActionStatus.UndoFailed, OrgActionCode.UndoUnavailable, 0, [], $"Yawble failed ({e.GetType().Name})")
                    : OrgActionOutcome.Failed(0, [], $"Yawble failed ({e.GetType().Name})");
            }
            await EndAsync(entry, outcome).ConfigureAwait(false);
        }
        finally
        {
            _one.Release();
        }
    }

    // ---------- results ----------

    /// <summary>Ends a bundle with the handler's outcome: its one result, kept until acknowledged and sent now. Nothing
    /// when it already ended (a cancel came first) unless <paramref name="force"/>.</summary>
    private async Task EndAsync(OrgActionEntry entry, OrgActionOutcome o, bool force = false, string? activity = null)
    {
        JsonObject result;
        long epoch;
        lock (_store.Gate)
        {
            epoch = _store.Epoch;
            if (!Live(entry))
            {
                _log?.Invoke($"Cloud Link: the action {entry.BundleId} ended after a detach; its result is dropped");
                return;
            }
            if (entry.State == "ended" && !force) return;
            var count = entry.Payload?["steps"] is JsonArray a ? a.Count : 0;
            result = Result(entry.BundleId, Text(entry.Payload?["run"]), o, count);
            Finish(entry, result, o.Status);
            _store.Note(activity ?? $"{TitleOf(entry.Payload)}: {o.Status.Replace('_', ' ')}{(o.Summary.Length > 0 ? $" ({Cut(o.Summary, MaxText)})" : "")}",
                dim: false);
            _store.Save();
        }
        // Sent only while this attachment and a connection of it last; otherwise it waits in Results, or went with them.
        await SendAsync(result, epoch).ConfigureAwait(false);
        Changed?.Invoke();
    }

    /// <summary>A refusal: <c>refused</c> with its code, kept and sent like any result. With no bundle id it cannot be
    /// answered (the site never learns of it); an Activity line is still kept for support. Nothing is kept or sent when
    /// the attachment it came for is gone: <paramref name="entry"/> no longer in the journal, or <paramref name="epoch"/> past.</summary>
    private async Task RefuseAsync(string? bundleId, string? run, string code, string summary, OrgActionEntry? entry, string? activity = null, bool quiet = false,
        long? epoch = null)
    {
        if (bundleId is not { Length: ActionBundleVerifier.IdLength })
        {
            lock (_store.Gate)
            {
                _store.Note($"An action from the organization was refused ({code}): {summary}", dim: true);
                _store.Save();
            }
            _log?.Invoke($"Cloud Link: an action with no readable id was refused ({code})");
            Changed?.Invoke();
            return;
        }
        var result = Result(bundleId, run, new OrgActionOutcome(OrgActionStatus.Refused, code, 0, [], summary), 0);
        long now;
        lock (_store.Gate)
        {
            if (entry is not null ? !Live(entry) : epoch is { } e && e != _store.Epoch) return;
            now = _store.Epoch;
            if (entry is not null)
            {
                if (entry.State == "ended") return;
                Finish(entry, result, OrgActionStatus.Refused);
            }
            if (activity is not null) _store.Note(activity);
            else if (!quiet) _store.Note($"An action from the organization was refused ({code}): {summary}", dim: true);
            // A refusal of an id this computer already took (a replay) is sent once: the result kept for it stays the bundle's own.
            if (entry is not null || !_store.Data.Journal.ContainsKey(bundleId))
                _store.Data.Results[bundleId] = new UnackedResult { Result = result, Until = Now() + OrgActionsStore.ResultsKeptFor };
            _store.Save();
        }
        _log?.Invoke($"Cloud Link: the action {bundleId} was refused ({code})");
        await SendAsync(result, now).ConfigureAwait(false);
        Changed?.Invoke();
    }

    /// <summary>The entry is still this attachment's (under the gate): a detach replaces the journal, so an entry held
    /// from before it is not the one there, even when the same id came again after a fresh attach.</summary>
    private bool Live(OrgActionEntry entry) => ReferenceEquals(_store.Data.Journal.GetValueOrDefault(entry.BundleId), entry);

    /// <summary>The entry ends with <paramref name="result"/>, kept to answer again, and the result waits for its ack (under the gate).</summary>
    private void Finish(OrgActionEntry entry, JsonObject result, string status)
    {
        entry.State = "ended";
        entry.Status = status;
        entry.Result = (JsonObject)result.DeepClone();
        // The steps' params may hold paths and command lines: only what names the bundle stays.
        entry.Payload = entry.Payload is { } p
            ? new JsonObject { ["kind"] = p["kind"]?.DeepClone(), ["run"] = p["run"]?.DeepClone(), ["script"] = p["script"]?.DeepClone() }
            : null;
        _store.Data.Results[entry.BundleId] = new UnackedResult { Result = result, Until = Now() + OrgActionsStore.ResultsKeptFor };
    }

    /// <summary>The <c>action.result</c> message: texts cut, steps capped at the bundle's count, <c>ok</c> from the status.</summary>
    private JsonObject Result(string bundleId, string? run, OrgActionOutcome o, int stepCount) => new()
    {
        ["type"] = "action.result",
        ["bundleId"] = bundleId,
        ["run"] = run,
        ["ok"] = o.Status is OrgActionStatus.Done or OrgActionStatus.Undone,
        ["status"] = o.Status,
        ["code"] = string.IsNullOrEmpty(o.Code) ? null : o.Code,
        ["stepReached"] = Math.Clamp(o.StepReached, 0, stepCount),
        ["steps"] = new JsonArray(o.Steps.Take(stepCount).Select(s => (JsonNode)new JsonObject
        {
            ["n"] = s.N,
            ["ok"] = s.Ok,
            ["error"] = StepError(s),
            ["undoable"] = s.Undoable,
        }).ToArray()),
        ["summary"] = Cut(o.Summary, MaxText),
        ["undoUntil"] = o.UndoUntil is { } u ? ActionKeyTrust.Stamp(u) : null,
        ["policyVersion"] = o.PolicyVersion,
        ["finished"] = ActionKeyTrust.Stamp(Now()),
    };

    /// <summary>
    /// A step's <c>error</c>: <c>code</c> and <c>message</c> cut, each left out when the step has none (the cloud keeps a
    /// missing one as null, an empty string as ""); null when it has neither.
    /// </summary>
    internal static JsonObject? StepError(OrgActionStepOutcome s)
    {
        if (string.IsNullOrEmpty(s.ErrorCode) && string.IsNullOrEmpty(s.ErrorMessage)) return null;
        var error = new JsonObject();
        if (!string.IsNullOrEmpty(s.ErrorCode)) error["code"] = Cut(s.ErrorCode, MaxErrorCode);
        if (!string.IsNullOrEmpty(s.ErrorMessage)) error["message"] = Cut(s.ErrorMessage, MaxText);
        return error;
    }

    /// <summary>At most <paramref name="max"/> UTF-16 units, never ending in half a surrogate pair.</summary>
    public static string Cut(string s, int max)
    {
        if (s.Length <= max) return s;
        return s[..(char.IsHighSurrogate(s[max - 1]) ? max - 1 : max)];
    }

    // ---------- upkeep ----------

    /// <summary>
    /// An asking bundle past its <c>expires</c> is answered <c>expired</c>; a bundle's record goes 1 day after its
    /// <c>expires</c> once it ended; a result not acknowledged in 30 days is dropped.
    /// </summary>
    public void Sweep()
    {
        var now = Now();
        List<OrgActionEntry> late;
        lock (_store.Gate)
        {
            var d = _store.Data;
            late = d.Journal.Values.Where(e => e.State == "asking" && now > e.Expires).ToList();
            var gone = d.Journal.Values.Where(e => e.State == "ended" && now > e.Expires + OrgActionsStore.ReplayAfterExpiry).Select(e => e.BundleId).ToList();
            var dropped = d.Results.Where(r => now > r.Value.Until).Select(r => r.Key).ToList();
            foreach (var id in gone) d.Journal.Remove(id);
            foreach (var id in dropped) d.Results.Remove(id);
            if (gone.Count + dropped.Count > 0) _store.Save();
        }
        foreach (var e in late)
            _ = RefuseAsync(e.BundleId, Text(e.Payload?["run"]), OrgActionCode.Expired, "The request ended before the computer's user answered", e,
                activity: $"{TitleOf(e.Payload)} ended before you answered");
    }

    /// <summary>A bundle queued or running when the app stopped ends failed: it never ran, or nobody knows how far.</summary>
    private void EndInterrupted()
    {
        lock (_store.Gate)
        {
            var cut = _store.Data.Journal.Values.Where(e => e.State is "queued" or "running").ToList();
            foreach (var e in cut)
            {
                var count = e.Payload?["steps"] is JsonArray a ? a.Count : 0;
                var o = e.Kind == OrgActionKind.Rollback
                    ? new OrgActionOutcome(OrgActionStatus.UndoFailed, OrgActionCode.UndoUnavailable, 0, [], "Yawble stopped before this action ended")
                    : OrgActionOutcome.Failed(0, [], e.Started ? "Yawble stopped while this action ran" : "Yawble stopped before this action started");
                Finish(e, Result(e.BundleId, Text(e.Payload?["run"]), o, count), o.Status);
                _store.Note($"{TitleOf(e.Payload)}: {o.Summary}");
            }
            if (cut.Count > 0) _store.Save();
        }
    }

    // ---------- the window ----------

    /// <summary>link.orgActions: the key (trust), the setting, the policy managing this computer, the bundles asking, and the Activity lines (newest last).</summary>
    public JsonObject ToJson()
    {
        var json = Trust.ToJson();
        json["setting"] = _store.SettingJson();
        json["managedBy"] = ManagedBy();
        lock (_store.Gate)
        {
            json["asking"] = new JsonArray(_store.Data.Journal.Values.Where(e => e.State == "asking").OrderBy(e => e.Issued).Select(e => (JsonNode)new JsonObject
            {
                ["bundleId"] = e.BundleId,
                ["kind"] = e.Kind,
                ["issued"] = ActionKeyTrust.Stamp(e.Issued),
                ["expires"] = ActionKeyTrust.Stamp(e.Expires),
                ["payload"] = e.Payload?.DeepClone(),
                // The steps the organization could undo, as the cloud predicts it (the prompt's "Can be undone").
                ["undoable"] = new JsonArray((e.Payload?["steps"] as JsonArray ?? []).OfType<JsonObject>()
                    .Where(s => e.Kind == OrgActionKind.Run && OrgUndoMethods.Predict(s))
                    .Select(s => (JsonNode?)OrgStepRules.Int(s["n"])).Where(n => n is not null).ToArray()),
            }).ToArray());
            json["activity"] = new JsonArray(_store.Data.Activity.Select(a => (JsonNode)new JsonObject
            {
                ["at"] = ActionKeyTrust.Stamp(a.At), ["text"] = a.Text, ["dim"] = a.Dim, ["detail"] = a.Detail,
                ["undoUntil"] = a.UndoUntil is { } until ? ActionKeyTrust.Stamp(until) : null,
            }).ToArray());
        }
        return json;
    }

    private static JsonObject Ack(string id, string state) => new() { ["type"] = "action.ack", ["bundleId"] = id, ["state"] = state };

    private static string Title(OrgAction a) => TitleOf(a.Payload);

    private static string TitleOf(JsonObject? payload)
    {
        var name = Text(payload?["script"]?["name"]);
        var kind = Text(payload?["kind"]);
        return kind == OrgActionKind.Policy ? "The computer policy"
            : name is null ? "An action from the organization"
            : kind == OrgActionKind.Rollback ? $"Undo of \"{name}\"" : $"\"{name}\"";
    }

    private static string? Text(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    public void Dispose()
    {
        _sweep.Dispose();
        _stop.Cancel();
    }
}
