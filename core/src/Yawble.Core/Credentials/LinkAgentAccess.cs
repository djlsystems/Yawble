using System.Globalization;
using System.Text.Json.Nodes;

namespace Yawble.Core.Credentials;

/// <summary>
/// yawble-agent's access to Yawble Cloud as the Cloud Link gives it: the site sends <c>agent.access</c> (a bearer token, when
/// it ends and when to renew it, the model proxy's address, and the organization, workgroup and connecting person it is for)
/// on the link socket, answers <c>agent.access.renew</c>, and ends it with <c>agent.access.ended</c> (a reason and a sentence).
/// The token is held IN MEMORY ONLY: never in the credential store, a run's files or a log line; it is dropped when the link
/// ends or moves to another site or computer, when "yawble-agent" is turned off for this computer in Settings › Cloud Link,
/// when the site ends it, when it expires, and when the model proxy answers 401.
/// "Turned off by your organization" (<c>agent_off</c>) lasts until the site sends a new <c>agent.access</c>; a reconnect
/// alone does not clear it. Any other end is shown until the next connect or access.
/// </summary>
public sealed class LinkAgentAccess : IDisposable
{
    /// <summary>The hello capability: this computer takes yawble-agent's access on the link.</summary>
    public const string Cap = "agentAccess";

    public const string AccessType = "agent.access";
    public const string EndedType = "agent.access.ended";
    public const string RenewType = "agent.access.renew";

    /// <summary>The <c>agent.access.ended</c> reason for "turned off by your organization".</summary>
    public const string AgentOff = "agent_off";

    /// <summary>The site answers at most one renew per this long; a sooner one is never sent.</summary>
    public static readonly TimeSpan RenewSpacing = TimeSpan.FromSeconds(30);

    /// <summary>A renew that got no answer is sent again after this long, while the token has not expired.</summary>
    public static readonly TimeSpan RenewRetry = TimeSpan.FromSeconds(60);

    /// <summary>When the site names no renewAfter: this long before the token expires.</summary>
    public static readonly TimeSpan RenewLead = TimeSpan.FromMinutes(15);

    private const int MaxName = 120;

    /// <summary>The sentences the site's reasons stand for, used when a message carries none.</summary>
    public static IReadOnlyDictionary<string, string> EndSentences { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["unlinked"] = "This computer is no longer linked to Yawble Cloud, so it has no yawble-agent access.",
        ["moved_org"] = "This computer moved to another organization. Its yawble-agent access from the old organization has ended.",
        ["org_suspended"] = "This computer's organization is suspended on Yawble Cloud, so yawble-agent is not available.",
        ["org_deleted"] = "This computer's organization was deleted, so yawble-agent is not available.",
        ["person_left"] = "The person who connected this computer is no longer in the organization. An Org Admin, or a Workgroup Owner or Workgroup Member of its workgroup, can confirm the computer again on Yawble Cloud.",
        ["not_confirmed"] = "Nobody has confirmed this computer for yawble-agent yet. An Org Admin, or a Workgroup Owner or Workgroup Member of its workgroup, can confirm it on Yawble Cloud.",
        [AgentOff] = YawbleAgentModel.OrgOff,
    };

    /// <summary>An end whose reason this app does not know, with no message.</summary>
    public const string OtherEnd = "Yawble Cloud ended this computer's yawble-agent access.";

    private sealed record Grant(string Token, DateTimeOffset ExpiresAt, DateTimeOffset RenewAfter, Uri? Gateway, string? OrgName, string? Workgroup, string? Person)
    {
        public override string ToString() => $"access until {ExpiresAt:O} (<redacted>)";
    }

    private readonly TimeProvider _clock;
    private readonly Lock _lock = new();
    private bool _allowed = true;
    private YawbleCloudLink? _link;
    private Func<JsonObject, Task>? _send;
    private Grant? _grant;
    private (string Reason, string Message)? _ended;
    private bool _orgOff;
    private DateTimeOffset? _lastRenew;
    private ITimer? _timer;
    private bool _disposed;

    public LinkAgentAccess(TimeProvider? clock = null, Action<string>? log = null)
    {
        _clock = clock ?? TimeProvider.System;
        Log = log;
    }

    /// <summary>Lines for the core's log (never the token).</summary>
    public Action<string>? Log { get; set; }

    /// <summary>Whether "yawble-agent" is allowed for this computer (Settings › Cloud Link); on until turned off.</summary>
    public bool Allowed
    {
        get { lock (_lock) return _allowed; }
    }

    /// <summary>Whether the link socket is open now (a renew can be sent).</summary>
    public bool Connected
    {
        get { lock (_lock) return _send is not null; }
    }

    /// <summary>
    /// The link's "yawble-agent" allowance. Turned off: the token is dropped at once and no access is taken until it is on
    /// again. Turned on: nothing is held until the site sends an access (the link says hello again for it).
    /// </summary>
    public void SetAllowed(bool on)
    {
        bool dropped;
        lock (_lock)
        {
            if (_allowed == on) return;
            _allowed = on;
            dropped = !on && _grant is not null;
            if (!on) DropLocked();
        }
        Log?.Invoke(on ? "yawble-agent: allowed for this computer again; waiting for its access from Yawble Cloud"
            : $"yawble-agent: turned off for this computer in Settings › Cloud Link{(dropped ? "; its access was dropped" : "")}");
    }

    /// <summary>
    /// The link socket opened for <paramref name="link"/>: renews go through <paramref name="send"/>. An end other than
    /// the organization's switch is cleared (the hello gets a new access or the same end); access given for another site
    /// or computer is dropped.
    /// </summary>
    public void LinkConnected(YawbleCloudLink link, Func<JsonObject, Task> send)
    {
        lock (_lock)
        {
            if (_link is { } was && !Same(was, link))
            {
                DropLocked();
                _orgOff = false;
            }
            _link = link;
            _send = send;
            _ended = null;
        }
    }

    /// <summary>The link socket closed (it reconnects by itself): no renew can go until it is open again; the token is kept until it expires.</summary>
    public void LinkDisconnected()
    {
        lock (_lock) _send = null;
    }

    /// <summary>The link ended (detached here or on the site, or the site no longer knows this computer): everything is forgotten.</summary>
    public void LinkEnded()
    {
        bool had;
        lock (_lock)
        {
            had = _grant is not null;
            DropLocked();
            _link = null;
            _send = null;
            _ended = null;
            _orgOff = false;
            _lastRenew = null;
        }
        if (had) Log?.Invoke("yawble-agent: the Cloud Link ended; its access was dropped");
    }

    /// <summary>One message from the site of type <see cref="AccessType"/> or <see cref="EndedType"/>; others are ignored.</summary>
    public void Handle(JsonObject message)
    {
        switch (Str(message, "type"))
        {
            case AccessType:
                Take(message);
                break;
            case EndedType:
                End(message);
                break;
        }
    }

    private void Take(JsonObject message)
    {
        var now = _clock.GetUtcNow();
        string? problem = null;
        lock (_lock)
        {
            if (!_allowed) problem = "yawble-agent is turned off for this computer";
            else if (_link is not { } link) problem = "the link is not connected";
            else if (Read(message, link, now, out var why) is not { } grant) problem = why;
            else
            {
                _grant = grant;
                _ended = null;
                _orgOff = false;
                Schedule(grant.RenewAfter - now);
                Log?.Invoke(FormattableString.Invariant(
                    $"yawble-agent: access from Yawble Cloud at {link.Root.Host} ({grant.OrgName ?? "organization"}{(grant.Workgroup is null ? "" : " / " + grant.Workgroup)}), renews at {grant.RenewAfter:O}"));
                return;
            }
        }
        Log?.Invoke($"yawble-agent: an access from Yawble Cloud was not taken: {problem}");
    }

    private void End(JsonObject message)
    {
        var reason = YawbleCloudText.Plain(Str(message, "reason")) ?? "ended";
        var sentence = YawbleCloudText.Plain(Str(message, "message"));
        lock (_lock)
        {
            DropLocked();
            if (reason == AgentOff)
            {
                _orgOff = true;
                _ended = null;
            }
            else _ended = (reason, sentence ?? (EndSentences.TryGetValue(reason, out var known) ? known : OtherEnd));
        }
        Log?.Invoke($"yawble-agent: Yawble Cloud ended this computer's access ({reason}); the token was dropped");
    }

    /// <summary>
    /// The model proxy answered 401 signed_out: the token is dead, so it is dropped and a renew is asked for (at most one per
    /// <see cref="RenewSpacing"/>); the site's answer says what comes next.
    /// </summary>
    public void SignedOut()
    {
        Func<JsonObject, Task>? send;
        lock (_lock)
        {
            DropLocked();
            send = RenewLocked();
        }
        Log?.Invoke("yawble-agent: Yawble Cloud refused its token; it was dropped" + (send is null ? "" : " and a renew was asked for"));
        Send(send);
    }

    /// <summary>The token and the model proxy's base address to use for <paramref name="link"/> now, or null.</summary>
    internal (string Token, Uri Gateway)? For(YawbleCloudLink link)
    {
        lock (_lock)
        {
            if (!_allowed || _grant is not { } g || _link is not { } given || !Same(given, link)) return null;
            if (_clock.GetUtcNow() >= g.ExpiresAt)
            {
                DropLocked();
                return null;
            }
            return (g.Token, g.Gateway ?? link.ProxyBase);
        }
    }

    /// <summary>Whether a token is held now (for tests and the status; never the token).</summary>
    public bool HoldsToken
    {
        get { lock (_lock) return _grant is not null; }
    }

    /// <summary>
    /// What the status shows for <paramref name="link"/> (the link as it is now): "off", "orgOff", "ready", "ended" or
    /// "waiting", its sentence (null when ready) and the organization's name from the access (null when none is held).
    /// </summary>
    internal (string State, string? Message, string? OrgName) State(YawbleCloudLink link)
    {
        lock (_lock)
        {
            if (!_allowed) return ("off", YawbleAgentModel.LocalOff, null);
            if (_orgOff) return ("orgOff", YawbleAgentModel.OrgOff, null);
            if (_grant is { } g && _link is { } given && Same(given, link))
            {
                if (_clock.GetUtcNow() < g.ExpiresAt) return ("ready", null, g.OrgName);
                DropLocked();
            }
            if (_ended is { } e) return ("ended", e.Message, null);
            return ("waiting", YawbleAgentModel.Waiting, null);
        }
    }

    /// <summary>The timer at renewAfter (and again every <see cref="RenewRetry"/> while no new access came).</summary>
    private void RenewDue()
    {
        Func<JsonObject, Task>? send = null;
        lock (_lock)
        {
            if (_disposed || _grant is not { } g || !_allowed) return;
            if (_clock.GetUtcNow() >= g.ExpiresAt)
            {
                DropLocked();
                Log?.Invoke("yawble-agent: its access expired before a renewal came; waiting for a new one");
            }
            else send = RenewLocked();
            if (_grant is not null) Schedule(RenewRetry);
        }
        Send(send);
    }

    /// <summary>The sender for one renew now, or null when none may go (not connected, or one went less than 30 s ago).</summary>
    private Func<JsonObject, Task>? RenewLocked()
    {
        if (!_allowed || _send is null) return null;
        var now = _clock.GetUtcNow();
        if (_lastRenew is { } last && now - last < RenewSpacing) return null;
        _lastRenew = now;
        return _send;
    }

    private void Send(Func<JsonObject, Task>? send)
    {
        if (send is null) return;
        Task sending;
        try
        {
            sending = send(new JsonObject { ["type"] = RenewType });
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            Log?.Invoke($"yawble-agent: the renew was not sent ({e.GetType().Name})");
            return;
        }
        _ = sending.ContinueWith(t => Log?.Invoke($"yawble-agent: the renew was not sent ({t.Exception?.InnerException?.GetType().Name})"),
            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
    }

    private void Schedule(TimeSpan due)
    {
        _timer?.Dispose();
        if (due < RenewSpacing) due = RenewSpacing;
        _timer = _clock.CreateTimer(_ => RenewDue(), null, due, Timeout.InfiniteTimeSpan);
    }

    private void DropLocked()
    {
        _grant = null;
        _timer?.Dispose();
        _timer = null;
    }

    private static bool Same(YawbleCloudLink a, YawbleCloudLink b) =>
        a.Root == b.Root && string.Equals(a.ComputerId, b.ComputerId, StringComparison.Ordinal);

    /// <summary>An access message as this app takes it, or null with why (never the token).</summary>
    private static Grant? Read(JsonObject m, YawbleCloudLink link, DateTimeOffset now, out string? why)
    {
        why = null;
        var token = Str(m, "token");
        if (!YawbleCloudTokenShape.IsUsable(token)) { why = "its token is not usable"; return null; }
        if (Str(m, "instanceId") is { } instance && !string.Equals(instance, link.ComputerId, StringComparison.Ordinal))
        {
            why = "it was for another computer";
            return null;
        }
        if (Time(Str(m, "expiresAt")) is not { } expires || expires <= now) { why = "it has no expiry in the future"; return null; }
        var renew = Time(Str(m, "renewAfter")) ?? expires - RenewLead;
        if (renew > expires) renew = expires;
        // The model proxy the site names, only on the linked site itself and over https; otherwise the site's own proxy path.
        // The token never goes to another host.
        Uri? gateway = null;
        if (Str(m, "gateway") is { } g && Uri.TryCreate(g, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps
            && u.UserInfo.Length == 0 && string.Equals(u.Authority, link.Root.Authority, StringComparison.OrdinalIgnoreCase))
            gateway = new Uri(u.GetLeftPart(UriPartial.Path));
        return new Grant(token!, expires, renew, gateway, Name(m, "org"), Name(m, "workgroup"), Name(m, "person"));
    }

    private static string? Name(JsonObject m, string part)
    {
        var text = YawbleCloudText.Plain((m[part] as JsonObject) is { } o ? Str(o, "name") : null);
        return text is null ? null : text.Length > MaxName ? text[..MaxName] : text;
    }

    private static DateTimeOffset? Time(string? text) =>
        DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? t : null;

    private static string? Str(JsonObject? o, string name) =>
        o?[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            DropLocked();
        }
    }
}
