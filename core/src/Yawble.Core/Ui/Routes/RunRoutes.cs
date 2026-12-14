using System.Globalization;
using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Ipc;

namespace Yawble.Core.Ui.Routes;

/// <summary>
/// runs.processes (read only): what each going run uses now, from its run marker (Launch/RunProcesses.cs):
/// <c>{ at: ISO UTC, runs: [{ teamId, team, member, runId, processes, memoryMb }] }</c>. <c>processes</c>: how many of the
/// run's processes are alive; <c>memoryMb</c>: their committed memory together. <c>teamId</c> is 0 for a run that is not a
/// team's (the Concierge's, an agent's Test); <c>runId</c> is the bus run, null for a run without one (a terminal session).
/// A cloud viewer is not shown an agent's Test session, as in runs.list.
/// </summary>
internal sealed class RunRoutes(BusEngine bus, Func<Launch.RunProcessKeeper?> keeper, Func<Gateway.CloudPacer?>? pacer = null)
{
    public const string Processes = "runs.processes";
    public const string CloudPace = "runs.cloudPace";

    public void Register(RouteTable routes)
    {
        // runs.cloudPace (read only): the one pacer of this computer's Yawble Cloud calls:
        // { waitingCalls, waitingRuns, resumesAt: ISO UTC or null (nothing waits), activeRuns, now }.
        routes.Read("runs.cloudPace",(p, ct) =>
        {
            var state = (pacer?.Invoke() ?? throw new RpcException("unavailable", "the Yawble Cloud pacer is not running in this core")).State;
            return Task.FromResult<JsonNode?>(new JsonObject
            {
                ["waitingCalls"] = state.WaitingCalls,
                ["waitingRuns"] = state.WaitingRuns,
                ["resumesAt"] = state.ResumesAt?.UtcDateTime.ToString("o", CultureInfo.InvariantCulture),
                ["activeRuns"] = state.ActiveRuns,
                ["now"] = bus.UtcNow.UtcDateTime.ToString("o", CultureInfo.InvariantCulture),
            });
        });
        routes.Read("runs.processes", async (p, ct) =>
        {
            var usage = (keeper() ?? throw new RpcException("unavailable", "the run processes are not followed in this core")).Usage();
            var teams = (await bus.TeamsAsync(ct)).GroupBy(t => t.Name, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First().Id, StringComparer.OrdinalIgnoreCase);
            var cloud = Provenance.Actor.Current?.Via == Provenance.Actor.Cloud;
            return new JsonObject
            {
                ["at"] = bus.UtcNow.UtcDateTime.ToString("o", CultureInfo.InvariantCulture),
                ["runs"] = new JsonArray([.. usage
                    .Where(u => !cloud || u.Team != Agents.AgentTestSessions.Team)
                    .OrderBy(u => u.Team, StringComparer.OrdinalIgnoreCase).ThenBy(u => u.Member, StringComparer.OrdinalIgnoreCase)
                    .Select(u => (JsonNode?)new JsonObject
                    {
                        ["teamId"] = teams.TryGetValue(u.Team, out var id) ? id : 0,
                        ["team"] = u.Team,
                        ["member"] = u.Member,
                        ["runId"] = u.RunId,
                        ["processes"] = u.Processes,
                        ["memoryMb"] = u.MemoryMb,
                    })]),
            };
        });
    }
}
