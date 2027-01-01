using System.Globalization;
using Yawble.Core.Integrations;

namespace Yawble.Core.Gateway;

/// <summary>
/// A host one run was refused <see cref="RefusedHostTally.Many"/> times or more, the last time no longer than
/// <see cref="RefusedHostTally.Recent"/> ago, as the run's end reason names it.
/// </summary>
/// <param name="AllowedSince">It has been allowed since the run started (from the next run on).</param>
public sealed record RefusedHost(string Host, int Count, bool AllowedSince);

/// <summary>
/// How often one run was refused each host because it is not on the run's allowlist (any port; CONNECT, plain http and
/// Read the web). A program retrying one can keep a run busy until the idle limit ends it, and its tool may swallow the
/// 403's words, so a host refused <see cref="Many"/> times is told to the agent in its next bus tool answer
/// (<see cref="TakeNotice"/>). An idle end's reason names it (<see cref="Reason"/>) only when it was still being refused
/// close to the end: a run that went on after the refusals stopped did not end on them. The run's gateway counts; its bus
/// server and verdict read. Safe to use from parallel requests.
/// </summary>
/// <param name="member">The run's member, "Team/Name".</param>
/// <param name="asks">Where the host's network ask stands (read when it is said, not when it was refused).</param>
/// <param name="clock">Times the refusals as elapsed time, so a change of the computer's clock does not matter.</param>
public sealed class RefusedHostTally(string member, Func<IHostRefusals?> asks, TimeProvider clock)
{
    /// <summary>Refusals of one host from which the agent is told, and an idle end names it.</summary>
    public const int Many = 10;

    /// <summary>How long after its last refusal a host is still named in an end reason.</summary>
    public static readonly TimeSpan Recent = TimeSpan.FromMinutes(5);

    /// <summary>The most hosts one notice names; the rest come with the next answers.</summary>
    public const int MaxHostsPerNotice = 5;

    /// <summary>The most hosts an end reason names before "and N more".</summary>
    public const int MaxHostsPerReason = 3;

    private sealed class Entry
    {
        public int Count;
        /// <summary>The clock's timestamp at the last refusal.</summary>
        public long Last;
        public bool ReadOnly;
        // Under _telling only: what the agent was already told of this host.
        public bool Told, ToldAllowed;
    }

    private readonly Lock _lock = new();
    private readonly Lock _telling = new();
    private readonly Dictionary<string, Entry> _hosts = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>One refusal of a host (no port).</summary>
    /// <param name="readOnly">Read the web reads the host (GET and HEAD); another request to it was refused.</param>
    public void Count(string host, bool readOnly = false)
    {
        // No name in DNS is longer: such text is not a website to name.
        if (host.Length is 0 or > 253) return;
        lock (_lock)
        {
            if (!_hosts.TryGetValue(host, out var entry)) _hosts[host] = entry = new Entry();
            entry.Count++;
            entry.Last = clock.GetTimestamp();
            entry.ReadOnly |= readOnly;
        }
    }

    /// <summary>The hosts refused <see cref="Many"/> times or more, most refused first, with their counts now.</summary>
    private List<(string Host, int Count, bool ReadOnly, Entry Entry)> ManyNow()
    {
        lock (_lock)
            return [.. _hosts.Where(h => h.Value.Count >= Many).OrderByDescending(h => h.Value.Count).ThenBy(h => h.Key, StringComparer.Ordinal)
                .Select(h => (h.Key, h.Value.Count, h.Value.ReadOnly, h.Value))];
    }

    private TimeSpan SinceLast(Entry entry)
    {
        lock (_lock)
            return clock.GetElapsedTime(entry.Last);
    }

    private HostAskOutcome State(string host)
    {
        try
        {
            return asks()?.State(member, host) ?? HostAskOutcome.None;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // The ask store failing must not fail the tool call or the run's end.
            return HostAskOutcome.None;
        }
    }

    /// <summary>The hosts an end reason names, asked at the run's end: refused often, and still <see cref="Recent"/>ly.</summary>
    public IReadOnlyList<RefusedHost> Refused() =>
        [.. ManyNow().Where(h => SinceLast(h.Entry) <= Recent).Select(h => new RefusedHost(h.Host, h.Count, State(h.Host) == HostAskOutcome.AllowedNextRun))];

    /// <summary>
    /// What the agent is told now, or null: each host that reached <see cref="Many"/> once, and once more if it has been
    /// allowed meanwhile. Taking it marks it said.
    /// </summary>
    public string? TakeNotice()
    {
        lock (_telling)
        {
            var lines = new List<string>();
            foreach (var (host, count, readOnly, entry) in ManyNow())
            {
                if (lines.Count == MaxHostsPerNotice) break;
                if (entry.ToldAllowed) continue;
                var state = State(host);
                var allowed = state == HostAskOutcome.AllowedNextRun;
                if (entry.Told && !allowed) continue;
                entry.Told = true;
                entry.ToldAllowed = allowed;
                lines.Add(NoticeLine(host, count, readOnly, state));
            }
            return lines.Count == 0 ? null : "[refused website] " + string.Join("\n", lines);
        }
    }

    /// <summary>One host's sentences, by what became of its network ask.</summary>
    public static string NoticeLine(string host, int count, bool readOnly, HostAskOutcome state)
    {
        var head = readOnly
            ? $"{host}: {Times(count)} refused in this run (it may only be read, with GET and HEAD)."
            : $"{host}: refused {Times(count)} in this run.";
        const string Stop = "Stop the command that keeps asking for it";
        var rest = state switch
        {
            HostAskOutcome.AllowedNextRun =>
                $"It is allowed now, but only from your next run: it stays refused in this one. {Stop} and hand back blocked on {host}, so the work is retried in a new run.",
            HostAskOutcome.Asked or HostAskOutcome.Pending =>
                $"It is not allowed for this agent. The person is asked to allow it (Needs you); an allow counts only from your next run. {Stop} and go on without the site, " +
                "or say what you need it for with request_host and hand back blocked on it.",
            HostAskOutcome.Denied =>
                $"It is not allowed for this agent: the person denied it in the last 24 hours. {Stop} and go on without the site, or hand back blocked on {host}. Do not try another site.",
            _ when NetworkAskFilter.Problem(host) is not null =>
                $"It is not allowed for this agent, and the person is never asked about it. {Stop} and go on without it; do not try to reach it another way.",
            _ => $"It is not allowed for this agent. {Stop} and go on without the site, or ask for it with request_host.",
        };
        return head + " " + rest;
    }

    /// <summary>What an end reason adds for the hosts refused many times (most refused first); empty for none.</summary>
    public static string Reason(IReadOnlyList<RefusedHost> hosts)
    {
        if (hosts.Count == 0) return "";
        // One allowed meanwhile is allowed for the agent now: only "for this run" stays true of it.
        var since = hosts.Any(h => h.AllowedSince);
        if (hosts.Count == 1)
            return $"; possible cause: {hosts[0].Host} {(since ? "was not allowed for this run" : "is not allowed for this agent")} and was refused {Times(hosts[0].Count)}";
        var names = hosts.Take(MaxHostsPerReason).Select(h => $"{h.Host} (refused {Times(h.Count)})").ToList();
        if (hosts.Count > MaxHostsPerReason) names.Add($"{(hosts.Count - MaxHostsPerReason).ToString(CultureInfo.InvariantCulture)} more");
        return $"; possible cause: {string.Join(", ", names.Take(names.Count - 1))} and {names[^1]} {(since ? "were not allowed for this run" : "are not allowed for this agent")}";
    }

    private static string Times(int count) => count.ToString(CultureInfo.InvariantCulture) + " times";
}
