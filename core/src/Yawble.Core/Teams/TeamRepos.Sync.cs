using Yawble.Core.Storage;

namespace Yawble.Core.Teams;

/// <summary>
/// What bringing a team's branches up to its base branch did. <c>Outcome</c>: <c>off</c> (the team's setting is
/// off: nothing was touched), <c>no-base</c> (the repository has no base branch yet), <c>in-step</c> (nothing was behind),
/// <c>synced</c> (<c>Moved</c> names the branches that moved) or <c>conflict</c> (the team branch could not be brought up:
/// <c>Conflicts</c> names the files). <c>Note</c> is what the run's instruction says: every line, the team branch's conflict
/// and each member's parked work; Needs You counts only what the person must act on (<see cref="TeamRepos.SyncNotesAsync"/>).
/// </summary>
public sealed record BranchSyncResult(string Outcome, string BaseBranch, string? BaseSha, int Behind,
    IReadOnlyList<string> Moved, IReadOnlyList<string> Conflicts, string? Note)
{
    public static BranchSyncResult Off(string baseBranch) => new("off", baseBranch, null, 0, [], [], null);

    /// <summary>The commits the team branch received from the base, newest first (empty when nothing came in).</summary>
    public IReadOnlyList<CommitRow> Incoming { get; init; } = [];

    public int IncomingCount { get; init; }

    public bool IncomingTruncated { get; init; }

    /// <summary>The from/to of <see cref="Incoming"/>: the team branch before, and the base it was brought to.</summary>
    public CommitRangeRef? IncomingRange { get; init; }

    /// <summary>
    /// What Sync now left standing, as plain sentences saying what clears each: a member's conflict its clone still has (or
    /// that the clone could not be looked at for), and the rest of the stored notice. Empty when nothing is left, and for a
    /// sync that is not Sync now. The team branch's own conflict is in <c>Note</c> and is not repeated here.
    /// </summary>
    public IReadOnlyList<string> Remaining { get; init; } = [];
}

/// <summary>
/// Sync before new work: before a deliverable's first run the host brings the team branch, and every member
/// branch, up to the base branch INSIDE THE HOST-OWNED team repository, then refreshes the shared view. Member clones
/// are never touched (no git runs inside a clone): a clone fetches its synced branch from the bundle, or is made from it.
/// The merge is computed in the object database (<c>merge-tree --write-tree</c>) and the branch moved with a
/// compare-and-swap <c>update-ref</c>, so a conflict changes nothing; nothing is rebased, forced or pushed, and the base
/// branch and the person's checkout never move.
/// </summary>
public sealed partial class TeamRepos
{
    /// <summary>Per team, on by default (0034): bring branches up to the base before new work.</summary>
    public bool SyncsToBase(long teamId)
    {
        using var c = Open();
        return c.Scalar("SELECT sync_to_base FROM teams WHERE id = $t;", ("$t", teamId)) is not long v || v != 0;
    }

    public void SetSyncsToBase(long teamId, bool on)
    {
        Exec("UPDATE teams SET sync_to_base = $v WHERE id = $t;", ("$v", on ? 1 : 0), ("$t", teamId));
        if (on) return;
        // Nothing is synced, so there is nothing to be asked about, and nothing the team is handling either.
        ClearMemberConflicts(teamId);
        SetSyncNote(teamId, null);
    }

    /// <summary>
    /// The text the team's syncs and fetch-backs left as it is stored: the team branch's conflict and fetch-backs that
    /// failed (null when there is none). What counts for the person is <see cref="SyncNotesAsync"/> and <see cref="SyncStateAsync"/>.
    /// </summary>
    public string? SyncNote(long teamId)
    {
        using var c = Open();
        return c.Scalar("SELECT sync_note FROM teams WHERE id = $t;", ("$t", teamId)) as string;
    }

    private void SetSyncNote(long teamId, string? note)
    {
        using (var c = Open())
        {
            // sync_note_at moves only when the text changes: the bell keeps a note's time while it says the same.
            c.Exec("UPDATE teams SET sync_note_at = CASE WHEN $n IS NULL THEN NULL WHEN sync_note IS $n THEN sync_note_at ELSE $a END, sync_note = $n WHERE id = $t;",
                ("$n", (object?)note ?? DBNull.Value), ("$a", Now()), ("$t", teamId));
        }
        SyncNotesChanged?.Invoke();
    }

    /// <summary>
    /// Called when what a team's sync asks of the person or its team may have changed: a note written or cleared, a
    /// member's conflict noted or cleared, or an escalation reached (its time passed, or the member went idle). It answers at once.
    /// </summary>
    public Action? SyncNotesChanged { get; set; }

    /// <summary>Adds a line to the team's note (a fetch-back that could not bring a clone's work in), once.</summary>
    internal void AddSyncNote(long teamId, string line)
    {
        var note = SyncNote(teamId);
        // Whole lines only: an extra repository's line ends with the text of the main one's. The text may be several lines
        // (git's own error), and a rewrite of the note drops the empty ones.
        static string Whole(string text) => $"\n{string.Join('\n', text.Split('\n', StringSplitOptions.RemoveEmptyEntries))}\n";
        if (note is not null && Whole(note).Contains(Whole(line), StringComparison.Ordinal)) return;
        SetSyncNote(teamId, note is null ? line : note + "\n" + line);
    }

    /// <summary>
    /// What the person and the Manager are told when the Manager clone's base branch could not be brought in because the team
    /// repository's base moved on (the two diverged): nothing was merged or dropped, the clone's tip waits at the staging ref.
    /// </summary>
    public static string BaseNotLandedText(string baseBranch, string baseSha) =>
        $"{baseBranch} not landed: the base moved to {Short7(baseSha)}; merge it into the team branch and move {baseBranch} again";

    /// <summary>A line about a parked base as the note keeps it: an extra repository's starts with its name; the main one's (<paramref name="repo"/> empty) is as it is.</summary>
    private static string InRepo(string repo, string line) => repo.Length == 0 ? line : $"{repo}: {line}";

    private static bool IsBaseNotLandedLine(string line, string repo, string baseBranch) =>
        line.StartsWith(InRepo(repo, baseBranch + " not landed: the base moved to "), StringComparison.Ordinal);

    /// <summary>Replaces one repository's base-not-landed line (any earlier sha) with <paramref name="line"/>, or drops it when null.</summary>
    private void SetBaseNotLanded(long teamId, string repo, string baseBranch, string? line)
    {
        var kept = (SyncNote(teamId) ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries).Where(l => !IsBaseNotLandedLine(l, repo, baseBranch)).ToList();
        if (line is not null) kept.Add(line);
        var next = kept.Count == 0 ? null : string.Join('\n', kept);
        if (next != SyncNote(teamId)) SetSyncNote(teamId, next);
    }

    /// <summary>
    /// The base-not-landed line while the Manager clone's base tip waits at the staging ref and the team repository's base
    /// is not an ancestor of it (they diverged); null once the base has caught up or nothing is parked. <paramref name="repo"/>
    /// is the extra repository's name, empty for the main one.
    /// </summary>
    private async Task<string?> BaseNotLandedLineAsync(string path, string baseBranch, CancellationToken ct, string repo = "")
    {
        var parked = await RevAsync(path, FetchStagingPrefix + baseBranch, ct);
        var current = await RevAsync(path, "refs/heads/" + baseBranch, ct);
        if (parked is null || current is null || parked == current) return null;
        if (await IsAncestorAsync(path, parked, current, ct) || await IsAncestorAsync(path, current, parked, ct)) return null;
        return InRepo(repo, BaseNotLandedText(baseBranch, current));
    }

    // ------------------------------------------------------------------ the note's lines about parked work, looked at again

    /// <summary>
    /// A note line about a branch's tip parked at refs/sandbox/fetch/&lt;branch&gt;, by its opening words:
    /// "&lt;branch&gt; not landed: ", "&lt;branch&gt; is checked out in ", "&lt;branch&gt; moved while ", each after
    /// "&lt;repository&gt;: " when it is about an extra repository's base. Any other line is None.
    /// </summary>
    private enum ParkedLineKind { None, NotLanded, CheckedOut, MovedWhile }

    private static (ParkedLineKind Kind, string Repo, string Branch) ParkedLineOf(string line)
    {
        var repo = "";
        var space = line.IndexOf(' ');
        // Neither a branch nor a repository's name holds ':', so a first word ending in one names the repository.
        if (space > 1 && line[space - 1] == ':')
        {
            repo = line[..(space - 1)];
            line = line[(space + 1)..];
            space = line.IndexOf(' ');
        }
        if (space <= 0) return (ParkedLineKind.None, "", "");
        var rest = line.AsSpan(space);
        var kind = rest.StartsWith(" not landed: ", StringComparison.Ordinal) ? ParkedLineKind.NotLanded
            : rest.StartsWith(" is checked out in ", StringComparison.Ordinal) ? ParkedLineKind.CheckedOut
            : rest.StartsWith(" moved while ", StringComparison.Ordinal) ? ParkedLineKind.MovedWhile
            : ParkedLineKind.None;
        return (kind, repo, line[..space]);
    }

    /// <summary>
    /// Drops every line about <paramref name="branch"/>'s parked tip in one repository (<paramref name="repo"/>, empty for
    /// the main one): its work has landed, or the clone's is level with it. The caller holds the team lock.
    /// </summary>
    private void DropParkedLines(long teamId, string repo, string branch)
    {
        var note = SyncNote(teamId);
        if (note is null) return;
        var kept = note.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Where(l => ParkedLineOf(l) is var p && (p.Kind == ParkedLineKind.None || p.Branch != branch || p.Repo != repo)).ToList();
        var next = kept.Count == 0 ? null : string.Join('\n', kept);
        if (next != note) SetSyncNote(teamId, next);
    }

    /// <summary>
    /// Looks at each line of the team's note about parked work again (a fetch-back, a sync, a Git dialog or banner read):
    /// a line whose branch now equals or contains its parked tip, or with nothing parked any more, is dropped; a base
    /// not landed gets the base's sha as it is now. Other lines, and member conflicts (kept apart), are left as they are.
    /// </summary>
    public Task ReconcileSyncNoteAsync(long teamId, string repoPath, CancellationToken ct = default) =>
        WithTeamLock(teamId, async () =>
        {
            await ReconcileSyncNoteLockedAsync(teamId, repoPath, ct);
            return true;
        }, ct);

    /// <summary>As <see cref="ReconcileSyncNoteAsync"/>, only when the team lock is free: the next read looks again otherwise.</summary>
    private async Task TryReconcileSyncNoteAsync(long teamId, string repoPath, CancellationToken ct)
    {
        var gate = _teamLocks.GetOrAdd(teamId, _ => new SemaphoreSlim(1, 1));
        if (!await gate.WaitAsync(TimeSpan.Zero, ct)) return;
        try
        {
            await ReconcileSyncNoteLockedAsync(teamId, repoPath, ct);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task ReconcileSyncNoteLockedAsync(long teamId, string repoPath, CancellationToken ct)
    {
        var note = SyncNote(teamId);
        if (note is null) return;
        var kept = new List<string>();
        foreach (var line in note.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            if (await ReconciledLineAsync(teamId, repoPath, line, ct) is { } now && !kept.Contains(now)) kept.Add(now);
        var next = kept.Count == 0 ? null : string.Join('\n', kept);
        if (next != note) SetSyncNote(teamId, next);
    }

    /// <summary>
    /// <paramref name="line"/> as it should stand now: null once its state is gone (see <see cref="ReconcileSyncNoteAsync"/>).
    /// A line about something else, or one git cannot read for, is kept as it is.
    /// </summary>
    private async Task<string?> ReconciledLineAsync(long teamId, string mainPath, string line, CancellationToken ct)
    {
        var (kind, repo, branch) = ParkedLineOf(line);
        if (kind == ParkedLineKind.None) return line;
        try
        {
            // A named line is its extra repository's only. An unnamed one about the main repository's base is the main
            // repository's only; about a member's branch, it can be in any of them.
            IEnumerable<string> paths;
            if (repo.Length > 0)
            {
                if (ExtrasOf(teamId).FirstOrDefault(e => e.Writable && e.Name == repo) is not { } extra) return null;
                if (!Directory.Exists(extra.Path)) return line;
                paths = [extra.Path];
            }
            else paths = branch == RepoOf(teamId)?.BaseBranch ? [mainPath] : ParkedRepoPaths(teamId, mainPath);
            // The diverged base: the same check as the sync's, with the base's sha as it is now.
            if (kind == ParkedLineKind.NotLanded && IsBaseNotLandedLine(line, repo, branch))
                return await BaseNotLandedLineAsync(repo.Length > 0 ? paths.First() : mainPath, branch, ct, repo);
            foreach (var path in paths)
                if (await HoldsParkedTipAsync(path, branch, ct)) return line;
            return null;
        }
        catch (Exception e) when (e is GitException or IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            _log?.Invoke($"team {teamId}: the note line about {branch} was not looked at again: {e.Message}");
            return line;
        }
    }

    /// <summary>The repositories a note line's parked tip can be in: the team's main one and its writable extras.</summary>
    private IEnumerable<string> ParkedRepoPaths(long teamId, string mainPath) =>
        new[] { mainPath }.Concat(ExtrasOf(teamId).Where(e => e.Writable).Select(e => e.Path)).Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase);

    /// <summary>Whether <paramref name="branch"/> still lacks the tip parked for it at refs/sandbox/fetch/&lt;branch&gt;.</summary>
    private async Task<bool> HoldsParkedTipAsync(string path, string branch, CancellationToken ct)
    {
        var parked = await RevAsync(path, FetchStagingPrefix + branch, ct);
        if (parked is null) return false;
        var current = await RevAsync(path, "refs/heads/" + branch, ct);
        if (current is null || current == parked) return false;
        return !await IsAncestorAsync(path, parked, current, ct);
    }

    /// <summary>
    /// The stored note's lines about parked work a sync does not write itself (a branch checked out, one that moved
    /// meanwhile, a base not landed for another reason), each looked at again: those whose state still holds.
    /// </summary>
    private async Task<List<string>> HeldParkedLinesAsync(long teamId, string path, CancellationToken ct)
    {
        var held = new List<string>();
        foreach (var line in (SyncNote(teamId) ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var (kind, repo, branch) = ParkedLineOf(line);
            if (kind == ParkedLineKind.None || (kind == ParkedLineKind.NotLanded && IsBaseNotLandedLine(line, repo, branch))) continue;
            if (await ReconciledLineAsync(teamId, path, line, ct) is { } now && !held.Contains(now)) held.Add(now);
        }
        return held;
    }

    /// <summary>The "Sync now" button: the same sync, on demand, whatever the team's setting says.</summary>
    public Task<BranchSyncResult> SyncNowAsync(long teamId, string team, CancellationToken ct = default) =>
        SyncBranchesAsync(teamId, team, "now", ct, force: true, lookAtClones: true);

    /// <summary>
    /// Brings the team branch and the member branches up to the base branch (see the type's remarks).
    /// <paramref name="label"/> names the deliverable in the merge commit: "Sync main into team/x before deliverable #N".
    /// With the team's setting off (and not <paramref name="force"/>) nothing is touched.
    /// </summary>
    public async Task<BranchSyncResult> SyncBranchesAsync(long teamId, string team, string label, CancellationToken ct = default, bool force = false, bool lookAtClones = false)
    {
        var repo = await EnsureTeamRepoAsync(teamId, team, ct);
        if (!force && !SyncsToBase(teamId)) return BranchSyncResult.Off(repo.BaseBranch);
        return await WithTeamLock(teamId, () => SyncLockedAsync(repo, team, label, lookAtClones, ct), ct);
    }

    private async Task<BranchSyncResult> SyncLockedAsync(TeamRepo repo, string team, string label, bool lookAtClones, CancellationToken ct)
    {
        var path = repo.Path;
        var baseName = repo.BaseBranch;
        if (await OriginUrlAsync(path, ct) is not null)
        {
            if (AppCloned(path)) await RefreshFromOriginAsync(path, baseName, ct);
            else
            {
                var fetched = await Pusher.RunAsync(path, ["fetch", "-q", "--no-tags", "origin"], ct);
                if (fetched.ExitCode != 0) _log?.Invoke($"team {team}: could not fetch origin before the sync: {PersonGitPush.Redact(fetched.Stderr)}");
            }
        }
        var local = await RevAsync(path, "refs/heads/" + baseName, ct);
        var remote = await OriginUrlAsync(path, ct) is null ? null : await RevAsync(path, "refs/remotes/origin/" + baseName, ct);
        // The same starting point as Merge to main: origin's base when the local one is only behind it. The person's own
        // base branch never moves here.
        var target = remote is not null && (local is null || local == remote || await IsAncestorAsync(path, local, remote, ct)) ? remote : local;
        if (target is null) return new BranchSyncResult("no-base", baseName, null, 0, [], [], null);

        var teamBranch = TeamBranchFor(team);
        var branches = new List<string>();
        var teamBefore = await RevAsync(path, "refs/heads/" + teamBranch, ct);
        if (teamBefore is not null) branches.Add(teamBranch);
        // This team's member branches only (members/<team>/*, and an old-style one a member is still on).
        // A branch whose restart is not finished is left as it is: a merge commit on it would carry the old commits back.
        foreach (var (memberBranch, _) in await TeamMemberBranchesAsync(repo.TeamId, team, path, legacyInUseOnly: true, ct))
        {
            if (UnfinishedRestartOfBranch(repo.TeamId, memberBranch) is { } open) _log?.Invoke($"team {team}: {memberBranch} is not synced: {open}");
            else branches.Add(memberBranch);
        }

        var checkedOut = await CurrentBranchAsync(path, ct);
        var moved = new List<string>();
        var behindTeam = 0;
        IReadOnlyList<string> conflicts = [];
        var teamConflict = false;
        foreach (var branch in branches)
        {
            if (branch == checkedOut || await CheckedOutAnywhereAsync(path, branch, ct) is not null)
            {
                var where = await CheckedOutAnywhereAsync(path, branch, ct) ?? path;
                var tip = await RevAsync(path, "refs/heads/" + branch, ct);
                if (tip is not null && await IsAncestorAsync(path, target, tip, ct)) continue; // already has the base
                // Only a clean worktree and a fast-forward move it, in place; a branch with work of its own needs a merge commit, which is not made under a checked-out branch.
                var why = tip is not null && await IsAncestorAsync(path, tip, target, ct)
                    ? await FastForwardCheckedOutAsync(branch, where, target, $"{baseName} is at {Short(target)}", ct)
                    : $"{branch} is checked out in {where} and has work of its own, so it is not synced";
                if (why is null) moved.Add(branch);
                else _log?.Invoke($"team {team}: {why}");
                continue;
            }
            var (outcome, behind, files) = await BringBranchUpAsync(path, branch, target, $"Sync {baseName} into {branch} before deliverable #{label}", ct);
            if (outcome == SyncStep.Moved) moved.Add(branch);
            if (branch == teamBranch && outcome == SyncStep.Conflict)
            {
                teamConflict = true;
                behindTeam = behind;
                conflicts = files;
            }
            else if (outcome == SyncStep.Conflict)
            {
                _log?.Invoke($"team {team}: {branch} does not merge cleanly with {baseName} ({string.Join(", ", files)}); left as it was");
            }
        }

        // The shared view and its bundle always follow the repository, so members fetch what the host now has.
        await TryUpdateSharedLockedAsync(team, repo, ct);

        // Clone work an earlier fetch-back could not bring in (it conflicts with its synced branch) is still said to the
        // team, until the member merges and the next fetch-back lands it. It is kept apart from the person's note: the
        // person is asked only when it is escalated (see TeamRepos.SyncConflicts.cs).
        var snapshot = ConflictRows(repo.TeamId);
        var (parkedByRepo, _) = await ParkedByRepoAsync(repo.TeamId, path, ct);
        // Sync now: a conflict about work the member's clone no longer has is not left standing.
        var unreadable = new Dictionary<(string Repo, string Branch), string>();
        if (lookAtClones)
        {
            var (replaced, whyNot) = await ReplaceGoneParkedWorkAsync(repo.TeamId, team, path, parkedByRepo, ct);
            unreadable = whyNot;
            if (replaced) (parkedByRepo, _) = await ParkedByRepoAsync(repo.TeamId, path, ct);
        }
        ReconcileConflicts(repo.TeamId, snapshot, parkedByRepo, add: true);
        var parked = parkedByRepo.Values.SelectMany(p => p.Select(c => c.Line)).ToList();
        // The Manager clone's base that could not be landed stays asked while the two still diverge, repository by repository.
        var baseLines = await BaseNotLandedLinesAsync(repo.TeamId, path, baseName, ct);
        string? Joined(string? first) => string.Join('\n', new[] { first }.Concat(baseLines).Concat(parked).Where(n => n is not null)) is { Length: > 0 } j ? j : null;
        // The person's other lines about parked work stay while their state holds; the rest of the note is this sync's.
        var held = await HeldParkedLinesAsync(repo.TeamId, path, ct);
        string? PersonNote(string? first) => string.Join('\n', new[] { first }.Concat(baseLines).Concat(held).Where(n => n is not null)) is { Length: > 0 } p ? p : null;

        IReadOnlyList<string> remaining = !lookAtClones ? [] : RemainingAfterSync(repo, parkedByRepo, unreadable, baseLines.Count > 0 || held.Count > 0);
        if (teamConflict)
        {
            var note = $"{teamBranch} is {behindTeam} commit{(behindTeam == 1 ? "" : "s")} behind {baseName} and could not be synced automatically "
                + $"(conflicts in: {string.Join(", ", conflicts)}). Merge {baseName} into it first and resolve the conflicts before other work.";
            SetSyncNote(repo.TeamId, PersonNote(note));
            _log?.Invoke($"team {team}: {note}");
            return new BranchSyncResult("conflict", baseName, target, behindTeam, moved, conflicts, Joined(note)) { Remaining = remaining };
        }
        SetSyncNote(repo.TeamId, PersonNote(null));
        if (moved.Count > 0) _log?.Invoke($"team {team}: brought {string.Join(", ", moved)} up to {baseName} at {Short(target)}");
        var result = new BranchSyncResult(moved.Count > 0 ? "synced" : "in-step", baseName, target, 0, moved, [], Joined(null)) { Remaining = remaining };
        if (teamBefore is null || !moved.Contains(teamBranch)) return result;
        // What came in to the team branch: the base's commits it did not have before.
        var incoming = await Previews.ListAsync(path, target, [teamBefore], GitPreviews.DefaultLimit, ct);
        return result with
        {
            Incoming = incoming.Commits, IncomingCount = incoming.Count, IncomingTruncated = incoming.Truncated,
            IncomingRange = new CommitRangeRef(teamBefore, target),
        };
    }

    /// <summary>
    /// The base-not-landed line of each repository set to never whose bases diverged: the main one's, then each writable
    /// extra's. An extra git cannot read keeps the line it has.
    /// </summary>
    private async Task<List<string>> BaseNotLandedLinesAsync(long teamId, string mainPath, string mainBase, CancellationToken ct)
    {
        var lines = new List<string>();
        if (NoPullRequests(teamId, null) && await BaseNotLandedLineAsync(mainPath, mainBase, ct) is { } main) lines.Add(main);
        foreach (var extra in ExtrasOf(teamId).Where(e => e.Writable && NoPullRequests(teamId, e.Name)))
        {
            try
            {
                if (!Directory.Exists(extra.Path)) throw new IOException($"its folder {extra.Path} is not there");
                if (await BaseNotLandedLineAsync(extra.Path, extra.BaseBranch, ct, extra.Name) is { } line) lines.Add(line);
            }
            catch (Exception e) when (e is GitException or IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                _log?.Invoke($"team {teamId}: the base of {extra.Name} was not looked at: {e.Message}");
                lines.AddRange((SyncNote(teamId) ?? "").Split('\n').Where(l => IsBaseNotLandedLine(l, extra.Name, extra.BaseBranch)));
            }
        }
        return lines;
    }

    private enum SyncStep { InStep, Moved, Conflict, Raced }

    /// <summary>
    /// Brings one branch up to <paramref name="target"/>: nothing when it has it; a fast-forward when the branch has no
    /// work of its own; otherwise a merge commit, only when the merge is clean. Never touches a file or ref on a conflict.
    /// </summary>
    private async Task<(SyncStep Outcome, int Behind, IReadOnlyList<string> Files)> BringBranchUpAsync(
        string path, string branch, string target, string message, CancellationToken ct)
    {
        var sha = await RevAsync(path, "refs/heads/" + branch, ct);
        if (sha is null) return (SyncStep.InStep, 0, []);
        if (await IsAncestorAsync(path, target, sha, ct)) return (SyncStep.InStep, 0, []);
        var behind = await CountAsync(path, target, sha, ct);
        string next;
        if (await IsAncestorAsync(path, sha, target, ct)) next = target;
        else
        {
            var (tree, files) = await MergeTreeAsync(path, sha, target, ct);
            if (tree is null) return (SyncStep.Conflict, behind, files);
            next = await Git.RunAsync(path, ct, "-c", "user.name=" + ManagedIdentityName, "-c", "user.email=" + ManagedIdentityEmail,
                "commit-tree", tree, "-p", sha, "-p", target, "-m", message);
        }
        var update = await Git.TryRunAsync(path, ["update-ref", "-m", "branch sync", "refs/heads/" + branch, next, sha], ct);
        return update.ExitCode == 0 ? (SyncStep.Moved, behind, []) : (SyncStep.Raced, behind, []);
    }

    /// <summary>
    /// The base-branch commit a member's branch was built on: the newest base commit the branch contains (as the team
    /// repository has it), or the base branch's tip when the member has no branch yet (its clone is made from the base).
    /// </summary>
    public async Task<string?> CloneBaseCommitAsync(string repoPath, string baseBranch, string memberBranch, CancellationToken ct)
    {
        return await CloneBaseCommitAsync(repoPath, baseBranch, memberBranch, clonePath: null, ct);
    }

    /// <summary>
    /// The base-branch commit the member's CLONE is on: its checked-out tip (read from its .git/HEAD file and with
    /// <c>ls-remote</c> through the strict upload-pack, never by running git in the clone), as the team repository knows
    /// it, merged-base with the base branch. Falls back to the team repository's view of the member's branch when the
    /// clone's tip cannot be read or is not in the team repository yet.
    /// </summary>
    internal async Task<string?> CloneBaseCommitAsync(string repoPath, string baseBranch, string memberBranch, string? clonePath, CancellationToken ct)
    {
        if (clonePath is not null && await CloneTipAsync(repoPath, clonePath, ct) is { } tip)
        {
            var at = await Git.TryRunAsync(repoPath, ["merge-base", tip, "refs/heads/" + baseBranch], ct);
            if (at.ExitCode == 0 && at.Stdout.Length >= 40) return at.Stdout.Trim();
        }
        return await TeamViewBaseCommitAsync(repoPath, baseBranch, memberBranch, ct);
    }

    /// <summary>The clone's checked-out commit when the host repository has it (null otherwise). No git runs in the clone.</summary>
    private async Task<string?> CloneTipAsync(string repoPath, string clonePath, CancellationToken ct)
    {
        if (CloneGitDirProblem(clonePath) is not null) return null;
        var gitDir = Path.Combine(clonePath, ".git");
        string? sha;
        switch (Concierge.CloneHead.Read(gitDir))
        {
            case { Detached: { } detached }:
                sha = detached;
                break;
            case { Branch: { } branch }:
                var listed = await Git.TryRunAsync(repoPath, ["ls-remote", StrictUploadPack, "--", gitDir, "refs/heads/" + branch], ct);
                sha = listed.ExitCode == 0 ? listed.Stdout.Split('\t', 2)[0].Trim() : null;
                break;
            default:
                return null;
        }
        return string.IsNullOrEmpty(sha) ? null : await RevAsync(repoPath, sha, ct);
    }

    private async Task<string?> TeamViewBaseCommitAsync(string repoPath, string baseBranch, string memberBranch, CancellationToken ct)
    {
        var branch = await RevAsync(repoPath, "refs/heads/" + memberBranch, ct);
        if (branch is null) return await BaseCommitAsync(repoPath, baseBranch, ct);
        var mb = await Git.TryRunAsync(repoPath, ["merge-base", branch, "refs/heads/" + baseBranch], ct);
        return mb.ExitCode == 0 && mb.Stdout.Length >= 40 ? mb.Stdout.Trim() : null;
    }
}
