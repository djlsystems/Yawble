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

    /// <summary>What Remove would do with what the moves that brought the team here made (<see cref="TeamMoveTarget.RemovePreview"/>); nothing for a team without such a move. Changes nothing.</summary>
    public async Task<MoveRemovePreview> MoveRemovePreviewAsync(long teamId, CancellationToken ct = default) =>
        MovesIn is { } moves && await UidForScreenAsync(teamId, ct) is { } uid
            ? await Task.Run(() => moves.RemovePreview(uid, teamId, ScriptTextsOf), ct) : MoveRemovePreview.Nothing;

    /// <summary>
    /// Removes what those moves made (<see cref="TeamMoveTarget.RemoveCreated"/>), off the caller's thread; once it has started it runs to its end, also
    /// when the caller goes away. One audit line says what was removed and what was kept and why, by name.
    /// </summary>
    /// <exception cref="MoveRemoveRefused">Code <c>remove_expired</c>.</exception>
    public async Task<MoveRemoveResult> RemoveMoveCreatedAsync(long teamId, CancellationToken ct = default)
    {
        if (MovesIn is not { } moves || (await TeamKeysForScreenAsync(ct)).FirstOrDefault(k => k.TeamId == teamId) is not { } team) return new MoveRemoveResult([], []);
        ct.ThrowIfCancellationRequested();
        return await Task.Run(() =>
        {
            var result = moves.RemoveCreated(team.Uid, teamId);
            // The call has its own audit line, with who made it; this one says what became of each entry.
            if (TeamMoveNotes.AuditText(result.Removed, result.Kept) is { } line) MoveAudit.Record(this, team.Name, "teams.moveRemoved", line);
            return result;
        }, CancellationToken.None);
    }

    /// <summary>The scripts the team uses, each by its name with the text of its code files as they are now; one that cannot be read is left out.</summary>
    private List<(string Script, string Code)> ScriptTextsOf(long teamId)
    {
        var texts = new List<(string Script, string Code)>();
        if (ScriptServices is not { } scripts) return texts;
        foreach (var use in scripts.Store.UsesOfTeam(teamId))
        {
            try
            {
                var code = scripts.Folders.Files(use.Key).Where(f => !f.Folder && f.Size <= Yawble.Core.Scripts.ScriptFolders.MaxFileBytes && IsScriptCode(f.Path)).Select(f => scripts.Folders.Read(use.Key, f.Path));
                texts.Add((use.Name, string.Join("\n", code)));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or Yawble.Core.Scripts.ScriptProblem)
            {
                Log($"script {use.Name}: whether it uses what the move made is not known ({e.GetType().Name})");
            }
        }
        return texts;
    }

    private static bool IsScriptCode(string path) =>
        !path.Contains("node_modules/", StringComparison.OrdinalIgnoreCase) && Path.GetExtension(path).ToLowerInvariant() is (".js" or ".mjs" or ".cjs" or ".ts");

    /// <summary>
    /// A team just imported has no active move yet, so lines kept under its uid and id are an older team's: an import counts its
    /// ids on from the highest one here, and a team deleted and imported again can get the same id. A failure is logged; the import stands.
    /// </summary>
    private async Task ForgetOlderMoveNotesAsync(ImportResult result)
    {
        try { await DismissMoveNotesAsync(result.TeamId, CancellationToken.None); }
        catch (Exception e) when (e is not OutOfMemoryException) { Log($"team {result.Name}: what an older move said about it was not cleared: {e.Message}"); }
    }

    /// <summary>
    /// An import has just committed this team: every open move but the one whose import it is learns that the team is not its own
    /// (<see cref="TeamMoveTarget.BroughtHere"/>). Under the gate of the import, so an undo, which looks for its team under the gate too, never sees the team
    /// without knowing this. A failure is logged; the import stands.
    /// </summary>
    private void TellMovesOfImport(ImportResult result, Guid? uid, string? byMove)
    {
        if (MovesIn is not { } moves || uid is not { } teamUid) return;
        try { moves.BroughtHere(teamUid, byMove); }
        catch (Exception e) when (e is not OutOfMemoryException) { Log($"team {result.Name}: the open moves were not told of its import ({e.GetType().Name})"); }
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

    /// <summary>The team's pause exactly as the database has it (null: it runs, or is gone), and whether it is archived. Two equal values are one and the same pause.</summary>
    internal Task<(string? PausedAt, bool Archived)> TeamPauseAsync(long teamId, CancellationToken ct = default) =>
        WithGate(() => _store.Team(teamId) is { } row ? (row.PausedAt, row.Archived) : (null, false), ct);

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

    /// <summary>
    /// What moving the team with this uid would carry: the runs going now, the repositories, the tables and what it needs. Its size is not worked out
    /// here: <see cref="MoveBytes"/> does that from <see cref="MovePreview.Folders"/>. Only the database is read under the gate. Nothing is changed.
    /// </summary>
    public async Task<MovePreview?> MovePreviewAsync(Guid uid, CancellationToken ct = default)
    {
        var read = await WithGate<(MovePreview Preview, List<string> Folders, List<(string Name, string Path)> Repos)?>(() =>
        {
            var key = _store.TeamKeys().FirstOrDefault(t => Guid.TryParse(t.Uid, out var g) && g == uid);
            if (key is null) return null;
            var runs = _store.TeamMembers(key.TeamId).Count(m => _active.Values.Any(a => a.Context.Member.Id == m.Id));
            var tables = 0;
            var folders = new List<string>();
            var repos = new List<(string Name, string Path)>();
            TeamNeeds needs;
            using (var nc = Db.OpenReadOnly(_store.ConnectionString)) needs = TeamCarry.Needs(nc, key.TeamId);
            if (_store.AppDataRoot is { } root)
            {
                using var c = Db.OpenReadOnly(_store.ConnectionString);
                tables = TeamPackageSchema.Plan(c).Item1.Count;
                var teamRoot = StoredPaths.TeamRoot(c, root, key.TeamId);
                if (teamRoot is not null) folders.Add(teamRoot);
                folders.Add(Path.Combine(root, "data", "transcripts", TeamRepos.Segment(key.Name)));
                if (teamRoot is not null)
                {
                    if (c.ScalarString("SELECT path FROM team_repos WHERE team_id = $t;", ("$t", key.TeamId)) is { Length: > 0 } main)
                        repos.Add(("main", StoredPaths.Whole(teamRoot, main)));
                    using var cmd = c.Command("SELECT path, name FROM team_extra_repos WHERE team_id = $t AND writable = 1;", ("$t", key.TeamId));
                    using var r = cmd.ExecuteReader();
                    while (r.Read()) repos.Add((r.GetString(1), StoredPaths.Whole(teamRoot, r.GetString(0))));
                }
            }
            return (new MovePreview(runs, 0, tables) { TeamId = key.TeamId, TeamName = key.Name, Needs = needs }, folders, repos);
        }, ct).ConfigureAwait(false);
        if (read is not var (preview, folders, repos)) return null;
        // The disk is looked at after the gate: a repository may be on a slow drive.
        var there = await Task.Run(() => repos.Where(r => Directory.Exists(r.Path)).ToList(), ct).ConfigureAwait(false);
        return preview with { Repos = there.Count, RepoNames = [.. there.Select(r => r.Name)], Folders = [.. folders, .. there.Select(r => r.Path)] };
    }

    /// <summary>The bytes of all files in the folders of a <see cref="MovePreview"/>, each folder counted by itself. Walks the disk, so never under the gate.</summary>
    internal static long MoveBytes(IReadOnlyList<string> folders) => folders.Sum(SizeOf);

    /// <summary>
    /// The source's half of the preview of a move that creates, from the same <c>setup.json</c> and <c>links</c> an export would write now, read back
    /// as the new computer reads them. No secret and no credential store is read, and nothing is changed. Null when no team here has the uid, or when
    /// it could not be worked out (logged): the preview then says nothing about it, and the move itself decides.
    /// </summary>
    public async Task<LinkSourceHalf?> MoveLinksAsync(Guid uid, CancellationToken ct = default)
    {
        if (await FindTeamByUidAsync(uid, ct) is not { } team) return null;
        try
        {
            return await Task.Run(() =>
            {
                using var c = Db.OpenReadOnly(_store.ConnectionString);
                var setup = TeamLinkSetup.Read(TeamLinkSetup.Collect(c, team.Id).Bytes);
                return TeamLinkCreate.SourceHalf(setup, TeamLinkMatch.Parse(TeamLinks.ToFileJson(TeamLinks.Collect(c, team.Id)), out _));
            }, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException and not OutOfMemoryException)
        {
            Log($"team {team.Name}: what a move would create could not be listed ({e.GetType().Name})");
            return null;
        }
    }

    /// <summary>
    /// The new computer's half: what this computer would create, reuse and leave out for the source's <c>linkPlan</c>, on its own rows, as the wire's
    /// <c>links</c>. The plan came through the cloud, so whatever is wrong with it is only logged by its kind and answered with null; an item whose text
    /// is no valid Unicode is left out. Writes nothing and reads no secret.
    /// </summary>
    public async Task<System.Text.Json.Nodes.JsonObject?> ArrivalLinksAsync(System.Text.Json.Nodes.JsonNode? linkPlan, CancellationToken ct = default)
    {
        if (linkPlan is not System.Text.Json.Nodes.JsonArray plan || (LinkCreator ?? NewLinkCreator()) is not { } creator) return null;
        try
        {
            return await Task.Run(() => creator.PreviewFromPlan(PlanText(plan)) is { } preview ? LinkPreviewWire.ToJson(preview) : null, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException and not OutOfMemoryException)
        {
            Log($"what the move would create here could not be worked out ({e.GetType().Name})");
            return null;
        }
    }

    /// <summary>
    /// Test-calls the sign-ins an import restored, as <see cref="ImportTeamAsync"/> does: for a move that would create, whose package had no settings and
    /// was therefore imported as today. The ones that do not work are named in the result.
    /// </summary>
    internal async Task<ImportResult> TestRestoredSignInsAsync(ImportResult result, CancellationToken ct)
    {
        if (result.Secrets.Restored.Count == 0 || SecretsService is not { } service) return result;
        var signIn = await service.TestTokens(result.TeamId, result.Secrets.Restored, ct);
        return signIn.Count == 0 ? result
            : result with { Needs = [.. signIn, .. result.Needs], Secrets = result.Secrets with { SignInAgain = signIn } };
    }

    private TeamLinkCreate? NewLinkCreator() =>
        _linkConnections is { } connections ? new TeamLinkCreate(_store.ConnectionString, connections, _store.Clock, Integrations) : null;

    /// <summary>The plan as text, item by item: one that cannot be written (a lone surrogate) or read again is left out, and the others stay.</summary>
    private static string PlanText(System.Text.Json.Nodes.JsonArray plan)
    {
        var items = new List<string>();
        foreach (var item in plan)
        {
            try
            {
                if (item is null) continue;
                var text = item.ToJsonString();
                using (System.Text.Json.JsonDocument.Parse(text)) items.Add(text);
            }
            catch (Exception e) when (e is InvalidOperationException or ArgumentException or System.Text.Json.JsonException) { }
        }
        return "[" + string.Join(',', items) + "]";
    }

    private static long SizeOf(string dir)
    {
        if (!Directory.Exists(dir)) return 0;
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

/// <summary>What teams.movePreview as the source says in every case: runsNow, repos, tables, and the fields below.</summary>
public sealed record MovePreview(int RunsNow, int Repos, int Tables)
{
    /// <summary>The folders <c>bytesEstimate</c> counts: the team's, its transcripts' and each repository's. For this computer only.</summary>
    internal IReadOnlyList<string> Folders { get; init; } = [];

    public long TeamId { get; init; }

    /// <summary>The team's present name.</summary>
    public string TeamName { get; init; } = "";

    /// <summary>What the team needs on the computer it moves to (as the package's manifest will say), for the target's dependency check.</summary>
    public TeamNeeds Needs { get; init; } = new();

    /// <summary>The repositories the package will carry, by the name a program gives ("main" for the team's own).</summary>
    public IReadOnlyList<string> RepoNames { get; init; } = [];
}
