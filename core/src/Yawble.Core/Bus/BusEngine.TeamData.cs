using Yawble.Core.Sandboxing;
using Yawble.Core.Storage;
using Yawble.Core.Teams;

namespace Yawble.Core.Bus;

/// <summary>
/// Team Settings &gt; Data and the export dialog: what a team's data is made of (<see cref="TeamDataDiagnostics"/>), and the
/// clean-up of an idle member's temp folders, sandbox profiles and worktrees.
/// </summary>
public sealed partial class BusEngine
{
    /// <summary>The members' profile and temp sweep, whose idle check the clean-up uses; null: nobody counts as running and the clean-up is refused.</summary>
    public RunProfileCleanup? ProfileCleanup { get; set; }

    /// <summary>
    /// Measures the team's database rows and folder, the essentials profile, each optional part and the large home files an
    /// export can carry; nothing is changed and the team is not paused.
    /// </summary>
    public async Task<TeamDataReport> DataDiagnosticsAsync(long teamId, CancellationToken ct = default)
    {
        var team = await WithGate(() => _store.Team(teamId) ?? throw new BusRefusal("no_such_team", $"there is no team {teamId}"), ct);
        var root = _store.AppDataRoot ?? throw new BusRefusal("no_app_root", "this computer has no app folder to measure");
        var (source, members) = await WithGate(() => (ExportSourceOf(teamId, team.Name, root), _store.TeamMembers(teamId).Select(m => m.Name).ToList()), ct);
        var cleanup = ProfileCleanup;
        return await Task.Run(() =>
        {
            var homeFiles = TeamExportProfile.HomeFileCandidates(source.TeamRoot, ct: ct);
            IReadOnlyList<DataGroupSize> groups;
            IReadOnlyList<DataExportPart> parts;
            DataBacklogCounts backlog;
            using (var c = Db.OpenReadOnly(_store.ConnectionString))
            {
                groups = TeamDataDiagnostics.MeasureDatabase(c, teamId, team.Name, ct);
                parts = TeamDataDiagnostics.MeasureParts(c, teamId, team.Name, source.TranscriptsRoot, homeFiles, ct);
                backlog = TeamDataDiagnostics.CountBacklog(c, teamId);
            }
            var folder = TeamDataDiagnostics.MeasureFolder(source.TeamRoot, members, m => cleanup?.IsGoing(team.Name, m) == true, ct);
            var (estimate, pieces) = TeamPackage.EstimateByPiece(source, ct, ExportOptions.Essentials, _store.Clock);
            var essentials = new DataExportProfile(TeamPackageImport.ProfileEssentials, TeamExportProfile.EssentialsLabel, TeamExportProfile.EssentialsIncludes,
                estimate.Bytes, pieces, TeamExportProfile.EssentialsNotCounted);
            return new TeamDataReport(teamId, _store.Clock.GetUtcNow(), groups, folder.Files, folder.Members, [essentials], parts, homeFiles, backlog);
        }, ct);
    }

    /// <summary>
    /// Removes the <paramref name="kinds"/> (temp, profiles, worktrees) of one idle member. Refused, removing nothing, while
    /// the member has a run in the run registry or a launch going. Skipped paths are relative to the team's folder.
    /// </summary>
    public async Task<MemberCleanup> DataCleanupAsync(long teamId, string member, IReadOnlyCollection<string> kinds, CancellationToken ct = default)
    {
        if (kinds.Count == 0) throw new BusRefusal("bad_kinds", "say what to clean: temp, profiles or worktrees");
        if (kinds.FirstOrDefault(k => !RunProfileCleanup.CleanableKinds.Contains(k, StringComparer.Ordinal)) is { } unknown)
            throw new BusRefusal("bad_kinds", $"'{unknown}' cannot be cleaned: say temp, profiles or worktrees");
        var team = await WithGate(() => _store.Team(teamId) ?? throw new BusRefusal("no_such_team", $"there is no team {teamId}"), ct);
        var root = _store.AppDataRoot ?? throw new BusRefusal("no_app_root", "this computer has no app folder to clean");
        var (teamRoot, name, deleted) = await ResolveMemberFolderAsync(teamId, team.Name, member, root, ct);
        if (deleted && kinds.Contains(RunProfileCleanup.KindWorktrees, StringComparer.Ordinal))
            throw new BusRefusal("bad_kinds", $"'{name}' is not a member of '{team.Name}' any more: only temp and profiles can be cleaned, or remove its folder");
        var cleanup = ProfileCleanup ?? throw new BusRefusal("no_cleanup", "this computer cannot tell whether a member is running, so nothing was removed");
        var home = Path.Combine(teamRoot, "members", name, "home");
        if (deleted) CheckHomeIsNotLink(teamRoot, name, home);
        using var run = BeginCleanup(teamId, name, [.. RunProfileCleanup.CleanableKinds.Where(k => kinds.Contains(k, StringComparer.Ordinal))]);
        var result = await Task.Run(() => cleanup.CleanKinds(team.Name, name, home, kinds, run), ct)
            ?? throw new BusRefusal("busy", $"{name} is running; clean up when it is idle.");
        Log($"team {team.Name}: cleaned {string.Join(", ", kinds)} of {name}: {result.RemovedEntries} entries, {result.RemovedBytes} bytes");
        return result with { Skipped = [.. result.Skipped.Select(s => s with { Path = Relative(teamRoot, s.Path) })] };
    }

    /// <summary>
    /// Removes the folder <c>members\&lt;member&gt;</c> of a member who no longer has a members row. Refused, removing nothing,
    /// for a current member, a name that is not one plain folder name, a missing folder, and while the name has a run or launch
    /// going. Skipped paths are relative to the team's folder.
    /// </summary>
    public async Task<MemberCleanup> DataRemoveMemberFolderAsync(long teamId, string member, CancellationToken ct = default)
    {
        var name = CheckedMemberName(member);
        var team = await WithGate(() => _store.Team(teamId) ?? throw new BusRefusal("no_such_team", $"there is no team {teamId}"), ct);
        var root = _store.AppDataRoot ?? throw new BusRefusal("no_app_root", "this computer has no app folder to clean");
        var teamRoot = await WithGate(() =>
        {
            if (_store.TeamMembers(teamId).Any(m => m.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                throw new BusRefusal("current_member", $"'{name}' is a member of '{team.Name}'; only the folder of a deleted member can be removed");
            return ExportSourceOf(teamId, team.Name, root).TeamRoot;
        }, ct);
        var cleanup = ProfileCleanup ?? throw new BusRefusal("no_cleanup", "this computer cannot tell whether a member is running, so nothing was removed");
        var folder = MemberFolderOf(teamRoot, name);
        if (!Directory.Exists(folder) || Ops.PathLinks.IsLink(folder))
            throw new BusRefusal("no_such_folder", $"'{team.Name}' has no members folder '{name}'");
        using var run = BeginCleanup(teamId, name, ["folder"]);
        var result = await Task.Run(() => cleanup.RemoveFolder(team.Name, name, folder, run), ct)
            ?? throw new BusRefusal("busy", $"{name} is running; remove the folder when it is idle.");
        Log($"team {team.Name}: removed the folder of {name}: {result.RemovedEntries} entries, {result.RemovedBytes} bytes");
        return result with { Skipped = [.. result.Skipped.Select(s => s with { Path = Relative(teamRoot, s.Path) })] };
    }

    /// <summary>
    /// Removes one entry of a member's home, current or deleted: <paramref name="path"/> is <c>members/&lt;member&gt;/home/&lt;entry&gt;</c>
    /// as the diagnostics' largest list gives it. Refused, removing nothing: bad_path, protected_entry, no_such_entry, busy,
    /// cleanup_running. Links inside the entry are not followed. Skipped paths are relative to the team's folder.
    /// </summary>
    public async Task<MemberCleanup> DataRemoveHomeEntryAsync(long teamId, string member, string path, CancellationToken ct = default)
    {
        if (!HomeEntryRules.TryParse(path, out var pathMember, out var entryName))
            throw new BusRefusal("bad_path", $"'{path}' is not one entry directly in a member's home (members/<member>/home/<entry>)");
        if (!pathMember.Equals(member?.Trim(), StringComparison.OrdinalIgnoreCase))
            throw new BusRefusal("bad_path", $"'{path}' is not in the home of {member}");
        var team = await WithGate(() => _store.Team(teamId) ?? throw new BusRefusal("no_such_team", $"there is no team {teamId}"), ct);
        var root = _store.AppDataRoot ?? throw new BusRefusal("no_app_root", "this computer has no app folder to clean");
        var (teamRoot, name, _) = await ResolveMemberFolderAsync(teamId, team.Name, member, root, ct);
        if (HomeEntryRules.IsProtected(entryName))
            throw new BusRefusal("protected_entry", $"'{entryName}' holds a sign-in or a tool's state and is never deleted here");
        var cleanup = ProfileCleanup ?? throw new BusRefusal("no_cleanup", "this computer cannot tell whether a member is running, so nothing was removed");
        var home = Path.Combine(teamRoot, "members", name, "home");
        CheckHomeIsNotLink(teamRoot, name, home);
        var entry = cleanup.FindHomeEntry(home, entryName)
            ?? throw new BusRefusal("no_such_entry", $"{name}'s home has no '{entryName}'");
        if (HomeEntryRules.IsProtected(entry.Name))
            throw new BusRefusal("protected_entry", $"'{entry.Name}' holds a sign-in or a tool's state and is never deleted here");
        if (entry.IsLink || Ops.PathLinks.IsLink(entry.Path))
            throw new BusRefusal("bad_path", $"'{path}' is a link; links are not followed");
        using var run = BeginCleanup(teamId, name, ["homeEntry"]);
        var result = await Task.Run(() => cleanup.RemoveEntry(team.Name, name, entry, run), ct)
            ?? throw new BusRefusal("busy", $"{name} is running; remove it when it is idle.");
        Log($"team {team.Name}: removed {entry.Name} from the home of {name}: {result.RemovedEntries} entries, {result.RemovedBytes} bytes");
        return result with { Skipped = [.. result.Skipped.Select(s => s with { Path = Relative(teamRoot, s.Path) })] };
    }

    /// <summary>A member name that is one plain folder name, trimmed; refused bad_member otherwise.</summary>
    private static string CheckedMemberName(string? member)
    {
        var name = member?.Trim() ?? "";
        if (name.Length == 0 || name is "." or ".." || name.Contains("..", StringComparison.Ordinal) || name.IndexOfAny(['/', '\\', ':', '\0']) >= 0 || Path.IsPathRooted(name))
            throw new BusRefusal("bad_member", $"'{member}' is not a member folder name");
        return name;
    }

    /// <summary>The full path of <c>members\&lt;name&gt;</c>, which must be a direct child of the members folder (bad_member otherwise).</summary>
    private static string MemberFolderOf(string teamRoot, string name)
    {
        var members = Path.GetFullPath(Path.Combine(teamRoot, "members"));
        var folder = Path.GetFullPath(Path.Combine(members, name));
        if (!string.Equals(Path.GetDirectoryName(folder), members, StringComparison.OrdinalIgnoreCase))
            throw new BusRefusal("bad_member", $"'{name}' is not a member folder name");
        return folder;
    }

    /// <summary>A member folder or home that is a link is never entered: removing through it would reach outside the team's folder.</summary>
    private static void CheckHomeIsNotLink(string teamRoot, string name, string home)
    {
        if (Ops.PathLinks.IsLink(MemberFolderOf(teamRoot, name)) || Ops.PathLinks.IsLink(home))
            throw new BusRefusal("bad_path", $"the home of {name} is a link; links are not followed");
    }

    /// <summary>
    /// A member by name: a current one (its name as stored), else one with no members row whose folder is still here. Neither:
    /// no_such_member. A name that is not one plain folder name: bad_member.
    /// </summary>
    private async Task<(string TeamRoot, string Name, bool Deleted)> ResolveMemberFolderAsync(long teamId, string teamName, string? member, string appRoot, CancellationToken ct) =>
        await WithGate(() =>
        {
            var teamRoot = ExportSourceOf(teamId, teamName, appRoot).TeamRoot;
            if (_store.TeamMembers(teamId).FirstOrDefault(m => m.Name.Equals(member?.Trim(), StringComparison.OrdinalIgnoreCase)) is { } found)
                return (teamRoot, found.Name, false);
            var name = CheckedMemberName(member);
            var folder = MemberFolderOf(teamRoot, name);
            if (!Directory.Exists(folder) || Ops.PathLinks.IsLink(folder))
                throw new BusRefusal("no_such_member", $"'{teamName}' has no member '{member}'");
            return (teamRoot, name, true);
        }, ct);

    private CleanupTracker? _cleanupTracker;

    private CleanupTracker Cleanups => _cleanupTracker ?? Interlocked.CompareExchange(ref _cleanupTracker, new CleanupTracker(_store.Clock), null) ?? _cleanupTracker!;

    /// <summary>
    /// The clean-ups running in the team now, each with what it has removed so far. Kept in memory and read without the bus
    /// gate; a clean-up is gone from it when it ends, also when it fails.
    /// </summary>
    public IReadOnlyList<CleanupProgress> DataCleanupStatus(long teamId) => Cleanups.Running(teamId);

    private CleanupRun BeginCleanup(long teamId, string member, IReadOnlyList<string> kinds)
    {
        try { return Cleanups.Begin(teamId, member, kinds); }
        catch (CleanupRunningException e) { throw new BusRefusal("cleanup_running", e.Message); }
    }

    private static string Relative(string root, string path) => Path.GetRelativePath(root, path).Replace('\\', '/');
}
