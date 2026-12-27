using System.Globalization;
using System.Text.Json;
using Yawble.Core.Storage;

namespace Yawble.Core.Teams;

/// <summary>
/// A member's fetched work that does not merge cleanly with its synced branch (parked at the staging ref). <c>Repo</c>:
/// the extra repository's name, null for the team's main one. <c>Since</c>: when this conflict was first seen.
/// <c>Escalated</c> with <c>Reason</c> <c>stale</c> (unresolved longer than <see cref="TeamRepos.StaleAfter"/>) or
/// <c>idle</c> (at least <see cref="TeamRepos.IdleGrace"/> old and the member has no run going or queued and no
/// instruction waiting): the person is then asked too. <c>Line</c>: what the team is told.
/// </summary>
public sealed record MemberSyncConflict(string Member, string Branch, string? Repo, IReadOnlyList<string> Files,
    DateTimeOffset Since, bool Escalated, string? Reason, string Line);

/// <summary>
/// A team's sync as teams.syncToBase shows it. <c>Note</c>: only what the person must act on (the team branch's conflict,
/// a fetch-back that failed, an escalated member conflict), null when nothing. <c>Members</c>: every unresolved member conflict.
/// <c>Error</c>: why git could not be read this time (the note and members are then what is stored), null when it could.
/// </summary>
public sealed record TeamSyncState(string? Note, IReadOnlyList<MemberSyncConflict> Members, string? Error = null);

/// <summary>A team whose sync needs the person: one Needs You item. <c>At</c>: when it came to need the person (the bell's time).</summary>
public sealed record TeamSyncAttention(long TeamId, string Team, string Note, DateTimeOffset At);

/// <summary>A member branch whose parked work conflicts with it, as git shows it now.</summary>
internal sealed record ParkedConflict(string Branch, string Member, IReadOnlyList<string> Files, string Line);

/// <summary>
/// Member-branch conflicts the team handles. A member whose new work does not merge with its synced branch is the
/// member's to resolve: the team is told (the run's sync note carries every line), and Needs You counts it only when it
/// is escalated: unresolved longer than <see cref="StaleAfter"/>, or nobody is working it (the member is idle) once it is
/// <see cref="IdleGrace"/> old, so a conflict a run's fetch-back finds gives the Manager a wake to act first. The team
/// branch's own conflict and a fetch-back that failed for another reason are the person's at once (teams.sync_note).
/// Each conflict is kept with the time it was first seen (team_sync_conflicts, 0089), so a restart or a later sync that
/// sees it again does not restart its clock; it goes as soon as the branch contains the parked work.
/// </summary>
public sealed partial class TeamRepos
{
    /// <summary>How long a member's conflict may stay unresolved before the person is asked about it.</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(120);

    /// <summary>How old a member's conflict must be before an idle member makes it the person's.</summary>
    public static readonly TimeSpan IdleGrace = TimeSpan.FromMinutes(10);

    public const string ReasonStale = "stale", ReasonIdle = "idle";

    /// <summary>
    /// The team's members who are working or about to: a run going or queued, an instruction waiting, a host run they
    /// asked for going. A member with a conflict who is not among them is idle. Null (or a read that fails): nobody is
    /// taken to be idle.
    /// </summary>
    public Func<long, CancellationToken, Task<IReadOnlySet<string>>>? BusyMembers { get; set; }

    /// <summary>The members of a team's cards who are not idle (see <see cref="BusyMembers"/>), by name, any letter case.</summary>
    public static IReadOnlySet<string> BusyMemberNames(IEnumerable<Bus.AgentCard> cards) =>
        cards.Where(c => c.State != "idle" || c.QueuedInstructions > 0 || c.WaitingOnHostRun is not null)
            .Select(c => c.Member.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

    private sealed record ConflictRow(string Repo, string Branch, string Member, IReadOnlyList<string> Files, string Line, DateTimeOffset Since, string SinceText);

    private List<ConflictRow> ConflictRows(long teamId)
    {
        using var c = Open();
        return c.Query("SELECT repo, branch, member, files, line, since FROM team_sync_conflicts WHERE team_id = $t ORDER BY since, repo, branch;",
            r => new ConflictRow(r.GetString(0), r.GetString(1), r.GetString(2), FilesOf(r.GetString(3)), r.GetString(4), TimeOf(r.GetString(5)), r.GetString(5)),
            ("$t", teamId));
    }

    private static IReadOnlyList<string> FilesOf(string json)
    {
        try { return JsonSerializer.Deserialize<List<string>>(json) ?? []; }
        catch (JsonException) { return []; }
    }

    private DateTimeOffset TimeOf(string at) =>
        DateTimeOffset.TryParse(at, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? t.ToUniversalTime() : _clock.GetUtcNow();

    /// <summary>Keeps a member's conflict, with the time it was first seen kept when it is noted again. Fires <see cref="SyncNotesChanged"/>.</summary>
    private void NoteMemberConflict(long teamId, string? repo, ParkedConflict p)
    {
        UpsertConflict(teamId, repo ?? "", p);
        ConflictsChanged();
    }

    private void UpsertConflict(long teamId, string repo, ParkedConflict p)
    {
        using var c = Open();
        c.Exec("INSERT INTO team_sync_conflicts (team_id, repo, branch, member, files, line, since) VALUES ($t, $r, $b, $m, $f, $l, $s) "
            + "ON CONFLICT (team_id, repo, branch) DO UPDATE SET member = excluded.member, files = excluded.files, line = excluded.line;",
            ("$t", teamId), ("$r", repo), ("$b", p.Branch), ("$m", p.Member), ("$f", JsonSerializer.Serialize(p.Files)), ("$l", p.Line), ("$s", Now()));
    }

    /// <summary>A member branch now has its clone's work: its conflict, if any, is gone.</summary>
    private void ClearMemberConflict(long teamId, string? repo, string branch)
    {
        int gone;
        using (var c = Open())
            gone = c.Exec("DELETE FROM team_sync_conflicts WHERE team_id = $t AND repo = $r AND branch = $b;", ("$t", teamId), ("$r", repo ?? ""), ("$b", branch));
        if (gone > 0) ConflictsChanged();
    }

    private void ClearMemberConflicts(long teamId)
    {
        int gone;
        using (var c = Open()) gone = c.Exec("DELETE FROM team_sync_conflicts WHERE team_id = $t;", ("$t", teamId));
        if (gone > 0) ConflictsChanged();
    }

    private void ConflictsChanged()
    {
        Interlocked.Exchange(ref _conflictCount, -1);
        SyncNotesChanged?.Invoke();
        ArmStaleTimer();
    }

    /// <summary>
    /// The parked work of the team's repositories as git shows it now, by repository ("" the main one). Read-only, in
    /// the host repositories. A repository git could not read is left out, so what is kept for it is not dropped; why
    /// it could not be read is in <c>Error</c> (one line each, an extra repository's after its name), null when all were.
    /// </summary>
    private async Task<(Dictionary<string, IReadOnlyList<ParkedConflict>> Parked, string? Error)> ParkedByRepoAsync(long teamId, string mainPath, CancellationToken ct)
    {
        var byRepo = new Dictionary<string, IReadOnlyList<ParkedConflict>>(StringComparer.Ordinal);
        var errors = new List<string>();
        async Task Read(string name, string path)
        {
            try { byRepo[name] = await ParkedNotesAsync(teamId, path, ct); }
            catch (Exception e) when (e is GitException or IOException or InvalidOperationException)
            {
                _log?.Invoke($"team {teamId}: could not read the parked work in {path}: {e.Message}");
                errors.Add(name.Length == 0 ? e.Message : $"{name}: {e.Message}");
            }
        }
        await Read("", mainPath);
        foreach (var extra in ExtrasOf(teamId).Where(e => e.Writable && Directory.Exists(e.Path))) await Read(extra.Name, extra.Path);
        return (byRepo, errors.Count == 0 ? null : string.Join('\n', errors));
    }

    /// <summary>The temporary ref a clone's tip is fetched to while a parked conflict is looked at (always removed).</summary>
    private const string LookAtPrefix = "refs/sandbox/lookat/";

    /// <summary>
    /// Sync now's look at the clones: for each branch git shows as in conflict (the main repository and the writable extras),
    /// the member's clone branch is read as a realign reads it (never running git inside the clone). The parked commit still
    /// in the clone's branch: the conflict stays. Not any more (reset or amended): the staging ref is set to the clone's tip
    /// with a compare-and-swap and git judges again. A clone that cannot be read, has no such branch, whose restart is not
    /// finished, or any git error: the conflict stays, never dropped on doubt. The caller holds the team lock. Replaced: a
    /// staging ref was replaced. WhyNot: for each conflict whose clone could not be looked at, why (by repository name, "" the
    /// main one, and branch).
    /// </summary>
    private async Task<(bool Replaced, Dictionary<(string Repo, string Branch), string> WhyNot)> ReplaceGoneParkedWorkAsync(long teamId, string team, string mainPath,
        IReadOnlyDictionary<string, IReadOnlyList<ParkedConflict>> parked, CancellationToken ct)
    {
        var replaced = false;
        var whyNot = new Dictionary<(string Repo, string Branch), string>();
        foreach (var (repoName, list) in parked)
        {
            var path = repoName.Length == 0 ? mainPath : ExtrasOf(teamId).FirstOrDefault(e => e.Name == repoName)?.Path;
            if (path is null) continue;
            foreach (var conflict in list)
            {
                try
                {
                    var (done, why) = await ReplaceGoneParkedCommitAsync(teamId, team, path, repoName, conflict, ct);
                    replaced |= done;
                    if (why is not null) whyNot[(repoName, conflict.Branch)] = why;
                }
                catch (Exception e) when (e is GitException or IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    _log?.Invoke($"team {team}: {conflict.Member}'s clone was not looked at for {conflict.Branch}: {e.Message}; the conflict stays");
                    whyNot[(repoName, conflict.Branch)] = PushRefusal.OneLine(e.Message, 200);
                }
            }
        }
        return (replaced, whyNot);
    }

    /// <summary>Replaced true when the staging ref was set to the clone's tip; Why when the clone could not be looked at (the conflict stays).</summary>
    private async Task<(bool Replaced, string? Why)> ReplaceGoneParkedCommitAsync(long teamId, string team, string path, string repoName, ParkedConflict conflict, CancellationToken ct)
    {
        var branch = conflict.Branch;
        if (UnfinishedRestartOfBranch(teamId, branch) is { } unfinished) return (false, unfinished);
        var user = RepoUsers(path).FirstOrDefault(u => u.TeamId == teamId && u.Branch == branch);
        if (user is null) return (false, $"it has no clone of {branch} recorded");
        if (CloneGitDirProblem(user.ClonePath) is { } problem) return (false, problem);
        var gitDir = Path.Combine(user.ClonePath, ".git");
        var listed = await Git.FetchLocalAsync(path, ["ls-remote", StrictUploadPack, "--", gitDir, "refs/heads/" + branch], ct);
        if (listed.ExitCode != 0) return (false, PushRefusal.OneLine(listed.Stderr, 200));
        if (listed.Stdout.Split('\t', 2)[0].Trim().Length == 0) return (false, $"it has no branch {branch}");
        var staging = FetchStagingPrefix + branch;
        var oldCommit = await RevAsync(path, staging, ct);
        if (oldCommit is null) return (false, null);
        var temp = LookAtPrefix + branch;
        try
        {
            var fetched = await Git.FetchLocalAsync(path,
                ["fetch", "-q", "--no-tags", "--no-write-fetch-head", "--no-recurse-submodules", StrictUploadPack, "--", gitDir, $"+refs/heads/{branch}:{temp}"], ct);
            if (fetched.ExitCode != 0) return (false, PushRefusal.OneLine(fetched.Stderr, 200));
            var tip = await RevAsync(path, temp, ct);
            if (tip is null) return (false, "its branch could not be read");
            var contains = await Git.TryRunAsync(path, ["merge-base", "--is-ancestor", oldCommit, tip], ct);
            if (contains.ExitCode == 0) return (false, null); // the clone still has the parked commit
            if (contains.ExitCode != 1) return (false, PushRefusal.OneLine(contains.Stderr, 200)); // anything but a plain "no" is doubt
            var swapped = await Git.TryRunAsync(path, ["update-ref", "-m", "the clone's branch no longer has the parked commit", staging, tip, oldCommit], ct);
            if (swapped.ExitCode != 0) return (false, null); // the staging ref moved meanwhile: the next look sees it
            _log?.Invoke($"team {team}: {conflict.Member}'s clone no longer has the parked commit {Short(oldCommit)} of {branch}{(repoName.Length == 0 ? "" : " in " + repoName)}; the parked work is now {Short(tip)}");
            return (true, null);
        }
        finally
        {
            await Git.TryRunAsync(path, ["update-ref", "-d", temp], CancellationToken.None);
        }
    }

    /// <summary>
    /// What Sync now left standing, in plain sentences (<see cref="BranchSyncResult.Remaining"/>): one for each member conflict
    /// that is still there, naming what clears it, and one when other lines of the stored notice stay.
    /// </summary>
    private List<string> RemainingAfterSync(TeamRepo repo, IReadOnlyDictionary<string, IReadOnlyList<ParkedConflict>> parked,
        IReadOnlyDictionary<(string Repo, string Branch), string> unreadable, bool otherLinesStay)
    {
        var lines = new List<string>();
        var extras = ExtrasOf(repo.TeamId);
        foreach (var (repoName, list) in parked)
        {
            var baseBranch = repoName.Length == 0 ? repo.BaseBranch : extras.FirstOrDefault(e => e.Name == repoName)?.BaseBranch ?? repo.BaseBranch;
            foreach (var c in list)
            {
                var where = repoName.Length == 0 ? "" : " in " + repoName;
                var state = unreadable.TryGetValue((repoName, c.Branch), out var why)
                    ? $"{c.Member}'s clone could not be looked at ({why.TrimEnd('.')})"
                    : $"{c.Member}'s clone still has that work";
                lines.Add($"Sync now cannot clear {c.Member}'s conflict on {c.Branch}{where}: {state}. {c.Member} can merge {c.Branch} from the team bundle and resolve the conflicts, "
                    + $"or in Git, Tidy branches, you can realign the branch to the clone or start it again from {baseBranch}.");
            }
        }
        if (otherLinesStay) lines.Add("Sync now cannot clear the rest of the notice: do what its lines say, then press Sync now again.");
        return lines;
    }

    /// <summary>
    /// Brings the kept conflicts in line with <paramref name="parked"/>: an entry of <paramref name="snapshot"/> (read
    /// BEFORE git was) whose branch no longer conflicts, or whose repository is gone, is dropped; with <paramref name="add"/>
    /// a conflict git shows that is not kept yet is kept from now. A conflict a fetch-back notes meanwhile is not in the
    /// snapshot, so it is never dropped here. Fires <see cref="SyncNotesChanged"/> when something changed.
    /// </summary>
    private void ReconcileConflicts(long teamId, IReadOnlyList<ConflictRow> snapshot, IReadOnlyDictionary<string, IReadOnlyList<ParkedConflict>> parked, bool add)
    {
        var repos = new HashSet<string>(ExtrasOf(teamId).Where(e => e.Writable).Select(e => e.Name), StringComparer.Ordinal) { "" };
        var changed = false;
        foreach (var row in snapshot)
        {
            var resolved = !repos.Contains(row.Repo)
                || (parked.TryGetValue(row.Repo, out var now) && !now.Any(p => p.Branch == row.Branch));
            if (!resolved) continue;
            using var c = Open();
            // Only the conflict that was read: one noted again since (a new since) is not this one.
            changed |= c.Exec("DELETE FROM team_sync_conflicts WHERE team_id = $t AND repo = $r AND branch = $b AND since = $s;",
                ("$t", teamId), ("$r", row.Repo), ("$b", row.Branch), ("$s", row.SinceText)) > 0;
        }
        if (add)
            foreach (var (repo, list) in parked)
                foreach (var p in list)
                {
                    var kept = snapshot.FirstOrDefault(r => r.Repo == repo && r.Branch == p.Branch);
                    if (kept is not null && kept.Line == p.Line && kept.Member == p.Member) continue;
                    UpsertConflict(teamId, repo, p);
                    changed = true;
                }
        if (changed) ConflictsChanged();
    }

    /// <summary>
    /// teams.syncToBase's sync state. Every read looks at git again (read-only, as a sync does): a member's entry, and a
    /// note line about parked work (<see cref="ReconcileSyncNoteAsync"/>), goes as soon as its branch contains the parked work, without a sync. With the team's setting on, parked work git shows that
    /// is not kept yet is kept from now. A git read that fails never fails the answer: what is stored is shown, with
    /// git's message in <see cref="TeamSyncState.Error"/>.
    /// </summary>
    public async Task<TeamSyncState> SyncStateAsync(long teamId, CancellationToken ct = default)
    {
        var snapshot = ConflictRows(teamId);
        var on = SyncsToBase(teamId);
        string? error = null;
        // The note's lines about parked work are looked at again too: one whose state is gone goes without a sync.
        if (RepoOf(teamId) is { } noted && SyncNote(teamId) is not null && Directory.Exists(noted.Path))
            await TryReconcileSyncNoteAsync(teamId, noted.Path, ct);
        if (RepoOf(teamId) is { } repo && (snapshot.Count > 0 || on) && Directory.Exists(repo.Path))
        {
            try
            {
                var (parked, failed) = await ParkedByRepoAsync(teamId, repo.Path, ct);
                error = failed;
                ReconcileConflicts(teamId, snapshot, parked, add: on);
            }
            catch (GitException e)
            {
                _log?.Invoke($"team {teamId}: could not read the parked work: {e.Message}");
                error = e.Message;
            }
        }
        var (note, members, _) = await EvaluateAsync(teamId, SyncNote(teamId), null, ConflictRows(teamId), ct);
        ArmStaleTimer();
        return new TeamSyncState(note, members, error);
    }

    /// <summary>
    /// The teams whose sync needs the person now, each one Needs You item: its stored note (the team branch's conflict, a
    /// fetch-back that failed) and its escalated member conflicts. An archived team counts nothing. No git runs.
    /// </summary>
    public async Task<IReadOnlyList<TeamSyncAttention>> SyncNotesAsync(CancellationToken ct = default)
    {
        List<(long Id, string Name, string? Note, string? At)> teams;
        using (var c = Open())
            teams = c.Query("SELECT id, name, sync_note, sync_note_at FROM teams WHERE archived_at IS NULL "
                + "AND (sync_note IS NOT NULL OR id IN (SELECT team_id FROM team_sync_conflicts)) ORDER BY id;",
                r => (r.GetInt64(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3)));
        var list = new List<TeamSyncAttention>();
        foreach (var t in teams)
        {
            var (note, _, at) = await EvaluateAsync(t.Id, t.Note, t.At, ConflictRows(t.Id), ct);
            if (note is not null) list.Add(new TeamSyncAttention(t.Id, t.Name, note, at ?? _clock.GetUtcNow()));
        }
        ArmStaleTimer();
        return list;
    }

    /// <summary>
    /// A team's note for the person (its stored lines, then each escalated member conflict with why), its member
    /// conflicts, and when the newest of the note's items came to need the person.
    /// </summary>
    private async Task<(string? Note, List<MemberSyncConflict> Members, DateTimeOffset? At)> EvaluateAsync(
        long teamId, string? stored, string? storedAt, IReadOnlyList<ConflictRow> rows, CancellationToken ct)
    {
        var now = _clock.GetUtcNow();
        IReadOnlySet<string>? busy = null;
        if (rows.Count > 0 && BusyMembers is { } read)
        {
            try { busy = await read(teamId, ct); }
            catch (Exception e) when (e is InvalidOperationException or ObjectDisposedException or Microsoft.Data.Sqlite.SqliteException)
            {
                busy = null; // not knowing who works is not "nobody works"
            }
        }
        var lines = PersonLines(stored);
        DateTimeOffset? at = lines.Count > 0 && storedAt is not null ? TimeOf(storedAt) : lines.Count > 0 ? now : null;
        var members = new List<MemberSyncConflict>();
        foreach (var r in rows)
        {
            var reason = now - r.Since > StaleAfter ? ReasonStale
                : r.Since + IdleGrace <= now && busy is not null && !busy.Contains(r.Member) ? ReasonIdle
                : null;
            members.Add(new MemberSyncConflict(r.Member, r.Branch, r.Repo.Length == 0 ? null : r.Repo, r.Files, r.Since, reason is not null, reason, r.Line));
            if (reason is null) continue;
            lines.Add(r.Line + " " + ReasonText(reason, r.Member));
            var since = r.Since + (reason == ReasonStale ? StaleAfter : IdleGrace);
            if (at is null || since > at) at = since;
        }
        return (lines.Count == 0 ? null : string.Join('\n', lines), members, at);
    }

    /// <summary>Why an escalated member conflict is asked of the person, in plain words.</summary>
    public static string ReasonText(string reason, string member) => reason == ReasonStale
        ? $"Unresolved for over {Span(StaleAfter)}."
        : $"{member} has no run going or queued, so the team has stopped handling it.";

    private static string Span(TimeSpan t) => t.TotalMinutes % 60 == 0
        ? $"{(int)t.TotalHours} hour{((int)t.TotalHours == 1 ? "" : "s")}"
        : $"{(int)t.TotalMinutes} minutes";

    /// <summary>
    /// The stored note's lines the person must act on. A line an older version kept there about a member's parked work
    /// is the team's (it is in the member conflicts, from the next read of git), so it is passed over.
    /// </summary>
    private static List<string> PersonLines(string? stored) => stored is null ? []
        : [.. stored.Split('\n', StringSplitOptions.RemoveEmptyEntries).Where(l => !IsParkedLine(l))];

    private static bool IsParkedLine(string line) =>
        line.Contains("'s new work on ", StringComparison.Ordinal) && line.Contains(" does not merge cleanly with the synced ", StringComparison.Ordinal);

    // ------------------------------------------------------------------ escalations that come with time or idleness

    private int _conflictCount = -1;
    private int _checking;
    private volatile bool _checkAgain;
    private string? _escalationsSeen;
    private readonly Lock _staleLock = new();
    private ITimer? _staleTimer;
    private DateTimeOffset? _staleDue;

    /// <summary>
    /// Looks again at what Needs You counts for the teams' syncs; fires <see cref="SyncNotesChanged"/> when it differs from
    /// the last look (a conflict passed <see cref="IdleGrace"/> or <see cref="StaleAfter"/>, or its member went idle or came
    /// back). Returns whether it fired.
    /// </summary>
    public async Task<bool> CheckEscalationsAsync(CancellationToken ct = default)
    {
        var notes = await SyncNotesAsync(ct);
        var seen = string.Join('\u0001', notes.Select(n => n.TeamId.ToString(CultureInfo.InvariantCulture) + ":" + n.Note));
        lock (_staleLock)
        {
            if (seen == _escalationsSeen) return false;
            _escalationsSeen = seen;
        }
        SyncNotesChanged?.Invoke();
        return true;
    }

    /// <summary>
    /// The bus moved (a run started or ended, an instruction came or went): when a member conflict is kept, whether one
    /// is escalated may have changed with it, so it is looked at again in the background. Answers at once.
    /// </summary>
    public void NoteBusMoved()
    {
        if (KeptConflicts() == 0) return;
        _checkAgain = true;
        if (Interlocked.Exchange(ref _checking, 1) == 1) return;
        _ = Task.Run(async () =>
        {
            try
            {
                while (_checkAgain)
                {
                    _checkAgain = false;
                    await CheckEscalationsAsync();
                }
            }
            catch (Exception e) when (e is InvalidOperationException or ObjectDisposedException or Microsoft.Data.Sqlite.SqliteException)
            {
                _log?.Invoke($"the teams' sync escalations were not looked at again: {e.Message}");
            }
            finally
            {
                Volatile.Write(ref _checking, 0);
            }
            if (_checkAgain) NoteBusMoved(); // a move that came while this look was ending
        });
    }

    /// <summary>How many member conflicts are kept (one statement, then remembered until one is noted or cleared).</summary>
    private int KeptConflicts()
    {
        var n = Volatile.Read(ref _conflictCount);
        if (n >= 0) return n;
        try
        {
            using var c = Open();
            n = (int)c.ScalarLong("SELECT COUNT(*) FROM team_sync_conflicts;");
        }
        catch (Microsoft.Data.Sqlite.SqliteException) { return 0; }
        Interlocked.CompareExchange(ref _conflictCount, n, -1);
        return n;
    }

    /// <summary>
    /// When the next kept conflict passes <see cref="IdleGrace"/> (an idle member's may then escalate) or
    /// <see cref="StaleAfter"/> (null when none is still under either).
    /// </summary>
    public DateTimeOffset? NextEscalationAt()
    {
        var now = _clock.GetUtcNow();
        List<string> sinces;
        using (var c = Open()) sinces = c.Query("SELECT since FROM team_sync_conflicts;", r => r.GetString(0));
        return sinces.Select(TimeOf).SelectMany(s => new[] { s + IdleGrace, s + StaleAfter })
            .Where(d => d >= now).Order().Select(d => (DateTimeOffset?)d).FirstOrDefault();
    }

    /// <summary>
    /// A timer on this TeamRepos' clock for the next conflict to pass <see cref="IdleGrace"/> or <see cref="StaleAfter"/>:
    /// it looks again then, so the counts change without a sync or a read.
    /// </summary>
    private void ArmStaleTimer()
    {
        DateTimeOffset? due;
        try { due = NextEscalationAt(); }
        catch (Microsoft.Data.Sqlite.SqliteException) { return; }
        lock (_staleLock)
        {
            if (due == _staleDue && (_staleTimer is not null || due is null)) return;
            _staleTimer?.Dispose();
            _staleTimer = null;
            _staleDue = due;
            if (due is null) return;
            // A second past the limit: "over" the limit when it fires.
            var wait = due.Value - _clock.GetUtcNow() + TimeSpan.FromSeconds(1);
            _staleTimer = _clock.CreateTimer(_ => OnStaleTimer(), null, wait < TimeSpan.Zero ? TimeSpan.Zero : wait, Timeout.InfiniteTimeSpan);
        }
    }

    private void OnStaleTimer()
    {
        lock (_staleLock)
        {
            _staleTimer?.Dispose();
            _staleTimer = null;
            _staleDue = null;
        }
        _ = Task.Run(async () =>
        {
            try { await CheckEscalationsAsync(); }
            catch (Exception e) when (e is InvalidOperationException or ObjectDisposedException or Microsoft.Data.Sqlite.SqliteException)
            {
                _log?.Invoke($"the teams' sync escalations were not looked at again: {e.Message}");
            }
        });
    }
}
