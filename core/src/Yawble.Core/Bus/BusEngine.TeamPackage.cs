using System.Diagnostics;
using Microsoft.Data.Sqlite;
using Yawble.Core.Storage;
using Yawble.Core.Teams;

namespace Yawble.Core.Bus;

/// <summary>
/// Export team and Import team (the team package, <see cref="TeamPackage"/>). They are files on disk and need no cloud
/// account. An export pauses and drains the team first and leaves it paused; an import lands the team paused.
/// <see cref="StartExportAsync"/> and <see cref="StartImport"/> run them in the background with <see cref="BackgroundOps"/>.
/// </summary>
public sealed partial class BusEngine
{
    /// <summary>The event name published on every change of a background export or import (payload null).</summary>
    public const string BackgroundOpsEvent = "teams.backgroundOps";

    /// <summary>The part of an export and an import that runs git. Tests give it a fake.</summary>
    public ITeamRepoBundler TeamBundler { get; set; } = new GitRepoBundler();

    /// <summary>Makes the folders of an imported team's scripts; null: git, as the app makes a script's folder.</summary>
    public IScriptFolderMaker? ScriptFolderMaker { get; set; }

    /// <summary>Reads the saved version of a script an export carries; null: git, from the script's own repository.</summary>
    public IScriptVersionReader? ScriptVersionReader { get; set; }

    /// <summary>The background exports and imports: the running ones and the finished ones not yet dismissed.</summary>
    public PackageOps BackgroundOps => _backgroundOps ?? Interlocked.CompareExchange(ref _backgroundOps, new PackageOps(_store.Clock), null) ?? _backgroundOps!;

    private PackageOps? _backgroundOps;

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
    public Task<ExportResult> ExportTeamAsync(long teamId, string destFile, CancellationToken ct = default, ExportOptions? options = null, ExportSecrets? secrets = null) =>
        ExportCoreAsync(teamId, destFile, ct, null, options ?? ExportOptions.Essentials, secrets);

    private async Task<ExportResult> ExportCoreAsync(long teamId, string destFile, CancellationToken ct, PackageOps.Entry? op, ExportOptions options, ExportSecrets? secrets = null)
    {
        if (string.IsNullOrWhiteSpace(destFile)) throw new BusRefusal("bad_path", "say where to save the file");
        CheckSecrets(secrets);
        ReportPackage("export", "pausing", 0);
        try
        {
            var team = await WithGate(() => _store.Team(teamId) ?? throw new BusRefusal("no_such_team", $"there is no team {teamId}"), ct);
            if (!team.Archived)
            {
                await DrainTeamAsync(team.Name, ct);
                var drained = WaitDrainedAsync(team.Name, ct);
                while (op is not null && !drained.IsCompleted)
                {
                    // "waiting for N runs": the runs the drain still waits for.
                    var status = await DrainStatusAsync(team.Name, ct);
                    BackgroundOps.Update(op, e => e.StepDetail = $"waiting for {status.Waiting.Count} runs");
                    await Task.WhenAny(drained, Task.Delay(PackageWaitPoll, ct));
                }
                if (!await drained)
                    throw new BusRefusal("not_drained", $"'{team.Name}' did not finish pausing, so it was not exported. Nothing was changed.");
            }
            var root = _store.AppDataRoot ?? throw new BusRefusal("no_app_root", "this computer has no app folder to export from");
            // The file carries the cards, and the computer that reads it never applies the thread to them: they are current now.
            if (Board is { } board) await board.ProjectAsync(ct);
            var source = await WithGate(() => ExportSourceOf(teamId, team.Name, root), ct);
            CheckHomeFiles(source, options);
            if (op is not null && secrets is not null) BackgroundOps.Update(op, e => { e.Step = "secrets"; e.StepDetail = null; });
            var packaged = await SealSecretsAsync(teamId, secrets, ct);
            PackageHooks? hooks = null;
            if (op is not null)
            {
                var total = await Task.Run(() => TeamPackage.EstimateBytes(source, team.Name, options), ct);
                BackgroundOps.Update(op, e => { e.Total = total; e.Step = "database"; e.StepDetail = null; });
                hooks = new PackageHooks
                {
                    Step = (step, detail) =>
                    {
                        if (step == "repository") Log($"export {team.Name}: repository {detail}");
                        BackgroundOps.Update(op, e => { e.Step = step; e.StepDetail = detail; });
                    },
                    Bytes = delta => BackgroundOps.AddBytes(op, delta),
                    StepPercent = percent => BackgroundOps.SetStepPercent(op, percent),
                };
            }
            try
            {
                var pins = await CarriedPinsAsync(teamId, ct);
                // The package's own steps run from 0 to 95 of the file; the pause before it is the first 5.
                var result = await Task.Run(() => TeamPackage.Export(_store.ConnectionString, teamId, destFile, source, TeamBundler, _store.Clock,
                    (step, percent) => ReportPackage("export", step, 5 + percent * 95 / 100), ct, hooks, pins, options, packaged), ct);
                Log($"team {team.Name}: exported to {destFile}");
                ReportPackage("export", "done", 100);
                return result;
            }
            catch (GitStalledException e)
            {
                throw new BusRefusal("git_stalled", e.Message);
            }
            catch (PackageRefusal e)
            {
                throw new BusRefusal(e.Code, $"'{team.Name}' was not exported: {e.Message}. It stays paused.");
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

    /// <summary>
    /// The pins of the team's host program approvals an export carries, by the entry's name. Null: the host programs'
    /// own (<see cref="Tasks.HostTaskService.CarriedPinAsync"/>); tests give their own.
    /// </summary>
    public Func<long, CancellationToken, Task<IReadOnlyDictionary<string, Tasks.CarriedPin>>>? CarriedPinsOf { get; set; }

    /// <summary>The pin of each program's standing approval that still covers what would run; read outside the gate (it runs git).</summary>
    private async Task<IReadOnlyDictionary<string, Tasks.CarriedPin>> CarriedPinsAsync(long teamId, CancellationToken ct)
    {
        if (CarriedPinsOf is { } of) return await of(teamId, ct);
        var pins = new Dictionary<string, Tasks.CarriedPin>(StringComparer.OrdinalIgnoreCase);
        if (Integrations?.HostTasks?.Service is not { } service) return pins;
        foreach (var task in service.Store.Tasks(teamId))
            if (await service.CarriedPinAsync(task, ct) is { } pin) pins[task.Def.Name] = pin;
        return pins;
    }

    /// <summary>How big an export of the team would be and what it would leave out. Reads the disk only; the team is not paused.</summary>
    public async Task<ExportEstimate> ExportEstimateAsync(long teamId, CancellationToken ct = default, ExportOptions? options = null)
    {
        options ??= ExportOptions.Essentials;
        var team = await WithGate(() => _store.Team(teamId) ?? throw new BusRefusal("no_such_team", $"there is no team {teamId}"), ct);
        var root = _store.AppDataRoot ?? throw new BusRefusal("no_app_root", "this computer has no app folder to export from");
        var source = await WithGate(() => ExportSourceOf(teamId, team.Name, root), ct);
        CheckHomeFiles(source, options);
        return await Task.Run(() => TeamPackage.Estimate(source, ct, options, _store.Clock), ct);
    }

    /// <summary>Refuses (<c>bad_parts</c>) home files that are not files of a member's home an export carries.</summary>
    private static void CheckHomeFiles(ExportSource source, ExportOptions options)
    {
        if (options.IsEverything || options.HomeFiles.Count == 0) return;
        try { TeamExportProfile.CheckHomeFiles(source.TeamRoot, options.HomeFiles); }
        catch (PackageRefusal e) { throw new BusRefusal(e.Code, e.Message); }
    }

    /// <summary>The export options a caller sent (<c>profile</c>, <c>parts</c>); refused as <c>bad_profile</c> or <c>bad_parts</c>.</summary>
    public static ExportOptions ExportOptionsOf(System.Text.Json.Nodes.JsonNode? profile, System.Text.Json.Nodes.JsonNode? parts)
    {
        try { return TeamExportProfile.Parse(profile, parts); }
        catch (PackageRefusal e) { throw new BusRefusal(e.Code, e.Message); }
    }

    /// <summary>How often the wait for a pausing team looks at the runs it still waits for. Tests shorten it.</summary>
    internal TimeSpan PackageWaitPoll { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Starts an export in the background and returns its op id at once. Refused as "busy" while the team is already being
    /// exported. The work ends in done, failed or cancelled; the team stays paused whatever the end.
    /// </summary>
    public async Task<string> StartExportAsync(long teamId, string destFile, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(destFile)) throw new BusRefusal("bad_path", "say where to save the file");
        return (await StartExportToAsync(teamId, destFile, ct)).OpId;
    }

    /// <summary>
    /// <see cref="StartExportAsync"/> that also answers where the file goes. With no <paramref name="destFile"/> the file goes
    /// to <see cref="ExportsFolder"/> (made when missing) as <c>&lt;team&gt;-&lt;yyyyMMdd-HHmm&gt;.yawble-team</c> in local time,
    /// with -2, -3 and so on when that name is taken.
    /// </summary>
    public async Task<(string OpId, string Path)> StartExportToAsync(long teamId, string? destFile, CancellationToken ct = default, ExportOptions? options = null, ExportSecrets? secrets = null)
    {
        options ??= ExportOptions.Essentials;
        CheckSecrets(secrets);
        var team = await WithGate(() => _store.Team(teamId) ?? throw new BusRefusal("no_such_team", $"there is no team {teamId}"), ct);
        if (_store.AppDataRoot is { } appRoot) CheckHomeFiles(await WithGate(() => ExportSourceOf(teamId, team.Name, appRoot), ct), options);
        if (string.IsNullOrWhiteSpace(destFile))
        {
            var root = _store.AppDataRoot ?? throw new BusRefusal("no_app_root", "this computer has no app folder to export to");
            var folder = ExportsFolder(root);
            try { Directory.CreateDirectory(folder); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                throw new BusRefusal("export_failed", $"'{team.Name}' was not exported: the exports folder could not be made: {e.Message}");
            }
            destFile = DefaultExportFile(folder, team.Name, _store.Clock.GetLocalNow());
        }
        var op = BackgroundOps.Start("export", teamId, team.Name, destFile);
        ObserveGitWarnings();
        Log($"export {team.Name}: started, to {destFile}");
        _ = Task.Run(() => RunExportAsync(op, teamId, team.Name, destFile, options, secrets));
        return (op.Id, destFile);
    }

    /// <summary>Where an export with no path goes: <c>&lt;app data&gt;\data\exports</c>.</summary>
    public static string ExportsFolder(string appDataRoot) => Path.Combine(appDataRoot, "data", "exports");

    /// <summary>
    /// A free file name in <paramref name="folder"/> for an export of <paramref name="teamName"/> at <paramref name="localNow"/>:
    /// <c>&lt;team&gt;-&lt;yyyyMMdd-HHmm&gt;.yawble-team</c>, then -2, -3 and so on before the extension.
    /// </summary>
    internal static string DefaultExportFile(string folder, string teamName, DateTimeOffset localNow)
    {
        var bad = Path.GetInvalidFileNameChars();
        var safe = new string(teamName.Select(ch => bad.Contains(ch) ? '-' : ch).ToArray()).Trim().TrimEnd('.');
        if (safe.Length == 0) safe = "team";
        var stem = $"{safe}-{localNow.ToString("yyyyMMdd-HHmm", System.Globalization.CultureInfo.InvariantCulture)}";
        var file = Path.Combine(folder, stem + TeamPackage.Extension);
        for (var n = 2; File.Exists(file) || File.Exists(file + ".partial"); n++)
            file = Path.Combine(folder, $"{stem}-{n}{TeamPackage.Extension}");
        return file;
    }

    private async Task RunExportAsync(PackageOps.Entry op, long teamId, string teamName, string destFile, ExportOptions options, ExportSecrets? secrets)
    {
        var watch = Stopwatch.StartNew();
        try
        {
            var result = await ExportCoreAsync(teamId, destFile, op.Token, op, options, secrets);
            BackgroundOps.End(op, "done", null, result.Bytes, teamPaused: true);
            Log($"export {teamName}: done, {result.Bytes} bytes, {Seconds(watch)}");
        }
        catch (OperationCanceledException)
        {
            var paused = await TeamStaysPausedAsync(teamId);
            BackgroundOps.End(op, "cancelled", null, null, paused);
            Log($"export {teamName}: cancelled after {Seconds(watch)}; the partial file was removed");
        }
        catch (Exception e)
        {
            var paused = await TeamStaysPausedAsync(teamId);
            BackgroundOps.End(op, "failed", e.Message, null, paused);
            Log($"export {teamName}: failed after {Seconds(watch)}: {e.Message}");
        }
    }

    private async Task<bool> TeamStaysPausedAsync(long teamId)
    {
        try
        {
            return await WithGate(() =>
            {
                var row = _store.Team(teamId);
                return row is not null && (row.PausedAt is not null || row.Archived);
            }, CancellationToken.None);
        }
        catch (Exception) { return false; }
    }

    private static string Seconds(Stopwatch w) => $"{w.Elapsed.TotalSeconds:0.#} s";

    /// <summary>A warning line from a git step that was stopped goes to the core log.</summary>
    private void ObserveGitWarnings()
    {
        if (TeamBundler is GitRepoBundler { Warn: null } g) g.Warn = line => Log("warning: " + line);
    }

    /// <summary>The finished exports and imports that wait in the bell: done and failed ones, until they are dismissed.</summary>
    public IReadOnlyList<PackageOpInfo> PackageBellEntries() =>
        [.. BackgroundOps.List().Where(o => o.State is "done" or "failed")];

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
        return new ExportSource(teamRoot, Path.Combine(appRoot, "data", "transcripts", TeamRepos.Segment(name)), repos, Path.Combine(appRoot, "data", "scripts"),
            ScriptVersionReader ?? new GitScriptVersionReader(appRoot), Path.Combine(appRoot, "data", Yawble.Core.Board.BacklogFiles.Folder));
    }

    /// <summary>What importing the package at <paramref name="file"/> would do; nothing is changed. <paramref name="newName"/> is the name chosen in the name step.</summary>
    /// <param name="moving">The import of a move: a taken name or key blocks it (<see cref="ImportContext.Moving"/>).</param>
    public Task<ImportPreview> ImportPreviewAsync(string file, string? newName, CancellationToken ct = default, string? newKey = null, bool asCopy = false, bool moving = false) =>
        WithGate(() => TeamPackageImport.Preview(file, _store.ConnectionString, newName, BranchPartRefusalOf, newKey, asCopy, moving), ct);

    /// <summary>
    /// Imports the package: the team lands paused, under <paramref name="newName"/> when one is given. Refused while the preview
    /// has a blocking issue (the same name, the same uid, a branch part another team has, a newer file), and while this
    /// computer is missing what the team needs (<see cref="TeamDependencyCheck.MissingCode"/>) unless
    /// <paramref name="goAheadAnyway"/>. Afterwards the team's "Ready on this computer" checklist is written.
    /// </summary>
    /// <param name="byMove">The cloud move whose own import this is; null: the person's. The other open moves learn that the team is not theirs. A move's import is refused when the name or key is taken here (<see cref="ImportContext.Moving"/>).</param>
    /// <param name="teamMade">As in <see cref="ImportCreatingAsync"/>.</param>
    /// <param name="lenient">A move that was given no name by an older cloud: its taken key gives the team a new one, as an import of a file does (the name is chosen by the caller).</param>
    public Task<ImportResult> ImportTeamAsync(string file, string? newName, CancellationToken ct = default, ImportSecrets? secrets = null, bool goAheadAnyway = false, string? newKey = null, bool asCopy = false, ImportLinking? linking = null,
        string? byMove = null, Action<long, Guid?>? teamMade = null, bool lenient = false) =>
        ImportCoreAsync(file, newName, ct, null, goAheadAnyway, secrets, newKey, asCopy, linking, byMove, teamMade, lenient);

    /// <summary>
    /// Checks a passphrase against the sealed secrets of the package at <paramref name="file"/> (teams.importCheckPassphrase): nothing is
    /// imported and nothing kept. A wrong passphrase, or a changed entry, is refused with <c>secrets_wrong_key</c>.
    /// </summary>
    public Task ImportCheckPassphraseAsync(string file, string? passphrase, CancellationToken ct = default) =>
        Task.Run(() =>
        {
            try { TeamPackageImport.CheckPassphrase(file, passphrase); }
            catch (PackageRefusal e) { throw new BusRefusal(e.Code, e.Message); }
        }, ct);

    private async Task<ImportResult> ImportCoreAsync(string file, string? newName, CancellationToken ct, PackageOps.Entry? op, bool goAheadAnyway, ImportSecrets? secrets, string? newKey = null, bool asCopy = false, ImportLinking? linking = null,
        string? byMove = null, Action<long, Guid?>? teamMade = null, bool lenient = false)
    {
        // The probe may start a CLI: checked off the caller's thread and outside the gate, before anything is written.
        var needs = await Task.Run(() => CheckArrival(file, goAheadAnyway, linking), ct);
        var result = await ImportGatedAsync(file, newName, ct, op, secrets, newKey, asCopy, null, byMove, teamMade, lenient);
        await ForgetOlderMoveNotesAsync(result);
        var notes = await Task.Run(() => WriteArrivalChecklist(result, needs, asCopy, file, linking), CancellationToken.None);
        if (notes.Count > 0) result = result with { Needs = [.. result.Needs, .. notes] };
        result = await AskOriginsAsync(result, ct);
        if (secrets is null || secrets.WithoutSecrets || result.Secrets.Restored.Count == 0 || SecretsService is not { } service) return result;
        // The integration tokens are test-called once the team is here (outside the gate: the call goes out over the network).
        var signIn = await service.TestTokens(result.TeamId, result.Secrets.Restored, ct);
        return signIn.Count == 0 ? result
            : result with { Needs = [.. signIn, .. result.Needs], Secrets = result.Secrets with { SignInAgain = signIn } };
    }

    /// <summary>
    /// Asks each address the import set as an origin once, outside the engine's gate and after the import is written (<see cref="RepoOriginAsk"/>);
    /// the lines of those that did not answer join the import's needs. Nothing here fails or undoes the import.
    /// </summary>
    private static async Task<ImportResult> AskOriginsAsync(ImportResult result, CancellationToken ct)
    {
        if (result.Origins.Count == 0) return result;
        var lines = await RepoOriginAsk.LinesAsync(result.Origins, ct);
        return lines.Count == 0 ? result : result with { Needs = [.. result.Needs, .. lines] };
    }

    /// <summary>The sentence of <c>secrets_not_tied</c>: shown to the person, so it says what to do.</summary>
    internal const string SecretsNotTiedText = "The old computer's Yawble is older and does not tie its secrets to the package, so they cannot be trusted. Nothing was changed. Update Yawble there, or move the team without Include secrets.";

    /// <summary>
    /// For every move import with sealed secrets, creating or plain, before the first row is written: the secrets must be sealed to the settings the package
    /// holds now. Different is <c>settings_changed</c>; a list with no hashes is <c>secrets_not_tied</c>. Nothing is written. No check without secrets, and none for a
    /// package that holds no sealed secrets.
    /// </summary>
    public static void RequireMoveBinding(string file, ImportSecrets? secrets)
    {
        if (secrets is not { WithoutSecrets: false } || !TeamPackageImport.HasSealedSecrets(file)) return;
        HashCheck check;
        try { check = TeamPackageImport.CheckBinding(file, secrets); }
        catch (PackageRefusal e) { throw new BusRefusal(e.Code, e.Message); }
        switch (check)
        {
            case HashCheck.Different: throw new BusRefusal("settings_changed", "The settings changed on the way; nothing was changed.");
            case HashCheck.HashMissing: throw new BusRefusal("secrets_not_tied", SecretsNotTiedText);
        }
    }

    /// <summary>What a move that creates keeps between the import and the creation: the secrets the import left for it.</summary>
    internal sealed class CreatingImport
    {
        public IReadOnlyList<SecretItem> Deferred { get; set; } = [];
    }

    /// <summary>Makes the entries of a package's <c>setup.json</c>; null until <see cref="UseSecretStores"/> gives the engine its Connections, then built on first use.</summary>
    public TeamLinkCreate? LinkCreator { get; set; }

    /// <summary>
    /// The target's one call for a move that creates the team's Connections and integrations (the caller then owns the Test, <c>move.ready</c> and
    /// the undoing). In this order: (1) the hashes of the sealed secrets are compared with the package's <c>setup.json</c> and <c>manifest.json</c> before
    /// the first row is written (refusal <c>settings_changed</c>); (2) the import, with <see cref="ImportContext.Creating"/> (no carried approval or pin;
    /// bindings keep the package's key), which restores only the team's variables; (3) <see cref="TeamLinkCreate.Apply"/>, which gets the other secrets
    /// and writes them only into the entries it made; (4) <see cref="TeamProgramBindings.BindThroughIds"/> with the ids the creation answers. A package
    /// without a <c>setup.json</c> (an older source, or one that did not create) is imported as today and <see cref="CreatingImportResult.Links"/> is null.
    /// With secrets, a package whose sealed list is the bare one (no hashes) is refused (<c>secrets_not_tied</c>), as is any other move import (<see cref="RequireMoveBinding"/>).
    /// Without secrets no hash is compared.
    /// </summary>
    /// <param name="teamMade">Told as soon as the import has committed, with the new team's id and uid, before the creation starts and before anything else can look at the team (under the engine's gate, so it must not call the engine). When a later step throws, the exception reaches the caller unchanged, and this is how the caller knows which team to take back.</param>
    public async Task<CreatingImportResult> ImportCreatingAsync(string file, string newName, string moveId, ImportSecrets? secrets, Action<long, Guid?>? teamMade = null,
        CancellationToken ct = default, string? newKey = null, bool asCopy = false, bool lenient = false)
    {
        SetupData? setup;
        IReadOnlyList<LinkEntryData> links;
        try
        {
            setup = TeamPackageImport.SetupOfFile(file);
            links = TeamPackageImport.LinksOfFile(file).Entries;
            // Before any row is written: the secrets are sealed to the settings the package holds now.
            // Also when the package names no setup: a file whose setup was taken out must not get its secrets restored by name.
            RequireMoveBinding(file, secrets);
        }
        catch (PackageRefusal e) { throw new BusRefusal(e.Code, e.Message); }
        var creating = setup is null ? null : new CreatingImport();

        var needs = await Task.Run(() => CheckArrival(file, true, ImportLinking.None), ct);
        // teamMade is told before the notes and the checklist, so a failure in them also finds the team to take back.
        var imported = await ImportGatedAsync(file, newName, ct, null, secrets, newKey, asCopy, creating, moveId, teamMade, lenient);
        await ForgetOlderMoveNotesAsync(imported);
        var notes = await Task.Run(() => WriteArrivalChecklist(imported, needs, asCopy, file, ImportLinking.None, creating: setup is not null), CancellationToken.None);
        if (notes.Count > 0) imported = imported with { Needs = [.. imported.Needs, .. notes] };
        imported = await AskOriginsAsync(imported, ct);
        if (setup is null || creating is null) return new CreatingImportResult(imported, null, null);

        var creator = LinkCreator ?? new TeamLinkCreate(_store.ConnectionString, _linkConnections ?? throw new BusRefusal("secrets_unavailable", "This computer has no Connections to create."), _store.Clock, Integrations);
        var made = await Task.Run(() => creator.Apply(new LinkCreateRequest(moveId, imported.TeamId, setup, links, creating.Deferred.Count > 0 ? creating.Deferred : null)), CancellationToken.None);
        var bound = await Task.Run(() =>
        {
            using var c = Db.Open(_store.ConnectionString);
            return c.InTransaction(tx => TeamProgramBindings.BindThroughIds(c, tx, imported.TeamId, made.Ids));
        }, CancellationToken.None);
        imported = await Task.Run(() => WriteMoveReady(imported, setup, made, bound), CancellationToken.None);
        return new CreatingImportResult(imported, made, bound) { Lists = MoveLinkLists.Of(setup, made) };
    }

    /// <summary>
    /// What the creation leaves for the person, once <see cref="TeamLinkCreate.Apply"/> and the bindings are done: the items to do (the team's checklist,
    /// <see cref="TeamReadyChecklist.WriteMoveItems"/>), the lines to know (put in the import's needs, which are the move notes) and the audit line. A failure in
    /// any of it is logged by name and never fails the move.
    /// </summary>
    private ImportResult WriteMoveReady(ImportResult imported, SetupData setup, LinkCreateResult made, TeamProgramBindings.BoundBindings bound)
    {
        try { ReadyChecklist.WriteMoveItems(imported.TeamId, setup, made, line => Log($"team {imported.Name}: {line}")); }
        catch (Exception e) when (e is not OutOfMemoryException) { Log($"team {imported.Name}: the Ready data of the move was not written ({e.GetType().Name})"); }
        // One line on this computer, by name. The method is not an RPC, and a method that is no read verb is audited as a change.
        try { Teams.MoveAudit.Record(this, imported.Name, "teams.moveCreated", TeamMoveNotes.AuditText(made)); }
        catch (Exception e) when (e is not OutOfMemoryException) { Log($"team {imported.Name}: the audit line of the move was not written ({e.GetType().Name})"); }
        try
        {
            var lines = TeamMoveNotes.Lines(setup, made, bound);
            return imported with { Needs = [.. lines.First, .. imported.Needs, .. lines.Last] };
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            Log($"team {imported.Name}: the notes of the move were not written ({e.GetType().Name})");
            return imported;
        }
    }

    private Guid? TeamUidOf(long teamId)
    {
        using var c = Db.Open(_store.ConnectionString);
        var bytes = c.Query("SELECT uid FROM teams WHERE id = $t;", r => r.IsDBNull(0) ? null : (byte[])r[0], ("$t", teamId)).FirstOrDefault();
        return bytes is { Length: 16 } ? TeamKeys.UidOf(bytes) : null;
    }

    private Task<ImportResult> ImportGatedAsync(string file, string? newName, CancellationToken ct, PackageOps.Entry? op, ImportSecrets? secrets, string? newKey, bool asCopy, CreatingImport? creating = null,
        string? byMove = null, Action<long, Guid?>? teamMade = null, bool lenient = false) =>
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
                ScriptFolderMaker = ScriptFolderMaker,
                BackupDir = Path.Combine(root, "data", "backups"),
                Clock = _store.Clock,
                Progress = (step, percent) =>
                {
                    ReportPackage("import", step, percent);
                    if (op is not null && ImportStepOf(step) is { } contractStep && contractStep != "repository")
                        BackgroundOps.Update(op, e => { e.Step = contractStep; e.StepDetail = null; });
                },
                RepoStarted = op is null ? null : name =>
                {
                    Log($"import {op.TeamName}: repository {name}");
                    BackgroundOps.Update(op, e => { e.Step = "repository"; e.StepDetail = name; });
                },
                Bytes = op is null ? null : delta => BackgroundOps.AddBytes(op, delta),
                Cancel = ct,
                Secrets = secrets,
                Creating = creating is not null,
                Moving = byMove is not null && !lenient,
                RestoreSecrets = creating is not null && secrets is not null
                    // A move that creates restores only the team's variables here; a Connection's secret and an MCP variable are written by the creation,
                    // into the entries it made, and never by name into a Connection that was here before.
                    ? (teamId, items) =>
                    {
                        var now = items.Where(i => i.Kind == SecretItem.TeamEnvKind).ToList();
                        creating.Deferred = [.. items.Where(i => i.Kind != SecretItem.TeamEnvKind)];
                        var done = now.Count > 0 && SecretsService is { } vars
                            ? vars.Restore(teamId, now, "the move", secrets.From ?? "an exported file", secrets.Via, keepExisting: asCopy)
                            : new SecretRestore([], [.. now.Select(i => i.Label)]) { SetAgainItems = [.. now.Select(i => new SecretToSet(i.Kind, i.Name, i.Ref))], HandledItems = [.. now.Select(i => new SecretToSet(i.Kind, i.Name, i.Ref))] };
                        return done with { HandledItems = [.. done.HandledItems, .. creating.Deferred.Select(i => new SecretToSet(i.Kind, i.Name, i.Ref))] };
                    }
                : secrets is null || SecretsService is not { } service ? null
                    : (teamId, items) => service.Restore(teamId, items, secrets.Via == TeamSecrets.ViaMove ? "the move" : Provenance.Actor.Current?.User ?? Provenance.Actor.LocalUser,
                        secrets.From ?? "an exported file", secrets.Via, keepExisting: asCopy),
            };
            ReportPackage("import", "checking", 0);
            try
            {
                var result = TeamPackageImport.Apply(file, _store.ConnectionString, newName, ctx, newKey, asCopy);
                TeamRepos.KeepBranchPart(result.Name, _store.TeamBranchName(result.TeamId));
                Log($"team {result.Name}: imported from {file}, paused");
                if (MovesIn is not null || teamMade is not null)
                {
                    var uid = TeamUidOf(result.TeamId);
                    TellMovesOfImport(result, uid, byMove);
                    teamMade?.Invoke(result.TeamId, uid);
                }
                return result;
            }
            catch (PackageRefusal e)
            {
                ReportPackage("import", "failed", PackageProgressNow?.Percent ?? 0);
                throw new BusRefusal(e.Code, e.Message);
            }
            catch (GitStalledException e)
            {
                ReportPackage("import", "failed", PackageProgressNow?.Percent ?? 0);
                throw new BusRefusal("git_stalled", e.Message);
            }
            catch (Exception e)
            {
                ReportPackage("import", EndStep(e), PackageProgressNow?.Percent ?? 0);
                throw;
            }
        }, ct);

    /// <summary>The contract's step word for one of the import's own step names (null: keep the current one).</summary>
    private static string? ImportStepOf(string step) => step switch
    {
        "checking" => "checking",
        "staging" or "rows" or "preparing" => "reading",
        "files" => "documents",
        "repositories" => "repository",
        "finishing" or "merging" => "database",
        _ => null,
    };

    /// <summary>
    /// Starts an import in the background and returns its op id at once. Refused as "busy" while another import runs.
    /// The team lands paused. Refused at once, before anything starts, while this computer is missing what the team needs
    /// (<see cref="TeamDependencyCheck.MissingCode"/>) unless <paramref name="goAheadAnyway"/>.
    /// </summary>
    public string StartImport(string file, string? newName, bool goAheadAnyway = false, ImportSecrets? secrets = null, string? newKey = null, bool asCopy = false, ImportLinking? linking = null)
    {
        if (string.IsNullOrWhiteSpace(file)) throw new BusRefusal("bad_path", "say which file to import");
        // Checked here so the refusal is the start's answer; the background import does not ask again.
        if (CheckArrival(file, goAheadAnyway, linking) is not null) goAheadAnyway = true;
        var label = string.IsNullOrWhiteSpace(newName) ? Path.GetFileNameWithoutExtension(file) : newName.Trim();
        var op = BackgroundOps.Start("import", null, label, file);
        ObserveGitWarnings();
        Log($"import {label}: started, from {file}");
        _ = Task.Run(() => RunImportAsync(op, file, newName, label, goAheadAnyway, secrets, newKey, asCopy, linking));
        return op.Id;
    }

    private async Task RunImportAsync(PackageOps.Entry op, string file, string? newName, string label, bool goAheadAnyway, ImportSecrets? secrets, string? newKey, bool asCopy, ImportLinking? linking)
    {
        var watch = Stopwatch.StartNew();
        try
        {
            long size = 0;
            try
            {
                size = new FileInfo(file).Length;
                using var zip = System.IO.Compression.ZipFile.OpenRead(file);
                var total = zip.Entries.Sum(e => e.Length);
                BackgroundOps.Update(op, e => { e.Total = total; e.Step = "checking"; });
            }
            catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException) { /* the import itself says what is wrong with the file */ }
            var result = await ImportCoreAsync(file, newName, op.Token, op, goAheadAnyway, secrets, newKey, asCopy, linking);
            BackgroundOps.Update(op, e => { e.TeamId = result.TeamId; e.TeamName = result.Name; });
            BackgroundOps.End(op, "done", null, size, teamPaused: true, result.Needs);
            Log($"import {result.Name}: done, {size} bytes read, {Seconds(watch)}");
            LogImportNeeds(result.Name, PackageOps.LimitNeeds(result.Needs));
        }
        catch (OperationCanceledException)
        {
            BackgroundOps.End(op, "cancelled", null, null, false);
            Log($"import {label}: cancelled after {Seconds(watch)}; nothing was kept");
        }
        catch (Exception e)
        {
            BackgroundOps.End(op, "failed", e.Message, null, false);
            Log($"import {label}: failed after {Seconds(watch)}: {e.Message}");
        }
    }

    /// <summary>Writes an import's lines, already cut, to the core log: one entry each (an import from a file and a move alike).</summary>
    internal void LogImportNeeds(string teamName, IReadOnlyList<string> lines)
    {
        foreach (var line in lines) Log($"import {teamName}: needs: {line}");
    }

    /// <summary>The refusal text when another team's branch part is this name's, else null. Under the gate.</summary>
    private string? BranchPartRefusalOf(string name)
    {
        var names = _store.Teams().Select(t => t.Name).ToList();
        return TeamRepos.BranchPartHolder(name, names, null) is { } holder ? TeamRepos.BranchPartTakenMessage(name, holder, names, null) : null;
    }
}
