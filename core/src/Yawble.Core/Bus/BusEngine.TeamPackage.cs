using Microsoft.Data.Sqlite;
using Yawble.Core.Storage;
using Yawble.Core.Teams;

namespace Yawble.Core.Bus;

/// <summary>
/// Export team and Import team (the team package, <see cref="TeamPackage"/>). They are files on disk and need no cloud
/// account. An export pauses and drains the team first and leaves it paused; an import lands the team paused.
/// </summary>
public sealed partial class BusEngine
{
    /// <summary>The part of an export and an import that runs git. Tests give it a fake.</summary>
    public ITeamRepoBundler TeamBundler { get; set; } = new GitRepoBundler();

    private PackageProgress? _packageProgress;

    /// <summary>Raised at each step of an export or an import (never under the gate's wait): the shell shows it as a bar.</summary>
    public event Action<PackageProgress>? PackageProgressChanged;

    /// <summary>
    /// Where the latest export or import is, or null when none ran since start. A step of done, failed or cancelled ends it.
    /// Read without the gate, so it answers while the work runs.
    /// </summary>
    public PackageProgress? PackageProgressNow => Volatile.Read(ref _packageProgress);

    private void ReportPackage(string op, string step, int percent)
    {
        var p = new PackageProgress(op, step, Math.Clamp(percent, 0, 100));
        Volatile.Write(ref _packageProgress, p);
        try { PackageProgressChanged?.Invoke(p); }
        catch (Exception) { /* a listener must not fail the work */ }
    }

    private static string EndStep(Exception e) => e is OperationCanceledException ? "cancelled" : "failed";

    /// <summary>
    /// Writes the team to <paramref name="destFile"/>. The team is paused and drained first (an archived team has nothing to
    /// drain); a drain that does not finish refuses the export. The team stays paused afterwards.
    /// </summary>
    public async Task<ExportResult> ExportTeamAsync(long teamId, string destFile, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(destFile)) throw new BusRefusal("bad_path", "say where to save the file");
        ReportPackage("export", "pausing", 0);
        try
        {
            var team = await WithGate(() => _store.Team(teamId) ?? throw new BusRefusal("no_such_team", $"there is no team {teamId}"), ct);
            if (!team.Archived)
            {
                await DrainTeamAsync(team.Name, ct);
                if (!await WaitDrainedAsync(team.Name, ct))
                    throw new BusRefusal("not_drained", $"'{team.Name}' did not finish pausing, so it was not exported. Nothing was changed.");
            }
            var root = _store.AppDataRoot ?? throw new BusRefusal("no_app_root", "this computer has no app folder to export from");
            var source = await WithGate(() => ExportSourceOf(teamId, team.Name, root), ct);
            try
            {
                // The package's own steps run from 0 to 95 of the file; the pause before it is the first 5.
                var result = await Task.Run(() => TeamPackage.Export(_store.ConnectionString, teamId, destFile, source, TeamBundler, _store.Clock,
                    (step, percent) => ReportPackage("export", step, 5 + percent * 95 / 100), ct), ct);
                Log($"team {team.Name}: exported to {destFile}");
                ReportPackage("export", "done", 100);
                return result;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or SqliteException)
            {
                throw new BusRefusal("export_failed", $"'{team.Name}' was not exported: {e.Message}. It stays paused.");
            }
        }
        catch (Exception e)
        {
            ReportPackage("export", EndStep(e), PackageProgressNow?.Percent ?? 0);
            throw;
        }
    }

    /// <summary>How big an export of the team would be and what it would leave out. Reads the disk only; the team is not paused.</summary>
    public async Task<ExportEstimate> ExportEstimateAsync(long teamId, CancellationToken ct = default)
    {
        var team = await WithGate(() => _store.Team(teamId) ?? throw new BusRefusal("no_such_team", $"there is no team {teamId}"), ct);
        var root = _store.AppDataRoot ?? throw new BusRefusal("no_app_root", "this computer has no app folder to export from");
        var source = await WithGate(() => ExportSourceOf(teamId, team.Name, root), ct);
        return await Task.Run(() => TeamPackage.Estimate(source, ct), ct);
    }

    private ExportSource ExportSourceOf(long teamId, string name, string appRoot)
    {
        using var c = Db.OpenReadOnly(_store.ConnectionString);
        var teamRoot = StoredPaths.TeamRoot(c, appRoot, teamId) ?? throw new BusRefusal("no_such_team", $"there is no team {teamId}");
        var repos = new List<PackageRepo>();
        if (c.ScalarString("SELECT path FROM team_repos WHERE team_id = $t;", ("$t", teamId)) is { Length: > 0 } main && Directory.Exists(StoredPaths.Whole(teamRoot, main)))
            repos.Add(new PackageRepo("repo", "team", StoredPaths.Whole(teamRoot, main)));
        using (var cmd = c.Command("SELECT name, path FROM team_extra_repos WHERE team_id = $t AND writable = 1 ORDER BY name;", ("$t", teamId)))
        using (var r = cmd.ExecuteReader())
            while (r.Read())
            {
                var path = StoredPaths.Whole(teamRoot, r.GetString(1));
                if (Directory.Exists(path)) repos.Add(new PackageRepo(r.GetString(0), "extra", path));
            }
        return new ExportSource(teamRoot, Path.Combine(appRoot, "data", "transcripts", TeamRepos.Segment(name)), repos);
    }

    /// <summary>What importing the package at <paramref name="file"/> would do; nothing is changed. <paramref name="newName"/> is the name chosen in the name step.</summary>
    public Task<ImportPreview> ImportPreviewAsync(string file, string? newName, CancellationToken ct = default) =>
        WithGate(() => TeamPackageImport.Preview(file, _store.ConnectionString, newName, BranchPartRefusalOf), ct);

    /// <summary>
    /// Imports the package: the team lands paused, under <paramref name="newName"/> when one is given. Refused while the preview
    /// has a blocking issue (the same name, the same uid, a branch part another team has, a newer file).
    /// </summary>
    public Task<ImportResult> ImportTeamAsync(string file, string? newName, CancellationToken ct = default) =>
        WithGate(() =>
        {
            var root = _store.AppDataRoot ?? throw new BusRefusal("no_app_root", "this computer has no app folder to import into");
            var ctx = new ImportContext
            {
                AppRoot = root,
                DataDir = Path.Combine(root, "data"),
                BranchPartRefusal = BranchPartRefusalOf,
                KeyTaken = _store.KeyTaken,
                FolderTaken = f => _store.FolderTaken(f) || Repos?.FolderOnDisk(f) == true,
                Bundler = TeamBundler,
                BackupDir = Path.Combine(root, "data", "backups"),
                Clock = _store.Clock,
                Progress = (step, percent) => ReportPackage("import", step, percent),
                Cancel = ct,
            };
            ReportPackage("import", "checking", 0);
            try
            {
                var result = TeamPackageImport.Apply(file, _store.ConnectionString, newName, ctx);
                TeamRepos.KeepBranchPart(result.Name, _store.TeamBranchName(result.TeamId));
                Log($"team {result.Name}: imported from {file}, paused");
                return result;
            }
            catch (PackageRefusal e)
            {
                ReportPackage("import", "failed", PackageProgressNow?.Percent ?? 0);
                throw new BusRefusal(e.Code, e.Message);
            }
            catch (Exception e)
            {
                ReportPackage("import", EndStep(e), PackageProgressNow?.Percent ?? 0);
                throw;
            }
        }, ct);

    /// <summary>The refusal text when another team's branch part is this name's, else null. Under the gate.</summary>
    private string? BranchPartRefusalOf(string name)
    {
        var names = _store.Teams().Select(t => t.Name).ToList();
        return TeamRepos.BranchPartHolder(name, names, null) is { } holder ? TeamRepos.BranchPartTakenMessage(name, holder, names, null) : null;
    }
}
