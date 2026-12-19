namespace Yawble.Core.Bus;

/// <summary>
/// A team's drain now. <paramref name="State"/> is "none", "draining" or "drained"; <paramref name="Prior"/> is the state the
/// team had before it ("running" or "paused"; null when none); <paramref name="Waiting"/> says, in words, what a draining team
/// still waits for.
/// </summary>
public sealed record DrainStatus(string Team, string State, string? Prior, IReadOnlyList<string> Waiting);

/// <summary>
/// "Pause and let current work finish": the team takes no new runs (as a pause does), the work going is let finish or is
/// stopped by the person, then the team's files are flushed and it is drained. The state is in the team's row, so a restart
/// keeps it. Ending a drain (cancel while draining, a failure, or a restore) puts the team back as it was.
/// </summary>
public sealed partial class BusEngine
{
    public const string Draining = "draining";
    public const string Drained = "drained";

    /// <summary>The UI event that tells each change of a team's drain: {team, state, prior, waiting[]}.</summary>
    public const string DrainEvent = "teams.drainProgress";

    /// <summary>The team's going script runs, in words (the script runner; null in a core without one).</summary>
    public Func<long, IReadOnlyList<string>>? ScriptRunsOf { get; set; }

    /// <summary>Stops the team's going script runs.</summary>
    public Action<long>? StopScriptRuns { get; set; }

    /// <summary>Stops a going host task run by its run id.</summary>
    public Func<long, Task>? StopHostRun { get; set; }

    /// <summary>Flushes the team's files once nothing works: the team's bundles. The WAL checkpoint follows it.</summary>
    public Func<long, Task>? FlushTeam { get; set; }

    /// <summary>Told each time a team's drain changes or its waiting list changes (the progress events).</summary>
    public Action<DrainStatus>? DrainProgress { get; set; }

    /// <summary>How often a draining team looks again at what it waits for.</summary>
    internal TimeSpan DrainPoll { get; set; } = TimeSpan.FromMilliseconds(500);

    /// <summary>The drains going in this process, by team id. Under the gate.</summary>
    private readonly Dictionary<long, Task> _drains = [];

    /// <summary>
    /// Starts the drain of a team and returns at once with its status; <see cref="WaitDrainedAsync"/> waits for the end.
    /// A team already draining or drained answers its status. Refused while archived.
    /// </summary>
    public Task<DrainStatus> DrainTeamAsync(string team, CancellationToken ct = default) =>
        WithGate(() =>
        {
            var row = TeamRow(team);
            if (row.Archived) throw new BusRefusal("archived", $"'{team}' is archived; unarchive it first");
            if (_store.DrainOf(row.Id) is null)
            {
                var prior = row.Paused ? "paused" : "running";
                _store.InTransaction(() =>
                {
                    if (!row.Paused) _store.SetPaused(row.Id, true);
                    _store.DequeueTeamRuns(row.Id);
                    _store.SetDrain(row.Id, Draining, prior);
                });
                Log($"team {row.Name}: draining (was {prior})");
                StartDrain(row.Id);
            }
            return StatusOf(row.Id, row.Name);
        }, ct);

    /// <summary>Waits for the team's drain to end; true when it ended drained, false when it was cancelled or failed.</summary>
    public async Task<bool> WaitDrainedAsync(string team, CancellationToken ct = default)
    {
        var (task, id) = await WithGate(() =>
        {
            var row = TeamRow(team);
            return (_drains.GetValueOrDefault(row.Id), row.Id);
        }, ct);
        if (task is not null) await task.WaitAsync(ct);
        return await WithGate(() => _store.DrainOf(id)?.State == Drained, ct);
    }

    public Task<DrainStatus> DrainStatusAsync(string team, CancellationToken ct = default) =>
        WithGate(() => { var row = TeamRow(team); return StatusOf(row.Id, row.Name); }, ct);

    /// <summary>The person's Cancel, allowed only while the team is still pausing: it goes back to what it was.</summary>
    public Task<DrainStatus> CancelDrainAsync(string team, CancellationToken ct = default) =>
        WithGate(() =>
        {
            var row = TeamRow(team);
            var drain = _store.DrainOf(row.Id);
            if (drain is null) throw new BusRefusal("not_draining", $"'{team}' is not being paused");
            if (drain.Value.State != Draining)
                throw new BusRefusal("drained", $"'{team}' has finished pausing; it stays paused until it is resumed");
            if (drain.Value.Prior == "running" && _store.KillHeld()) throw new BusRefusal(KillHeldCode, KillHeldText);
            RestoreLocked(row, drain.Value.Prior);
            return StatusOf(row.Id, row.Name);
        }, ct);

    /// <summary>Ends a drain, drained or not, and puts the team back as it was (resumed if it was running, left paused if it was paused): a failed or cancelled export's way back.</summary>
    public Task<DrainStatus> RestoreDrainAsync(string team, CancellationToken ct = default) =>
        WithGate(() =>
        {
            var row = TeamRow(team);
            if (_store.DrainOf(row.Id) is { } drain) RestoreLocked(row, drain.Prior);
            return StatusOf(row.Id, row.Name);
        }, ct);

    /// <summary>The person's way out of a stuck drain: stops the runs, host tasks and scripts the team waits for. The count stopped.</summary>
    public Task<int> StopDrainWorkAsync(string team, CancellationToken ct = default) =>
        WithGate(() =>
        {
            var row = TeamRow(team);
            if (_store.DrainOf(row.Id)?.State != Draining) throw new BusRefusal("not_draining", $"'{team}' is not being paused");
            var stopped = 0;
            var ids = _store.TeamMembers(row.Id).Select(m => m.Id).ToHashSet();
            foreach (var run in _active.Values.Where(a => ids.Contains(a.Context.Member.Id)).ToList())
            {
                _stopRequested[run.Context.RunId] = StoppedReason;
                run.Cancel.Cancel();
                stopped++;
            }
            foreach (var session in _sessions.Values.Where(s => ids.Contains(s.Member.Id)).ToList())
            {
                session.StopRequested = true;
                session.Cancel.Cancel();
                stopped++;
            }
            foreach (var waiter in _sessionWaiters.Values.Where(w => ids.Contains(w.Member.Id)).ToList())
            {
                Withdraw(waiter);
                stopped++;
            }
            if (StopHostRun is { } stopHost)
                foreach (var hostRun in _store.HostRunsNow().Where(r => r.TeamId == row.Id))
                {
                    _ = stopHost(hostRun.RunId);
                    stopped++;
                }
            if (ScriptRunsOf?.Invoke(row.Id) is { Count: > 0 } scripts)
            {
                StopScriptRuns?.Invoke(row.Id);
                stopped += scripts.Count;
            }
            Log($"team {row.Name}: stopped {stopped} piece{(stopped == 1 ? "" : "s")} of work to finish pausing");
            Signal();
            return stopped;
        }, ct);

    /// <summary>After a restart: the teams still draining go on. Nothing of theirs runs any more, so they finish at once. Under the gate.</summary>
    private void ResumeDrains()
    {
        foreach (var id in _store.DrainingTeams()) StartDrain(id);
    }

    private void StartDrain(long teamId) =>
        _drains[teamId] = Task.Run(() => FinishDrainAsync(teamId), CancellationToken.None);

    private async Task FinishDrainAsync(long teamId)
    {
        try
        {
            while (true)
            {
                var waiting = await WithGate(() =>
                {
                    if (_store.DrainOf(teamId)?.State != Draining) return null;
                    var row = _store.Team(teamId);
                    if (row is null) return null;
                    var list = WaitingOf(teamId);
                    DrainProgress?.Invoke(new DrainStatus(row.Name, Draining, _store.DrainOf(teamId)?.Prior, list));
                    return list;
                }, _stop.Token);
                if (waiting is null) return;
                if (waiting.Count > 0)
                {
                    await Task.Delay(DrainPoll, _stop.Token);
                    continue;
                }
                if (FlushTeam is { } flush) await flush(teamId);
                var done = await WithGate(() =>
                {
                    if (_store.DrainOf(teamId)?.State != Draining) return false;
                    if (WaitingOf(teamId).Count > 0) return false; // something started during the flush: wait for it too
                    _store.CheckpointWal();
                    _store.SetDrain(teamId, Drained);
                    var row = _store.Team(teamId)!;
                    Log($"team {row.Name}: drained");
                    DrainProgress?.Invoke(StatusOf(teamId, row.Name));
                    return true;
                }, _stop.Token);
                if (done) return;
            }
        }
        catch (OperationCanceledException) when (_stopping || _stop.IsCancellationRequested)
        {
            // The core is stopping: the drain stays 'draining' in the row and goes on at the next start.
        }
        catch (Exception e)
        {
            // A flush that failed: the team goes back as it was, and the reason is told.
            await WithGate(() =>
            {
                if (_store.Team(teamId) is not { } row || _store.DrainOf(teamId) is not { } drain) return;
                RestoreLocked(row, drain.Prior);
                Log($"team {row.Name}: pausing failed: {e.Message}");
                DrainProgress?.Invoke(new DrainStatus(row.Name, "none", null, [$"failed: {e.Message}"]));
            }, CancellationToken.None);
        }
        finally
        {
            await WithGate(() => _drains.Remove(teamId), CancellationToken.None);
        }
    }

    /// <summary>Under the gate: clears the drain and puts the team back as it was.</summary>
    private void RestoreLocked(TeamRow row, string prior)
    {
        _store.InTransaction(() =>
        {
            _store.SetDrain(row.Id, null);
            if (prior == "running" && !_store.KillHeld()) _store.SetPaused(row.Id, false);
        });
        Log($"team {row.Name}: back as it was ({prior})");
        DrainProgress?.Invoke(new DrainStatus(row.Name, "none", null, []));
        Signal();
    }

    private DrainStatus StatusOf(long teamId, string name)
    {
        if (_store.DrainOf(teamId) is not { } drain) return new DrainStatus(name, "none", null, []);
        return new DrainStatus(name, drain.State, drain.Prior, drain.State == Draining ? WaitingOf(teamId) : []);
    }

    /// <summary>Under the gate: what the team's drain waits for, in words. Instructions not yet started do not count: they wait in place.</summary>
    private List<string> WaitingOf(long teamId)
    {
        var waiting = new List<string>();
        foreach (var m in _store.TeamMembers(teamId))
        {
            if (_active.Values.Any(a => a.Context.Member.Id == m.Id)) waiting.Add($"{m.Name}'s run");
            if (HasSession(m.Id)) waiting.Add($"{m.Name}'s terminal session");
            if (_membersResetting.Contains(m.Id)) waiting.Add($"{m.Name} is being reset");
        }
        foreach (var r in _store.HostRunsNow().Where(r => r.TeamId == teamId)) waiting.Add($"host task {r.Task}");
        if (ScriptRunsOf?.Invoke(teamId) is { } scripts) waiting.AddRange(scripts);
        return waiting;
    }
}
