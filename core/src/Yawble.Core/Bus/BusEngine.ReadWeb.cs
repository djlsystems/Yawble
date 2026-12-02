using System.Text.Json;
using Yawble.Core.Gateway;
using Yawble.Core.Integrations;

namespace Yawble.Core.Bus;

/// <summary>A team's Read the web as Team settings > Network shows it: on or off, its passthrough hosts, and what could leave.</summary>
public sealed record ReadWebState(bool On, IReadOnlyList<string> Passthrough, ReadWebRisks Risks);

public sealed partial class BusEngine
{
    /// <summary>What the person reads when turning Read the web on for a team whose runs hold something a GET could carry out, without confirming it.</summary>
    public const string ReadWebConfirmNeeded =
        "this team's runs hold a repository, a variable or a Connection: a GET can carry data out in its address. Confirm to turn Read the web on.";

    /// <summary>
    /// Reads, or sets when <paramref name="on"/> is given, the team's "Read the web" (0081; off by default). Turning it on
    /// for a team with <see cref="ReadWebRisks.Any"/> needs <paramref name="confirmed"/> (the person's explicit confirmation
    /// in the dialog that names what could leave); without it nothing changes. Turning it off never needs it.
    /// </summary>
    public Task<ReadWebState> TeamReadWebAsync(string team, bool? on, bool confirmed, CancellationToken ct = default) =>
        WithGate(() =>
        {
            var id = TeamId(team);
            var (now, _) = _store.TeamReadWeb(id);
            if (on is { } v && v != now)
            {
                if (v && !confirmed && _store.TeamReadWebRisks(id).Any) throw new BusRefusal("confirm_needed", ReadWebConfirmNeeded);
                _store.SetTeamReadWeb(id, v);
                Log($"team {team}: Read the web turned {(v ? "on" : "off")}");
            }
            return ReadWebStateOf(id);
        }, ct);

    /// <summary>
    /// Makes a host a passthrough host of the team's Read the web (a plain tunnel for a client that pins its
    /// certificates). Only the person adds one. The host is read as the network asks read it: a URL as its host, case and
    /// a trailing dot normalised; a port, a path, an address, a private or vendor name, an empty text or more than one
    /// host is refused and nothing changes.
    /// </summary>
    public Task<ReadWebState> AddReadWebPassthroughAsync(string team, string host, CancellationToken ct = default) =>
        WithGate(() =>
        {
            var id = TeamId(team);
            var h = PassthroughHost(host);
            var list = ReadWebSetting.ParseHosts(_store.TeamReadWeb(id).PassthroughJson).ToList();
            if (!list.Contains(h, StringComparer.Ordinal))
            {
                if (list.Count >= ReadWebSetting.MaxPassthrough)
                    throw new BusRefusal("bad_host", $"a team has at most {ReadWebSetting.MaxPassthrough} passthrough hosts");
                list.Add(h);
                _store.SetTeamReadWebPassthrough(id, JsonSerializer.Serialize(list));
                Log($"team {team}: Read the web passthrough host {h} added");
            }
            return ReadWebStateOf(id);
        }, ct);

    /// <summary>Takes a host off the team's passthrough hosts (written as for <see cref="AddReadWebPassthroughAsync"/>); one not listed is refused.</summary>
    public Task<ReadWebState> RemoveReadWebPassthroughAsync(string team, string host, CancellationToken ct = default) =>
        WithGate(() =>
        {
            var id = TeamId(team);
            var h = NetworkAskFilter.Normalize(NetworkAskFilter.AsHost(host ?? ""));
            var list = ReadWebSetting.ParseHosts(_store.TeamReadWeb(id).PassthroughJson).ToList();
            if (!list.Remove(h)) throw new BusRefusal("not_found", $"'{h}' is not a passthrough host of {team}");
            _store.SetTeamReadWebPassthrough(id, JsonSerializer.Serialize(list));
            Log($"team {team}: Read the web passthrough host {h} removed");
            return ReadWebStateOf(id);
        }, ct);

    /// <summary>The sites the team's runs read through Read the web: per host, how many requests and response bytes, the most bytes first.</summary>
    public Task<IReadOnlyList<ReadWebHostTotal>> ReadWebSitesAsync(string team, CancellationToken ct = default) =>
        WithGate(() =>
        {
            TeamId(team);
            return _store.ReadWebHosts(team);
        }, ct);

    /// <summary>Every run's Read the web requests from <paramref name="since"/>, one group per run and host (the Monitor's activity lines).</summary>
    public Task<IReadOnlyList<ReadWebGroup>> ReadWebGroupsAsync(DateTimeOffset since, int limit, CancellationToken ct = default) =>
        WithGate(() => _store.ReadWebGroups(since, limit), ct);

    private ReadWebState ReadWebStateOf(long teamId)
    {
        var (on, json) = _store.TeamReadWeb(teamId);
        return new ReadWebState(on, ReadWebSetting.ParseHosts(json), _store.TeamReadWebRisks(teamId));
    }

    /// <summary>One passthrough host as given, normalised as the network asks normalise it; refused (bad_host) with the reason otherwise.</summary>
    internal static string PassthroughHost(string? given)
    {
        NetworkAskFilter.HostList list;
        try
        {
            list = NetworkAskFilter.ParseHosts([given]);
        }
        catch (ArgumentException)
        {
            throw new BusRefusal("bad_host", "no host was given: name the host, e.g. api.example.com");
        }
        if (list.Refused.Count > 0) throw new BusRefusal("bad_host", list.Refused[0].Problem);
        if (list.Hosts.Count != 1) throw new BusRefusal("bad_host", "give one host at a time");
        // A trailing slash or path after a URL's host is read as the host by AsHost; written without a scheme it is refused above.
        return list.Hosts[0];
    }
}
