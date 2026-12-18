using Yawble.Core.Teams;

namespace Yawble.Core.Bus;

/// <summary>One thing the Kill Switch could not do: its kind (run, terminal, hostRun, scriptRun or team), the team, the item's id and why.</summary>
public sealed record KillFailure(string Kind, string Team, string Id, string Reason);

/// <summary>What the Kill Switch did: the teams paused after it, the runs it stopped and what failed.</summary>
public sealed record KillSwitchResult(int TeamsPaused, int RunsStopped, IReadOnlyList<KillFailure> Failed);

/// <summary>
/// The Kill Switch: every team is paused and every agent run, interactive terminal session, host task run and script run
/// is stopped, in one step under the gate so nothing starts in between. Nothing resumes by itself.
/// </summary>
public sealed partial class BusEngine
{
    /// <summary>Ids of a team's going script runs (the script runner; null in a core without one).</summary>
    public Func<long, IReadOnlyList<long>>? ScriptRunIdsOf { get; set; }

    /// <summary>Stops one going script run by its id.</summary>
    public Func<long, bool>? StopScriptRun { get; set; }

    public async Task<KillSwitchResult> KillSwitchAsync(CancellationToken ct = default)
    {
        var failed = new List<KillFailure>();
        var stopped = 0;
        var hostRuns = new List<(long TeamId, string Team, long RunId)>();
        var teamsPaused = await WithGate(() =>
        {
            var paused = 0;
            foreach (var row in _store.Teams())
            {
                try
                {
                    if (!row.Paused)
                    {
                        _store.InTransaction(() =>
                        {
                            _store.SetPaused(row.Id, true);
                            _store.DequeueTeamRuns(row.Id);
                        });
                        Log($"team {row.Name}: paused by the Kill Switch");
                    }
                    paused++;
                }
                catch (Exception e)
                {
                    failed.Add(new KillFailure("team", row.Name, row.Id.ToString(), e.Message));
                }
            }
            foreach (var row in _store.Teams())
            {
                var ids = _store.TeamMembers(row.Id).Select(m => m.Id).ToHashSet();
                foreach (var run in _active.Values.Where(a => ids.Contains(a.Context.Member.Id) && !_stopRequested.ContainsKey(a.Context.RunId)).ToList())
                {
                    try
                    {
                        _stopRequested[run.Context.RunId] = StoppedReason;
                        run.Cancel.Cancel();
                        stopped++;
                    }
                    catch (Exception e)
                    {
                        failed.Add(new KillFailure("run", row.Name, Shown(row.Id, IdentKind.BusRun, run.Context.RunId), e.Message));
                    }
                }
                foreach (var session in _sessions.Values.Where(s => ids.Contains(s.Member.Id) && !s.StopRequested).ToList())
                {
                    try
                    {
                        session.StopRequested = true;
                        session.Cancel.Cancel();
                        stopped++;
                    }
                    catch (Exception e)
                    {
                        failed.Add(new KillFailure("terminal", row.Name, session.SessionId.ToString(), e.Message));
                    }
                }
                foreach (var waiter in _sessionWaiters.Values.Where(w => ids.Contains(w.Member.Id)).ToList())
                {
                    try
                    {
                        Withdraw(waiter);
                        stopped++;
                    }
                    catch (Exception e)
                    {
                        failed.Add(new KillFailure("terminal", row.Name, waiter.QueueId.ToString(), e.Message));
                    }
                }
                foreach (var hostRun in _store.HostRunsNow().Where(r => r.TeamId == row.Id))
                    hostRuns.Add((row.Id, row.Name, hostRun.RunId));
                if (ScriptRunIdsOf?.Invoke(row.Id) is { } scripts)
                    foreach (var id in scripts)
                    {
                        try
                        {
                            if (StopScriptRun?.Invoke(id) ?? false) stopped++;
                        }
                        catch (Exception e)
                        {
                            failed.Add(new KillFailure("scriptRun", row.Name, id.ToString(), e.Message));
                        }
                    }
            }
            Signal();
            return paused;
        }, ct);

        // Host runs stop outside the gate (the stop waits for the process tree); every team is paused, so none starts meanwhile.
        if (StopHostRun is { } stopHost)
            foreach (var (teamId, team, runId) in hostRuns)
            {
                try
                {
                    await stopHost(runId);
                    stopped++;
                }
                catch (Exception e)
                {
                    failed.Add(new KillFailure("hostRun", team, Shown(teamId, IdentKind.HostTaskRun, runId), e.Message));
                }
            }
        Log($"Kill Switch: {teamsPaused} team(s) paused, {stopped} run(s) stopped, {failed.Count} failed");
        return new KillSwitchResult(teamsPaused, stopped, failed);
    }
}
