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
    /// </summary>
    private async Task<JsonNode> WorkSeriesAsync(RpcArgs p, CancellationToken ct)
    {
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
        try { page = await bus.WorkSeriesAsync(f.TeamId, f.Q, f.State, f.Include, f.Retros, from, to, p.OptStr("bucket"), zone, ct); }
        catch (WorkSeriesRefusal e) { throw new RpcException("bad_params", e.Message); }
        return new JsonObject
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
