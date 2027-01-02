using Yawble.Core.Bus;
using Yawble.Core.Sandboxing;
using Yawble.Core.Policy;

namespace Yawble.Core.Launch;

// The seams to the credentials, gateway, bridge and transcripts (Credentials/, Gateway/, bridge/, Transcripts/). Each is small on purpose: the launcher
// needs a port and a run token before it compiles, a verdict after the run, and a credential mode before it starts.
// The real implementations are in GatewayWiring.cs (wired in LaunchWiring.cs); the launcher tests also run with fakes
// (core/tests/.../Launch/LaunchFakes.cs).

/// <summary>
/// Who a run is, for the gateway: the bus identity that the run token stands for. RunNumber keys the run in
/// the gateway's token registry, the gateway log and the transcripts: the bus run id, or for a run with no bus run
/// (an interactive session) a negative number unique to this core.
/// </summary>
public sealed record RunIdentity(
    string RunKey,
    long RunNumber,
    long? BusRunId,
    string Team,
    string Member,
    AgentCli Cli,
    CredentialMode Credential,
    IReadOnlyList<string> AllowHosts,
    TimeSpan TokenLifetime,
    RunContext? Bus,
    Gateway.IBusEndpoint? Tools = null);

/// <summary>Starts the per-run gateway on 127.0.0.1 (IPv4 only) before the request is compiled.</summary>
public interface IRunGatewayFactory
{
    /// <summary>
    /// Binds the run's gateway. Every bridge tool call the gateway relays to the bus must call
    /// <see cref="RunActivity.Touch"/>, and every model call <see cref="RunActivity.ModelRequest"/>: a tool call and a
    /// complete answer are what restart the idle watchdog (progress).
    /// </summary>
    Task<IRunGateway> StartAsync(RunIdentity run, RunActivity activity, CancellationToken ct);
}

public interface IRunGateway : IAsyncDisposable
{
    int Port { get; }

    /// <summary>
    /// The run token the gateway issued for this run: random, bound to the run, revoked when the gateway is disposed.
    /// It is also every placeholder credential in the sandbox and the bridge's bus identity.
    /// </summary>
    string RunToken { get; }

    /// <summary>The compiled plan: CONNECT allowlist and vhosts (with the credential to swap in). Before launch.</summary>
    void Configure(GatewayPlan plan);

    /// <summary>
    /// What the gateway saw, read after the sandbox exited. A credential the upstream rejected is reported from
    /// here and never from the CLI's exit code: grok -p exits 0 on a revoked credential (on Linux).
    /// </summary>
    GatewayVerdict Verdict();

    /// <summary>
    /// What the run is given to trust this computer's Read the web CA when its team has Read the web on and the gateway
    /// reads https for it (public certificates only); null otherwise, and the run gets none of it.
    /// </summary>
    ReadWebTrust? ReadWeb => null;

    /// <summary>
    /// The model this run's first Grok model request used, as the provider reported it, else as the request named it;
    /// null when none went through (or the run is not Grok's).
    /// </summary>
    string? ModelUsed => null;
}

/// <summary>
/// CredentialRejected: the upstream refused the swapped-in credential, or the gateway had none to swap in (no Grok
/// session the keeper could refresh). Reason is the gateway's own wording for the card, when it has one.
/// </summary>
public sealed record GatewayVerdict(bool CredentialRejected, int DeniedConnects, IReadOnlyList<string> DeniedHosts, string? Reason = null)
{
    /// <summary>The model API limited the run (429) and no later request on it went through: when it said to come back.</summary>
    public DateTimeOffset? RateLimitedUntil { get; init; }

    /// <summary>The provider stated <see cref="RateLimitedUntil"/> (false: it is the first unknown-reset wait).</summary>
    public bool RateLimitKnown { get; init; } = true;

    /// <summary>The limit's kind (<see cref="UsageLimitKinds"/>), when one limited the run.</summary>
    public string? RateLimitKind { get; init; }

    /// <summary>A limit with no time to wait for (Yawble Cloud's monthly usage limit): held until a person acts or the cloud accepts calls.</summary>
    public bool UsageUntimed { get; init; }

    /// <summary>
    /// The hosts off the allowlist the run was refused many times and until shortly before now
    /// (<see cref="Gateway.RefusedHostTally"/>).
    /// </summary>
    public IReadOnlyList<Gateway.RefusedHost> RefusedOften { get; init; } = [];

    public static GatewayVerdict Clean { get; } = new(false, 0, []);

    /// <summary>The card reason for a rejected credential.</summary>
    public const string CredentialReason = "credential expired or revoked";
}

/// <summary>Which credential each CLI uses on this machine (the person's choice in Settings → Agents).</summary>
public interface ICredentialModes
{
    /// <summary>Null when the person has not set one up: the run fails at once with a reason the card shows.</summary>
    CredentialMode? ModeFor(AgentCli cli);

    /// <summary>
    /// Why a run of this CLI cannot start on this computer now (its model credential is missing or cannot be used), or null.
    /// Asked before every run that may call the model (not the guardrail check's probe).
    /// </summary>
    string? NotReady(AgentCli cli) => null;
}

/// <summary>
/// The idle clock. Restarted by every bridge tool call and every complete answer from the model; read by the watchdog.
/// Held while the run waits in the heavy-work lease's queue (the watchdog then sees no idle time); resumed with a full
/// window when the wait ends. It keeps what was last seen for the reason of an idle end (<see cref="Seen"/>).
/// It also keeps the run's quiet stretches for the board's time accounting: each gap between two signs of
/// activity (a bus call, or a model request going out or streaming back: <see cref="Saw"/>) of at least <see cref="Bus.RunActivitySpans.StallAfter"/> (Stalled, from the last sign of activity), and each
/// hold (Waiting for a slot). Those are clock times, for people to read; the idle time is measured in elapsed time, so
/// setting the computer's clock does not touch it.
/// </summary>
public sealed class RunActivity(TimeProvider clock) : Bus.IRunIdleClock
{
    /// <summary>One thing seen: its place in the order (not the wall time, which can be set), its words and when.</summary>
    private readonly record struct Mark(long Order, string What, DateTimeOffset At);

    private long _order;
    private Mark _progress = new(0, "the run's start", clock.GetUtcNow()); // what last restarted the idle time
    private Mark _failed; // the last model call that failed; Order 0: none
    private readonly Dictionary<long, Mark> _open = []; // model calls without an answer yet

    /// <summary>The clock's timestamp at the last restart of the idle time: what it is measured from.</summary>
    private long _lastCall = clock.GetTimestamp();

    /// <summary>The last sign of any activity, model requests included: what Stalled is measured from.</summary>
    private long _signTicks = clock.GetUtcNow().UtcTicks;
    private volatile bool _held;
    private readonly object _lock = new();
    private readonly List<Bus.ActivitySpan> _stalls = [], _holds = [];
    private DateTimeOffset _heldSince;

    /// <summary>The time that has passed since the idle time last restarted; none while the run is held.</summary>
    public TimeSpan Idle => _held ? TimeSpan.Zero : clock.GetElapsedTime(Interlocked.Read(ref _lastCall));

    public bool Held => _held;

    /// <summary>The clock the idle time is measured with.</summary>
    public TimeProvider Clock => clock;

    /// <summary>The run's CLI is about to start: a full idle window from now.</summary>
    public void Started() => Restart("the run's start");

    /// <summary>A team tool call: the idle time restarts.</summary>
    public void Touch() => Restart("a team tool call");

    private void Restart(string what)
    {
        lock (_lock)
        {
            var now = clock.GetUtcNow();
            NoteGap(now);
            Interlocked.Exchange(ref _lastCall, clock.GetTimestamp());
            _signTicks = now.UtcTicks;
            _progress = new(++_order, what, now);
        }
    }

    /// <summary>
    /// A model call came in. What it returns is told once how it ended: null for a complete answer, which restarts the
    /// idle time, else why there is none, which only goes into <see cref="Seen"/>. Neither touches the time accounting
    /// (<see cref="Saw"/>).
    /// </summary>
    public Action<string?> ModelRequest()
    {
        long call;
        lock (_lock)
        {
            call = ++_order;
            _open[call] = new(call, "a model request still without an answer", clock.GetUtcNow());
        }
        return why =>
        {
            lock (_lock)
            {
                if (!_open.Remove(call)) return;
                var now = clock.GetUtcNow();
                if (why is not null)
                {
                    _failed = new(++_order, $"a model request that failed ({why})", now);
                    return;
                }
                Interlocked.Exchange(ref _lastCall, clock.GetTimestamp());
                _progress = new(++_order, "an answer from the model", now);
            }
        };
    }

    /// <summary>
    /// "last seen: &lt;what&gt; at &lt;time&gt; UTC", the latest of the run's start, a team tool call, the end of the wait for
    /// the heavy-work lease, an answer, a failed model request and one still open; when that is not what last restarted
    /// the idle time, "; last progress: ..." names what did.
    /// </summary>
    public string Seen()
    {
        lock (_lock)
        {
            var latest = _open.Values.Append(_failed).Append(_progress).MaxBy(m => m.Order);
            var words = "last seen: " + Words(latest);
            return latest.Order == _progress.Order ? words : $"{words}; last progress: {Words(_progress)}";
        }

        static string Words(Mark m) => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{m.What} at {m.At.UtcDateTime:yyyy-MM-dd HH:mm} UTC");
    }

    /// <summary>
    /// The agent is working without calling the bus: a model request went out or its answer is streaming back. It
    /// counts against Stalled in the time accounting and nothing else: the idle watchdog restarts on a complete answer
    /// (<see cref="ModelRequest"/>), not on this.
    /// </summary>
    public void Saw()
    {
        lock (_lock)
        {
            var now = clock.GetUtcNow();
            NoteGap(now);
            _signTicks = now.UtcTicks;
        }
    }

    public void Hold()
    {
        lock (_lock)
        {
            if (_held) return;
            var now = clock.GetUtcNow();
            NoteGap(now);
            _heldSince = now;
            _held = true;
        }
    }

    public void Resume()
    {
        lock (_lock)
        {
            var now = clock.GetUtcNow();
            if (_held) _holds.Add(new(_heldSince, now));
            else NoteGap(now);
            Interlocked.Exchange(ref _lastCall, clock.GetTimestamp());
            _signTicks = now.UtcTicks;
            _progress = new(++_order, "the end of the wait for the heavy-work lease", now);
            _held = false;
        }
    }

    public Bus.RunActivitySpans Spans(DateTimeOffset now)
    {
        lock (_lock)
        {
            var stalls = new List<Bus.ActivitySpan>(_stalls);
            var holds = new List<Bus.ActivitySpan>(_holds);
            var last = new DateTimeOffset(_signTicks, TimeSpan.Zero);
            if (_held) holds.Add(new(_heldSince, now));
            else if (now - last >= Bus.RunActivitySpans.StallAfter) stalls.Add(new(last, now));
            return new(stalls, holds);
        }
    }

    /// <summary>Called under the lock: the quiet time since the last sign of activity, when it is long enough, is a stall.</summary>
    private void NoteGap(DateTimeOffset now)
    {
        if (_held) return;
        var last = new DateTimeOffset(_signTicks, TimeSpan.Zero);
        if (now - last >= Bus.RunActivitySpans.StallAfter) _stalls.Add(new(last, now));
    }
}

/// <summary>Where a run's terminal output goes (the replay buffer).</summary>
public interface IRunOutput
{
    void Write(ReadOnlySpan<byte> data);
}
