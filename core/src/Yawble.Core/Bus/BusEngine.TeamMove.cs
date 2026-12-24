using Yawble.Core.Storage;
using Yawble.Core.Teams;

namespace Yawble.Core.Bus;

/// <summary>The engine's part of a cloud team move: finding a team by the uid the cloud names it with, and what is to know about a move that brought one here.</summary>
public sealed partial class BusEngine
{
    /// <summary>The moves that brought teams to this computer (set by the host; null: none).</summary>
    public TeamMoveTarget? MovesIn { get; set; }

    /// <summary>The things to know about the move that brought the team here (<see cref="TeamMoveTarget.NotesOf"/>); null when there are none.</summary>
    public async Task<MoveNotes?> MoveNotesAsync(long teamId, CancellationToken ct = default) =>
        MovesIn is { } moves && await UidForScreenAsync(teamId, ct) is { } uid ? await Task.Run(() => moves.NotesOf(uid, teamId), ct) : null;

    /// <summary>Clears them for good; safe to repeat, and nothing happens for a team that has none. <paramref name="keepCode"/>: the lines only.</summary>
    public async Task DismissMoveNotesAsync(long teamId, CancellationToken ct = default, bool keepCode = false)
    {
        if (MovesIn is { } moves && await UidForScreenAsync(teamId, ct) is { } uid) await Task.Run(() => moves.DismissNotes(uid, teamId, keepCode), ct);
    }

    /// <summary>
    /// A team just imported has no active move yet, so lines kept under its uid and id are an older team's: an import counts its
    /// ids on from the highest one here, and a team deleted and imported again can get the same id. A failure is logged; the import stands.
    /// </summary>
    private async Task ForgetOlderMoveNotesAsync(ImportResult result)
    {
        try { await DismissMoveNotesAsync(result.TeamId, CancellationToken.None); }
        catch (Exception e) when (e is not OutOfMemoryException) { Log($"team {result.Name}: what an older move said about it was not cleared: {e.Message}"); }
    }

    private async Task<string?> UidForScreenAsync(long teamId, CancellationToken ct) =>
        (await TeamKeysForScreenAsync(ct)).FirstOrDefault(k => k.TeamId == teamId)?.Uid;

    /// <summary>The team with this uid (its id and name); null when this computer holds none.</summary>
    public Task<(long Id, string Name)?> FindTeamByUidAsync(Guid uid, CancellationToken ct = default) =>
        WithGate<(long Id, string Name)?>(() =>
        {
            var key = _store.TeamKeys().FirstOrDefault(t => Guid.TryParse(t.Uid, out var g) && g == uid);
            return key is null ? null : (key.TeamId, key.Name);
        }, ct);

    /// <summary>
    /// Checks a move's export options against the team's folder before the team is paused: each home file chosen must be one
    /// an export carries (<c>bad_parts</c>), as exportStart checks them. Nothing is changed.
    /// </summary>
    public async Task CheckExportOptionsAsync(long teamId, ExportOptions options, CancellationToken ct = default)
    {
        if (options.IsEverything || options.HomeFiles.Count == 0) return;
        var team = await WithGate(() => _store.Team(teamId) ?? throw new BusRefusal("no_such_team", $"there is no team {teamId}"), ct);
        var root = _store.AppDataRoot ?? throw new BusRefusal("no_app_root", "this computer has no app folder to export from");
        CheckHomeFiles(await WithGate(() => ExportSourceOf(teamId, team.Name, root), ct), options);
    }

    /// <summary>What moving the team with this uid would carry: a rough size, the runs going now, the repositories and the tables. Nothing is changed.</summary>
    public Task<MovePreview?> MovePreviewAsync(Guid uid, CancellationToken ct = default) =>
        WithGate<MovePreview?>(() =>
        {
            var key = _store.TeamKeys().FirstOrDefault(t => Guid.TryParse(t.Uid, out var g) && g == uid);
            if (key is null) return null;
            var runs = _store.TeamMembers(key.TeamId).Count(m => _active.Values.Any(a => a.Context.Member.Id == m.Id));
            long bytes = 0;
            int repos = 0, tables = 0;
            var repoNames = new List<string>();
            TeamNeeds needs;
            using (var nc = Db.OpenReadOnly(_store.ConnectionString)) needs = TeamCarry.Needs(nc, key.TeamId);
            if (_store.AppDataRoot is { } root)
            {
                using var c = Db.OpenReadOnly(_store.ConnectionString);
                tables = TeamPackageSchema.Plan(c).Item1.Count;
                var teamRoot = StoredPaths.TeamRoot(c, root, key.TeamId);
                bytes += SizeOf(teamRoot);
                bytes += SizeOf(Path.Combine(root, "data", "transcripts", TeamRepos.Segment(key.Name)));
                if (teamRoot is not null)
                {
                    if (c.ScalarString("SELECT path FROM team_repos WHERE team_id = $t;", ("$t", key.TeamId)) is { Length: > 0 } main
                        && Directory.Exists(StoredPaths.Whole(teamRoot, main))) { repos++; bytes += SizeOf(StoredPaths.Whole(teamRoot, main)); repoNames.Add("main"); }
                    using var cmd = c.Command("SELECT path, name FROM team_extra_repos WHERE team_id = $t AND writable = 1;", ("$t", key.TeamId));
                    using var r = cmd.ExecuteReader();
                    while (r.Read())
                    {
                        var path = StoredPaths.Whole(teamRoot, r.GetString(0));
                        if (Directory.Exists(path)) { repos++; bytes += SizeOf(path); repoNames.Add(r.GetString(1)); }
                    }
                }
            }
            return new MovePreview(bytes, runs, repos, tables) { Needs = needs, RepoNames = repoNames };
        }, ct);

    private static long SizeOf(string? dir)
    {
        if (dir is null || !Directory.Exists(dir)) return 0;
        long total = 0;
        try
        {
            foreach (var f in new DirectoryInfo(dir).EnumerateFiles("*", SearchOption.AllDirectories))
                try { total += f.Length; } catch (IOException) { }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return total;
    }
}

/// <summary>teams.movePreview as the source: bytesEstimate, runsNow, repos, tables.</summary>
public sealed record MovePreview(long BytesEstimate, int RunsNow, int Repos, int Tables)
{
    /// <summary>What the team needs on the computer it moves to (as the package's manifest will say), for the target's dependency check.</summary>
    public TeamNeeds Needs { get; init; } = new();

    /// <summary>The repositories the package will carry, by the name a program gives ("main" for the team's own).</summary>
    public IReadOnlyList<string> RepoNames { get; init; } = [];
}
