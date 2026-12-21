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
            using (var c = Db.OpenReadOnly(_store.ConnectionString))
            {
                groups = TeamDataDiagnostics.MeasureDatabase(c, teamId, team.Name, ct);
                parts = TeamDataDiagnostics.MeasureParts(c, teamId, team.Name, source.TranscriptsRoot, homeFiles, ct);
            }
            var folder = TeamDataDiagnostics.MeasureFolder(source.TeamRoot, members, m => cleanup?.IsGoing(team.Name, m) == true, ct);
            var estimate = TeamPackage.Estimate(source, ct, ExportOptions.Essentials, _store.Clock);
            var essentials = new DataExportProfile(TeamPackageImport.ProfileEssentials, TeamExportProfile.EssentialsLabel, TeamExportProfile.EssentialsIncludes, estimate.Bytes);
            return new TeamDataReport(teamId, _store.Clock.GetUtcNow(), groups, folder.Files, folder.Members, [essentials], parts, homeFiles);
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
        var (teamRoot, name) = await WithGate(() =>
        {
            var found = _store.TeamMembers(teamId).FirstOrDefault(m => m.Name.Equals(member?.Trim(), StringComparison.OrdinalIgnoreCase))
                ?? throw new BusRefusal("no_such_member", $"'{team.Name}' has no member '{member}'");
            return (ExportSourceOf(teamId, team.Name, root).TeamRoot, found.Name);
        }, ct);
        var cleanup = ProfileCleanup ?? throw new BusRefusal("no_cleanup", "this computer cannot tell whether a member is running, so nothing was removed");
        var home = Path.Combine(teamRoot, "members", name, "home");
        var result = await Task.Run(() => cleanup.CleanKinds(team.Name, name, home, kinds), ct)
            ?? throw new BusRefusal("busy", $"{name} is running; clean up when it is idle.");
        Log($"team {team.Name}: cleaned {string.Join(", ", kinds)} of {name}: {result.RemovedEntries} entries, {result.RemovedBytes} bytes");
        return result with { Skipped = [.. result.Skipped.Select(s => s with { Path = Relative(teamRoot, s.Path) })] };
    }

    private static string Relative(string root, string path) => Path.GetRelativePath(root, path).Replace('\\', '/');
}
