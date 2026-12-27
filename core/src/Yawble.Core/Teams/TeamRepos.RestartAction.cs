using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using Yawble.Core.Storage;

namespace Yawble.Core.Teams;

/// <summary>What a confirmed restart did: the plain sentence, the backup, whether origin's copy moved, and whether the app has more to do (<c>Finished</c> false).</summary>
public sealed record RestartResult(string Message, string BackupId, bool OriginUpdated, bool Finished);

/// <summary>
/// The restart itself, its journal and its recovery. Every step runs under the team's lock and is safe to run again: the
/// manifest's phase says how far it got, and each step looks at what is really there before it acts.
/// </summary>
public sealed partial class TeamRepos
{
    private readonly ConcurrentDictionary<string, string> _restartProblems = new();
    private readonly ConcurrentDictionary<long, byte> _restartRecoveries = new();

    /// <summary>The last recovery the app started in the background (the start-up one, or a retry); tests wait on it.</summary>
    internal Task RestartRecovery { get; private set; } = Task.CompletedTask;

    private sealed record RestartAdvance(bool Finished, bool RolledBack, string? Problem, string Code, bool OriginUpdated);

    private static bool HasFiles(string dir)
    {
        try { return Directory.Exists(dir) && Directory.EnumerateFileSystemEntries(dir).Any(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return true; }
    }

    // ------------------------------------------------------------------ what an unfinished restart blocks

    private IEnumerable<RestartManifest> OpenRestarts(long teamId) =>
        RestartJournals().Select(j => j.Manifest).OfType<RestartManifest>().Where(m => m.TeamId == teamId && m.Phase != RestartPhases.Done);

    /// <summary>
    /// When the app goes on with an unfinished restart. It is exactly these three places and no timer: when the app starts, when the
    /// member's next run starts, and when a session (terminal or guardrail check) of the member is refused because of it.
    /// </summary>
    internal static string RetryWords(string member) =>
        $"the app tries again when it starts, when {member}'s next run starts, and when a session of {member} is refused because of it";

    private string OpenRestartWords(RestartManifest open)
    {
        var what = open.Kind == RestartKinds.Restore ? "putting back" : "restart";
        var why = _restartProblems.TryGetValue(open.Id, out var p) ? $" ({p})" : "";
        return $"the {what} of {open.Member}'s {open.Branch} (backup {open.Id}) is not finished yet (it stopped at {open.Phase}){why}; {RetryWords(open.Member)}";
    }

    /// <summary>
    /// A plain reason when <paramref name="member"/> has a restart that is not finished (it may not start a run or a session
    /// until the app has finished it), else null. With <paramref name="retry"/> the app also tries to finish it in the background.
    /// A journal that exists but cannot be read just now (another program has it open) counts as open for everyone: never as none.
    /// </summary>
    public string? UnfinishedRestartReason(long teamId, string member, bool retry = false)
    {
        var open = OpenRestarts(teamId).FirstOrDefault(m => string.Equals(m.Member, member, StringComparison.OrdinalIgnoreCase));
        if (open is null) return JournalBusyWhy(member);
        if (retry) RetryRestartsInBackground(teamId);
        return $"{member} cannot start yet: {OpenRestartWords(open)}.";
    }

    /// <summary>A restart's journal is open in another program right now and was never read before: it may belong to anyone.</summary>
    private string? JournalBusyWhy(string who) =>
        _busyJournals.IsEmpty ? null : $"{who} cannot start yet: a restart's journal cannot be read just now (another program has it open); try again in a moment.";

    /// <summary>A plain reason when the member branch <paramref name="branch"/> has a restart that is not finished (nothing may move, push or delete it), else null.</summary>
    public string? UnfinishedRestartOfBranch(long teamId, string branch) =>
        OpenRestarts(teamId).FirstOrDefault(m => string.Equals(m.Branch, branch, StringComparison.OrdinalIgnoreCase)) is { } open
            ? $"{OpenRestartWords(open)}, so {branch} is left alone"
            : _busyJournals.IsEmpty ? null : $"a restart's journal cannot be read just now (another program has it open), so {branch} is left alone for the moment";

    // ------------------------------------------------------------------ what was removed meanwhile

    private bool TeamExists(long teamId)
    {
        using var c = Open();
        return c.Scalar("SELECT 1 FROM teams WHERE id = $t;", ("$t", teamId)) is not null;
    }

    /// <summary>The repository a restart was made in (the main one or an added one), as it is now; null when the team no longer has it.</summary>
    private TeamRepo? ResolveRestartRepo(RestartManifest m)
    {
        var extra = ExtrasOf(m.TeamId).FirstOrDefault(e => string.Equals(e.Name, m.Repo, StringComparison.OrdinalIgnoreCase));
        if (extra is not null) return new TeamRepo(m.TeamId, extra.Path, false, extra.BaseBranch);
        return string.Equals(m.Repo, MainRepoName, StringComparison.OrdinalIgnoreCase) ? RepoOf(m.TeamId) : null;
    }

    /// <summary>Why a restart can never be finished (or a backup put back) because its team, member or repository was removed since; else null.</summary>
    private string? RestartGoneWhy(RestartManifest m)
    {
        if (!TeamExists(m.TeamId)) return $"team {m.Team} no longer exists";
        using (var c = Open())
            if (c.Scalar("SELECT 1 FROM members WHERE team_id = $t AND name = $n COLLATE NOCASE;", ("$t", m.TeamId), ("$n", m.Member)) is null)
                return $"{m.Member} is no longer a member of team {m.Team}";
        if (ResolveRestartRepo(m) is not { } repo) return $"team {m.Team} no longer has the repository {m.Repo}";
        // A member removed and hired again under the same name has no clone record of the repository until it starts, and it cannot
        // start while this restart is open: the restart can never be finished.
        return RepoUsers(repo.Path).Any(u => u.TeamId == m.TeamId && string.Equals(u.Member, m.Member, StringComparison.OrdinalIgnoreCase))
            ? null
            : $"{m.Member} has no clone of {m.Repo} (it was removed and may have been hired again)";
    }

    // ------------------------------------------------------------------ the action

    /// <summary>
    /// The restart, or with <paramref name="restoreOf"/> the way back (the same phases, journal, refusals and recovery): the plan was just
    /// compared with the token. Up to and including the second "running" check the caller's token is used and a failure changes nothing;
    /// from "moving" on the restart is never cancelled halfway (the route's token ends with the window or the client's request), and
    /// a failure is answered as "not finished" with its plain reason, never as a raw error.
    /// </summary>
    private async Task<RestartResult> RunRestartLockedAsync(long teamId, string team, string shown, TeamRepo repo, RepoUser user, RestartPlan plan,
        Func<CancellationToken, Task<string?>>? running, CancellationToken ct, RestartManifest? restoreOf = null)
    {
        var path = repo.Path;
        var restore = restoreOf is not null;
        var id = _clock.GetUtcNow().ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N")[..6];
        var folder = Path.Combine(BranchRestartsRoot, id);
        var m = new RestartManifest
        {
            Id = id, TeamId = teamId, Team = team, Member = user.Member, Repo = shown, Branch = user.Branch, BaseBranch = repo.BaseBranch,
            BaseSha = plan.NewSha, CloneSha = plan.CloneSha, TeamSha = plan.TeamSha, OriginSha = plan.OriginSha, OriginChanged = plan.OriginChanges,
            At = Now(), Phase = RestartPhases.Prepared,
            Kind = restore ? RestartKinds.Restore : RestartKinds.Restart,
            RestoresId = restoreOf?.Id, ToTeamSha = restoreOf?.TeamSha, ToOriginSha = restore && plan.OriginChanges ? restoreOf!.OriginSha : null,
        };
        try
        {
            // The old commits are checked (and taken from the backup's bundle when git no longer has them) before anything changes.
            if (restoreOf is not null
                && await EnsureOldCommitsAsync(path, Path.Combine(BranchRestartsRoot, restoreOf.Id), id, [m.ToTeamSha, m.ToOriginSha], ct) is { } missing)
                throw new TeamGitRefusal("no_way_back", $"{missing}. Nothing changed.");
            Directory.CreateDirectory(folder);
            await WriteRestartBundleAsync(path, folder, m, ct);
            SaveManifest(folder, m);
            // The manifest is on disk first, then "running" is asked again: a session that asks for the terminal from here on
            // finds the manifest, and one asked for before is seen by this check (queued or open).
            if (running is not null && await running(ct) is { } why)
                throw new TeamGitRefusal("running", $"{user.Member} is running ({why}), so its clone may still move: start the branch again after the run ends or the terminal is closed. Nothing changed.");
        }
        catch
        {
            RemoveJournal(folder);
            throw;
        }
        finally
        {
            if (restore) await RemoveTempRefsAsync(path, id);
        }

        // From here on the clone may move: never the route's token, and never a raw error.
        RestartAdvance outcome;
        try
        {
            outcome = await AdvanceRestartLockedAsync(m, folder, repo, user, recovering: false, CancellationToken.None);
        }
        catch (Exception e) when (e is not TeamGitRefusal && e is GitException or IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            outcome = new RestartAdvance(false, false, PushRefusal.OneLine(PersonGitPush.Redact(e.Message), 300), "unfinished",
                m.OriginChanged && m.Phase is RestartPhases.Pushed or RestartPhases.Moved or RestartPhases.Done);
        }
        if (outcome.RolledBack) throw new TeamGitRefusal(outcome.Code, outcome.Problem ?? "the restart was not done. Nothing changed.");
        var what = restore ? $"{user.Member}'s old branch {user.Branch} in {shown} is put back" : $"{user.Member}'s branch {user.Branch} in {shown} is started again";
        if (!outcome.Finished)
        {
            _restartProblems[id] = outcome.Problem ?? "waiting";
            return new RestartResult($"{what} as far as it could go: {outcome.Problem}. It is not finished: {RetryWords(user.Member)}. "
                + $"{user.Member} cannot start until it is finished. What {user.Member} had is kept in backup {id}.", id, outcome.OriginUpdated, false);
        }
        _restartProblems.TryRemove(id, out _);
        if (restore)
        {
            var back = plan.RestoreTo;
            var originBack = outcome.OriginUpdated ? $" Origin's copy of {user.Branch} is at {Short(m.ToOriginSha ?? "")} now." : $" {plan.OriginNote}";
            return new RestartResult($"{user.Member}'s old branch {user.Branch} in {shown} is back: the old clone folder is in place and the team's copy is at "
                + $"{(back?.TeamSha is { } t ? Short(t) : "the commit it had")}. What {user.Member} had until now is kept in backup {id} ({folder}), so this can be undone.{originBack}",
                id, outcome.OriginUpdated, true);
        }
        var originText = outcome.OriginUpdated ? $" Origin's copy of {user.Branch} is at {Short(plan.NewSha)} now." : $" {plan.OriginNote}";
        return new RestartResult($"{user.Member}'s branch {user.Branch} in {shown} now starts again from {repo.BaseBranch} ({Short(plan.NewSha)}), in a new clone."
            + $" The old clone folder and the old commits are kept in backup {id} ({folder}).{originText}", id, outcome.OriginUpdated, true);
    }

    // ------------------------------------------------------------------ the old commits of a restore

    private const string TempRestoreRefs = "refs/sandbox/restore/";

    /// <summary>
    /// Null when every given commit is in the team repository. Otherwise they are taken from the backup's <c>old-commits.bundle</c>
    /// (verified first) into temporary refs under <see cref="TempRestoreRefs"/> (the caller removes them in <c>finally</c> with
    /// <see cref="RemoveTempRefsAsync"/>); else why they cannot be had.
    /// </summary>
    private async Task<string?> EnsureOldCommitsAsync(string path, string backupFolder, string tempId, IEnumerable<string?> shas, CancellationToken ct)
    {
        async Task<List<string>> MissingAsync(List<string> all)
        {
            var gone = new List<string>();
            foreach (var sha in all)
                if ((await Git.TryRunAsync(path, ["cat-file", "-e", sha + "^{commit}"], ct)).ExitCode != 0) gone.Add(sha);
            return gone;
        }
        var wanted = shas.OfType<string>().Distinct().ToList();
        var missing = await MissingAsync(wanted);
        if (missing.Count == 0) return null;
        var bundle = Path.Combine(backupFolder, RestartBundleFile);
        if (!File.Exists(bundle))
            return $"the old commits ({string.Join(", ", missing.Select(Short))}) are no longer in the team repository, and the backup holds no bundle of them";
        var verified = await Git.TryRunAsync(path, ["bundle", "verify", bundle], ct);
        if (verified.ExitCode != 0)
            return $"the old commits are no longer in the team repository, and the backup's bundle cannot be read ({PushRefusal.OneLine(verified.Stderr, 200)})";
        var fetched = await Git.TryRunAsync(path, ["fetch", "-q", "--no-tags", bundle, $"+refs/*:{TempRestoreRefs}{tempId}/*"], ct);
        if (fetched.ExitCode != 0)
            return $"the old commits could not be taken from the backup's bundle ({PushRefusal.OneLine(fetched.Stderr, 200)})";
        missing = await MissingAsync(wanted);
        return missing.Count == 0 ? null : $"the backup's bundle does not hold {string.Join(", ", missing.Select(Short))}";
    }

    private async Task RemoveTempRefsAsync(string path, string tempId)
    {
        var listed = await Git.TryRunAsync(path, ["for-each-ref", "--format=%(refname)", TempRestoreRefs + tempId + "/"], CancellationToken.None);
        if (listed.ExitCode != 0) return;
        foreach (var name in listed.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim()))
            await Git.TryRunAsync(path, ["update-ref", "-d", name], CancellationToken.None);
    }

    private async Task WriteRestartBundleAsync(string path, string folder, RestartManifest m, CancellationToken ct)
    {
        var refs = new List<string>();
        try
        {
            var n = 0;
            foreach (var sha in new[] { m.TeamSha, m.OriginSha }.OfType<string>().Distinct())
            {
                var name = $"refs/sandbox/restart/{m.Id}/{n++}";
                await Git.RunAsync(path, ct, "update-ref", name, sha);
                refs.Add(name);
            }
            if (refs.Count > 0)
            {
                var made = await Git.TryRunAsync(path, ["bundle", "create", "-q", Path.Combine(folder, RestartBundleFile), .. refs], ct);
                if (made.ExitCode != 0) throw new GitException("could not write the backup of the old commits: " + made.Stderr.Trim());
            }
        }
        finally
        {
            foreach (var r in refs) await Git.TryRunAsync(path, ["update-ref", "-d", r], CancellationToken.None);
        }
    }

    /// <summary>How often, and how long apart, a read or the replacing write of a manifest is tried when another program has the file.</summary>
    private const int JournalTries = 12;

    private const int JournalPauseMs = 25;

    /// <summary>The last manifest of each backup folder this app read or wrote: stands in for one that is momentarily unreadable.</summary>
    private readonly ConcurrentDictionary<string, RestartManifest> _journalsSeen = new(StringComparer.Ordinal);

    /// <summary>The backup folders whose manifest exists but could not be read (another program has it open) and was never read before.</summary>
    private readonly ConcurrentDictionary<string, byte> _busyJournals = new(StringComparer.Ordinal);

    /// <summary>
    /// Writes to a temporary file and replaces the manifest with it, trying again briefly when a reader has the file open
    /// (readers open it with <c>FileShare.ReadWrite | FileShare.Delete</c>, so on Windows the replacing move is not stopped by one).
    /// </summary>
    internal void SaveManifest(string folder, RestartManifest m)
    {
        var file = Path.Combine(folder, RestartManifestFile);
        var temp = file + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(m, RestartJson));
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                File.Move(temp, file, overwrite: true);
                break;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException && attempt < JournalTries)
            {
                Thread.Sleep(JournalPauseMs);
            }
        }
        _journalsSeen[Path.GetFileName(folder)] = m.Copy();
        _busyJournals.TryRemove(Path.GetFileName(folder), out _);
    }

    /// <summary>
    /// The manifest of a backup folder: null when there is none, or it is damaged. A file another program has open is read with
    /// <c>FileShare.ReadWrite | FileShare.Delete</c> and tried again briefly; when it still cannot be read, the last copy this app
    /// saw stands in for it, and when there is none the folder is remembered as busy (see <see cref="JournalBusyWhy"/>): a manifest
    /// that exists is never taken for "no restart open".
    /// </summary>
    internal RestartManifest? ReadJournal(string folder)
    {
        var key = Path.GetFileName(folder);
        var file = Path.Combine(folder, RestartManifestFile);
        for (var attempt = 1; attempt <= JournalTries; attempt++)
        {
            try
            {
                if (!File.Exists(file))
                {
                    _busyJournals.TryRemove(key, out _);
                    return null;
                }
                using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var m = JsonSerializer.Deserialize<RestartManifest>(stream, RestartJson);
                _busyJournals.TryRemove(key, out _);
                if (m is not null) _journalsSeen[key] = m.Copy();
                return m;
            }
            catch (JsonException)
            {
                _busyJournals.TryRemove(key, out _);
                return null; // damaged: listed as unreadable
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (attempt < JournalTries) Thread.Sleep(JournalPauseMs);
            }
        }
        if (_journalsSeen.TryGetValue(key, out var seen)) return seen.Copy();
        _busyJournals[key] = 0;
        return null;
    }

    private void Reach(string folder, RestartManifest m, string phase)
    {
        m.Phase = phase;
        SaveManifest(folder, m);
        RestartPhaseReached?.Invoke(phase);
    }

    /// <summary>Tests only: called after each phase is on disk; throwing from it stands for the app stopping there.</summary>
    internal Action<string>? RestartPhaseReached { get; set; }

    /// <summary>Tests only: stands in for the commands that reach origin (ls-remote, push), since git's local transport cannot run in a sandbox.</summary>
    internal Func<IReadOnlyList<string>, CancellationToken, Task<GitResult>>? RestartOriginSeam { get; set; }

    /// <summary>Tests only: stands in for the clone into the temporary folder (it is given that folder's path and makes it).</summary>
    internal Func<string, CancellationToken, Task>? RestartCloneSeam { get; set; }

    private Task<GitResult> RestartOriginAsync(string path, IReadOnlyList<string> args, CancellationToken ct) =>
        RestartOriginSeam is { } seam ? seam(args, ct) : Pusher.RunAsync(path, args, ct);

    private void RemoveJournal(string folder)
    {
        _journalsSeen.TryRemove(Path.GetFileName(folder), out _);
        _busyJournals.TryRemove(Path.GetFileName(folder), out _);
        try
        {
            var manifest = Path.Combine(folder, RestartManifestFile);
            if (File.Exists(manifest)) File.Delete(manifest);
            Ops.TreeRemoval.Remove(folder, []);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* a leftover folder is listed as unreadable */ }
    }

    // ------------------------------------------------------------------ the phases

    /// <summary>
    /// Goes on from the manifest's phase. <paramref name="recovering"/>: the app found it unfinished (a stop, or a failure it could
    /// not finish): what was not yet changed is rolled back instead of started.
    /// </summary>
    private async Task<RestartAdvance> AdvanceRestartLockedAsync(RestartManifest m, string folder, TeamRepo repo, RepoUser user, bool recovering, CancellationToken ct)
    {
        var restore = m.Kind == RestartKinds.Restore;
        try
        {
            // A restore sets the team's copy and origin's copy to commits git may have dropped: they are taken from the backup's
            // bundle again if need be, into temporary refs that are always removed.
            if (restore && m.Phase is RestartPhases.Pushing or RestartPhases.Pushed
                && await EnsureOldCommitsAsync(repo.Path, Path.Combine(BranchRestartsRoot, m.RestoresId ?? ""), m.Id, [m.ToTeamSha, m.ToOriginSha], ct) is { } why)
                return new RestartAdvance(false, false, why, "unfinished", false);
            return await AdvancePhasesAsync(m, folder, repo, user, recovering, ct);
        }
        finally
        {
            if (restore) await RemoveTempRefsAsync(repo.Path, m.Id);
        }
    }

    /// <summary>The commit the team's copy is set to: the base for a restart, the old copy for a restore (null: it is left alone).</summary>
    private static string? TeamTargetOf(RestartManifest m) => m.Kind == RestartKinds.Restore ? m.ToTeamSha : m.BaseSha;

    /// <summary>The commit origin's copy is set to (only when <see cref="RestartManifest.OriginChanged"/>).</summary>
    private static string? OriginTargetOf(RestartManifest m) => m.Kind == RestartKinds.Restore ? m.ToOriginSha : m.BaseSha;

    private async Task<RestartAdvance> AdvancePhasesAsync(RestartManifest m, string folder, TeamRepo repo, RepoUser user, bool recovering, CancellationToken ct)
    {
        var path = repo.Path;
        var branch = m.Branch;
        var clone = user.ClonePath;
        var restore = m.Kind == RestartKinds.Restore;
        var held = Path.Combine(folder, RestartCloneFolder);
        _ = m.BaseSha ?? throw new InvalidOperationException("the restart has no base commit recorded");
        var teamTarget = TeamTargetOf(m);
        var newSha = OriginTargetOf(m) ?? "";
        var originUpdated = false;
        RestartAdvance Open(string why) => new(false, false, why, "unfinished", originUpdated);

        if (m.Phase == RestartPhases.Prepared)
        {
            if (recovering) return await RollBackRestartAsync(m, folder, clone, held, null, null);
            Reach(folder, m, RestartPhases.Moving);
        }

        if (m.Phase == RestartPhases.Moving)
        {
            var here = HasFiles(clone);
            var there = HasFiles(held);
            if (here && there) return Open("both the clone folder and the backup hold files, so the app cannot tell which is the old clone");
            if (here && recovering) return await RollBackRestartAsync(m, folder, clone, held, null, null);
            if (here)
            {
                try
                {
                    if (Directory.Exists(held)) Directory.Delete(held);
                    Directory.Move(clone, held);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    return await RollBackRestartAsync(m, folder, clone, held, "folder",
                        $"{user.Member}'s clone folder cannot be moved ({PushRefusal.OneLine(e.Message, 200)}): a program may have a file in it open. Nothing changed.");
                }
            }
            Reach(folder, m, m.OriginChanged ? RestartPhases.Pushing : RestartPhases.Pushed);
        }

        if (m.Phase == RestartPhases.Pushing)
        {
            var tip = await OriginTipAsync(path, branch, ct);
            if (!tip.Reachable)
            {
                return recovering ? Open($"origin cannot be reached ({tip.Error})")
                    : await RollBackRestartAsync(m, folder, clone, held, "push_failed", $"origin cannot be reached ({tip.Error}); nothing changed.");
            }
            if (tip.Sha == newSha) originUpdated = true;
            else if (tip.Sha is not null && tip.Sha == m.OriginSha)
            {
                var run = await RestartOriginAsync(path, ["push", "--porcelain", "--no-verify", $"--force-with-lease=refs/heads/{branch}:{m.OriginSha}",
                    "origin", $"{newSha}:refs/heads/{branch}"], ct);
                if (run.ExitCode == 0) originUpdated = true;
                else
                {
                    var said = PersonGitPush.Redact(string.Join('\n', run.Stderr, run.Stdout).Trim());
                    if (PersonGitPush.IsRefused(said))
                        return await RollBackRestartAsync(m, folder, clone, held, "push_rejected", $"origin refused to move {branch}: {PushRefusal.WhyOf(said)}. Nothing changed.");
                    var again = await OriginTipAsync(path, branch, ct);
                    if (again.Reachable && again.Sha == newSha) originUpdated = true;
                    else if (again.Reachable)
                        return await RollBackRestartAsync(m, folder, clone, held, "push_failed", $"origin's {branch} was not changed ({PushRefusal.OneLine(said, 300)}). Nothing changed.");
                    else return Open($"the push to origin may or may not have gone through ({PushRefusal.OneLine(said, 300)}); the app asks origin again");
                }
            }
            else
            {
                return await RollBackRestartAsync(m, folder, clone, held, "push_rejected",
                    $"origin's {branch} is not at the commit last fetched any more (now {(tip.Sha is null ? "none" : Short(tip.Sha))}); nothing changed. Fetch origin and look at the plan again.");
            }
            await Git.TryRunAsync(path, ["update-ref", "refs/remotes/origin/" + branch, newSha], ct);
            Reach(folder, m, RestartPhases.Pushed);
        }
        else if (m.Phase is RestartPhases.Pushed or RestartPhases.Moved or RestartPhases.Done) originUpdated = m.OriginChanged;

        if (m.Phase == RestartPhases.Pushed)
        {
            // The team's copy moves with a compare-and-swap on the commit recorded; a copy that is neither is not ours to move.
            // A restart leaves a team with no copy alone; a restore sets a copy that is gone (an old commit was recorded for it).
            if (teamTarget is not null && (m.TeamSha is not null || restore))
            {
                var current = await RevAsync(path, "refs/heads/" + branch, ct);
                if (current != teamTarget)
                {
                    if (current != m.TeamSha)
                        return Open($"the team's copy of {branch} is at {(current is null ? "none" : Short(current))}, not at the commit recorded for the {(restore ? "restore" : "restart")} ({(m.TeamSha is null ? "none" : Short(m.TeamSha))})");
                    if (await MoveTeamCopyAsync(path, branch, teamTarget, m.TeamSha,
                            restore ? $"restore {branch} from backup {m.RestoresId}" : $"restart {branch} from {m.BaseBranch}", ct) is { } notMoved)
                        return Open(notMoved);
                }
                await ExpireBranchReflogsAsync(path, branch, false, ct);
            }
            // Origin's remote-tracking ref too, also when the team has no copy of its own.
            if (m.OriginChanged) await ExpireBranchReflogsAsync(path, branch, true, ct);
            // Work parked for the old branch is about commits the branch no longer has: a restart sets the parked ref to the
            // base (the new clone's commit, so the old commits stay reachable only in the backup), a put-back removes it (the
            // next fetch-back reads the restored clone and parks it again if it really conflicts). Done again on a recovery.
            var extraRepo = ExtrasOf(m.TeamId).Any(e => string.Equals(e.Name, m.Repo, StringComparison.OrdinalIgnoreCase)) ? m.Repo : null;
            if (await SettleParkedWorkLockedAsync(m.TeamId, path, extraRepo, branch, restore ? null : m.BaseSha, ct) is { } notSettled)
                return Open(notSettled);
            ResetCloneRow(m);
            Reach(folder, m, RestartPhases.Moved);
        }

        if (m.Phase == RestartPhases.Moved)
        {
            // The team's name now (a renamed team keeps its folder and branches; the manifest has the name it had).
            await TryUpdateSharedLockedAsync(user.Team, repo, ct);
            var git = new Concierge.ConciergeGit(Git, Pusher);
            var verb = restore ? $"restored (backup {m.RestoresId} put back)" : "restarted";
            await git.AppendLogAsync(path, $"{Now()} {verb} {branch} {m.TeamSha ?? "none"} -> {teamTarget ?? "none"} ({m.Member}'s clone {m.CloneSha ?? "none"}; backup {m.Id})"
                + (m.OriginChanged ? $"; origin {m.OriginSha ?? "none"} -> {newSha}" : "") + "\n", ct);
            _log?.Invoke($"team {user.Team}: {(restore ? "put back" : "restarted")} {branch} at {Short(teamTarget ?? newSha)} (backup {m.Id}; team {m.TeamSha ?? "none"}, origin {m.OriginSha ?? "none"}, clone {m.CloneSha ?? "none"})");
            var made = restore ? await PutOldCloneBackAsync(m, repo, user, clone, ct) : await MakeNewCloneAsync(m, user.Team, repo, clone, ct);
            if (made is not null) return Open(made);
            ResetCloneRow(m);
            Reach(folder, m, RestartPhases.Done);
        }
        return new RestartAdvance(true, false, null, "", originUpdated);
    }

    /// <summary>Moves the team's copy of <paramref name="branch"/> to <paramref name="target"/> with a compare-and-swap on <paramref name="expected"/> (null: no copy yet). Null when moved, else why not.</summary>
    private async Task<string?> MoveTeamCopyAsync(string path, string branch, string target, string? expected, string message, CancellationToken ct)
    {
        var moved = await Git.TryRunAsync(path, ["update-ref", "-m", message, "refs/heads/" + branch, target, expected ?? new string('0', 40)], ct);
        return moved.ExitCode == 0 ? null : $"the team's copy of {branch} could not be moved: {PushRefusal.OneLine(moved.Stderr, 200)}";
    }

    /// <summary>No ref, and no reflog entry, keeps the old commits in the team repository: they are in the backup. <paramref name="tracking"/>: origin's remote-tracking ref of the branch instead of the team's copy.</summary>
    private async Task ExpireBranchReflogsAsync(string path, string branch, bool tracking, CancellationToken ct) =>
        await Git.TryRunAsync(path, ["reflog", "expire", "--expire=now", "--expire-unreachable=now", (tracking ? "refs/remotes/origin/" : "refs/heads/") + branch], ct);

    /// <summary>
    /// The new clone: made in a temporary folder beside the clone folder and renamed into place, so a stop halfway never leaves a half
    /// clone where a start looks. Null when it is there; otherwise why it is not. An empty clone folder counts as none; a folder with
    /// files counts as the finished clone only when it is a readable git clone (<see cref="CloneGitDirProblem"/>), else the restart
    /// stays open and nothing in it is deleted.
    /// </summary>
    private async Task<string?> MakeNewCloneAsync(RestartManifest m, string team, TeamRepo repo, string clone, CancellationToken ct)
    {
        if (HasFiles(clone))
            return CloneGitDirProblem(clone) is { } notClone
                ? $"the clone folder holds files that are not a readable git clone ({notClone}); nothing in it was deleted, and the app cannot tell whether they matter"
                : null;
        var prefix = Path.GetFileName(clone) + ".restart-";
        var parent = Path.GetDirectoryName(clone)!;
        void Sweep()
        {
            if (!Directory.Exists(parent)) return;
            foreach (var leftover in Directory.EnumerateDirectories(parent, prefix + "*"))
                Ops.TreeRemoval.Remove(leftover, []);
        }
        var temp = clone + ".restart-" + m.Id;
        try
        {
            Sweep();
            Directory.CreateDirectory(parent);
            if (Directory.Exists(clone)) Directory.Delete(clone);
            if (RestartCloneSeam is { } seam) await seam(temp, ct);
            else await CloneMemberAsync(Git, m.Member, team, repo.Path, repo.BaseBranch, temp, m.Branch, ct);
            Directory.Move(temp, clone);
            return null;
        }
        catch (Exception e) when (e is GitException or IOException or UnauthorizedAccessException)
        {
            try { Ops.TreeRemoval.Remove(temp, []); } catch (Exception) { /* swept at the next try */ }
            return $"the new clone could not be made ({PushRefusal.OneLine(PersonGitPush.Redact(e.Message), 300)})";
        }
    }

    /// <summary>
    /// The last step of a restore: the old clone folder is renamed back from the backup it was put back from. The current clone is
    /// already in this restore's own backup (the "moving" phase), so at any moment each folder is in exactly one of three places
    /// and the manifests say which is which: this restore's <c>clone</c> (what the member had), the old backup's <c>clone</c> (what is
    /// put back), and the clone folder. Null when the old clone is in place (and the old backup is marked as put back).
    /// </summary>
    private async Task<string?> PutOldCloneBackAsync(RestartManifest m, TeamRepo repo, RepoUser user, string clone, CancellationToken ct)
    {
        var backupFolder = Path.Combine(BranchRestartsRoot, m.RestoresId ?? "");
        var old = Path.Combine(backupFolder, RestartCloneFolder);
        if (HasFiles(old))
        {
            if (HasFiles(clone))
                return $"both the clone folder and the old clone in backup {m.RestoresId} hold files, so the app cannot tell which one to keep";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(clone)!);
                if (Directory.Exists(clone)) Directory.Delete(clone);
                Directory.Move(old, clone);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return $"the old clone folder could not be put back ({PushRefusal.OneLine(e.Message, 200)}): a program may have a file in it open";
            }
        }
        else if (!HasFiles(clone))
        {
            // The backup held no clone folder (the member had none): a new clone is made from the team's copy.
            var made = await MakeNewCloneAsync(m, user.Team, repo, clone, ct);
            if (made is not null) return made;
        }
        else if (CloneGitDirProblem(clone) is { } notClone)
        {
            return $"the clone folder holds files that are not a readable git clone ({notClone}); nothing in it was deleted";
        }
        var journal = ReadJournal(backupFolder);
        if (journal is not null && journal.RestoredAt is null)
        {
            journal.RestoredAt = Now();
            journal.RestoredBy = m.Id;
            SaveManifest(backupFolder, journal);
        }
        return null;
    }

    private async Task<RestartAdvance> RollBackRestartAsync(RestartManifest m, string folder, string clone, string held, string? code, string? why)
    {
        if (HasFiles(held))
        {
            if (HasFiles(clone))
                return new RestartAdvance(false, false, "both the clone folder and the backup hold files, so the old clone folder was not put back", "unfinished", false);
            try
            {
                if (Directory.Exists(clone)) Directory.Delete(clone);
                Directory.Move(held, clone);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return new RestartAdvance(false, false, $"{why} The old clone folder could not be moved back ({PushRefusal.OneLine(e.Message, 200)})", "unfinished", false);
            }
        }
        RemoveJournal(folder);
        _restartProblems.TryRemove(m.Id, out _);
        await Task.CompletedTask;
        return new RestartAdvance(false, true, why, code ?? "", false);
    }

    private async Task<(bool Reachable, string? Sha, string Error)> OriginTipAsync(string path, string branch, CancellationToken ct)
    {
        var run = await RestartOriginAsync(path, ["ls-remote", "origin", "refs/heads/" + branch], ct);
        if (run.ExitCode != 0)
            return (false, null, PushRefusal.OneLine(PersonGitPush.Redact(string.Join('\n', run.Stderr, run.Stdout).Trim()), 300));
        var line = run.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault(l => l.TrimEnd().EndsWith("\trefs/heads/" + branch, StringComparison.Ordinal));
        return (true, line?.Split('\t')[0].Trim(), "");
    }

    private void ResetCloneRow(RestartManifest m)
    {
        var extra = ExtrasOf(m.TeamId).Any(e => string.Equals(e.Name, m.Repo, StringComparison.OrdinalIgnoreCase));
        if (!extra)
            Exec("UPDATE member_clones SET fetched_sha = NULL, last_error = NULL WHERE member_id IN (SELECT id FROM members WHERE team_id = $t AND name = $n COLLATE NOCASE);",
                ("$t", m.TeamId), ("$n", m.Member));
        else
            Exec("UPDATE member_extra_clones SET fetched_sha = NULL, last_error = NULL WHERE repo_name = $r COLLATE NOCASE AND member_id IN (SELECT id FROM members WHERE team_id = $t AND name = $n COLLATE NOCASE);",
                ("$t", m.TeamId), ("$n", m.Member), ("$r", m.Repo));
    }

    // ------------------------------------------------------------------ recovery

    /// <summary>
    /// Finishes (or rolls back) the restart in <paramref name="folder"/>; the team's lock is held. True when it is no longer open. What
    /// cannot be finished now (origin cannot be reached, a folder is locked) is kept as the reason and tried again at the next call.
    /// </summary>
    private async Task<bool> FinishRestartLockedAsync(string folder, CancellationToken ct)
    {
        if (ReadJournal(folder) is not { } m || m.Phase == RestartPhases.Done) return true;
        try
        {
            // The team, the member or the repository was removed: nothing can finish this. The backup keeps the old clone and commits
            // whole, and the person deletes it in the Git dialog (the plan then says it is the last copy).
            if (RestartGoneWhy(m) is { } gone)
            {
                _restartProblems[m.Id] = $"{gone}, so this cannot be finished; its old clone and commits stay in the backup until it is deleted in the Git dialog";
                return false;
            }
            // Not GitRepoAsync: it takes the team's lock, which is held.
            var repo = ResolveRestartRepo(m)!;
            var user = RepoUsers(repo.Path).FirstOrDefault(u => u.TeamId == m.TeamId && string.Equals(u.Member, m.Member, StringComparison.OrdinalIgnoreCase));
            if (user is null)
            {
                _restartProblems[m.Id] = $"{m.Member} has no clone record of {m.Repo} any more";
                return false;
            }
            var outcome = await AdvanceRestartLockedAsync(m, folder, repo, user, recovering: true, ct);
            if (outcome.Finished || outcome.RolledBack)
            {
                _restartProblems.TryRemove(m.Id, out _);
                _log?.Invoke($"team {user.Team}: the restart of {m.Member}'s {m.Branch} (backup {m.Id}) was {(outcome.Finished ? "finished" : "rolled back: " + outcome.Problem)}");
                return true;
            }
            _restartProblems[m.Id] = outcome.Problem ?? "waiting";
            return false;
        }
        catch (Exception e) when (e is GitException or IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            _restartProblems[m.Id] = PushRefusal.OneLine(PersonGitPush.Redact(e.Message), 300);
            return false;
        }
    }

    /// <summary>The team's lock is held: finishes every unfinished restart of <paramref name="member"/>; the reason when one cannot be finished now, else null.</summary>
    private async Task<string?> FinishRestartsOfMemberLockedAsync(long teamId, string member, CancellationToken ct)
    {
        foreach (var (folder, m) in RestartJournals())
        {
            if (m is null || m.TeamId != teamId || m.Phase == RestartPhases.Done || !string.Equals(m.Member, member, StringComparison.OrdinalIgnoreCase)) continue;
            if (!await FinishRestartLockedAsync(folder, ct))
                return $"{member} cannot start yet: {OpenRestartWords(ReadJournal(folder) ?? m)}.";
        }
        return null;
    }

    /// <summary>Every unfinished restart of the team (or of every team), each under its team's lock. Never throws for git.</summary>
    public async Task RecoverRestartsAsync(long? teamId, CancellationToken ct = default)
    {
        foreach (var group in RestartJournals().Where(j => j.Manifest is { Phase: not RestartPhases.Done } m && (teamId is null || m.TeamId == teamId))
                     .GroupBy(j => j.Manifest!.TeamId).ToList())
        {
            if (!_restartRecoveries.TryAdd(group.Key, 0)) continue;
            try
            {
                foreach (var (folder, _) in group)
                    await WithTeamLock(group.Key, () => FinishRestartLockedAsync(folder, ct), ct);
            }
            finally
            {
                _restartRecoveries.TryRemove(group.Key, out _);
            }
        }
    }

    private void RetryRestartsInBackground(long? teamId)
    {
        RestartRecovery = Task.Run(async () =>
        {
            try { await RecoverRestartsAsync(teamId); }
            catch (Exception e) when (e is not OperationCanceledException) { _log?.Invoke($"restart recovery failed: {e.Message}"); }
        });
    }
}
