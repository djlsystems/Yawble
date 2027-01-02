using System.Globalization;
using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Ipc;
using Yawble.Core.Stats;

namespace Yawble.Core.Ui.Routes;

/// <summary>Work statistics: the deliverables, agent time and script time of a filter, per day, week, month, quarter or year (reads only).</summary>
internal sealed class StatsRoutes(BusEngine bus) : BusRoutes(bus)
{
    internal void Register(RouteTable routes) =>
        routes.Read("stats.workSeries", async (p, ct) => await WorkSeriesAsync(p, ct));

    /// <summary>
    /// stats.workSeries {filter?, bucket?, from, to, tz?}: {buckets: [{start, deliverables: {open, completed, closed}, agentMs,
    /// scriptMs, hostMs, busyMs, agents, peakAgents}], bucket, tz, end, now}. hostMs: the running time of host task runs in the
    /// bucket (whole ms, 0 when none; queued, refused and not-run runs count nothing), attributed as scriptMs and never part of
    /// agentMs or busyMs. busyMs: the time in the bucket at least one agent's run
    /// was going (the union of the runs agentMs sums); agents: the distinct members with a run in it; peakAgents: the most
    /// runs going at one moment in it. filter is deliverables.list's own (read by <see cref="DeliverableRoutes.FilterAsync"/>;
    /// its limit is not applied). bucket: day, week, month, quarter or year; missing, the range's default. tz: an IANA zone
    /// (missing, this computer's); buckets start at local midnight there and are given as UTC instants. A bad argument is
    /// a bad_params error.
    /// For a caller that adds up several computers, which can hold the same team, three more (null: not given; the answer is then the one above):
    /// teams: true adds teams: [{uid, movedAway, arrived}], every team with work in the buckets' range. rows: [uid] adds rows: [{team,
    /// deliverables: [[key, endMs]], runs: [[key, memberKey, startMs, endMs]], scripts: [[key, endMs]], hosts: [[key, endMs]]}], each asked team's
    /// work in that range (<see cref="WorkKeys"/>; Unix ms, null: not ended), or rowsTooMany: true alone when they are more than
    /// <see cref="WorkSeriesAsk.MaxRows"/>. except: {uid: {deliverables, runs, scripts, hosts}}, lists of keys: the buckets without exactly those
    /// pieces. A uid or key not known here is passed over. teams and rows follow the filter and say nothing of except.
    /// </summary>
    private async Task<JsonNode> WorkSeriesAsync(RpcArgs p, CancellationToken ct)
    {
        var ask = AskOf(p);
        if (p["filter"] is { } fv && fv is not JsonObject) throw new RpcException("bad_params", "filter must be an object (deliverables.list's filter)");
        if (p["bucket"] is { } bv && !(bv is JsonValue b && b.TryGetValue<string>(out _))) throw new RpcException("bad_params", "bucket must be text");
        var (zone, tzId) = ZoneOf(p);
        DateTimeOffset from, to;
        try
        {
            from = WorkSeries.ParseBound(Text(p, "from"), "from", zone, end: false);
            to = WorkSeries.ParseBound(Text(p, "to"), "to", zone, end: true);
            // A date alone as to is its whole day: from must not be after the day's start either.
            if (from > WorkSeries.ParseBound(Text(p, "to"), "to", zone, end: false)) throw new WorkSeriesRefusal("from must not be after to");
        }
        catch (WorkSeriesRefusal e) { throw new RpcException("bad_params", e.Message); }
        var f = await DeliverableRoutes.FilterAsync(bus, p.Sub("filter"), ct);
        WorkSeriesPage page;
        try { page = await bus.WorkSeriesAsync(f.TeamId, f.Q, f.State, f.Include, f.Retros, from, to, p.OptStr("bucket"), zone, ct, ask); }
        catch (WorkSeriesRefusal e) { throw new RpcException("bad_params", e.Message); }
        var answer = new JsonObject
        {
            ["buckets"] = new JsonArray([.. page.Buckets.Select(x => (JsonNode)new JsonObject
            {
                ["start"] = WorkSeries.Wire(x.Start),
                ["deliverables"] = new JsonObject { ["open"] = x.Open, ["completed"] = x.Completed, ["closed"] = x.Closed },
                ["agentMs"] = x.AgentMs,
                ["scriptMs"] = x.ScriptMs,
                ["hostMs"] = x.HostMs,
                ["busyMs"] = x.BusyMs,
                ["agents"] = x.Agents,
                ["peakAgents"] = x.PeakAgents,
            })]),
            ["bucket"] = page.Bucket,
            ["tz"] = tzId ?? zone.Id,
            ["end"] = page.Buckets.Count > 0 ? WorkSeries.Wire(page.Buckets[^1].End) : null,
            ["now"] = page.Now.ToString("O", CultureInfo.InvariantCulture),
        };
        if (page.Teams is { } teams)
        {
            var moved = bus.MovedAway?.Invoke();
            answer["teams"] = new JsonArray([.. teams.Select(t => (JsonNode)new JsonObject
            {
                ["uid"] = t.Uid.ToString("D"),
                // As teams.list says it: a team that came back is not moved away.
                ["movedAway"] = t.Archived && moved?.ContainsKey(t.Uid.ToString("D")) == true,
                ["arrived"] = t.Arrived?.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
            })]);
        }
        if (page.RowsTooMany) answer["rowsTooMany"] = true;
        else if (page.Rows is { } rows)
            answer["rows"] = new JsonArray([.. rows.Select(r => (JsonNode)new JsonObject
            {
                ["team"] = r.Team.ToString("D"),
                ["deliverables"] = Pieces(r.Deliverables),
                ["runs"] = new JsonArray([.. r.Runs.Select(x => (JsonNode)new JsonArray(x.Key, x.Member, x.Start.ToUnixTimeMilliseconds(), x.End?.ToUnixTimeMilliseconds()))]),
                ["scripts"] = Pieces(r.Scripts),
                ["hosts"] = Pieces(r.Hosts),
            })]);
        return answer;

        static JsonArray Pieces(IReadOnlyList<SeriesPiece> pieces) =>
            new([.. pieces.Select(x => (JsonNode)new JsonArray(x.Key, x.End?.ToUnixTimeMilliseconds()))]);
    }

    /// <summary>teams, rows and except as the call gives them; null when it gives none. A wrong type is a bad_params error that names the parameter.</summary>
    private static WorkSeriesAsk? AskOf(RpcArgs p)
    {
        var teams = false;
        if (p["teams"] is { } tv && !(tv is JsonValue t && t.TryGetValue(out teams))) throw new RpcException("bad_params", "teams must be true or false");
        HashSet<Guid>? rows = null;
        if (p["rows"] is { } rv) rows = [.. Texts(rv, "rows", "team uids").Select(UidOrNull).OfType<Guid>()];
        Dictionary<Guid, SeriesExcept>? except = null;
        if (p["except"] is { } ev)
        {
            if (ev is not JsonObject byTeam) throw new RpcException("bad_params", "except must be an object of team uids, each with lists of keys");
            except = [];
            foreach (var (uid, value) in byTeam)
            {
                if (value is null) continue;
                if (value is not JsonObject lists) throw new RpcException("bad_params", "except must have an object with lists of keys for each team uid");
                HashSet<string> Keys(string name) => lists[name] is { } list ? [.. Texts(list, $"except's {name}", "keys")] : [];
                var keys = new SeriesExcept(Keys("deliverables"), Keys("runs"), Keys("scripts"), Keys("hosts"));
                if (UidOrNull(uid) is not { } team) continue;
                if (!except.TryAdd(team, keys))
                {
                    // The same uid written in two ways names one team.
                    except[team].Deliverables.UnionWith(keys.Deliverables);
                    except[team].Runs.UnionWith(keys.Runs);
                    except[team].Scripts.UnionWith(keys.Scripts);
                    except[team].Hosts.UnionWith(keys.Hosts);
                }
            }
        }
        return teams || rows is not null || except is { Count: > 0 } ? new WorkSeriesAsk(teams, rows, except) : null;

        static Guid? UidOrNull(string text) => Guid.TryParse(text, out var uid) ? uid : null;

        static IEnumerable<string> Texts(JsonNode node, string name, string of)
        {
            if (node is not JsonArray list) throw new RpcException("bad_params", $"{name} must be a list of {of}");
            return list.Select(x => x is JsonValue v && v.TryGetValue<string>(out var s) ? s : throw new RpcException("bad_params", $"{name} must be a list of {of}"));
        }
    }

    /// <summary>
    /// A call's tz {tz?}: an IANA zone id (<see cref="IanaZones.Find"/>), or missing for this computer's zone; anything else
    /// is a bad_params error. The one reader of it, for stats.workSeries and deliverables.list alike. Id: the tz as given (null when missing).
    /// </summary>
    internal static (TimeZoneInfo Zone, string? Id) ZoneOf(RpcArgs p)
    {
        if (p["tz"] is { } tv && !(tv is JsonValue t && t.TryGetValue<string>(out _))) throw new RpcException("bad_params", "tz must be an IANA time zone id, like Europe/London");
        var tzId = p.OptStr("tz");
        var zone = tzId is null ? TimeZoneInfo.Local
            : IanaZones.Find(tzId) ?? throw new RpcException("bad_params", $"tz '{Clip(tzId)}' is not an IANA time zone id this computer knows, like Europe/London");
        return (zone, tzId);
    }

    /// <summary>from / to: text, or missing (refused by <see cref="WorkSeries.ParseBound"/>); anything else is refused here.</summary>
    private static string? Text(RpcArgs p, string key) =>
        p[key] is null ? null : p.OptStr(key) ?? throw new RpcException("bad_params", $"{key} must be a date (yyyy-MM-dd) or an ISO 8601 time with its offset");

    private static string Clip(string s) => s.Length > 64 ? s[..64] + "…" : s;
}
