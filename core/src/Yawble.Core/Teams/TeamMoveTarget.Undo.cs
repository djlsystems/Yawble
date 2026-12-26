namespace Yawble.Core.Teams;

/// <summary>
/// Taking back what a move made here, when it failed, was cancelled or was cut off by a stop: the team first (its links and rules go with it), then
/// the Connections and integrations the move created (<see cref="TeamMoveCreated.Rollback"/>), of which one that another team uses by now stays. The
/// list of what it created is in the database, written with each entry, so it is right after a stop at any moment.
/// </summary>
public sealed partial class TeamMoveTarget
{
    // The moves being taken back now: none of them is imported again or activated meanwhile.
    private readonly List<string> _undoing = [];

    /// <summary>Tests only: runs after an undo has looked at the team and before it deletes it, when anything can still happen to the team.</summary>
    internal Func<Task>? BeforeUndoDelete { get; set; }

    /// <summary>
    /// Takes back what the move made. It never throws: a step that fails is logged by name, the others are still done, and the move ends as failed or
    /// restored all the same. Entries whose turn did not come keep their record, and <see cref="FinishUndoAsync"/> tries again at the next connect.
    /// </summary>
    /// <param name="again">
    /// A later try, for a move that ended long ago (any try after one that left the team is a later one too). The team is then deleted only when it is the
    /// one this move made and nobody took it over (<see cref="StillOurs"/>); else it stays, and the entries it uses stay with it. It keeps what was
    /// changed, as <paramref name="keepChanged"/> does.
    /// </param>
    /// <param name="keepChanged">
    /// Time can have passed since the move made its entries (a stop cut it off, the cloud no longer knows it, or the cloud cancels it): an entry that was changed
    /// or taken over since stays, and the log and the audit name it. The team is removed as at any first try. False for the undo at once after an import that
    /// failed, which takes everything the move made.
    /// </param>
    /// <returns>The record, whose <see cref="Record.TeamId"/> is the team that could not be removed, or null.</returns>
    private async Task<Record> UndoAsync(Record rec, bool again = false, bool keepChanged = false)
    {
        var name = rec.Team ?? "the team";
        // The moved team while it is still here: its own links are then not another team's use of an entry.
        var own = rec.TeamId;
        var later = again || rec.TeamLeft;
        var leftPausedAt = rec.TeamLeft ? rec.LeftPausedAt : null;
        try
        {
            var held = Guid.TryParse(rec.Uid, out var uid) ? await engine.FindTeamByUidAsync(uid).ConfigureAwait(false) : null;
            if (held is null || (later && !StillOurs(rec, held.Value.Id))) own = null;
            else if (IsTheirs(rec.MoveId, rec.Uid) || (rec.TeamId is { } made && made != held.Value.Id))
            {
                // The person brought the same team here in another way (the one this move made, if it made one, was deleted): that one is theirs.
                log?.Invoke($"move {rec.MoveId}: {held.Value.Name} is not the team this move made here: it was kept");
                own = null;
            }
            else
            {
                own = held.Value.Id;
                name = held.Value.Name;
                // Read before the delete, for the case that it fails; a later try keeps the first one's.
                if (!later) leftPausedAt = (await engine.TeamPauseAsync(held.Value.Id).ConfigureAwait(false)).PausedAt;
                if (BeforeUndoDelete is { } hook) await hook().ConfigureAwait(false);
                // Anything can have happened to the team since it was looked at: the delete checks it again, in one step with the delete.
                if (!await engine.DeleteTeamIfSameAsync(held.Value.Id, uid, samePause: later, leftPausedAt).ConfigureAwait(false))
                    log?.Invoke($"move {rec.MoveId}: {name} is no longer the team this move left here, or it was changed since: it was kept");
                own = null;
            }
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            log?.Invoke($"move {rec.MoveId}: {name} could not be removed ({Kind(e)})");
            // The delete can fail after the team itself is gone.
            try { if (Guid.TryParse(rec.Uid, out var uid) && await engine.FindTeamByUidAsync(uid).ConfigureAwait(false) is null) own = null; }
            catch (Exception ask) when (ask is not OutOfMemoryException) { /* not known: the record goes on naming it */ }
        }
        if (created is not null)
            try
            {
                // When time has passed the person may have edited an entry since: that one is theirs now.
                var back = await Task.Run(() => created.Rollback(rec.MoveId, own, keepChanged: later || keepChanged)).ConfigureAwait(false);
                if (back.Removed.Count > 0) log?.Invoke($"move {rec.MoveId}: removed what it had created: {string.Join(", ", back.Removed)}");
                foreach (var kept in back.Kept) log?.Invoke($"move {rec.MoveId}: {kept.Type} {kept.Name}: {KeptText(kept.Why)}");
                if (TeamMoveNotes.AuditText(back.Removed, back.Kept) is { } line) MoveAudit.Record(engine, name, "teams.moveTakenBack", line);
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                log?.Invoke($"move {rec.MoveId}: what it had created for {name} was not all removed ({Kind(e)}); it is tried again when the cloud is connected");
            }
        return rec with { TeamId = own, TeamLeft = own is not null, LeftPausedAt = own is null ? null : leftPausedAt };
    }

    private static string KeptText(string why) => why switch
    {
        TeamMoveCreated.KeptChanged => "changed since the move: kept",
        TeamMoveCreated.KeptUsed => "something else uses it: kept",
        _ => why,
    };

    private static string Kind(Exception e) => e is Bus.BusRefusal b ? b.Code : e.GetType().Name;

    /// <summary>
    /// Whether the records say that the team is the one the move made and could not remove, and no other move's. That nobody touched it since is checked by the
    /// delete itself (<see cref="Bus.BusEngine.DeleteTeamIfSameAsync"/>): not archived, and still in the very pause it was left in. A resume ends that pause, and
    /// a pause after it (or an unarchive) has another time, so a team the person took over is not mistaken for it.
    /// </summary>
    private bool StillOurs(Record rec, long teamId)
    {
        if (!rec.TeamLeft || rec.TeamId != teamId || rec.LeftPausedAt is null) return false;
        foreach (var id in MoveIds())
            if (id != rec.MoveId && Load(id) is { } other && other.TeamId == teamId && (Open(other.State) || other.State == Active)) return false;
        return true;
    }

    /// <summary>Every move this computer has a record of as a target.</summary>
    private List<string> MoveIds()
    {
        try
        {
            return !Directory.Exists(stateDir) ? []
                : [.. Directory.GetFiles(stateDir, "in-*.json").Select(f => Path.GetFileNameWithoutExtension(f)["in-".Length..]).Where(id => MoveIdShape().IsMatch(id))];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }

    /// <summary>
    /// At a connect: finishes the undo of a move that failed or was cancelled and still has its team or entries on record, and forgets what a move created once it
    /// has been active for the time in which it can be removed. An active move is never taken back. A failure is logged; the next connect tries again.
    /// </summary>
    private async Task FinishUndoAsync()
    {
        if (created is null) return;
        foreach (var id in MoveIds())
        {
            try
            {
                lock (_lock) if (_running.ContainsKey(id) || _undoing.Contains(id)) continue;
                if (Load(id) is not { } rec) continue;
                if (rec.State == Active)
                {
                    if (rec.ActiveAt is { } at) created.DropIfExpired(id, at);
                }
                else if (rec.State is Failed or Restored && (rec.TeamLeft || created.Rows(id).Count > 0))
                    SaveUndone(await UndoAsync(rec, again: true).ConfigureAwait(false));
            }
            catch (Exception e) when (e is not OutOfMemoryException) { log?.Invoke($"move {id}: what it created could not be looked at ({e.GetType().Name})"); }
        }
    }

    /// <summary>Forgets what the moves created, so that it can no longer be removed as the move's. A failure is logged: the entries' time runs out by itself.</summary>
    private void DropCreated(IEnumerable<string> moveIds)
    {
        if (created is null) return;
        foreach (var id in moveIds)
            try { created.Drop(id); }
            catch (Exception e) when (e is not OutOfMemoryException) { log?.Invoke($"move {id}: the list of what it created was not cleared ({e.GetType().Name})"); }
    }
}
