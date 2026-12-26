using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace Yawble.Core.Concierge;

/// <summary>
/// The Concierge's requests for the person's approval: an action that needs a yes (a merge, a delete) waits here, listed
/// in the app's window with Approve and Don't approve, instead of waiting for a yes typed in the chat. Approve runs the
/// very call that was asked, once, and only if what it would do is still what was shown (the same key as
/// <see cref="ConfirmationBook"/> uses); otherwise nothing runs and the new list waits as a new request. There is no
/// "always": each request is one click for one action. The outcome is posted in the chat that asked, and the Concierge
/// gets a turn there to carry on. Kept in memory: a request does not outlive the app.
/// </summary>
public sealed class ConciergeApprovals(ConfirmationBook book, TimeProvider? clock = null) : IDisposable
{
    /// <summary>What the window shows as the asker of these requests.</summary>
    public const string Asker = "Concierge";

    /// <summary>How long a request waits for the person before it expires.</summary>
    public static readonly TimeSpan Life = TimeSpan.FromDays(7);

    /// <summary>How long a decided request is kept (the window reads how its run ended).</summary>
    public static readonly TimeSpan KeepFinished = TimeSpan.FromHours(1);

    public enum State { Pending, Running, Done, Failed, Denied, Changed, Expired }

    public sealed class Entry(string id, string conversationId, string tool, JsonObject args, string plan, string key, string? team, DateTimeOffset asked)
    {
        public string Id { get; } = id;
        public string ConversationId { get; } = conversationId;
        public string Tool { get; } = tool;
        /// <summary>The call's arguments as asked, without any confirmation token.</summary>
        public JsonObject Args { get; } = args;
        /// <summary>The exact list the person is shown.</summary>
        public string Plan { get; } = plan;
        /// <summary>What the list was worked out from: the call runs only while it works out to the same.</summary>
        public string Key { get; } = key;
        public string? Team { get; } = team;
        public DateTimeOffset Asked { get; } = asked;
        /// <summary>The chat's own token for the same list (a yes typed in the chat still works while it lives).</summary>
        public string? Token { get; set; }
        public State State { get; set; } = State.Pending;
        public string? Result { get; set; }
        /// <summary>For <see cref="State.Changed"/>: the request that waits with the new list.</summary>
        public string? NextId { get; set; }
        public DateTimeOffset? FinishedAt { get; set; }
        /// <summary>The plan whose step this request was for, once it was approved; null for a request of its own.</summary>
        public long? PlanId { get; set; }
    }

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Entry> _entries = [];
    private readonly CancellationTokenSource _life = new();

    /// <summary>Runs an approved request's call in its chat, as approved by the named person: the tool's answer, and whether it is an error.</summary>
    public Func<Entry, string, CancellationToken, Task<(string Text, bool IsError)>>? Run { get; set; }

    /// <summary>A request came to its end (done, failed, not approved, changed): the chat that asked is told.</summary>
    public Action<Entry>? Finished { get; set; }

    /// <summary>The list of requests changed (one came, was decided, ended): the window reads again.</summary>
    public Action? Changed { get; set; }

    private DateTimeOffset Now => _clock.GetUtcNow();

    /// <summary>Under the gate: requests nobody answered in time expire, and decided ones are forgotten after a while.</summary>
    private void Sweep()
    {
        var now = Now;
        foreach (var e in _entries.Values.Where(e => e.State == State.Pending && e.Asked + Life <= now).ToList())
        {
            e.State = State.Expired;
            e.FinishedAt = now;
        }
        foreach (var id in _entries.Values.Where(e => e.FinishedAt is { } at && at + KeepFinished <= now).Select(e => e.Id).ToList()) _entries.Remove(id);
    }

    /// <summary>
    /// A request for the person's click: the id of the one already waiting in this chat for the same tool and list, or of a
    /// new one.
    /// </summary>
    public string Request(string conversationId, string tool, JsonObject args, string plan, string key, string? token, string? team)
    {
        string id;
        lock (_gate)
        {
            Sweep();
            if (_entries.Values.FirstOrDefault(e => e.State == State.Pending && e.ConversationId == conversationId && e.Tool == tool && e.Key == key) is { } waiting)
            {
                waiting.Token = token ?? waiting.Token;
                return waiting.Id;
            }
            id = "c" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(6));
            var clean = args.DeepClone().AsObject();
            clean.Remove("confirm");
            _entries[id] = new Entry(id, conversationId, tool, clean, plan, key, team, Now) { Token = token };
        }
        Changed?.Invoke();
        return id;
    }

    /// <summary>The person said yes in the chat instead, and the call ran there: its request no longer waits.</summary>
    public void Close(string conversationId, string tool, string key)
    {
        var closed = false;
        lock (_gate)
        {
            foreach (var e in _entries.Values.Where(e => e.State == State.Pending && e.ConversationId == conversationId && e.Tool == tool && e.Key == key).ToList())
                closed |= _entries.Remove(e.Id);
        }
        if (closed) Changed?.Invoke();
    }

    /// <summary>Takes back one request that still waits: what asked for it no longer wants it (its plan ended). Nobody is told.</summary>
    public void Drop(string id)
    {
        lock (_gate)
        {
            if (!_entries.TryGetValue(id, out var e) || e.State != State.Pending) return;
            if (e.Token is { } token) book.Withdraw(token);
            _entries.Remove(id);
        }
        Changed?.Invoke();
    }

    /// <summary>The requests of a deleted chat: nobody is left to tell, so they are dropped.</summary>
    public void Forget(string conversationId)
    {
        var dropped = false;
        lock (_gate)
        {
            foreach (var e in _entries.Values.Where(e => e.ConversationId == conversationId && e.State != State.Running).ToList())
            {
                if (e.Token is { } token) book.Withdraw(token);
                dropped |= _entries.Remove(e.Id);
            }
        }
        if (dropped) Changed?.Invoke();
    }

    public bool Has(string id)
    {
        lock (_gate) return _entries.ContainsKey(id);
    }

    public Entry? Get(string id)
    {
        lock (_gate)
        {
            Sweep();
            return _entries.GetValueOrDefault(id);
        }
    }

    /// <summary>The requests waiting for the person, oldest first.</summary>
    public IReadOnlyList<Entry> Pending()
    {
        lock (_gate)
        {
            Sweep();
            return [.. _entries.Values.Where(e => e.State == State.Pending).OrderBy(e => e.Asked)];
        }
    }

    /// <summary>The requests of one chat still waiting for the person (for the Concierge's prompt).</summary>
    public IReadOnlyList<Entry> PendingIn(string conversationId) => [.. Pending().Where(e => e.ConversationId == conversationId)];

    public int PendingCount => Pending().Count;

    /// <summary>The window's list: what waits, and what runs now.</summary>
    public IReadOnlyList<Entry> Open()
    {
        lock (_gate)
        {
            Sweep();
            return [.. _entries.Values.Where(e => e.State is State.Pending or State.Running).OrderBy(e => e.Asked)];
        }
    }

    /// <summary>
    /// The person's Approve or Don't approve. An approval answers at once with the request running: the call goes on by
    /// itself and <see cref="Changed"/> and <see cref="Finished"/> say when it ended. A request already decided is
    /// answered as it stands and nothing runs twice. Null for an unknown id.
    /// </summary>
    public Entry? Decide(string id, bool approve, string approver)
    {
        Entry entry;
        lock (_gate)
        {
            Sweep();
            if (!_entries.TryGetValue(id, out var found)) return null;
            entry = found;
            if (entry.State != State.Pending) return entry;
            // The chat's token for this list goes with the click: a later yes in the chat cannot run it a second time.
            if (entry.Token is { } token) book.Withdraw(token);
            if (!approve)
            {
                entry.State = State.Denied;
                entry.Result = "not approved by the person; nothing was done";
                entry.FinishedAt = Now;
            }
            else
            {
                entry.State = State.Running;
                var life = _life.Token;
                _ = Task.Run(() => RunApprovedAsync(entry, approver, life), CancellationToken.None);
            }
        }
        if (entry.State == State.Denied) Finished?.Invoke(entry);
        Changed?.Invoke();
        return entry;
    }

    private async Task RunApprovedAsync(Entry entry, string approver, CancellationToken ct)
    {
        State state;
        string result;
        try
        {
            if (Run is not { } run) throw new InvalidOperationException("the Concierge's actions are not available");
            var (text, isError) = await run(entry, approver, ct);
            // The call answers "NOT DONE" when what it would do is no longer what was shown: nothing ran, the new list waits.
            state = isError ? State.Failed : text.StartsWith("NOT DONE", StringComparison.Ordinal) ? State.Changed : State.Done;
            result = text;
        }
        catch (OperationCanceledException)
        {
            state = State.Failed;
            result = "failed: the app closed while it ran (it may have partly run; check before asking again)";
        }
        catch (Exception e)
        {
            state = State.Failed;
            result = "failed: " + e.Message;
        }
        lock (_gate)
        {
            if (state == State.Changed)
            {
                var next = _entries.Values.Where(e => e.State == State.Pending && e.ConversationId == entry.ConversationId && e.Tool == entry.Tool && e.Id != entry.Id)
                    .OrderByDescending(e => e.Asked).FirstOrDefault();
                entry.NextId = next?.Id;
                result = next is null
                    ? "What this would change moved on since the request was made, so nothing was done."
                    : $"What this would change moved on since the request was made, so nothing was done. A new request with the current list waits for the person (request {next.Id}).";
            }
            entry.State = state;
            entry.Result = result;
            entry.FinishedAt = Now;
        }
        try { Finished?.Invoke(entry); }
        finally { Changed?.Invoke(); }
    }

    public void Dispose()
    {
        _life.Cancel();
        _life.Dispose();
    }
}
