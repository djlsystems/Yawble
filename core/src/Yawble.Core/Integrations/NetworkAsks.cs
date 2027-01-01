using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Yawble.Core.Bus;
using Yawble.Core.Gateway;
using Yawble.Core.Ipc;
using Yawble.Core.Policy;
using Yawble.Core.Storage;
using static Yawble.Core.Integrations.PersonAsks;

namespace Yawble.Core.Integrations;

/// <summary>A host an agent was refused (or asked for), waiting for the person or decided (network_asks, 0039).</summary>
/// <param name="Member">"Team/Name".</param>
/// <param name="Scope">How it was allowed: agent, team or everywhere; null while pending, when denied or closed.</param>
/// <param name="State">pending, allowed, denied, or closed (the member was removed from the team while it waited).</param>
/// <param name="MemberId">The asking member's id (0041); null for an ask from before it whose member is gone.</param>
public sealed record NetworkAskRow(long Id, string At, long TeamId, string Team, string Member, string Host, string? Reason, string? Method,
    string? PathSample, int Count, string LastSeen, long? Deliverable, long? CausationSeq, string State, string? Scope, string? DecidedBy,
    string? DecidedVia, string? DecidedAt, string? Note, long? MemberId = null, string? AskGroup = null)
{
    public string MemberName => Member[(Member.IndexOf('/') + 1)..];

    /// <summary>The card the ask came from (its group "c:&lt;card id&gt;", 0080); null when not known.</summary>
    public long? Card => AskGroup is { } g && g.StartsWith("c:", StringComparison.Ordinal)
        && long.TryParse(g.AsSpan(2), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var card) ? card : null;

    /// <summary>The refusal was a plain-http request (not CONNECT, not request_host): only https is forwarded, even once the host is allowed.</summary>
    public bool PlainHttp => Method is { Length: > 0 } m && !string.Equals(m, "CONNECT", StringComparison.OrdinalIgnoreCase);
}

/// <summary>The person's four answers to a network ask (network.answer's choice).</summary>
public static class NetworkAskChoices
{
    public const string Agent = "agent", Team = "team", Everywhere = "everywhere", Deny = "deny";

    public static readonly IReadOnlyList<string> All = [Agent, Team, Everywhere, Deny];
}

/// <summary>Which refused hosts the person is asked about: host names only, never an address or a host no policy may list.</summary>
public static class NetworkAskFilter
{
    /// <summary>The app's own registrable domains: never asked about (the Cloud Link's site and anything under it).</summary>
    public static readonly IReadOnlyList<string> AppDomains = ["yawble.ai", FloorRules.ReservedSuffix];

    /// <summary>Names that only mean something on a private network (mDNS, home routers, intranets).</summary>
    private static readonly string[] PrivateSuffixes = ["local", "lan", "home.arpa", "internal", "intranet", "corp", "home", "localdomain"];

    public static string Normalize(string host) => host.Trim().TrimEnd('.').ToLowerInvariant();

    /// <summary>Why the person is not asked about this host (it stays a plain refusal), or null when they are.</summary>
    public static string? Problem(string host)
    {
        var h = Normalize(host);
        if (h.Length == 0) return "no host was given";
        // The gateway compares the name as sent, so a trailing dot would be allowed under one name and refused under another.
        if (host.Trim().EndsWith('.')) return $"'{host.Trim()}' ends in a dot: give the name without it ({h})";
        if (IPAddress.TryParse(h.Trim('[', ']'), out _)) return $"'{h}' is an IP address: the policy is host-name based, and addresses are never asked about";
        if (h.Contains(':') || h.Contains('/') || h.Contains('@')) return $"'{h}' is not a host name: give the name alone (api.nuget.org), without a scheme, port or path";
        // Only plain ASCII names (letters, digits, hyphens, dots) are asked about: a name in another script, or its xn--
        // form, can look like a well-known host (pypí.org) while it resolves somewhere else.
        if (h.Any(ch => !(ch is >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '.')))
            return $"'{h}' has characters other than letters, digits, hyphens and dots; such names are never asked about";
        if (h.Split('.').Any(label => label.StartsWith("xn--", StringComparison.Ordinal)))
            return $"'{h}' is an internationalized (xn--) name; such names are never asked about";
        if (h == "localhost" || h.EndsWith(".localhost", StringComparison.Ordinal)) return $"'{h}' is this computer (loopback) and is never reachable";
        if (!h.Contains('.') || PrivateSuffixes.Any(s => h.EndsWith("." + s, StringComparison.Ordinal)))
            return $"'{h}' is a private-network name and is never reachable";
        if (AppDomains.Any(d => h == d || h.EndsWith("." + d, StringComparison.Ordinal))) return $"'{h}' is one of the app's own hosts and is never reachable by an agent";
        if (Vhosts.IsNeverConnect(h)) return $"'{h}' is a model vendor's API or sign-in host; no one can allow it (a floor rule)";
        return FloorRules.HostProblem(h);
    }

    /// <summary>The most hosts one request_host call, or one card, may name.</summary>
    public const int MaxHostsPerRequest = 100;

    /// <summary>A list of hosts as given (request_host's hosts, a card's hosts): each one normalised, or refused with its reason.</summary>
    /// <param name="Hosts">The hosts to ask about, normalised (lower case, no trailing dot, a URL read as its host), each once, in the order given.</param>
    /// <param name="Refused">Each entry that is no host the person may be asked about, as given, with why.</param>
    public sealed record HostList(IReadOnlyList<string> Hosts, IReadOnlyList<(string Given, string Problem)> Refused);

    private static readonly char[] ListSeparators = [',', ';', ' ', '\t', '\r', '\n'];

    /// <summary>
    /// Reads a list of hosts: each text may hold several, separated by commas, semicolons or white space; an empty entry
    /// is skipped. A URL is read as its host (https://api.nuget.org/v3/index.json is api.nuget.org); case and a trailing
    /// dot are normalised; a repeat counts once. Anything else <see cref="Problem"/> refuses (a port, a path without a
    /// scheme, an address, a private name) is refused with its reason. Throws when no host is given, or more than
    /// <see cref="MaxHostsPerRequest"/>: then nothing is asked.
    /// </summary>
    public static HostList ParseHosts(IEnumerable<string?> given)
    {
        var entries = given.SelectMany(g => (g ?? "").Split(ListSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).ToList();
        if (entries.Count == 0) throw new ArgumentException("no host was given: name each host the work needs, e.g. api.nuget.org");
        if (entries.Count > MaxHostsPerRequest)
            throw new ArgumentException($"{entries.Count} hosts were given; the limit is {MaxHostsPerRequest} hosts per request, a size limit that does not wait out. Nothing was asked: name only the hosts the work needs");
        var hosts = new List<string>();
        var refused = new List<(string, string)>();
        foreach (var entry in entries)
        {
            var h = Normalize(AsHost(entry));
            if (Problem(h) is { } problem)
            {
                refused.Add((entry, problem));
                continue;
            }
            if (!hosts.Contains(h, StringComparer.Ordinal)) hosts.Add(h);
        }
        return new HostList(hosts, refused);
    }

    /// <summary>A URL as its host (https://api.nuget.org/v3/index.json → api.nuget.org); anything else as given.</summary>
    public static string AsHost(string given) =>
        given.Contains("://", StringComparison.Ordinal) && Uri.TryCreate(given.Trim(), UriKind.Absolute, out var uri) && uri.Host.Length > 0 ? uri.Host : given;

    /// <summary>What a well-known package registry is for, shown with the ask; null for any other host.</summary>
    public static string? Hint(string host) => Normalize(host) switch
    {
        "api.nuget.org" => "NuGet: .NET packages (dotnet restore, dotnet test)",
        "registry.npmjs.org" => "npm: Node.js packages (npm install, npm ci)",
        "pypi.org" or "files.pythonhosted.org" => "pip: Python packages (pip install)",
        _ => null,
    };
}

/// <summary>
/// The policy changes a network ask makes, through the policy store (its checks): an exact host, or the domain allow
/// the person chose ("*.digicert.com", only ever <see cref="NetworkAskService.DomainPattern"/>).
/// </summary>
public interface INetworkPolicy
{
    /// <summary>Whether the host is on the member's effective allowlist for its next run.</summary>
    bool AllowedFor(long memberId, string host);

    /// <summary>Adds the host to the member's loosen block.</summary>
    Task AllowForMemberAsync(long memberId, string host, CancellationToken ct);

    /// <summary>Adds the host to the team's network allow list (team_network_allows), in one write: every member's run has it, later hires too.</summary>
    Task AllowForTeamAsync(long teamId, string host, CancellationToken ct);

    /// <summary>Adds the host to the global network.allowHosts.</summary>
    Task AllowEverywhereAsync(string host, CancellationToken ct);
}

/// <summary>Tells a member something as the person (the bus's PersonTellAsync): joins the deliverable of <paramref name="causation"/> when given.</summary>
public delegate Task NetworkAskTell(string team, string member, string text, long? causation, CancellationToken ct);

/// <summary>The same tell with fields added to the instruction's payload (the bus's PersonTellAsync extra): a retry's marker.</summary>
public delegate Task NetworkAskRetryTell(string team, string member, string text, long? causation, JsonObject extra, CancellationToken ct);

/// <summary>
/// Network asks: a run's gateway refusing a host that is not on the agent's allowlist, or the agent's request_host tool,
/// raises one pending ask per (team, member, host); repeats only count up. The person answers in Needs you: allow it for
/// this agent (its loosen block), for the team (the team's network allow list, which later hires get too), everywhere (the
/// global allowlist), or deny it (not asked again for that member, by its id, for 24 hours). An allow is for the host, or
/// (when <see cref="DomainPattern"/> offers one) for "*.&lt;registrable domain&gt;", which closes every waiting ask it covers
/// at that scope. One member's waiting asks from one card or deliverable (their ask_group, 0080: request_host with several
/// hosts, the refusals of the run going, the hosts named on the card) are one item in Needs you, whatever their domains;
/// an ask with no group is one item with the member's other ungrouped asks of its registrable domain. An item is answered
/// together (<see cref="AnswerGroupAsync"/>); the per-member cap counts each group once and each host without one, and a group holds at most 100 hosts. The policy store makes every
/// change; nothing is allowed without the person's answer. After an allow each member it reached is told to retry, in its
/// open work (a run going, or a card not in Done in a deliverable not ended); with none, its team's Manager is, in a new
/// deliverable marked as the retry of the blocked card (<see cref="RetryOfCards"/>). After a deny the agent is told. A member removed from the team has its waiting asks closed (BusStore.DeleteMember). Each ask
/// and its answer is in the Approvals log (Logs/LogSources.cs).
/// </summary>
public sealed class NetworkAskService(string connectionString, INetworkPolicy policy, NetworkAskTell tell, TimeProvider? clock = null) : IHostRefusals
{
    /// <summary>
    /// The person puts a host on a team's list directly, not answering an ask (policy.addTeamHost, yawble-companion's
    /// team_network_allow): checked against every member's run, as "Allow for this team" is.
    /// </summary>
    public Task AllowForTeamAsync(long teamId, string host, CancellationToken ct) => policy.AllowForTeamAsync(teamId, host, ct);

    /// <summary>How long a denied host is not asked again for the same member.</summary>
    public static readonly TimeSpan DenyQuiet = TimeSpan.FromHours(24);

    /// <summary>Pushed when an ask is raised or answered: Needs you refreshes.</summary>
    public const string ChangedEvent = "network.asksChanged";

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    // The part every ask for the person shares: the database, who may answer, the answer's claim, the tell.
    private readonly PersonAsks _asks = new(connectionString, tell, clock ?? TimeProvider.System, "network request");
    /// <summary>How many different hosts may wait for the person per member at once.</summary>
    public const int MaxWaitingPerMember = 10;

    private readonly Lock _lock = new();

    /// <summary>
    /// Looks a name up (production: the system resolver). Called only when the person answers with an allow, once per
    /// answer: an allowed name that resolves only to loopback, private or link-local addresses would never be reachable
    /// (the gateway refuses those addresses), so that answer is refused and the ask stays for Deny. Never called for an
    /// agent's request, so an agent cannot make the app look up names it chooses. Null: no check.
    /// </summary>
    public Func<string, CancellationToken, Task<System.Net.IPAddress[]>>? Resolve { get; set; }

    /// <summary>How long the answer's lookup may take before the allow goes ahead without it.</summary>
    public static readonly TimeSpan ResolveLimit = TimeSpan.FromSeconds(5);

    public Action? Changed { get; set; }

    /// <summary>
    /// Called when a waiting ask's count went up and nothing else of it changed (the gateway refused the same host
    /// again). It answers at once. Kept apart from <see cref="Changed"/>, which an agent that retries in a loop would
    /// call on every refusal: the core turns this one into its "something changed" event, a burst of refusals into one.
    /// </summary>
    public Action? Repeated { get; set; }

    public static bool Handles(string method) => method.StartsWith("network.", StringComparison.Ordinal);

    private sealed record Who(long MemberId, long TeamId, string Team, string Name)
    {
        public string Qualified => $"{Team}/{Name}";
    }

    /// <summary>What raising an ask came to. <paramref name="Problem"/>: why it was not asked (filtered).</summary>
    public sealed record Raised(HostAskOutcome Outcome, long? Id, string Host, string? Problem = null, DateTimeOffset? QuietUntil = null);

    // ------------------------------------------------------------------ raising

    /// <summary>The gateway refused a host not on the allowlist (CONNECT, or plain http).</summary>
    public HostAskOutcome Refused(string member, string host, string method, string? path)
    {
        var slash = member.IndexOf('/');
        if (slash <= 0 || Find(member[..slash], member[(slash + 1)..]) is not { } who) return HostAskOutcome.None;
        // Refusals of the member's run going are one item with its card's (or deliverable's) other asks.
        var group = RunningRun(who.MemberId) is { } running ? GroupOf(who, running.Deliverable, running.Causation) : null;
        return Raise(who, host, null, method, Sample(path), null, null, group).Outcome;
    }

    /// <summary>Where the member's ask of a host stands now, raising and counting nothing.</summary>
    public HostAskOutcome State(string member, string host)
    {
        var slash = member.IndexOf('/');
        if (slash <= 0 || NetworkAskFilter.Problem(host) is not null || Find(member[..slash], member[(slash + 1)..]) is not { } who) return HostAskOutcome.None;
        var h = NetworkAskFilter.Normalize(host);
        if (policy.AllowedFor(who.MemberId, h)) return HostAskOutcome.AllowedNextRun;
        using var c = _asks.Open();
        if (c.Scalar("SELECT count(*) FROM network_asks WHERE team_id = $t AND member = $m AND state = 'pending' AND host = $h;",
                ("$t", who.TeamId), ("$m", who.Qualified), ("$h", h)) is not 0L) return HostAskOutcome.Pending;
        return QuietUntil(c.Scalar("SELECT decided_at FROM network_asks WHERE member_id = $id AND host = $h AND state = 'denied' ORDER BY decided_at DESC LIMIT 1;",
            ("$id", who.MemberId), ("$h", h)), _clock.GetUtcNow(), DenyQuiet) is null ? HostAskOutcome.None : HostAskOutcome.Denied;
    }

    /// <summary>
    /// What an ask is grouped by in Needs you (network_asks.ask_group, 0080): the card of the instruction that started the
    /// run (its payload's card, the Manager's tell with card), else the member's open card in the deliverable
    /// ("c:&lt;card id&gt;"), else the deliverable ("d:&lt;deliverable&gt;"). Two cards are never one group.
    /// </summary>
    private string GroupOf(Who who, long deliverable, long? causation) =>
        ((causation is { } seq ? CardOfInstruction(seq, deliverable) : null) ?? OpenCardIn(who, deliverable)) is { } card
            ? "c:" + card.ToString(System.Globalization.CultureInfo.InvariantCulture)
            : "d:" + deliverable.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>The card an instruction of the deliverable was sent for (its payload's "card"); null for none.</summary>
    private long? CardOfInstruction(long seq, long deliverable)
    {
        if (_asks.Scalar("SELECT payload FROM messages WHERE seq = $s AND correlation_id = $d;", ("$s", seq), ("$d", deliverable)) is not string payload) return null;
        try
        {
            return JsonNode.Parse(payload) is JsonObject o && o["card"] is JsonValue v && v.TryGetValue<long>(out var card) ? card : null;
        }
        catch (System.Text.Json.JsonException) { return null; }
    }

    /// <summary>The member's run going (its deliverable and the message that started it); null when none is.</summary>
    private (long Deliverable, long? Causation)? RunningRun(long memberId)
    {
        using var c = _asks.Open();
        using var cmd = c.Command("SELECT correlation_id, causation_seq FROM runs WHERE member_id = $id AND state = 'running' ORDER BY id DESC LIMIT 1;", ("$id", memberId));
        using var r = cmd.ExecuteReader();
        return r.Read() ? (r.GetInt64(0), r.LongOrNull(1)) : null;
    }

    /// <summary>The request_host tool: the same ask, with the agent's reason and its deliverable. A host may hold several (comma or space separated).</summary>
    public string RequestFromAgent(Bus.MemberRef member, string host, string reason, long deliverable, long causation) =>
        host.Trim().IndexOfAny([',', ';', ' ', '\t', '\r', '\n']) < 0
            ? RequestOne(member, host, reason, deliverable, causation)
            : RequestFromAgent(member, [host], reason, deliverable, causation);

    /// <summary>
    /// request_host with several hosts (hosts, or a host listing several): each is checked as one host is
    /// (<see cref="NetworkAskFilter.ParseHosts"/>), and every host asked is in ONE Needs you entry (the card's or
    /// deliverable's group), answered with one click. A host already allowed or denied within 24 hours is not asked.
    /// </summary>
    public string RequestFromAgent(Bus.MemberRef member, IReadOnlyList<string?> hosts, string reason, long deliverable, long causation)
    {
        if (string.IsNullOrWhiteSpace(reason)) throw new ArgumentException("give a reason: one line on what you need the hosts for");
        var list = NetworkAskFilter.ParseHosts(hosts);
        if (list.Hosts.Count == 1 && list.Refused.Count == 0) return RequestOne(member, list.Hosts[0], reason, deliverable, causation);
        var who = new Who(member.Id, member.TeamId, member.Team, member.Name);
        var results = RaiseAll(who, list.Hosts, Clip(reason.Trim(), 500), deliverable, causation, GroupOf(who, deliverable, causation));
        return ManyText(results, list.Refused);
    }

    /// <summary>The outcome of each host of a list, in order.</summary>
    private List<Raised> RaiseAll(Who who, IReadOnlyList<string> hosts, string reason, long deliverable, long causation, string group) =>
        [.. hosts.Select(h => Raise(who, h, reason, null, null, deliverable, causation, group))];

    /// <summary>What request_host with several hosts says: each host's outcome, then what to do once.</summary>
    private static string ManyText(IReadOnlyList<Raised> results, IReadOnlyList<(string Given, string Problem)> refused)
    {
        var lines = new List<string>();
        var waiting = results.Where(r => r.Outcome is HostAskOutcome.Asked or HostAskOutcome.Pending).ToList();
        if (waiting.Count > 0)
            lines.Add($"asked: the person is asked to allow {JoinAnd(waiting.Select(r => r.Host).ToList())} in one Needs you entry " +
                      $"(network request{(waiting.Count == 1 ? "" : "s")} {JoinAnd(waiting.Select(r => r.Id!.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)).Distinct().ToList())}).");
        foreach (var r in results)
            switch (r.Outcome)
            {
                case HostAskOutcome.AllowedNextRun:
                    lines.Add(AllowedNextRunLine(r.Host));
                    break;
                case HostAskOutcome.Denied:
                    lines.Add($"{r.Host}: refused: the person denied it for you; it is not asked again before {r.QuietUntil?.UtcDateTime:yyyy-MM-dd HH:mm} UTC.");
                    break;
                case HostAskOutcome.None:
                    lines.Add($"{r.Host}: refused: {r.Problem}.");
                    break;
            }
        foreach (var (given, problem) in refused) lines.Add($"'{given}': refused: {problem}. The person is not asked about it.");
        if (waiting.Count > 0)
            lines.Add($"A host the person allows is reachable from your next run, not this one. Hand back now as blocked on {JoinAnd(waiting.Select(r => r.Host).ToList())} " +
                      "(say what they are for); when they are allowed you are told to retry in this card (the Manager is, once it is closed). " +
                      "Do not retry in a loop or try another site.");
        else
            lines.Add("Nothing new was asked. Do not try to reach a refused host another way.");
        return string.Join(Environment.NewLine, lines);
    }

    /// <summary>
    /// The hosts the Manager named on a card (board plan/edit hosts), asked for the member told the card, in ONE Needs you
    /// entry (the card's group): those already allowed for the member are not asked, nor those it was denied within 24
    /// hours. Returns a line for the Manager, or null when the card names no host or the member is not found.
    /// </summary>
    public string? AskForCard(string team, string member, long card, string title, IReadOnlyList<string> hosts, long deliverable, long causation)
    {
        if (hosts.Count == 0 || Find(team, member) is not { } who) return null;
        var list = NetworkAskFilter.ParseHosts(hosts.Take(NetworkAskFilter.MaxHostsPerRequest));
        var results = RaiseAll(who, list.Hosts, Clip($"named on card {card}: {title.Trim()}", 500), deliverable, causation,
            "c:" + card.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var parts = new List<string>();
        if (results.Where(r => r.Outcome is HostAskOutcome.Asked or HostAskOutcome.Pending).Select(r => r.Host).ToList() is { Count: > 0 } asked)
            parts.Add($"the person is asked to allow {JoinAnd(asked)} for {who.Name} in one Needs you entry");
        if (results.Where(r => r.Outcome == HostAskOutcome.AllowedNextRun).Select(r => r.Host).ToList() is { Count: > 0 } allowed)
            parts.Add($"already allowed: {JoinAnd(allowed)}");
        if (results.Where(r => r.Outcome == HostAskOutcome.Denied).Select(r => r.Host).ToList() is { Count: > 0 } denied)
            parts.Add($"denied for {who.Name} within 24 hours, not asked: {JoinAnd(denied)}");
        if (results.Where(r => r.Outcome == HostAskOutcome.None).Select(r => $"{r.Host} ({r.Problem})").Concat(list.Refused.Select(x => $"{x.Given} ({x.Problem})")).ToList() is { Count: > 0 } refused)
            parts.Add($"not asked: {string.Join("; ", refused)}");
        return $"Card {card}'s hosts: {string.Join("; ", parts)}.";
    }

    /// <summary>request_host with one host: the ask, and what the agent is told.</summary>
    private string RequestOne(Bus.MemberRef member, string host, string reason, long deliverable, long causation)
    {
        // A URL is read as its host (https://api.nuget.org/v3/index.json → api.nuget.org); anything else is checked as given.
        var h = NetworkAskFilter.Normalize(NetworkAskFilter.AsHost(host));
        if (string.IsNullOrWhiteSpace(reason)) throw new ArgumentException("give a reason: one line on what you need the host for");
        var who = new Who(member.Id, member.TeamId, member.Team, member.Name);
        var r = Raise(who, h, Clip(reason.Trim(), 500), null, null, deliverable, causation, GroupOf(who, deliverable, causation));
        return r.Outcome switch
        {
            HostAskOutcome.Asked or HostAskOutcome.Pending =>
                $"asked: the person is asked to allow {r.Host} (network request {r.Id}){(r.Outcome == HostAskOutcome.Pending ? "; it was already waiting, and your reason is added" : "")}. " +
                $"A host the person allows is reachable from your next run, not this one. Hand back now as blocked on {r.Host} (say what it is for); " +
                "when it is allowed you are told to retry in this card (the Manager is, once it is closed). Do not retry in a loop or try another site.",
            HostAskOutcome.Denied =>
                $"refused: the person denied {r.Host} for you; it is not asked again before {r.QuietUntil?.UtcDateTime:yyyy-MM-dd HH:mm} UTC. " +
                "Do not try another site: carry on without it, or hand back blocked on it.",
            HostAskOutcome.AllowedNextRun => AllowedNextRunText(r.Host),
            _ => $"refused: {r.Problem}. The person is not asked about it; do not try to reach it another way.",
        };
    }

    /// <summary>
    /// What a request_host for a host already allowed says: a 403 "host not on this agent's allowlist" in this run is
    /// retried in a new run; a 502 "name did not resolve" is not a refusal and is not asked about again.
    /// </summary>
    public static string AllowedNextRunText(string host) =>
        $"{host} is already allowed for you (from your next run at the latest); it is not asked again. " +
        $"If this run got 403 \"{Gateway.RunGateway.NotOnAllowlist}\" for {host}, hand back blocked on {host} so the work is retried in a new run. " +
        $"A 502 \"name did not resolve\" means {host} IS allowed and its name does not exist in DNS: do not ask for it again; report it to the Manager.";

    /// <summary>The line request_host with several hosts gives a host already allowed (<see cref="AllowedNextRunText"/>, short).</summary>
    public static string AllowedNextRunLine(string host) =>
        $"{host}: already allowed for you (from your next run at the latest); not asked again. If this run got 403 \"{Gateway.RunGateway.NotOnAllowlist}\" for it, " +
        "hand back blocked on it so the work is retried in a new run; a 502 \"name did not resolve\" means it IS allowed and its name does not exist in DNS: " +
        "do not ask again, report it to the Manager.";

    /// <param name="group">What the ask is grouped by in Needs you (<see cref="GroupOf"/>); null: an item alone (or by its domain).</param>
    private Raised Raise(Who who, string host, string? reason, string? method, string? sample, long? deliverable, long? causation, string? group = null)
    {
        var h = NetworkAskFilter.Normalize(host);
        if (NetworkAskFilter.Problem(host) is { } problem) return new Raised(HostAskOutcome.None, null, h, problem);
        long id, count;
        lock (_lock)
        {
            if (policy.AllowedFor(who.MemberId, h)) return new Raised(HostAskOutcome.AllowedNextRun, null, h);
            var now = _clock.GetUtcNow();
            using var c = _asks.Open();
            // At most MaxWaitingPerMember items wait for the person per member: past that a host that would start a new item
            // stays a plain refusal (a repeat of one already waiting still counts up), so one agent cannot fill Needs you. An
            // ask with no group is an item per host; a card's (or deliverable's) asks are one item, of at most MaxHostsPerRequest hosts.
            var alreadyWaiting = c.Scalar("SELECT count(*) FROM network_asks WHERE team_id = $t AND member = $m AND state = 'pending' AND host = $h;",
                ("$t", who.TeamId), ("$m", who.Qualified), ("$h", h)) is not 0L;
            if (!alreadyWaiting)
            {
                var inGroup = group is null ? 0L : (long)(c.Scalar("SELECT count(*) FROM network_asks WHERE team_id = $t AND member = $m AND state = 'pending' AND ask_group = $g;",
                    ("$t", who.TeamId), ("$m", who.Qualified), ("$g", group)) ?? 0L);
                if (inGroup == 0 && c.Scalar(
                        "SELECT count(DISTINCT COALESCE('g:' || ask_group, 'h:' || host)) FROM network_asks WHERE team_id = $t AND member = $m AND state = 'pending' AND host <> $h;",
                        ("$t", who.TeamId), ("$m", who.Qualified), ("$h", h)) is long waiting && waiting >= MaxWaitingPerMember)
                    return new Raised(HostAskOutcome.None, null, h,
                        $"the limit of {MaxWaitingPerMember} waiting network requests per member is reached: {MaxWaitingPerMember} of your requests already wait for the person; a place frees when the person answers one, so wait for their answers before asking for another host");
                if (inGroup >= NetworkAskFilter.MaxHostsPerRequest)
                    return new Raised(HostAskOutcome.None, null, h,
                        $"the limit of {NetworkAskFilter.MaxHostsPerRequest} hosts per request is reached: {NetworkAskFilter.MaxHostsPerRequest} hosts of this card already wait for the person; a place frees when the person answers, so wait for their answer before asking for another host");
            }
            // The 24-hour deny is the member's, by its id: a later hire with the same name is asked again.
            if (QuietUntil(c.Scalar("SELECT decided_at FROM network_asks WHERE member_id = $id AND host = $h AND state = 'denied' ORDER BY decided_at DESC LIMIT 1;",
                    ("$id", who.MemberId), ("$h", h)), now, DenyQuiet) is { } quietUntil)
                return new Raised(HostAskOutcome.Denied, null, h, null, quietUntil);
            // A plain-http refusal's method wins over CONNECT's or none, so the card can say only https is forwarded.
            using var cmd = c.Command(
                """
                INSERT INTO network_asks (at, team_id, member, member_id, host, reason, method, path_sample, count, last_seen, deliverable, causation_seq, ask_group)
                VALUES ($now, $t, $m, $mid, $h, $r, $method, $p, 1, $now, $w, $c, $g)
                ON CONFLICT (team_id, member, host) WHERE state = 'pending' DO UPDATE SET
                    count = count + 1, last_seen = excluded.last_seen,
                    member_id = COALESCE(member_id, excluded.member_id),
                    ask_group = COALESCE(ask_group, excluded.ask_group),
                    reason = COALESCE(excluded.reason, reason),
                    method = CASE WHEN excluded.method IS NOT NULL AND excluded.method <> 'CONNECT' AND (method IS NULL OR method = 'CONNECT')
                                  THEN excluded.method ELSE COALESCE(method, excluded.method) END,
                    path_sample = COALESCE(path_sample, excluded.path_sample),
                    deliverable = COALESCE(excluded.deliverable, deliverable), causation_seq = COALESCE(excluded.causation_seq, causation_seq)
                RETURNING id, count;
                """,
                ("$now", Stamp(now)), ("$t", who.TeamId), ("$m", who.Qualified), ("$mid", who.MemberId), ("$h", h), ("$r", reason), ("$method", method), ("$p", sample),
                ("$w", deliverable), ("$c", causation), ("$g", group));
            using var r = cmd.ExecuteReader();
            r.Read();
            id = r.GetInt64(0);
            count = r.GetInt64(1);
        }
        // A repeat of the gateway's refusal changes only the count: it is told of apart (a restore loop would flood the window).
        if (count == 1 || reason is not null) Changed?.Invoke();
        else Repeated?.Invoke();
        return new Raised(count == 1 ? HostAskOutcome.Asked : HostAskOutcome.Pending, id, h);
    }

    private static async Task<bool> ResolvesOnlyPrivateAsync(Func<string, CancellationToken, Task<System.Net.IPAddress[]>> resolve, string host, CancellationToken ct)
    {
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(ResolveLimit);
            var addresses = await resolve(host, limit.Token).ConfigureAwait(false);
            return addresses.Length > 0 && addresses.All(Gateway.RunGateway.IsPrivate);
        }
        catch (Exception e) when (e is System.Net.Sockets.SocketException or OperationCanceledException or ArgumentException && !ct.IsCancellationRequested)
        {
            return false; // not resolvable (now): nothing says it is private
        }
    }

    /// <summary>A plain-http path as shown with the ask: no query (it may carry a token), at most 80 characters.</summary>
    private static string? Sample(string? path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        var p = path.Split('?', '#')[0];
        return Clip(p, 80);
    }

    // ------------------------------------------------------------------ reading

    public int PendingCount() => (int)(long)(_asks.Scalar("SELECT count(*) FROM network_asks WHERE state = 'pending';") ?? 0L);

    public IReadOnlyList<NetworkAskRow> Asks(bool pendingOnly = true, long? teamId = null)
    {
        using var c = _asks.Open();
        using var cmd = c.Command(
            "SELECT a.id, a.at, a.team_id, COALESCE(t.name, ''), a.member, a.host, a.reason, a.method, a.path_sample, a.count, a.last_seen, a.deliverable, a.causation_seq, " +
            "a.state, a.scope, a.decided_by, a.decided_via, a.decided_at, a.note, a.member_id, a.ask_group FROM network_asks a LEFT JOIN teams t ON t.id = a.team_id WHERE 1 = 1" +
            (pendingOnly ? " AND a.state = 'pending'" : "") + (teamId is null ? "" : " AND a.team_id = $t") + " ORDER BY a.id;",
            ("$t", teamId));
        using var r = cmd.ExecuteReader();
        var list = new List<NetworkAskRow>();
        while (r.Read())
            list.Add(new NetworkAskRow(r.GetInt64(0), r.GetString(1), r.GetInt64(2), r.GetString(3), r.GetString(4), r.GetString(5), r.StringOrNull(6), r.StringOrNull(7), r.StringOrNull(8),
                (int)r.GetInt64(9), r.GetString(10), r.LongOrNull(11), r.LongOrNull(12), r.GetString(13), r.StringOrNull(14),
                r.StringOrNull(15), r.StringOrNull(16), r.StringOrNull(17), r.StringOrNull(18), r.LongOrNull(19), r.StringOrNull(20)));
        return list;
    }

    /// <summary>One ask as the Needs you item reads it (network.asks).</summary>
    public static JsonObject ToJson(NetworkAskRow a) => new()
    {
        ["id"] = a.Id, ["at"] = a.At, ["teamId"] = a.TeamId, ["team"] = a.Team, ["member"] = a.Member, ["memberName"] = a.MemberName,
        ["host"] = a.Host, ["reason"] = a.Reason, ["method"] = a.Method, ["pathSample"] = a.PathSample, ["count"] = a.Count, ["lastSeen"] = a.LastSeen,
        ["hint"] = NetworkAskFilter.Hint(a.Host), ["deliverable"] = a.Deliverable, ["state"] = a.State, ["scope"] = a.Scope,
        ["decidedBy"] = a.DecidedBy, ["decidedAt"] = a.DecidedAt,
        // A plain-http refusal: the card says only https is forwarded, even once the host is allowed.
        ["plainHttp"] = a.PlainHttp,
        ["choices"] = new JsonArray(NetworkAskChoices.All.Select(ch => (JsonNode?)ch).ToArray()),
        // Needs you shows one member's waiting asks with the same registrable domain as one item (null: the host alone).
        ["domain"] = PublicSuffix.RegistrableDomain(a.Host),
        // The domain allow offered with the ask ("All of *.digicert.com"); null when only the host may be allowed.
        ["domainPattern"] = DomainPattern(a.Host),
        // One member's waiting asks with the same group are one item in Needs you, whatever their domains (0080): the
        // card's ("c:12") or the deliverable's ("d:40"); null: grouped by domain as above. card: the card it came from.
        ["group"] = a.AskGroup,
        ["card"] = a.Card,
    };

    /// <summary>
    /// The domain allow that may be offered for an ask's host (<see cref="PublicSuffix.DomainPatternFor"/>), or null. Null
    /// too for the registrable domain itself (digicert.com): "*.digicert.com" never covers the apex.
    /// </summary>
    public static string? DomainPattern(string host) =>
        PublicSuffix.DomainPatternFor(host) is { } pattern && Covers(pattern, host) ? pattern : null;

    /// <summary>Whether an allowHosts entry (an exact host, or "*.example.com") covers the host, as the gateway matches it.</summary>
    internal static bool Covers(string entry, string host) => Vhosts.HostAllowed(host, [entry]);

    /// <summary>The open asks as plain lines (the Concierge's and the companion's status reads).</summary>
    public IReadOnlyList<string> PendingLines() => Asks().Select(a =>
        $"- {a.Member} asks for {a.Host}{(NetworkAskFilter.Hint(a.Host) is { } hint ? $" ({hint})" : "")}: " +
        (a.Reason is { Length: > 0 } why ? $"\"{Clip(why, 200)}\"" : $"refused {a.Method ?? "a request"}{(a.PathSample is null ? "" : " " + a.PathSample)}") +
        $"; {a.Count} time(s) since {Concierge.ConciergeTime.Text(a.At)} (network request {a.Id})").ToList();

    // ------------------------------------------------------------------ the person's answer

    public async Task<JsonNode?> DispatchAsync(string method, JsonObject? p, CancellationToken ct)
    {
        try
        {
            return method switch
            {
                // [{ id, at, teamId, team, member, memberName, host, reason, method, pathSample, count, lastSeen, hint, deliverable, state, scope, decidedBy, decidedAt, plainHttp, choices, domain, domainPattern, group, card }]
                "network.asks" => new JsonArray(Asks(p?["all"]?.GetValue<bool>() != true, OptLong(p, "teamId")).Select(a => (JsonNode?)ToJson(a)).ToArray()),
                // { id, choice, note?, domain?: bool (allow the ask's "*.<domain>"), ids?: [..] (a grouped item: every listed ask) }
                "network.answer" => await AnswerGroupAsync(
                    OptLong(p, "id") ?? throw new ArgumentException("id is required"), OptLongs(p, "ids"),
                    OptStr(p, "choice") ?? throw new ArgumentException("choice is required (agent, team, everywhere or deny)"), OptStr(p, "note"),
                    p?["domain"] is JsonValue dv && dv.TryGetValue<bool>(out var d) && d, ct),
                _ => throw new RpcException("unknown_method", $"no method named '{method}'"),
            };
        }
        catch (ArgumentException e)
        {
            throw new RpcException("bad_params", e.Message);
        }
        catch (PolicyException e)
        {
            throw new RpcException("policy_refused", string.Join("; ", e.Errors));
        }
    }

    /// <summary>
    /// The person's answer to one ask: the policy change first (through the policy store; a refusal leaves the ask
    /// waiting), then the ask closes (with any other waiting ask it covers), then the Manager or the agent is told.
    /// </summary>
    /// <summary>
    /// The person's answer to a grouped item in Needs you: <paramref name="id"/> and the other asks in
    /// <paramref name="ids"/>, all waiting for one member with one registrable domain. Each is answered in turn with the
    /// same choice (an ask an earlier answer already covered is skipped), so Allow answers every listed host; the notices
    /// merge in the receiver's notice window, so the item is one note. Deny denies every listed host and tells the member once, listing them all.
    /// With no other ids it is <see cref="AnswerAsync"/>.
    /// </summary>
    public async Task<JsonObject> AnswerGroupAsync(long id, IReadOnlyList<long> ids, string choice, string? note, bool domain, CancellationToken ct)
    {
        var rest = ids.Where(i => i != id).Distinct().ToList();
        if (rest.Count == 0) return await AnswerAsync(id, choice, note, ct, domain);
        var waiting = Asks();
        var first = waiting.FirstOrDefault(a => a.Id == id) ?? throw _asks.NotWaiting(id);
        var key = PublicSuffix.RegistrableDomain(first.Host);
        // An item is one member's asks from one card or deliverable (their group, 0080), or with one registrable domain.
        // Every listed id is checked before anything is answered: one that is not of the item refuses the whole answer, so
        // an answer never reaches a host the item did not list, nor another card's.
        var oneDomain = key is not null;
        foreach (var other in rest)
        {
            if (waiting.FirstOrDefault(a => a.Id == other) is not { } o) continue; // answered meanwhile: nothing to do
            var sameDomain = key is not null && PublicSuffix.RegistrableDomain(o.Host) == key;
            var sameGroup = first.AskGroup is { } g && string.Equals(o.AskGroup, g, StringComparison.Ordinal);
            // Two cards' (or deliverables') asks are never one item, even under one domain.
            if (!SameMember(o, first) || !(sameGroup || sameDomain && (o.AskGroup is null || first.AskGroup is null)))
                throw new ArgumentException($"network request {other} is not one of {first.MemberName}'s requests in this item ({(first.Card is { } card ? $"card {card}" : key ?? first.Host)}); answer it on its own");
            oneDomain &= sameDomain;
        }
        if (domain && !oneDomain && choice != NetworkAskChoices.Deny)
            throw new ArgumentException("these hosts are not under one domain: allow the hosts themselves, or answer each on its own to allow a whole domain");

        // A Deny tells each member once, after every ask is answered, listing all of its denied hosts; an Allow's
        // notices already merge in the receiver's notice window.
        var deny = choice == NetworkAskChoices.Deny;
        var denied = new List<NetworkAskRow>();
        var result = await AnswerAsync(id, choice, note, ct, domain, tellDeny: !deny);
        if (deny) denied.Add(first);
        var closed = result["closed"]!.AsArray().Select(n => n!.GetValue<long>()).ToHashSet();
        var told = result["told"]!.AsArray().Select(n => n!.GetValue<string>()).ToList();
        var allowed = new List<string> { result["allowed"]?.GetValue<string>() ?? first.Host };
        foreach (var other in rest)
        {
            if (closed.Contains(other) || Asks().FirstOrDefault(a => a.Id == other) is not { } row) continue;
            var r = await AnswerAsync(other, choice, note, ct, domain, tellDeny: !deny);
            if (deny) denied.Add(row);
            foreach (var c in r["closed"]!.AsArray()) closed.Add(c!.GetValue<long>());
            told.AddRange(r["told"]!.AsArray().Select(n => n!.GetValue<string>()));
            if (r["allowed"]?.GetValue<string>() is { } a) allowed.Add(a);
        }
        if (deny)
        {
            var cleanNote = CleanNote(note);
            foreach (var member in denied.GroupBy(a => (a.TeamId, Key: a.MemberId?.ToString() ?? a.Member)))
            {
                var asks = member.ToList();
                var one = asks[0];
                var causation = asks.Select(a => a.CausationSeq).FirstOrDefault(s => s is not null);
                if (await _asks.TellAsync(one.Team, one.MemberName, DeniedText(asks, cleanNote), causation, ct)) told.Add(one.Member);
            }
        }
        result["closed"] = new JsonArray(closed.Order().Select(c => (JsonNode?)c).ToArray());
        result["told"] = new JsonArray(told.Distinct().Select(t => (JsonNode?)t).ToArray());
        if (choice != NetworkAskChoices.Deny) result["allowed"] = string.Join(", ", allowed.Distinct());
        return result;
    }

    /// <summary>Two asks from the same member: by its id (0041), by name for an older ask without one.</summary>
    private static bool SameMember(NetworkAskRow a, NetworkAskRow b) =>
        a.TeamId == b.TeamId && (a.MemberId is { } x && b.MemberId is { } y ? x == y : string.Equals(a.Member, b.Member, StringComparison.Ordinal));

    /// <param name="domain">
    /// Allow the ask's domain ("*.digicert.com", <see cref="DomainPattern"/>) instead of the host alone; it closes every
    /// waiting ask it covers at the chosen scope. Refused when no domain allow may be offered for the host. Ignored for Deny.
    /// </param>
    public Task<JsonObject> AnswerAsync(long id, string choice, string? note, CancellationToken ct, bool domain = false) =>
        AnswerAsync(id, choice, note, ct, domain, tellDeny: true);

    /// <param name="tellDeny">False for a grouped Deny: <see cref="AnswerGroupAsync"/> tells the member once for the group.</param>
    private async Task<JsonObject> AnswerAsync(long id, string choice, string? note, CancellationToken ct, bool domain, bool tellDeny)
    {
        // Never without the person's click: an agent, the Concierge, a trigger or a paired program cannot answer.
        var who = _asks.Person();
        if (!NetworkAskChoices.All.Contains(choice)) throw new ArgumentException($"'{choice}' is not a choice (agent, team, everywhere or deny)");
        using (_asks.Answering(id))
            return await AnswerClaimedAsync(id, choice, note, who, domain, tellDeny, ct);
    }

    private async Task<JsonObject> AnswerClaimedAsync(long id, string choice, string? note, Provenance.Actor who, bool domain, bool tellDeny, CancellationToken ct)
    {
        var ask = Asks().FirstOrDefault(a => a.Id == id) ?? throw _asks.NotWaiting(id);
        if (NetworkAskFilter.Problem(ask.Host) is { } problem) throw new ArgumentException(problem);
        var allow = choice != NetworkAskChoices.Deny;
        // What is written: the host, or for a domain allow "*.<registrable domain>". The registrable domain itself (the
        // apex, which "*." never covers) is allowed as its host, so a grouped item's Allow still answers it.
        var target = ask.Host;
        if (allow && domain)
        {
            var pattern = PublicSuffix.DomainPatternFor(ask.Host)
                ?? throw new ArgumentException($"{ask.Host} cannot be allowed as a whole domain (a shared or vendor domain, or not a registrable one); allow the host itself");
            if (Covers(pattern, ask.Host)) target = pattern;
        }
        if (allow && Resolve is { } resolve && await ResolvesOnlyPrivateAsync(resolve, ask.Host, ct))
            throw new ArgumentException($"{ask.Host} resolves only to private or loopback addresses, which agents can never reach, so allowing it would change nothing; choose Deny");
        // The other waiting asks this answer covers, listed once before the policy writes: only these close with it,
        // so an ask raised while the writes run (its member never checked) stays waiting. The same rules for a host and a
        // domain allow: this member's asks for an agent answer, the team's for team, every team's for everywhere.
        List<NetworkAskRow> others = allow
            ? Asks().Where(a => a.Id != id && Covers(target, a.Host) && choice switch
            {
                NetworkAskChoices.Agent => SameMember(a, ask),
                NetworkAskChoices.Team => a.TeamId == ask.TeamId,
                _ => true,
            }).ToList()
            : [];
        if (allow)
        {
            var asker = Asker(ask) ?? throw new ArgumentException($"{ask.Member} is no longer on the team");
            switch (choice)
            {
                case NetworkAskChoices.Agent:
                    await policy.AllowForMemberAsync(asker.MemberId, target, ct);
                    break;
                case NetworkAskChoices.Team:
                    // One write: the team's list, which every member's run (and every later hire's) gets at launch.
                    await policy.AllowForTeamAsync(ask.TeamId, target, ct);
                    break;
                default:
                    await policy.AllowEverywhereAsync(target, ct);
                    break;
            }

            // The members this answer tells the Manager about: the asker, and each member whose waiting ask the answer
            // covers, each with the hosts it waited for. A member's own override can narrow the global list (it is an
            // intersection), so the global list alone does not reach it: that member also gets the entry in its loosen block.
            // The team's list is added after the override's narrowing, so a team answer never writes a loosen block.
            var reached = new List<(Who Member, List<string> Hosts)> { (asker, [ask.Host]) };
            foreach (var a in others)
            {
                if (Asker(a) is not { } m) continue;
                var at = reached.FindIndex(r => r.Member.MemberId == m.MemberId);
                if (at < 0) reached.Add((m, [a.Host]));
                else reached[at].Hosts.Add(a.Host);
            }
            if (choice != NetworkAskChoices.Team)
                foreach (var (m, hosts) in reached)
                    if (hosts.Any(h => !policy.AllowedFor(m.MemberId, h))) await policy.AllowForMemberAsync(m.MemberId, target, ct);
            // Never tell the Manager a host is allowed unless the member's effective hosts now include it.
            if (reached.Where(r => r.Hosts.Any(h => !policy.AllowedFor(r.Member.MemberId, h))).Select(r => r.Member.Qualified).ToList() is { Count: > 0 } missed)
                throw new PolicyException([$"{target} is still not allowed for {string.Join(", ", missed)} after the change; the request stays waiting"]);
        }

        var cleanNote = CleanNote(note);
        List<NetworkAskRow> closed;
        lock (_lock)
        {
            using var c = _asks.Open();
            using var tx = c.BeginTransaction();
            var now = Stamp(_clock.GetUtcNow());
            const string Close = "UPDATE network_asks SET state = $s, scope = $scope, decided_by = $by, decided_via = $via, decided_at = $now, note = $note WHERE state = 'pending'";
            (string, object?)[] Args(string? n, long target) => [("$s", allow ? "allowed" : "denied"), ("$scope", allow ? choice : null), ("$by", who.User), ("$via", who.Via), ("$now", now), ("$note", n), ("$id", target)];
            // exactly one answer wins: a second one (the window and a cloud viewer at once) finds nothing waiting
            if (c.Exec(tx, Close + " AND id = $id;", Args(cleanNote, id)) == 0) throw _asks.NotWaiting(id);
            // Only the asks listed (and whose members were reached) before the writes; one answered meanwhile is not claimed.
            var also = others.Where(o => c.Exec(tx, Close + " AND id = $id;", Args($"covered by network request {id}", o.Id)) > 0).ToList();
            tx.Commit();
            closed = [ask, .. also];
        }
        Changed?.Invoke();

        var told = new JsonArray();
        if (allow)
        {
            // Each member reached: "<host> is now allowed for <member>; retry what was blocked", told to that member in its
            // open work (a run going, or a card not in Done in a deliverable not ended), else to its team's Manager. A
            // member removed from the team since it asked is told nothing. Notices to one receiver within NoticeWindow are
            // gathered into one note listing every host (AllowedText); this answer's notices to one receiver are one.
            var receivers = new List<(Receiver To, List<RetryAsk> Asks)>();
            foreach (var member in closed.GroupBy(a => (a.TeamId, Key: a.MemberId?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? a.Member.ToLowerInvariant())))
            {
                if (Asker(member.First()) is not { } stillHere) continue;
                var retry = new RetryAsk(stillHere, new AllowNotice(target, stillHere.Name, choice, stillHere.Team, member.Select(a => a.CausationSeq).FirstOrDefault(s => s is not null)),
                    member.Select(a => a.Deliverable).OfType<long>().Distinct().ToList());
                if (ReceiverOf(retry) is not { } to) continue;
                var at = receivers.FindIndex(r => r.To.Key == to.Key);
                if (at < 0) receivers.Add((to, [retry]));
                else receivers[at].Asks.Add(retry);
            }
            foreach (var (to, asks) in receivers)
                if (await NoticeAsync(to, asks, ct)) told.Add($"{to.Team}/{to.Name}");
        }
        else if (tellDeny)
        {
            if (await _asks.TellAsync(ask.Team, ask.MemberName, DeniedText([ask], cleanNote), ask.CausationSeq, ct)) told.Add(ask.Member);
        }
        var answer = new JsonObject
        {
            ["ok"] = true, ["id"] = id, ["host"] = ask.Host, ["choice"] = choice,
            ["closed"] = new JsonArray(closed.Select(a => (JsonNode?)a.Id).ToArray()), ["told"] = told,
        };
        // What the policy now lists: the host, or the domain allow ("*.digicert.com").
        if (allow) answer["allowed"] = target;
        return answer;
    }

    /// <summary>
    /// What a member is told about a Deny: one ask ("The person denied network access to api.nuget.org (network request
    /// 7). It is not asked again ...") or a grouped item's asks, every host in one message.
    /// </summary>
    internal static string DeniedText(IReadOnlyList<NetworkAskRow> asks, string? note)
    {
        var hosts = JoinAnd(asks.Select(a => a.Host).Distinct(StringComparer.OrdinalIgnoreCase).ToList());
        var reason = note is null ? "" : $": {note}";
        if (asks.Count == 1)
            return $"The person denied network access to {hosts} (network request {asks[0].Id}){reason}. " +
                   $"It is not asked again for you for 24 hours. Do not try another site or a way around it: carry on without it, or hand back blocked on {hosts}.";
        return $"The person denied network access to {hosts} (network requests {JoinAnd(asks.Select(a => a.Id.ToString()).ToList())}){reason}. " +
               $"They are not asked again for you for 24 hours. Do not try another site or a way around them: carry on without them, or hand back blocked on {hosts}.";
    }

    // ------------------------------------------------------------------ "now allowed" notices

    /// <summary>
    /// How long "now allowed" notices to one receiver (the member in its open work, or the team's Manager) are gathered
    /// before it is told once, listing every host (one dotnet restore needed four hosts, each approved on its own). The
    /// window opens with the first notice; every notice to the same receiver before it closes joins it. Zero or less:
    /// each answer's notices are told at once.
    /// </summary>
    public TimeSpan NoticeWindow { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Waits out the notice window; null: a timer on the service's clock. Tests give a fake one.</summary>
    public Func<TimeSpan, Task>? NoticeDelay { get; set; }

    /// <summary>
    /// Tells the Manager about a retry with the marker (production: the bus's PersonTellAsync with its extra); null: the
    /// plain tell, without it. The extra is <c>{ "retryOfCards": [card ids] }</c> (<see cref="RetryOfCards"/>).
    /// </summary>
    public NetworkAskRetryTell? RetryTell { get; set; }

    /// <summary>
    /// The payload field of the instruction that starts a retry deliverable: the ids of the board cards whose blocked
    /// work it retries. The board makes no card for it (Board/BoardProjector.cs) and lists it on those cards (retries).
    /// </summary>
    public const string RetryOfCards = "retryOfCards";

    /// <summary>One allow to tell about: the host, the members it was allowed for, and the answer's scope.</summary>
    internal sealed record AllowNotice(string Host, string Names, string Choice, string Team, long? Causation);

    /// <summary>One member's part of an answer: who, the notice, and the deliverables its asks came from.</summary>
    private sealed record RetryAsk(Who Member, AllowNotice Notice, IReadOnlyList<long> Deliverables);

    /// <summary>Who is told: the member itself (<paramref name="Member"/> set) or the team's Manager.</summary>
    private sealed record Receiver(long TeamId, string Team, string Name, long? Member)
    {
        public (long, string) Key => (TeamId, Name.ToLowerInvariant());
    }

    private sealed record NoticeBatch(Receiver To, List<RetryAsk> Items);

    // Open windows, by (team id, receiver's name); guarded by _lock.
    private readonly Dictionary<(long TeamId, string Name), NoticeBatch> _notices = [];

    /// <summary>Where a member's open work is: a deliverable not ended and its card there (null: a run with no card).</summary>
    internal sealed record OpenWork(long Deliverable, long? Card);

    /// <summary>The member, when it has open work; else the team's Manager; null when there is no Manager.</summary>
    private Receiver? ReceiverOf(RetryAsk ask) =>
        OpenWorkOf(ask.Member, ask.Deliverables) is not null
            ? new Receiver(ask.Member.TeamId, ask.Member.Team, ask.Member.Name, ask.Member.MemberId)
            : _asks.ManagerOf(ask.Member.TeamId) is { } manager ? new Receiver(ask.Member.TeamId, ask.Member.Team, manager, null) : null;

    /// <summary>
    /// Tells the receiver about the allows, or adds them to its open window (opening one when none is). True when it is
    /// told or will be at the window's end; false when it was told at once and is gone.
    /// </summary>
    private async Task<bool> NoticeAsync(Receiver to, List<RetryAsk> asks, CancellationToken ct)
    {
        if (NoticeWindow <= TimeSpan.Zero) return await FlushAsync(new NoticeBatch(to, asks), ct);
        NoticeBatch batch;
        lock (_lock)
        {
            if (_notices.TryGetValue(to.Key, out var open))
            {
                open.Items.AddRange(asks);
                return true;
            }
            _notices[to.Key] = batch = new NoticeBatch(to, [.. asks]);
        }
        _ = FlushLaterAsync(to.Key, batch);
        return true;
    }

    private async Task FlushLaterAsync((long, string) key, NoticeBatch batch)
    {
        try { await (NoticeDelay ?? (w => Task.Delay(w, _clock)))(NoticeWindow).ConfigureAwait(false); }
        catch (Exception) { /* told now rather than never */ }
        List<RetryAsk> items;
        lock (_lock)
        {
            _notices.Remove(key);
            items = [.. batch.Items];
        }
        // The window outlives the answer, so the answer's token does not apply.
        try { await FlushAsync(batch with { Items = items }, CancellationToken.None); }
        catch (Exception e) { Console.Error.WriteLine($"network asks: telling {batch.To.Team}/{batch.To.Name} a host is allowed failed: {e.Message}"); }
    }

    /// <summary>
    /// Tells a gathered note. To a member: in its open work, looked up again (its run may have ended and its card or
    /// deliverable closed inside the window: then its Manager is told instead, and a member removed meanwhile is told
    /// nothing). To the Manager: <see cref="TellManagerAsync"/>.
    /// </summary>
    private async Task<bool> FlushAsync(NoticeBatch batch, CancellationToken ct)
    {
        if (batch.To.Member is not { } memberId) return await TellManagerAsync(batch.To, batch.Items, ct);
        var who = MemberById(memberId, batch.To.TeamId);
        if (who is null) return false;
        var asks = batch.Items.Select(i => i with { Member = who }).ToList();
        if (OpenWorkOf(who, asks.SelectMany(a => a.Deliverables).Distinct().ToList()) is { } work)
        {
            // Joins the open deliverable (its first message): the member's card there takes the note as new work.
            try
            {
                await tell(who.Team, who.Name, AllowedText(asks.Select(a => a.Notice).ToList()), work.Deliverable, ct);
                return true;
            }
            catch (BusRefusal) { /* it cannot be joined (ended meanwhile, too deep): the Manager is told instead */ }
        }
        return _asks.ManagerOf(who.TeamId) is { } manager && await TellManagerAsync(new Receiver(who.TeamId, who.Team, manager, null), asks, ct);
    }

    /// <summary>
    /// Nothing is open for the members: their Manager is told. When an ask's deliverable has not ended, the note joins it
    /// (as before). Otherwise, when the members' blocked cards are known (each member's card in the ask's deliverable, else
    /// its newest card), it starts one new deliverable marked as their retry (<see cref="RetryOfCards"/>; the text names
    /// the cards). With no card known it is the plain note in the first ask's deliverable, as before.
    /// </summary>
    private async Task<bool> TellManagerAsync(Receiver manager, IReadOnlyList<RetryAsk> asks, CancellationToken ct)
    {
        var text = AllowedText(asks.Select(a => a.Notice).ToList());
        var causation = asks.Select(a => a.Notice.Causation).FirstOrDefault(c => c is not null);
        var deliverables = asks.SelectMany(a => a.Deliverables).Distinct().ToList();
        if (deliverables.Where(DeliverableOpen).Select(d => (long?)d).FirstOrDefault() is { } open)
            return await _asks.TellAsync(manager.Team, manager.Name, text, causation is { } c && CorrelationOf(c) == open ? c : open, ct);
        var cards = asks.Select(a => BlockedCardOf(a.Member, a.Deliverables)).OfType<long>().Distinct().ToList();
        if (cards.Count == 0) return await _asks.TellAsync(manager.Team, manager.Name, text, causation, ct);
        text += cards.Count == 1 ? $" This retries card {cards[0]}." : $" This retries cards {JoinAnd(cards.Select(c => c.ToString(System.Globalization.CultureInfo.InvariantCulture)).ToList())}.";
        var extra = new JsonObject { [RetryOfCards] = new JsonArray(cards.Select(c => (JsonNode?)c).ToArray()) };
        try
        {
            if (RetryTell is { } retry) await retry(manager.Team, manager.Name, text, null, extra, ct);
            else await tell(manager.Team, manager.Name, text, null, ct);
            return true;
        }
        catch (BusRefusal) { return false; }
    }

    /// <summary>
    /// What one or more allows are told as: "api.nuget.org is now allowed for Priya; retry what was blocked. It applies
    /// to runs that start from now on." Allows for the same members at the same scope share one sentence
    /// ("crl3.digicert.com and ocsp.digicert.com are now allowed for Priya; ..."), and one host at one scope for several
    /// members names them all ("... for Priya and Bo; ..."), in the order they came.
    /// </summary>
    internal static string AllowedText(IReadOnlyList<AllowNotice> items)
    {
        // Each host at a scope with every member it was allowed for, then the hosts of the same members together.
        var perHost = items.GroupBy(i => (Host: i.Host.ToLowerInvariant(), i.Choice, i.Team))
            .Select(g => g.First() with { Names = JoinAnd(g.Select(i => i.Names).Distinct(StringComparer.OrdinalIgnoreCase).ToList()) });
        var groups = perHost.GroupBy(i => (Names: i.Names.ToLowerInvariant(), i.Choice, i.Team)).Select(g =>
        {
            var hosts = g.Select(i => i.Host).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var it = hosts.Count == 1 ? "it" : "them";
            var scope = g.Key.Choice switch
            {
                NetworkAskChoices.Team => $" The person allowed {it} for every member of {g.Key.Team}.",
                NetworkAskChoices.Everywhere => $" The person allowed {it} for every agent on this computer.",
                _ => "",
            };
            return $"{JoinAnd(hosts)} {(hosts.Count == 1 ? "is" : "are")} now allowed for {g.First().Names}; retry what was blocked.{scope}";
        });
        var many = items.Select(i => i.Host).Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1;
        return $"{string.Join(" ", groups)} {(many ? "They apply" : "It applies")} to runs that start from now on.";
    }

    // ------------------------------------------------------------------ the member's open work

    /// <summary>
    /// Where the member works now, or null: first its card not in Done in one of <paramref name="deliverables"/> (the
    /// asks' own) or a run going there; then a run going (state running) in any deliverable; then its newest card not
    /// in Done. Only a deliverable that has not ended (completed, closed or expired) counts.
    /// </summary>
    private OpenWork? OpenWorkOf(Who who, IReadOnlyList<long> deliverables)
    {
        foreach (var d in deliverables)
        {
            if (!DeliverableOpen(d)) continue;
            if (OpenCardIn(who, d) is { } card) return new OpenWork(d, card);
            if (RunningIn(who.MemberId).Contains(d)) return new OpenWork(d, null);
        }
        foreach (var d in RunningIn(who.MemberId))
            if (DeliverableOpen(d)) return new OpenWork(d, OpenCardIn(who, d));
        using var c = _asks.Open();
        using var cmd = c.Command("SELECT id, deliverable FROM board_cards WHERE team_id = (SELECT id FROM teams WHERE name = $t) AND member = $m COLLATE NOCASE " +
                                  "AND lane <> 'done' AND deliverable IS NOT NULL ORDER BY updated_at DESC, id DESC;", ("$t", who.Team), ("$m", who.Name));
        using var r = cmd.ExecuteReader();
        var open = new List<(long Card, long Deliverable)>();
        while (r.Read()) open.Add((r.GetInt64(0), r.GetInt64(1)));
        return open.Where(o => DeliverableOpen(o.Deliverable)).Select(o => new OpenWork(o.Deliverable, o.Card)).FirstOrDefault();
    }

    private long? OpenCardIn(Who who, long deliverable) =>
        _asks.Scalar("SELECT id FROM board_cards WHERE team_id = (SELECT id FROM teams WHERE name = $t) AND member = $m COLLATE NOCASE AND deliverable = $d AND lane <> 'done' " +
                     "ORDER BY id DESC LIMIT 1;", ("$t", who.Team), ("$m", who.Name), ("$d", deliverable)) as long?;

    private List<long> RunningIn(long memberId)
    {
        using var c = _asks.Open();
        using var cmd = c.Command("SELECT correlation_id FROM runs WHERE member_id = $id AND state = 'running' ORDER BY id DESC;", ("$id", memberId));
        using var r = cmd.ExecuteReader();
        var list = new List<long>();
        while (r.Read()) list.Add(r.GetInt64(0));
        return list;
    }

    /// <summary>The deliverable exists and has not ended: its newest end (deliverable_heads.last_end) is not newer than its newest instruction.</summary>
    private bool DeliverableOpen(long deliverable) =>
        _asks.Scalar("SELECT count(*) FROM deliverable_heads WHERE id = $d AND (last_end IS NULL OR (last_instr IS NOT NULL AND last_instr > last_end));",
            ("$d", deliverable)) is > 0L;

    private long? CorrelationOf(long seq) => _asks.Scalar("SELECT correlation_id FROM messages WHERE seq = $s;", ("$s", seq)) as long?;

    /// <summary>The card whose work was blocked: the member's newest card in one of the asks' deliverables, else its newest card.</summary>
    private long? BlockedCardOf(Who who, IReadOnlyList<long> deliverables)
    {
        foreach (var d in deliverables)
            if (_asks.Scalar("SELECT id FROM board_cards WHERE team_id = (SELECT id FROM teams WHERE name = $t) AND member = $m COLLATE NOCASE AND deliverable = $d ORDER BY id DESC LIMIT 1;",
                    ("$t", who.Team), ("$m", who.Name), ("$d", d)) is long card)
                return card;
        return _asks.Scalar("SELECT id FROM board_cards WHERE team_id = (SELECT id FROM teams WHERE name = $t) AND member = $m COLLATE NOCASE ORDER BY updated_at DESC, id DESC LIMIT 1;",
            ("$t", who.Team), ("$m", who.Name)) as long?;
    }

    private static string JoinAnd(IReadOnlyList<string> parts) =>
        parts.Count == 1 ? parts[0] : $"{string.Join(", ", parts.Take(parts.Count - 1))} and {parts[^1]}";

    // ------------------------------------------------------------------ the store

    private Who? Find(string team, string member)
    {
        using var c = _asks.Open();
        using var cmd = c.Command("SELECT m.id, t.id, t.name, m.name FROM members m JOIN teams t ON t.id = m.team_id WHERE t.name = $t AND m.name = $m;", ("$t", team), ("$m", member));
        using var r = cmd.ExecuteReader();
        return r.Read() ? new Who(r.GetInt64(0), r.GetInt64(1), r.GetString(2), r.GetString(3)) : null;
    }

    /// <summary>The member who asked, by its id (0041); by name only for an older ask without one. Null when it has left the team.</summary>
    private Who? Asker(NetworkAskRow ask) => ask.MemberId is { } id ? MemberById(id, ask.TeamId) : Find(ask.Team, ask.MemberName);

    /// <summary>The member of this id on this team; null when it has left the team.</summary>
    private Who? MemberById(long id, long teamId)
    {
        using var c = _asks.Open();
        using var cmd = c.Command("SELECT m.id, t.id, t.name, m.name FROM members m JOIN teams t ON t.id = m.team_id WHERE m.id = $id AND t.id = $t;", ("$id", id), ("$t", teamId));
        using var r = cmd.ExecuteReader();
        return r.Read() ? new Who(r.GetInt64(0), r.GetInt64(1), r.GetString(2), r.GetString(3)) : null;
    }

    /// <summary>
    /// Closes the member's waiting asks when it is removed from the team (within the removal's transaction): state closed,
    /// with a note, so a later hire with the same name starts with none. Returns how many closed.
    /// </summary>
    public static int CloseForRemovedMember(SqliteConnection c, SqliteTransaction? tx, long memberId, long teamId, string qualified, string now)
    {
        using var cmd = c.Command(
            "UPDATE network_asks SET state = 'closed', decided_by = $by, decided_via = $via, decided_at = $now, note = $note " +
            "WHERE state = 'pending' AND (member_id = $id OR (member_id IS NULL AND team_id = $t AND member = $m));",
            ("$by", Provenance.Actor.Current?.User ?? Provenance.Actor.LocalUser), ("$via", Provenance.Actor.Current?.Via ?? Provenance.Actor.Host), ("$now", now),
            ("$note", $"closed: {qualified[(qualified.IndexOf('/') + 1)..]} was removed from the team"), ("$id", memberId), ("$t", teamId), ("$m", qualified));
        cmd.Transaction = tx;
        return cmd.ExecuteNonQuery();
    }

    private static List<long> OptLongs(JsonObject? p, string name) =>
        p?[name] is JsonArray a
            ? a.Select(n => n is JsonValue v && v.TryGetValue<long>(out var l) ? l : throw new ArgumentException($"{name} is a list of request ids")).ToList()
            : [];
}

/// <summary>
/// The production <see cref="INetworkPolicy"/>: the policy store, with each member's run layout for its checks. A host for
/// an agent goes in its loosen block, confirmed as exactly that one host (the click is the confirmation); a host for the
/// team goes in the team's network allow list, checked against each current member's run, in one write; a host for
/// everywhere goes in the global network.allowHosts, checked against a sample member's run.
/// </summary>
public sealed class StoreNetworkPolicy(PolicyStore store, Func<long, CancellationToken, Task<RunLayout>> layoutFor, Func<CancellationToken, Task<RunLayout?>> sample)
    : INetworkPolicy
{
    /// <summary>Whether the member's run reaches the host, matched as the gateway matches it (a "*.example.com" entry covers its subdomains).</summary>
    public bool AllowedFor(long memberId, string host) =>
        Vhosts.HostAllowed(host, EffectiveHosts(store.GetGlobal(), store.GetMember(memberId), store.TeamHostsOfMember(memberId)));

    /// <summary>
    /// network.allowHosts as <see cref="PolicyMerger.Merge"/> computes it: the global list, narrowed by an override, plus
    /// the loosen block and the member's team's list (<paramref name="teamHosts"/>).
    /// </summary>
    public static IReadOnlyList<string> EffectiveHosts(GlobalPolicy global, MemberPolicy member, IReadOnlyList<string>? teamHosts = null)
    {
        var hosts = global.Network.AllowHosts.ToList();
        if (member.Override.Network?.AllowHosts is { } narrowed) hosts = hosts.Where(h => narrowed.Contains(h, StringComparer.Ordinal)).ToList();
        hosts.AddRange(member.Loosen.Network?.AllowHosts ?? []);
        hosts.AddRange(teamHosts ?? []);
        return hosts.Where(h => FloorRules.HostProblem(h) is null).Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary>How many times <see cref="AllowForTeamAsync"/> builds the member list again after the team's members changed under it before it refuses.</summary>
    public const int TeamMembersAttempts = 3;

    /// <summary>
    /// Adds the host to the team's list, checked against every current member's run. The list of members (with each one's
    /// run layout) is built here; when a member is hired or removed before the write, the store writes nothing and says
    /// so, and the list is built again - so a member hired mid-add is checked too. Refused after
    /// <see cref="TeamMembersAttempts"/> lists.
    /// </summary>
    public async Task AllowForTeamAsync(long teamId, string host, CancellationToken ct)
    {
        var who = Provenance.Actor.Current ?? Provenance.Actor.Window;
        for (var attempt = 1; ; attempt++)
        {
            var members = new List<(long, RunLayout)>();
            foreach (var id in store.TeamMemberIds(teamId)) members.Add((id, await layoutFor(id, ct)));
            try
            {
                store.AddTeamHost(teamId, host, members, who.User ?? Provenance.Actor.LocalUser, who.Via);
                return;
            }
            catch (TeamMembersChangedException) when (attempt < TeamMembersAttempts)
            {
                // a hire or removal landed after the list was built: build it again and check every member
            }
            catch (TeamMembersChangedException e)
            {
                throw new PolicyException([$"the team's members kept changing while {host} was checked; nothing was written, try again", .. e.Errors]);
            }
        }
    }

    public async Task AllowForMemberAsync(long memberId, string host, CancellationToken ct)
    {
        var current = store.GetMember(memberId);
        var hosts = (current.Loosen.Network?.AllowHosts ?? []).ToList();
        if (hosts.Contains(host, StringComparer.Ordinal)) return;
        hosts.Add(host);
        var loosen = current.Loosen with { Network = new NetworkPatch(hosts) };
        var layout = await layoutFor(memberId, ct);
        var before = store.PreviewLoosen(memberId, current.Loosen, layout);
        var after = store.PreviewLoosen(memberId, loosen, layout);
        // The person confirmed this host only; what the block loosened before was confirmed when it was saved.
        var added = after.Except(before, StringComparer.Ordinal).ToList();
        if (added.Any(a => a != $"network.allowHosts + {host}"))
            throw new PolicyException([$"adding {host} would loosen more than that host: {string.Join(", ", added)}"]);
        store.SaveLoosen(memberId, loosen, layout, after);
    }

    public async Task AllowEverywhereAsync(string host, CancellationToken ct)
    {
        var global = store.GetGlobal();
        if (global.Network.AllowHosts.Contains(host, StringComparer.Ordinal)) return;
        store.SaveGlobal(global with { Network = new NetworkPolicy([.. global.Network.AllowHosts, host]) }, await sample(ct));
    }
}
